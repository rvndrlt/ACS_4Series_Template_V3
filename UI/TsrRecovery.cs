using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Crestron.SimplSharp;
using Crestron.SimplSharp.CrestronIO;
using Crestron.SimplSharp.Ssh;
using Crestron.SimplSharp.Ssh.Common;
using Newtonsoft.Json;

namespace ACS_4Series_Template_V3.UI
{
    /// <summary>
    /// Reboots a TSR-310 that is stuck replaying a source press, through the remote's own SSH
    /// console. Sibling of Cameras/PanelRecovery (TSW PROJECTRESTART over port 41795), but a
    /// TSR-310 only has SSH open (22; 41795 and 23 are closed on the 30 BPT remotes).
    ///
    /// Why (2026-11-24): a TSR-310 can lose the release of a quickly repeated press and then
    /// replay that press on every wake (Suite 2 TP-33, 11-20 to 11-22). TouchpanelUI's press +
    /// release gate (TSRSourceEdge) already stops the replays from changing anything, but the
    /// stuck button itself stops working - its release only arrives 28 s to 9 min later, or when
    /// the remote sleeps - until the remote restarts. The SDK has no reboot join for a TSR-310;
    /// its console does: REBOOT (Operator). Tested on a bench TSR-310 (v3.001.0016) 11-24: the
    /// command over SSH answers "Rebooting system.  Please wait...", the remote drops at once
    /// and is back on SSH 176 s later.
    ///
    /// When - only on an IDLE wake, never while someone is using the remote:
    ///  - Stuck signs come from TSRSourceEdge: a press released only by the remote going offline,
    ///    a press held over 10 s, or a replay arriving with a wake. A replay is counted when its
    ///    press arrives (once per wake), so the remote is awake right then.
    ///  - On a wake that replays the stuck button, with SignsToReboot signs inside SignWindow,
    ///    the program logs in to the remote at once (invisible on the remote) and waits.
    ///  - REBOOT goes at one of two moments:
    ///    1. QuietMs after the wake, if nothing else came from the remote (no other button, list
    ///       or dock change) - an idle wake.
    ///    2. QuietAfterOffMs after a Room Off (join 150) with nothing pressed since - someone used
    ///       it and turned the room off. Another Room Off restarts the wait; any other press holds
    ///       it until the next Room Off.
    ///    Otherwise (it sleeps without a Room Off, or MaxWaitPerWake passes) log out, no reboot,
    ///    and try again on its next replay wake.
    ///  Data (usage logs): every Suite 2 wake nobody touched lasted 27-28 s, and in wakes with a
    ///  person the first logged press came 4-14 s after the wake (one at 27 s). After a final
    ///  Room Off, 59 of 98 TSR-310 wakes (30 days) slept 32-41 s later; the rest were docked.
    ///  Audio Off (148) / Video Off (149) leave the other half on, so they don't count.
    /// Caps: one reboot per remote per MinBetweenReboots, MaxRebootsPerDay for the house, and at
    /// least MinBetweenAttempts after a failed try. A skipped wake is not an attempt.
    ///
    /// OPT-IN via \NVRAM\tsrRecovery.json - absent = inert (the gate and alerts still work):
    ///     { "enabled": true, "username": "acs", "password": "..." }
    /// A remote with authentication off logs in as "crestron" with an empty password.
    /// Console: tsrreboot | tsrreboot setup &lt;user&gt; [password] | tsrreboot on|off | tsrreboot now &lt;tp&gt;
    /// </summary>
    public class TsrRecovery
    {
        public const string ConfigFilePath = @"\NVRAM\tsrRecovery.json";
        private const int SshPort = 22;
        private const int SignsToReboot = 2;
        private static readonly TimeSpan SignWindow = TimeSpan.FromHours(12);
        private static readonly TimeSpan MinBetweenReboots = TimeSpan.FromHours(6);
        private static readonly TimeSpan MinBetweenAttempts = TimeSpan.FromMinutes(30);
        private const int MaxRebootsPerDay = 4;
        private const int QuietMs = 18000;          // REBOOT this long after the wake, if nothing was pressed
        private const uint RoomOffJoin = 150;       // TSR power page Room Off
        private const int QuietAfterOffMs = 6000;   // ...or this long after a Room Off, if nothing since
        private static readonly TimeSpan MaxWaitPerWake = TimeSpan.FromMinutes(10);
        private const int MaxActivityPerWake = 20;  // newest kept

