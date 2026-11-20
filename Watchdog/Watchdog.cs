using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Crestron.SimplSharp;
using Crestron.SimplSharp.CrestronIO;
using Crestron.SimplSharpPro;
using Crestron.SimplSharpPro.DeviceSupport;
using Crestron.SimplSharpPro.EthernetCommunication;

namespace ACSWatchdog
{
    /// <summary>
    /// Restarts slot 1 (the ACS template) when it jams the way it did at 30 BPT on 2026-11-19:
    /// App01 and TLDM's IPC queues full in both directions, every panel and NVX dropped, for
    /// hours, until someone runs progreset by hand. Read README.md before changing a number here.
    ///
    /// It acts ONLY when ALL of these hold at once:
    ///   1. The heartbeat EISC to App01 is ONLINE. Offline means App01 isn't running: it was
    ///      stopped on purpose, or it's loading. That is never this program's business.
    ///   2. Both App01's start and this program's start are more than Grace ago.
    ///   3. App01 has not echoed a probe for Silence. The echo goes TLDM -> App01 callback thread
    ///      -> join write -> TLDM, the exact path that jams.
    ///   4. App01's own CTimer counter has not moved for Silence either.
    ///   5. The processor's `err` log shows at least ErrMinHits queue-full (0xb) errors naming
    ///      App01 or App1Queue in the last ErrWindow. This tells "App01 is jammed" apart from
    ///      "this watchdog's own link is broken". If `err` can't be read, it does NOT act.
    ///   6. The kill switch file is absent and the latch is not set.
    ///   7. The caps allow it: no restart in the last MinGap, and fewer than MaxPer24h in the
    ///      last 24 h. Reaching the 24 h cap sets the latch, which only `wdog clear` (App01
    ///      console) or deleting \user\watchdog\LATCHED removes.
    ///
    /// The restart is recorded in \user\watchdog\restarts.txt BEFORE the command is sent, so a
    /// restart that kills or wedges this program still counts against the caps. It never reboots
    /// the processor and never does anything but `progreset -p:1`.
    /// </summary>
    public class Watchdog
    {
        // ── tuning (see README.md) ───────────────────────────────────────────
        public const int TargetSlot = 1;
        public const uint EiscIpid = 0xC8;                 // must match App01's WatchdogLink.EiscIpid
        public const uint JoinProbe = 1;                   // analog, here -> App01
        public const uint JoinEcho = 1;                    // analog, App01 -> here
        public const uint JoinAlive = 2;                   // analog, App01 -> here
        public const uint JoinStatus = 1;                  // serial, App01 -> here

        private static readonly TimeSpan LoopEvery = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan ProbeEvery = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan Silence = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan Grace = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan MinGap = TimeSpan.FromMinutes(30);
        private const int MaxPer24h = 2;
        private static readonly TimeSpan ErrWindow = TimeSpan.FromMinutes(10);
        private const int ErrMinHits = 3;
        private static readonly TimeSpan RecoveryTimeout = TimeSpan.FromMinutes(15);
        private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan SuspectLogEvery = TimeSpan.FromMinutes(5);

        // ── state ─────────────────────────────────────────────────────────────
        private readonly ThreeSeriesTcpIpEthernetIntersystemCommunications _eisc;
        private readonly object _lock = new object();
        private readonly DateTime _startedAt = DateTime.Now;
        private DateTime _linkOnlineSince = DateTime.MinValue;
        private ushort _probe;
        private ushort _prevProbe;
        private DateTime _lastProbeSent = DateTime.MinValue;
        private DateTime _lastEchoOk = DateTime.MinValue;
        private ushort _lastAlive;
        private DateTime _lastAliveChange = DateTime.MinValue;
        private string _appStatus = "";
        private DateTime _appStatusAt = DateTime.MinValue;

        private DateTime _restartIssuedAt = DateTime.MinValue;   // MinValue = no restart pending
        private bool _sawOfflineSinceRestart;
        private DateTime _lastSuspectLog = DateTime.MinValue;
        private string _state = "starting";
        private string _errSelfTest = "not run yet";