        private const int Wait = 0, Send = 1, GiveUp = 2;
        private delegate int DecideFn(out string text);

        private class Config
        {
            [JsonProperty("enabled")] public bool Enabled { get; set; }
            [JsonProperty("username")] public string Username { get; set; }
            [JsonProperty("password")] public string Password { get; set; }
        }

        private class Activity
        {
            public uint Join;       // UI digital join; 0 = not a join (list, dock)
            public string What;
            public DateTime At;
        }

        /// <summary>One online period of one remote.</summary>
        private class Wake
        {
            public DateTime At;
            public uint StuckJoin;
            public bool ReplayCounted;
            public readonly List<Activity> Activity = new List<Activity>();
        }

        private readonly ControlSystem _cs;
        private readonly object _lock = new object();
        private Config _cfg;
        private readonly Dictionary<ushort, List<DateTime>> _signs = new Dictionary<ushort, List<DateTime>>();
        private readonly Dictionary<ushort, Wake> _wakes = new Dictionary<ushort, Wake>();
        private readonly Dictionary<ushort, DateTime> _lastReboot = new Dictionary<ushort, DateTime>();
        private readonly Dictionary<ushort, DateTime> _lastAttempt = new Dictionary<ushort, DateTime>();
        private readonly Dictionary<ushort, string> _lastResult = new Dictionary<ushort, string>();
        private readonly HashSet<ushort> _inProgress = new HashSet<ushort>();
        private readonly List<DateTime> _reboots = new List<DateTime>();

        public TsrRecovery(ControlSystem cs)
        {
            _cs = cs;
            Load();
        }

        public void Load()
        {
            Config cfg = null;
            try
            {
                // TrimStart: files saved by builds before 2026-12-01 start with a UTF-8 byte-order
                // mark, which File.ReadToEnd leaves in and Json.NET refuses ("Unexpected character
                // ... Line 0, position 0"). That silently turned the automatic reboot off at the
                // 11-30 processor reboot. Save now writes without one.
                if (File.Exists(ConfigFilePath))
                    cfg = JsonConvert.DeserializeObject<Config>(
                        File.ReadToEnd(ConfigFilePath, System.Text.Encoding.UTF8).TrimStart('﻿'));
            }
            catch (Exception ex)
            {
                ErrorLog.Error("TsrRecovery: can't read {0}: {1}", ConfigFilePath, ex.Message);
            }
            lock (_lock) { _cfg = cfg; }
            CrestronConsole.PrintLine("TsrRecovery: {0}", cfg == null ? "no " + ConfigFilePath + " - automatic remote reboot off"
                : string.Format("automatic remote reboot {0}, user '{1}'", cfg.Enabled ? "ON" : "off", cfg.Username));
        }

        // ------------------------------------------------------------------ events from TouchpanelUI

        /// <summary>A TSR-310 came online: a new wake starts.</summary>
        public void OnOnline(TouchpanelUI tp)
        {
            if (tp == null) return;
            DateTime now = DateTime.Now;
            lock (_lock)
            {
                // A replay can be handled a moment before ONLINE is (TSRSourceEdge treats that as
                // part of the wake too) - keep the wake it started.
                Wake w;
                if (_wakes.TryGetValue(tp.Number, out w) && (now - w.At).TotalSeconds < 3) return;
                _wakes[tp.Number] = new Wake { At = now };
            }
        }

        /// <summary>Anything a person does on the remote: a button press (rising edge), a list
        /// press, a dock change. join = the UI digital join, 0 otherwise.</summary>
        public void OnActivity(TouchpanelUI tp, uint join, string what)
        {
            if (tp == null) return;
            DateTime now = DateTime.Now;
            lock (_lock)
            {
                Wake w;
                if (!_wakes.TryGetValue(tp.Number, out w)) return;
                if (w.Activity.Count >= MaxActivityPerWake) w.Activity.RemoveAt(0);
                w.Activity.Add(new Activity { Join = join, What = what, At = now });
            }
        }