        private System.Threading.Thread _loop;
        private volatile bool _running;
        private string _currentDay = "";

        public Watchdog(ControlSystem cs)
        {
            _eisc = new ThreeSeriesTcpIpEthernetIntersystemCommunications(EiscIpid, "127.0.0.2", cs);
            _eisc.SigChange += OnSig;
            _eisc.OnlineStatusChange += OnLink;
            var resp = _eisc.Register();
            if (resp != eDeviceRegistrationUnRegistrationResponse.Success)
            {
                ErrorLog.Error("[WDOG] EISC 0x{0:X2} failed registration: {1} - the watchdog cannot work", EiscIpid, _eisc.RegistrationFailureReason);
            }
        }

        public void Start()
        {
            if (_running) return;
            _running = true;
            Log("START ACSWatchdog: slot {0}, EISC 0x{1:X2}. Acts only if link online + no echo AND no alive for {2} min + err shows 0xb; grace {3} min; caps 1 per {4} min, {5} per 24 h then latch.",
                TargetSlot, EiscIpid, Silence.TotalMinutes, Grace.TotalMinutes, MinGap.TotalMinutes, MaxPer24h);
            _loop = new System.Threading.Thread(Loop) { IsBackground = true, Name = "ACSWatchdog" };
            _loop.Start();
        }

        public void Stop() { _running = false; }

        // ── EISC events: record only, never write from here ─────────────────

        private void OnLink(GenericBase dev, OnlineOfflineEventArgs args)
        {
            lock (_lock)
            {
                if (args.DeviceOnLine)
                {
                    _linkOnlineSince = DateTime.Now;
                    // Fresh start for App01: give it the full Silence before judging.
                    _lastEchoOk = DateTime.Now;
                    _lastAliveChange = DateTime.Now;
                }
                else
                {
                    _linkOnlineSince = DateTime.MinValue;
                    if (_restartIssuedAt != DateTime.MinValue) _sawOfflineSinceRestart = true;
                }
            }
            Log("LINK App01 heartbeat EISC {0}", args.DeviceOnLine ? "ONLINE" : "OFFLINE (App01 stopped, loading, or restarting)");
        }

        private void OnSig(BasicTriList dev, SigEventArgs args)
        {
            lock (_lock)
            {
                if (args.Sig.Type == eSigType.UShort && args.Sig.Number == JoinEcho)
                {
                    ushort v = args.Sig.UShortValue;
                    if (v != 0 && (v == _probe || v == _prevProbe)) _lastEchoOk = DateTime.Now;
                }
                else if (args.Sig.Type == eSigType.UShort && args.Sig.Number == JoinAlive)
                {
                    if (args.Sig.UShortValue != _lastAlive)
                    {
                        _lastAlive = args.Sig.UShortValue;
                        _lastAliveChange = DateTime.Now;
                    }
                }
                else if (args.Sig.Type == eSigType.String && args.Sig.Number == JoinStatus)
                {
                    _appStatus = args.Sig.StringValue ?? "";
                    _appStatusAt = DateTime.Now;
                }
            }
        }

        // ── main loop: own thread, not a CTimer ──────────────────────────────

        private void Loop()
        {
            DateTime nextStatusFile = DateTime.MinValue;
            bool selfTestDone = false;

            while (_running)
            {
                try { System.Threading.Thread.Sleep(LoopEvery); } catch { }
                DateTime now = DateTime.Now;
                try
                {
                    if (!selfTestDone && now - _startedAt > TimeSpan.FromSeconds(60))
                    {
                        selfTestDone = true;
                        int hits; string detail;
                        bool ok = ReadErr(now, out hits, out detail);
                        _errSelfTest = ok ? "err readable (" + detail + ")" : "err NOT readable: " + detail + " - restarts will never be confirmed";
                        Log("SELFTEST {0}", _errSelfTest);
                    }

                    SendProbeIfDue(now);
                    Evaluate(now);

                    if (now >= nextStatusFile)
                    {
                        nextStatusFile = now.AddSeconds(30);
                        WriteStatusFile(now);
                    }
                }
                catch (Exception ex)
                {
                    Log("ERROR in watchdog loop: {0}", ex.Message);
                }
            }
        }