        /// <summary>From TSRSourceEdge on a release that shows a stuck remote (released by going
        /// offline, or held over 10 s). Counted only - a reboot waits for an idle wake.</summary>
        public void OnStuckSign(TouchpanelUI tp, string reason)
        {
            if (tp == null) return;
            lock (_lock) { AddSign(tp.Number, DateTime.Now); }
        }

        /// <summary>From TSRSourceEdge when a press of a button whose last press was never
        /// released arrives with a wake: the remote is stuck and awake right now.</summary>
        public void OnWakeReplay(TouchpanelUI tp, uint join)
        {
            if (tp == null) return;
            DateTime now = DateTime.Now;
            Wake w;
            Config cfg = null;
            string note = null;
            lock (_lock)
            {
                if (!_wakes.TryGetValue(tp.Number, out w))
                {
                    w = new Wake { At = tp.OnlineSince != DateTime.MinValue ? tp.OnlineSince : now };
                    _wakes[tp.Number] = w;
                }
                // The release-and-re-press pattern replays twice in one wake: one sign per wake.
                if (w.ReplayCounted) return;
                w.ReplayCounted = true;
                w.StuckJoin = join;
                int signs = AddSign(tp.Number, now);

                if (_cfg == null || !_cfg.Enabled || string.IsNullOrEmpty(_cfg.Username)
                    || signs < SignsToReboot || _inProgress.Contains(tp.Number)) return;
                string block = AttemptBlockReason(tp.Number, now);
                if (block != null)
                {
                    note = string.Format("TSR REBOOT not tried {0}: {1} stuck signs in {2:0} h but {3}",
                        _cs.PanelLabel(tp.Number), signs, SignWindow.TotalHours, block);
                }
                else
                {
                    _inProgress.Add(tp.Number);
                    cfg = _cfg;
                    note = string.Format("TSR REBOOT armed {0}: join {1} replayed at wake ({2} stuck signs in {3:0} h) - reboots {4} s after the wake if nothing else is pressed, or {5} s after a Room Off",
                        _cs.PanelLabel(tp.Number), join, signs, SignWindow.TotalHours, QuietMs / 1000, QuietAfterOffMs / 1000);
                }
            }
            if (note != null) _cs.UsageNote(note);
            if (cfg != null) Launch(tp, "auto", false, cfg, w);
        }

        // ------------------------------------------------------------------ rules

        /// <summary>Caller holds _lock. Returns the count inside SignWindow.</summary>
        private int AddSign(ushort tpNumber, DateTime now)
        {
            List<DateTime> list;
            if (!_signs.TryGetValue(tpNumber, out list)) { list = new List<DateTime>(); _signs[tpNumber] = list; }
            list.Add(now);
            list.RemoveAll(t => now - t > SignWindow);
            return list.Count;
        }

        /// <summary>Caller holds _lock. Null = allowed.</summary>
        private string AttemptBlockReason(ushort tpNumber, DateTime now)
        {
            DateTime last;
            if (_lastReboot.TryGetValue(tpNumber, out last) && now - last < MinBetweenReboots)
                return string.Format("it was rebooted at {0:HH:mm} (min {1:0} h apart)", last, MinBetweenReboots.TotalHours);
            if (_lastAttempt.TryGetValue(tpNumber, out last) && now - last < MinBetweenAttempts)
                return string.Format("the last try failed at {0:HH:mm} (min {1:0} min apart)", last, MinBetweenAttempts.TotalMinutes);
            _reboots.RemoveAll(t => now - t > TimeSpan.FromHours(24));
            if (_reboots.Count >= MaxRebootsPerDay)
                return string.Format("{0} remote reboots in the last 24 h already (max {0})", MaxRebootsPerDay);
            return null;
        }

        /// <summary>Send = reboot now; GiveUp = not on this wake; Wait = ask again shortly.</summary>
        private int Decide(TouchpanelUI tp, Wake w, out string text)
        {
            DateTime now = DateTime.Now;
            bool online = false;
            try { online = tp.UserInterface != null && tp.UserInterface.IsOnline; } catch { }
            lock (_lock)
            {
                Wake cur;
                if (!_wakes.TryGetValue(tp.Number, out cur) || cur != w) { text = "it went to sleep and woke again"; return GiveUp; }

                Activity last = null;
                foreach (var a in w.Activity)
                {
                    if (a.Join != 0 && a.Join == w.StuckJoin) continue;   // the stuck button itself
                    last = a;
                }
                if (!online)
                {
                    text = last == null ? "it went back to sleep first"
                         : string.Format("it went to sleep without a Room Off (last: {0} {1:0.0} s after it woke)", last.What, (last.At - w.At).TotalSeconds);
                    return GiveUp;
                }
                if (last == null && now >= w.At.AddMilliseconds(QuietMs))
                {
                    text = string.Format("idle wake, nothing pressed for {0} s", QuietMs / 1000);
                    return Send;
                }
                if (last != null && last.Join == RoomOffJoin && now >= last.At.AddMilliseconds(QuietAfterOffMs))
                {
                    text = string.Format("Room Off {0:0.0} s after it woke, nothing pressed for {1} s since", (last.At - w.At).TotalSeconds, QuietAfterOffMs / 1000);
                    return Send;
                }
                if (now >= w.At.Add(MaxWaitPerWake))
                {
                    text = string.Format("in use for {0:0} min with no Room Off", MaxWaitPerWake.TotalMinutes);
                    return GiveUp;
                }
            }
            text = null;
            return Wait;
        }

        // ------------------------------------------------------------------ reboot

        /// <summary>Console reboot: at once, no idle check, no caps.</summary>
        private void StartManualReboot(TouchpanelUI tp)
        {
            Config cfg;
            lock (_lock)
            {
                cfg = _cfg;
                if (cfg == null || string.IsNullOrEmpty(cfg.Username))
                {
                    CrestronConsole.PrintLine("tsrreboot: no login in {0} ('tsrreboot setup <user> [password]')", ConfigFilePath);
                    return;
                }
                if (_inProgress.Contains(tp.Number)) { CrestronConsole.PrintLine("tsrreboot: TP-{0} already has a reboot in progress", tp.Number); return; }
                _inProgress.Add(tp.Number);
            }
            Launch(tp, "manual (console)", true, cfg, null);
        }

        /// <summary>Caller has added tp to _inProgress. wake = null for the console (send at once);
        /// otherwise log in now and send REBOOT QuietMs after the wake only if it is still idle.</summary>
        private void Launch(TouchpanelUI tp, string why, bool manual, Config cfg, Wake wake)
        {
            // SSH takes seconds: never on a sig or timer thread.
            var t = new System.Threading.Thread(() =>
            {
                string result;
                string ip = null;
                // A replay can arrive a moment before the connection is fully up.
                for (int i = 0; i < 12 && ip == null; i++)
                {
                    ip = IpFor(tp);
                    if (ip == null && !manual) System.Threading.Thread.Sleep(250);
                    else if (ip == null) break;
                }
                if (ip == null)
                {
                    result = "SKIPPED: not connected, no IP address";
                }
                else
                {
                    DecideFn decide = null;
                    if (wake != null) decide = (out string text) => Decide(tp, wake, out text);
                    string how;
                    result = SendReboot(ip, cfg.Username, cfg.Password ?? "", decide, out how);
                    if (how != null) why += ": " + how;
                }

                bool ok = result.StartsWith("delivered", StringComparison.Ordinal);
                bool skipped = result.StartsWith("SKIPPED", StringComparison.Ordinal);
                DateTime now = DateTime.Now;
                lock (_lock)
                {
                    _inProgress.Remove(tp.Number);
                    _lastResult[tp.Number] = now.ToString("MM-dd HH:mm:ss") + " " + result;
                    if (ok)
                    {
                        _signs.Remove(tp.Number);
                        _lastReboot[tp.Number] = now;
                        _reboots.Add(now);
                    }
                    else if (!skipped && !manual)
                    {
                        _lastAttempt[tp.Number] = now;   // a failed try; a skipped wake is not one
                    }
                }
                // The rebooted remote's first real press of that button must not look like a replay.
                if (ok) { try { tp.ClearTsrStuckState(); } catch { } }

                string msg = string.Format("TSR REBOOT {0}{1} - {2} - {3}{4}", _cs.PanelLabel(tp.Number),
                    ip != null ? " at " + ip : "", why, result,
                    ok ? " (back in about 3 min)"
                       : manual ? ""
                       : skipped ? "; tried again on its next replay wake"
                       : "; tried again on a later wake, at most every 30 min");
                _cs.UsageNote(msg);
                if (!skipped) { try { ErrorLog.Warn("[TSR] {0}", msg); } catch { } }
                if (manual) CrestronConsole.PrintLine(msg);
            }) { IsBackground = true, Name = "TsrReboot" };
            t.Start();
        }