        private void SendProbeIfDue(DateTime now)
        {
            if (!_eisc.IsOnline || now - _lastProbeSent < ProbeEvery) return;
            ushort next;
            lock (_lock)
            {
                _prevProbe = _probe;
                _probe = (ushort)(_probe >= 60000 ? 1 : _probe + 1);
                next = _probe;
                _lastProbeSent = now;
            }
            // May block if TLDM is jammed. That only delays this loop; the decision below
            // still runs on the next pass.
            _eisc.UShortInput[JoinProbe].UShortValue = next;
        }

        private void Evaluate(DateTime now)
        {
            DateTime linkSince, echoOk, aliveChange, restartAt;
            bool sawOffline;
            lock (_lock)
            {
                linkSince = _linkOnlineSince;
                echoOk = _lastEchoOk;
                aliveChange = _lastAliveChange;
                restartAt = _restartIssuedAt;
                sawOffline = _sawOfflineSinceRestart;
            }
            bool online = _eisc.IsOnline;

            // A restart is pending: watch for recovery, never act again until it resolves.
            if (restartAt != DateTime.MinValue)
            {
                bool recovered = online && sawOffline && now - echoOk < TimeSpan.FromMinutes(1) && echoOk > restartAt;
                if (recovered)
                {
                    Log("RECOVERED App01 is echoing again {0:0} s after the restart", (now - restartAt).TotalSeconds);
                    ErrorLog.Notice("[WDOG] App01 recovered {0:0} s after the watchdog restart", (now - restartAt).TotalSeconds);
                    lock (_lock) { _restartIssuedAt = DateTime.MinValue; _sawOfflineSinceRestart = false; }
                    _state = "healthy (recovered after restart)";
                }
                else if (now - restartAt > RecoveryTimeout)
                {
                    Log("NOT RECOVERED {0:0} min after the restart (link {1}, saw offline: {2}). NOT escalating - needs a person.",
                        (now - restartAt).TotalMinutes, online ? "online" : "offline", sawOffline);
                    ErrorLog.Error("[WDOG] App01 did NOT recover {0:0} min after the watchdog restart - manual attention needed", (now - restartAt).TotalMinutes);
                    lock (_lock) { _restartIssuedAt = DateTime.MinValue; _sawOfflineSinceRestart = false; }
                    _state = "restart did not recover App01 - waiting for a person (caps still apply)";
                }
                else
                {
                    _state = string.Format("restart issued {0:0} s ago, waiting for App01", (now - restartAt).TotalSeconds);
                }
                return;
            }

            if (!online)
            {
                _state = "App01 link offline (stopped, loading or restarting) - not acting";
                return;
            }
            if (linkSince == DateTime.MinValue) { lock (_lock) { _linkOnlineSince = linkSince = now; } }

            TimeSpan sinceStart = now - _startedAt, sinceLink = now - linkSince;
            if (sinceStart < Grace || sinceLink < Grace)
            {
                _state = string.Format("grace period ({0:0} min left)", (Grace - (sinceStart < sinceLink ? sinceStart : sinceLink)).TotalMinutes);
                return;
            }

            TimeSpan echoAge = now - echoOk, aliveAge = now - aliveChange;
            bool echoSilent = echoAge >= Silence, aliveSilent = aliveAge >= Silence;
            if (!echoSilent || !aliveSilent)
            {
                _state = echoSilent || aliveSilent
                    ? string.Format("DEGRADED: echo {0:0} s, alive {1:0} s - needs BOTH silent {2} min to act", echoAge.TotalSeconds, aliveAge.TotalSeconds, Silence.TotalMinutes)
                    : "healthy";
                return;
            }

            // Suspect. Everything from here on is logged, rate-limited.
            bool logNow = now - _lastSuspectLog >= SuspectLogEvery;
            int hits; string errDetail;
            bool errRead = ReadErr(now, out hits, out errDetail);
            if (!errRead || hits < ErrMinHits)
            {
                _state = string.Format("SUSPECT (echo {0:0} s, alive {1:0} s) but err does not confirm: {2}", echoAge.TotalSeconds, aliveAge.TotalSeconds, errDetail);
                if (logNow) { _lastSuspectLog = now; Log("SUSPECT not confirmed by err ({0}) - not acting", errDetail); }
                return;
            }

            if (File.Exists(WatchdogFiles.Disabled))
            {
                _state = "WOULD RESTART but the kill switch is OFF (wdog on to re-enable)";
                if (logNow) { _lastSuspectLog = now; Log("JAMMED (err: {0}) - kill switch is OFF, not acting", errDetail); ErrorLog.Error("[WDOG] App01 looks jammed but the watchdog is switched off"); }
                return;
            }
            if (File.Exists(WatchdogFiles.Latched))
            {
                _state = "WOULD RESTART but LATCHED (caps reached; wdog clear to re-arm)";
                if (logNow) { _lastSuspectLog = now; Log("JAMMED (err: {0}) - LATCHED, not acting", errDetail); ErrorLog.Error("[WDOG] App01 looks jammed but the watchdog is latched (caps reached)"); }
                return;
            }

            List<DateTime> history = LoadRestarts();
            DateTime last = history.Count > 0 ? history.Max() : DateTime.MinValue;
            int in24h = history.Count(t => now - t < TimeSpan.FromHours(24));
            if (last != DateTime.MinValue && now - last < MinGap)
            {
                _state = string.Format("WOULD RESTART but the last one was {0:0} min ago (min gap {1} min)", (now - last).TotalMinutes, MinGap.TotalMinutes);
                if (logNow) { _lastSuspectLog = now; Log("JAMMED - inside the {0} min gap since the last restart, not acting", MinGap.TotalMinutes); }
                return;
            }
            if (in24h >= MaxPer24h)
            {
                SafeWrite(WatchdogFiles.Latched, string.Format("Latched {0:yyyy-MM-dd HH:mm:ss}: {1} restarts in 24 h and App01 jammed again. 'wdog clear' on the App01 console to re-arm.\n", now, in24h));
                _state = "LATCHED just now (caps reached)";
                Log("LATCH {0} restarts in the last 24 h and App01 is jammed again. Not acting; latched until 'wdog clear'.", in24h);
                ErrorLog.Error("[WDOG] latched: App01 jammed again after {0} restarts in 24 h - needs a person", in24h);
                return;
            }

            Restart(now, echoAge, aliveAge, errDetail, in24h);
        }

        private void Restart(DateTime now, TimeSpan echoAge, TimeSpan aliveAge, string errDetail, int in24h)
        {
            // Record FIRST, so this restart counts against the caps even if what follows hangs.
            AppendRestart(now);
            string status; DateTime statusAt;
            lock (_lock) { status = _appStatus; statusAt = _appStatusAt; _restartIssuedAt = now; _sawOfflineSinceRestart = false; }

            Log("RESTART slot {0}: link online, no echo for {1:0} s, no alive for {2:0} s, err: {3}. App01's last status \"{4}\" at {5}. Restart {6} of max {7} in 24 h.",
                TargetSlot, echoAge.TotalSeconds, aliveAge.TotalSeconds, errDetail, status,
                statusAt == DateTime.MinValue ? "never" : statusAt.ToString("HH:mm:ss"), in24h + 1, MaxPer24h);
            ErrorLog.Error("[WDOG] restarting slot {0}: App01 jammed (no echo {1:0} s, no alive {2:0} s, err {3})", TargetSlot, echoAge.TotalSeconds, aliveAge.TotalSeconds, errDetail);
            _state = "restart issued";

            string cmd = "progreset -p:" + TargetSlot;
            string resp;
            bool ok = RunCommand(cmd, out resp);
            Log("RESTART sent '{0}': {1} {2}", cmd, ok ? "returned" : "FAILED/TIMED OUT", Short(resp, 300));
        }

        // ── err confirmation ─────────────────────────────────────────────────

        private static readonly Regex ErrTime = new Regex(@"#\s*(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\s*#", RegexOptions.Compiled);