        private static string IpFor(TouchpanelUI tp)
        {
            try
            {
                if (tp.UserInterface == null || !tp.UserInterface.IsOnline) return null;
                foreach (var c in tp.UserInterface.ConnectedIpList)
                {
                    if (c != null && !string.IsNullOrEmpty(c.DeviceIpAddress)) return c.DeviceIpAddress;
                }
            }
            catch { }
            return null;
        }

        private static readonly Regex Prompt = new Regex(@">\s*$", RegexOptions.Compiled);

        /// <summary>Log in and wait for the "TSR-310>" prompt (done early, so the decision only
        /// has one line left to send). With decide != null, hold the session and ask it every
        /// 250 ms until it says Send (how = its reason) or GiveUp. Then REBOOT and wait for
        /// "Rebooting system". A session held a while may have been dropped by the remote: one
        /// fresh login if the first REBOOT gets no answer. Password and keyboard-interactive auth
        /// are both offered.</summary>
        private static string SendReboot(string ip, string user, string password, DecideFn decide, out string how)
        {
            how = null;
            SshClient client = null;
            ShellStream shell = null;
            try
            {
                string err = Open(ip, user, password, out client, out shell);
                if (err != null) return err;
                if (decide != null)
                {
                    while (true)
                    {
                        string text;
                        int d = decide(out text);
                        if (d == Send) { how = text; break; }
                        if (d == GiveUp) return "SKIPPED: " + text;
                        System.Threading.Thread.Sleep(250);
                    }
                }
                if (TryReboot(shell)) return "delivered: \"Rebooting system\"";
                if (decide == null) return "delivered?: sent REBOOT, no acknowledgement";

                Close(ref client, ref shell);
                err = Open(ip, user, password, out client, out shell);
                if (err != null) return "delivered?: sent REBOOT, no acknowledgement, and a fresh login failed (probably rebooting)";
                return TryReboot(shell) ? "delivered: \"Rebooting system\" (second login)" : "delivered?: sent REBOOT twice, no acknowledgement";
            }
            catch (Exception ex)
            {
                return "FAILED: " + ex.Message;
            }
            finally
            {
                Close(ref client, ref shell);
            }
        }

        private static string Open(string ip, string user, string password, out SshClient client, out ShellStream shell)
        {
            shell = null;
            var pwd = new PasswordAuthenticationMethod(user, password);
            var kbd = new KeyboardInteractiveAuthenticationMethod(user);
            kbd.AuthenticationPrompt += (s, e) =>
            {
                foreach (var p in e.Prompts) p.Response = password;
            };
            var info = new ConnectionInfo(ip, SshPort, user, pwd, kbd);
            info.Timeout = TimeSpan.FromSeconds(8);
            client = new SshClient(info);
            client.Connect();
            shell = client.CreateShellStream("vt100", 120, 24, 800, 600, 4096);
            return shell.Expect(Prompt, TimeSpan.FromSeconds(6)) == null ? "FAILED: logged in but no console prompt" : null;
        }

        private static bool TryReboot(ShellStream shell)
        {
            try
            {
                shell.WriteLine("REBOOT");
                return shell.Expect("Rebooting", TimeSpan.FromSeconds(6)) != null;
            }
            catch { return false; }
        }

        private static void Close(ref SshClient client, ref ShellStream shell)
        {
            try { if (shell != null) shell.Dispose(); } catch { }
            try { if (client != null) { if (client.IsConnected) client.Disconnect(); client.Dispose(); } } catch { }
            shell = null;
            client = null;
        }

        // ------------------------------------------------------------------ console

        /// <summary>Console: tsrreboot | setup &lt;user&gt; [password] | on | off | now &lt;tp&gt; | reload</summary>
        public void Command(string args)
        {
            string[] parts = (args ?? "").Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string sub = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";
            try
            {
                if (sub == "setup" && parts.Length >= 2)
                {
                    var cfg = new Config { Enabled = _cfg != null && _cfg.Enabled, Username = parts[1], Password = parts.Length >= 3 ? parts[2] : "" };
                    Save(cfg);
                    CrestronConsole.PrintLine("tsrreboot: login saved for '{0}' ({1}). Automatic reboot is {2}. 'tsrreboot now <tp>' to test.",
                        cfg.Username, cfg.Password.Length > 0 ? "with password" : "empty password", cfg.Enabled ? "ON" : "off ('tsrreboot on')");
                    return;
                }
                if (sub == "on" || sub == "off")
                {
                    if (_cfg == null || string.IsNullOrEmpty(_cfg.Username)) { CrestronConsole.PrintLine("tsrreboot: set a login first: tsrreboot setup <user> [password]"); return; }
                    var cfg = new Config { Enabled = sub == "on", Username = _cfg.Username, Password = _cfg.Password };
                    Save(cfg);
                    CrestronConsole.PrintLine("tsrreboot: automatic reboot of stuck TSR-310s is {0}", cfg.Enabled ? "ON" : "off");
                    return;
                }
                if (sub == "reload") { Load(); return; }
                ushort tpNumber;
                if (sub == "now" && parts.Length == 2 && ushort.TryParse(parts[1].ToUpperInvariant().Replace("TP-", ""), out tpNumber))
                {
                    TouchpanelUI tp;
                    if (_cs.manager == null || !_cs.manager.touchpanelZ.TryGetValue(tpNumber, out tp) || tp.TSR310 == null)
                    {
                        CrestronConsole.PrintLine("tsrreboot: TP-{0} is not a TSR-310", tpNumber);
                        return;
                    }
                    CrestronConsole.PrintLine("tsrreboot: rebooting TP-{0} - the result follows in a few seconds", tpNumber);
                    StartManualReboot(tp);
                    return;
                }
                if (sub.Length > 0)
                {
                    CrestronConsole.PrintLine("usage: tsrreboot | tsrreboot setup <user> [password] | tsrreboot on|off | tsrreboot now <tp> | tsrreboot reload");
                    return;
                }

                lock (_lock)
                {
                    CrestronConsole.PrintLine("TSR-310 automatic reboot: {0}", _cfg == null ? "no login set (" + ConfigFilePath + ")"
                        : string.Format("{0}, user '{1}'", _cfg.Enabled ? "ON" : "off", _cfg.Username));
                    CrestronConsole.PrintLine("  rule: {0} stuck signs in {1:0} h, then on a wake that replays the button: reboot {2} s after the wake if nothing else was pressed, or {3} s after a Room Off",
                        SignsToReboot, SignWindow.TotalHours, QuietMs / 1000, QuietAfterOffMs / 1000);
                    CrestronConsole.PrintLine("  caps: 1 per remote per {0:0} h, {1} per day, {2:0} min after a failed try",
                        MinBetweenReboots.TotalHours, MaxRebootsPerDay, MinBetweenAttempts.TotalMinutes);
                    var tps = _signs.Keys.Concat(_lastReboot.Keys).Concat(_lastResult.Keys).Distinct().OrderBy(x => x);
                    foreach (ushort n in tps)
                    {
                        List<DateTime> s;
                        DateTime last;
                        string res;
                        CrestronConsole.PrintLine("  TP-{0}: signs {1} | last reboot {2} | last result {3}", n,
                            _signs.TryGetValue(n, out s) ? s.Count(x => DateTime.Now - x <= SignWindow) : 0,
                            _lastReboot.TryGetValue(n, out last) ? last.ToString("MM-dd HH:mm") : "never",
                            _lastResult.TryGetValue(n, out res) ? res : "-");
                    }
                }
            }
            catch (Exception ex)
            {
                CrestronConsole.PrintLine("tsrreboot: {0}", ex.Message);
            }
        }

        private void Save(Config cfg)
        {
            string json = JsonConvert.SerializeObject(cfg, Formatting.Indented);
            using (var fs = new FileStream(ConfigFilePath, FileMode.Create))
            using (var w = new StreamWriter(fs, new System.Text.UTF8Encoding(false))) // no byte-order mark - see Load
            {
                w.Write(json);
            }
            lock (_lock) { _cfg = cfg; }
        }
    }
}