        /// <summary>Counts queue-full errors that name the target slot in the last ErrWindow.</summary>
        private bool ReadErr(DateTime now, out int hits, out string detail)
        {
            hits = 0;
            string resp;
            if (!RunCommand("err", out resp) || string.IsNullOrEmpty(resp))
            {
                detail = "could not read err (" + Short(resp, 80) + ")";
                return false;
            }
            string appTag = string.Format("App{0:00}", TargetSlot);       // SimplSharpPro[App01]
            string queueTag = string.Format("App{0}Queue", TargetSlot);   // App1Queue
            int lines = 0;
            foreach (string line in resp.Split('\n'))
            {
                lines++;
                if (line.IndexOf("0xb", StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (line.IndexOf(queueTag, StringComparison.Ordinal) < 0 && line.IndexOf(appTag, StringComparison.Ordinal) < 0) continue;
                var m = ErrTime.Match(line);
                DateTime t;
                if (!m.Success || !DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) continue;
                if (now - t <= ErrWindow && t <= now.AddMinutes(1)) hits++;
            }
            detail = string.Format("{0} queue-full errors for {1} in the last {2} min, {3} lines read", hits, appTag, ErrWindow.TotalMinutes, lines);
            return true;
        }

        /// <summary>Runs a console command on its own thread so a hung command can't stop the loop.</summary>
        private static bool RunCommand(string cmd, out string response)
        {
            string result = null;
            bool returned = false;
            var t = new System.Threading.Thread(() =>
            {
                try
                {
                    string r = "";
                    CrestronConsole.SendControlSystemCommand(cmd, ref r);
                    result = r;
                    returned = true;
                }
                catch (Exception ex) { result = "exception: " + ex.Message; }
            }) { IsBackground = true, Name = "ACSWatchdogCmd" };
            t.Start();
            bool finished = t.Join(CommandTimeout);
            response = finished ? (result ?? "") : "timed out after " + CommandTimeout.TotalSeconds + " s";
            return finished && returned;
        }

        // ── files ─────────────────────────────────────────────────────────────

        private static List<DateTime> LoadRestarts()
        {
            var list = new List<DateTime>();
            try
            {
                if (!File.Exists(WatchdogFiles.Restarts)) return list;
                foreach (string line in WatchdogFiles.ReadText(WatchdogFiles.Restarts).Split('\n'))
                {
                    DateTime t;
                    if (DateTime.TryParseExact(line.Trim(), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) list.Add(t);
                }
            }
            catch (Exception ex) { ErrorLog.Error("[WDOG] can't read restart history: {0}", ex.Message); }
            return list;
        }

        private void AppendRestart(DateTime t)
        {
            try
            {
                EnsureDir();
                WatchdogFiles.WriteText(WatchdogFiles.Restarts, t.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "\n", true);
            }
            catch (Exception ex)
            {
                // If the history can't be written, the caps can't be trusted: latch instead of restarting blind.
                Log("can't write restart history ({0})", ex.Message);
                ErrorLog.Error("[WDOG] can't write restart history: {0}", ex.Message);
                throw;
            }
        }

        private void WriteStatusFile(DateTime now)
        {
            DateTime echoOk, aliveChange, statusAt, linkSince;
            string status;
            lock (_lock) { echoOk = _lastEchoOk; aliveChange = _lastAliveChange; status = _appStatus; statusAt = _appStatusAt; linkSince = _linkOnlineSince; }
            var hist = LoadRestarts();
            var sb = new StringBuilder();
            sb.AppendFormat("ACSWatchdog status at {0:yyyy-MM-dd HH:mm:ss} (running since {1:yyyy-MM-dd HH:mm:ss})\n", now, _startedAt);
            sb.AppendFormat("state: {0}\n", _state);
            sb.AppendFormat("link to App01 (EISC 0x{0:X2}): {1}\n", EiscIpid, _eisc.IsOnline ? "online since " + (linkSince == DateTime.MinValue ? "?" : linkSince.ToString("MM-dd HH:mm:ss")) : "OFFLINE");
            sb.AppendFormat("last echo: {0}\n", echoOk == DateTime.MinValue ? "never" : string.Format("{0:0} s ago", (now - echoOk).TotalSeconds));
            sb.AppendFormat("last alive tick: {0}\n", aliveChange == DateTime.MinValue ? "never" : string.Format("{0:0} s ago", (now - aliveChange).TotalSeconds));
            sb.AppendFormat("App01 says: \"{0}\" ({1})\n", status, statusAt == DateTime.MinValue ? "never" : statusAt.ToString("HH:mm:ss"));
            sb.AppendFormat("restarts in last 24 h: {0} of {1}; last: {2}\n", hist.Count(t => now - t < TimeSpan.FromHours(24)), MaxPer24h,
                hist.Count > 0 ? hist.Max().ToString("yyyy-MM-dd HH:mm:ss") : "never");
            sb.AppendFormat("kill switch: {0}; latch: {1}\n", File.Exists(WatchdogFiles.Disabled) ? "OFF" : "on", File.Exists(WatchdogFiles.Latched) ? "LATCHED" : "no");
            sb.AppendFormat("self-test: {0}\n", _errSelfTest);
            SafeWrite(WatchdogFiles.Status, sb.ToString());
        }

        private void SafeWrite(string path, string text)
        {
            try { EnsureDir(); WatchdogFiles.WriteText(path, text, false); }
            catch (Exception ex) { ErrorLog.Error("[WDOG] can't write {0}: {1}", path, ex.Message); }
        }

        private static void EnsureDir()
        {
            if (!Directory.Exists(WatchdogFiles.Dir)) Directory.CreateDirectory(WatchdogFiles.Dir);
        }

        private void Log(string fmt, params object[] args)
        {
            string text;
            try { text = args == null || args.Length == 0 ? fmt : string.Format(fmt, args); } catch { text = fmt; }
            DateTime now = DateTime.Now;
            try
            {
                EnsureDir();
                string day = now.ToString("yyyyMMdd");
                if (day != _currentDay)
                {
                    _currentDay = day;
                    foreach (string f in Directory.GetFiles(WatchdogFiles.Dir, "watchdog-*.log"))
                        if (File.GetLastWriteTime(f) < now.AddDays(-60)) File.Delete(f);
                }
                WatchdogFiles.WriteText(string.Format("{0}/watchdog-{1}.log", WatchdogFiles.Dir, day),
                    now.ToString("yyyy-MM-dd HH:mm:ss ") + text + "\n", true);
                _logFailed = false;
            }
            catch (Exception ex)
            {
                // Never fail silently again: say so once in the processor error log.
                if (!_logFailed) { _logFailed = true; ErrorLog.Error("[WDOG] can't write the watchdog log: {0}", ex.Message); }
            }
        }

        private bool _logFailed;

        private static string Short(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length <= max ? s : s.Substring(0, max) + "...";
        }
    }

    /// <summary>Same file names as App01's Diagnostics.WatchdogFiles. Keep them in step.</summary>
    public static class WatchdogFiles
    {
        public static string Dir
        {
            get
            {
                try { return string.Format(@"{0}/User/watchdog", Directory.GetApplicationRootDirectory()); }
                catch { return "/user/watchdog"; }
            }
        }
        public static string Disabled { get { return Dir + "/DISABLED"; } }
        public static string Latched { get { return Dir + "/LATCHED"; } }
        public static string Restarts { get { return Dir + "/restarts.txt"; } }
        public static string Status { get { return Dir + "/status.txt"; } }

        // ALL file access goes through Crestron's FileStream (Crestron.SimplSharp.CrestronIO),
        // never System.IO.File. Crestron maps "/User/..." to the real /user folder; System.IO takes
        // "/User" literally, which on a CP4 is a different, root-owned system folder, so every
        // System.IO write failed silently (30 BPT, 2026-11-20).
        public static void WriteText(string path, string text, bool append)
        {
            using (var fs = new FileStream(path, append ? FileMode.Append : FileMode.Create))
            using (var w = new StreamWriter(fs, Encoding.UTF8))
            {
                w.Write(text);
            }
        }

        public static string ReadText(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open))
            using (var r = new StreamReader(fs, Encoding.UTF8))
            {
                return r.ReadToEnd();
            }
        }
    }
}
