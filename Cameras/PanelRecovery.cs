using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Text;
using Crestron.SimplSharp;
using Newtonsoft.Json;

namespace ACS_4Series_Template_V3.Cameras
{
    /// <summary>
    /// Brings a panel's camera video back by itself when its native player locks up:
    /// first a project restart, then a panel reboot if the restart did not fix it.
    ///
    /// Why: TP-1 (TSW-1060) locks up every few days to weeks: streams hang connecting (4) or
    /// stopping (3), then every attempt dies with 56529. The panel is discontinued, so no
    /// firmware fix is coming. Measured while broken:
    ///     reloadpanel 1 (page reload)              -> still broken           (10/28, 11/24)
    ///     PROJECTRESTART on the panel console      -> fixed                  (10/28)
    ///     PROJECTRESTART on the panel console      -> still broken           (11/24 14:45)
    ///     REBOOT on the panel console              -> fixed                  (11/24 16:45)
    /// A project restart relaunches the project (com.crestron.blackbird) and txrxservice, but
    /// not Android's mediaserver (same PID 17275 on 10/28 and 11/24). The leading theory is that
    /// the broken state sometimes lives there, where only a reboot reaches it.
    ///
    /// The ladder, per panel:
    ///     attempt fails with the lockup signature -> PROJECTRESTART when the panel is idle
    ///     next lockup with no picture since       -> REBOOT when the panel is idle
    ///     next lockup with no picture since       -> stop: the panel is probably not the cause
    ///                                                (camera / UniFi / network). Alert, pause 24 h.
    /// A real picture at any point resets the ladder. "Real picture" = CAMSTREAM OK: state 2
    /// with a connect (4) behind it, INSIDE the attempt window. A late state 2 after a stalled
    /// try does NOT count: on 11/24 a broken TP-1 reported 4 -> 2 after a failed retry with
    /// nothing on screen.
    ///
    /// The verdict on a restart or reboot comes from the next real attempt (doorbell / person
    /// popup, or someone opening the Cameras page). Nothing is known about the video while no
    /// stream is playing.
    ///
    /// Guard rails: only on the lockup signature (not plain stalls); only when the panel is
    /// online, off the Cameras page and untouched (2 min before a restart, 5 min before a
    /// reboot); at most one restart per hour and MaxRestartsPerDay per 24 h; at most one reboot
    /// per 24 h; failures in the first VerdictGraceMin after an action are ignored (the action
    /// itself). Every decision and action goes to the error log. State is in memory, so a
    /// program load starts the ladder over at the restart step.
    ///
    /// OPT-IN per panel via "panelRecovery" in \NVRAM\cameraConfig.json; absent = inert:
    ///     "panelRecovery": [ { "tp": 1, "ip": "192.168.1.240" }, { "tp": 5, "reboot": false } ]
    /// "ip" is optional; without it the address the panel is connected from is used. That is
    /// wrong for an XPanel or a Crestron One / remote connection, which is why it is opt-in.
    /// "reboot" defaults to true; false = restart only, then alert.
    /// </summary>
    public class PanelRecovery
    {
        public class Entry
        {
            [JsonProperty("tp")]
            public ushort Tp { get; set; }

            [JsonProperty("ip")]
            public string Ip { get; set; }

            [JsonProperty("reboot")]
            public bool? Reboot { get; set; }

            public bool RebootAllowed { get { return Reboot != false; } }
        }

        private enum Step { None, Restart, Reboot }

        private class PanelState
        {
            public Step PendingStep = Step.None;
            public string PendingReason;
            public Step LastStep = Step.None;     // the ladder position; None = start over
            public Step LastActionStep = Step.None;   // what was last sent (not reset by a pause)
            public DateTime LastActionAt = DateTime.MinValue;
            public string LastActionReason;
            public string LastActionResult;
            public bool OkSinceAction;
            public DateTime LastRebootAt = DateTime.MinValue;
            public readonly List<DateTime> RestartTimes = new List<DateTime>();
            public DateTime PausedUntil = DateTime.MinValue;
            public string PausedWhy;
            public int Restarts;                  // since program start
            public int Reboots;
        }

        private const int ConsolePort = 41795;
        private const long PollMs = 30000;
        private const double RestartIdleMs = 120000;
        private const double RebootIdleMs = 300000;
        private const double VerdictGraceMin = 5;
        private const double MinRestartIntervalMin = 60;
        private const int MaxRestartsPerDay = 6;
        private const double MinRebootIntervalHours = 24;
        private const double PauseHours = 24;

        private readonly ControlSystem _cs;
        private readonly Func<ushort, bool> _isPageActive;
        private readonly object _lock = new object();

        private readonly Dictionary<ushort, Entry> _enabled = new Dictionary<ushort, Entry>();
        private readonly Dictionary<ushort, PanelState> _state = new Dictionary<ushort, PanelState>();
        private CTimer _poll;

        public PanelRecovery(ControlSystem cs, Func<ushort, bool> isPageActive)
        {
            _cs = cs;
            _isPageActive = isPageActive;
        }

        /// <summary>Caller holds _lock.</summary>
        private PanelState StateFor(ushort tpNumber)
        {
            PanelState st;
            if (!_state.TryGetValue(tpNumber, out st))
            {
                st = new PanelState();
                _state[tpNumber] = st;
            }
            return st;
        }

        /// <summary>Apply the config's panel list (cameraConfig.json load / reloadcameras).</summary>
        public void Configure(List<Entry> entries)
        {
            string summary = null;
            lock (_lock)
            {
                _enabled.Clear();
                if (entries != null)
                {
                    foreach (Entry e in entries)
                    {
                        if (e != null && e.Tp > 0) { _enabled[e.Tp] = e; }
                    }
                }

                // The poll timer only exists while some panel is enabled, so a project without
                // this in its config carries nothing.
                if (_enabled.Count > 0 && _poll == null)
                {
                    _poll = new CTimer(o => Poll(), null, PollMs, PollMs);
                }
                else if (_enabled.Count == 0 && _poll != null)
                {
                    _poll.Stop();
                    _poll.Dispose();
                    _poll = null;
                }

                if (_enabled.Count > 0)
                {
                    var parts = new List<string>();
                    foreach (var kv in _enabled)
                    {
                        parts.Add(string.Format("TP-{0} ({1})", kv.Key, kv.Value.RebootAllowed ? "restart, then reboot" : "restart only"));
                    }
                    summary = string.Join(", ", parts.ToArray());
                }
            }
            if (summary != null)
            {
                CrestronConsole.PrintLine("Cameras: automatic video recovery enabled for {0}", summary);
            }
        }

        /// <summary>A stream attempt ended with the lockup signature. Decides the next rung of the
        /// ladder and queues it for when the panel is idle. Does nothing for a panel that has not
        /// opted in. Called with CameraManager's lock held: takes only _lock, logs outside it.</summary>
        public void Suspect(ushort tpNumber, string reason)
        {
            string msg = null;
            bool alarm = false;
            lock (_lock)
            {
                Entry entry;
                if (!_enabled.TryGetValue(tpNumber, out entry)) { return; }
                PanelState st = StateFor(tpNumber);
                DateTime now = DateTime.Now;

                if (st.PendingStep != Step.None) { return; }
                if (now < st.PausedUntil) { return; }

                // Too soon after a restart or reboot to judge it: this is the panel coming back up.
                if (st.LastStep != Step.None && !st.OkSinceAction &&
                    (now - st.LastActionAt).TotalMinutes < VerdictGraceMin)
                {
                    return;
                }

                // A picture since the last action means that action worked and this is a new
                // lockup: start the ladder over.
                Step last = st.OkSinceAction ? Step.None : st.LastStep;
                string since = st.LastActionAt == DateTime.MinValue ? "" : st.LastActionAt.ToString("MM-dd HH:mm");

                if (last == Step.None)
                {
                    st.RestartTimes.RemoveAll(t => (now - t).TotalHours >= 24);
                    if (st.RestartTimes.Count >= MaxRestartsPerDay)
                    {
                        msg = Pause(st, tpNumber, now, string.Format(
                            "{0} project restarts in 24 h and it keeps locking up - something else is wrong", st.RestartTimes.Count), reason);
                        alarm = true;
                    }
                    else
                    {
                        st.PendingStep = Step.Restart;
                        st.PendingReason = reason;
                        msg = string.Format("Cameras: TP-{0} lockup signature ({1}) - project restart queued for when the panel is idle",
                            tpNumber, reason);
                    }
                }
                else if (last == Step.Restart)
                {
                    if (!entry.RebootAllowed)
                    {
                        msg = Pause(st, tpNumber, now, string.Format(
                            "the project restart at {0} did not fix it and \"reboot\" is false for this panel", since), reason);
                        alarm = true;
                    }
                    else if ((now - st.LastRebootAt).TotalHours < MinRebootIntervalHours)
                    {
                        msg = Pause(st, tpNumber, now, string.Format(
                            "the project restart at {0} did not fix it and the panel was already rebooted at {1} (max 1 per {2} h)",
                            since, st.LastRebootAt.ToString("MM-dd HH:mm"), MinRebootIntervalHours), reason);
                        alarm = true;
                    }
                    else
                    {
                        st.PendingStep = Step.Reboot;
                        st.PendingReason = reason;
                        msg = string.Format("Cameras: TP-{0} lockup signature ({1}) - the project restart at {2} did not fix it " +
                            "(no picture since) - panel REBOOT queued for when the panel is idle", tpNumber, reason, since);
                    }
                }
                else
                {
                    msg = Pause(st, tpNumber, now, string.Format(
                        "still failing after the panel REBOOT at {0} - the panel is probably NOT the cause: check the camera, " +
                        "UniFi Protect and the network", since), reason);
                    alarm = true;
                }
            }

            // Error log too: when an action lands hours later, this line is what says why, and the
            // console is not being watched when it happens.
            CrestronConsole.PrintLine("{0} {1}", DateTime.Now.ToString("HH:mm:ss.fff"), msg);
            try { if (alarm) { ErrorLog.Warn(msg); } else { ErrorLog.Notice(msg); } } catch { }
        }

        /// <summary>Stop acting on this panel for PauseHours and reset the ladder. Caller holds _lock.</summary>
        private static string Pause(PanelState st, ushort tpNumber, DateTime now, string why, string reason)
        {
            st.PausedUntil = now.AddHours(PauseHours);
            st.PausedWhy = why;
            st.LastStep = Step.None;
            return string.Format("Cameras: TP-{0} VIDEO RECOVERY GAVE UP ({1}): {2}. No automatic restart or reboot until {3}. " +
                "Manual: panelrecovery restart|reboot {0}", tpNumber, reason, why, st.PausedUntil.ToString("MM-dd HH:mm"));
        }

        /// <summary>A real picture (CAMSTREAM OK): the panel works, so whatever was done before it
        /// worked. Resets the ladder and lifts a pause.</summary>
        public void NoteOk(ushort tpNumber)
        {
            string msg = null;
            lock (_lock)
            {
                PanelState st;
                if (!_state.TryGetValue(tpNumber, out st)) { return; }
                if (st.LastStep != Step.None && !st.OkSinceAction)
                {
                    msg = string.Format("Cameras: TP-{0} picture OK after the {1} at {2} - video recovered",
                        tpNumber, st.LastStep == Step.Reboot ? "panel reboot" : "project restart", st.LastActionAt.ToString("MM-dd HH:mm"));
                }
                st.OkSinceAction = true;
                st.PendingStep = Step.None;
                st.PendingReason = null;
                st.PausedUntil = DateTime.MinValue;
                st.PausedWhy = null;
            }
            if (msg != null)
            {
                CrestronConsole.PrintLine("{0} {1}", DateTime.Now.ToString("HH:mm:ss.fff"), msg);
                try { ErrorLog.Notice(msg); } catch { }
            }
        }

        private void Poll()
        {
            var due = new List<ushort>();
            lock (_lock)
            {
                foreach (var kv in _state)
                {
                    if (kv.Value.PendingStep != Step.None && _enabled.ContainsKey(kv.Key)) { due.Add(kv.Key); }
                }
            }

            // Acted on outside _lock: _isPageActive takes CameraManager's lock, which is held
            // while it calls Suspect. Taking them in the other order here would deadlock.
            foreach (ushort tpNumber in due)
            {
                try { TryAct(tpNumber, Step.None, null); }
                catch (Exception ex)
                {
                    CrestronConsole.PrintLine("Cameras: TP-{0} video recovery error: {1}", tpNumber, ex.Message);
                }
            }
        }

        /// <summary>Carry out the pending step if the panel is idle and its limits allow it.
        /// manualStep != None = console command: do that step now, skipping the idle and rate
        /// checks. Returns false when nothing was sent.</summary>
        private bool TryAct(ushort tpNumber, Step manualStep, string manualReason)
        {
            UI.TouchpanelUI tp;
            if (_cs.manager == null || !_cs.manager.touchpanelZ.TryGetValue(tpNumber, out tp) ||
                tp == null || tp.UserInterface == null)
            {
                return false;
            }

            bool manual = manualStep != Step.None;
            Step step;
            string reason;
            lock (_lock)
            {
                PanelState st = StateFor(tpNumber);
                step = manual ? manualStep : st.PendingStep;
                reason = manual ? manualReason : st.PendingReason;
                if (step == Step.None) { return false; }

                if (!manual && step == Step.Restart && st.LastActionAt != DateTime.MinValue &&
                    (DateTime.Now - st.LastActionAt).TotalMinutes < MinRestartIntervalMin)
                {
                    return false;   // stays pending; tried again on a later poll
                }
            }

            if (!manual)
            {
                if (!tp.UserInterface.IsOnline) { return false; }
                if (_isPageActive(tpNumber)) { return false; }
                double idleMs = step == Step.Reboot ? RebootIdleMs : RestartIdleMs;
                if ((DateTime.Now - tp.LastInteraction).TotalMilliseconds < idleMs) { return false; }
            }

            string ip = IpFor(tpNumber, tp);
            if (string.IsNullOrEmpty(ip))
            {
                string noIp = string.Format("Cameras: TP-{0} {1} skipped - no IP (add \"ip\" to its panelRecovery entry)",
                    tpNumber, step == Step.Reboot ? "panel reboot" : "project restart");
                CrestronConsole.PrintLine(noIp);
                try { ErrorLog.Warn(noIp); } catch { }
                return false;
            }

            string result = step == Step.Reboot
                ? SendConsoleCommand(ip, "REBOOT", "Rebooting")
                : SendConsoleCommand(ip, "PROJECTRESTART", null);
            bool sent = !result.StartsWith("FAILED");

            int count;
            lock (_lock)
            {
                PanelState st = StateFor(tpNumber);
                DateTime now = DateTime.Now;
                st.PendingStep = Step.None;
                st.PendingReason = null;
                st.LastActionResult = result;
                if (sent)
                {
                    st.LastStep = step;
                    st.LastActionStep = step;
                    st.LastActionAt = now;
                    st.LastActionReason = reason;
                    st.OkSinceAction = false;
                    if (step == Step.Reboot) { st.LastRebootAt = now; }
                    else { st.RestartTimes.Add(now); }
                }
                if (step == Step.Reboot) { count = sent ? ++st.Reboots : st.Reboots; }
                else { count = sent ? ++st.Restarts : st.Restarts; }
            }

            string msg = string.Format("Cameras: TP-{0} {1} sent to {2}:{3} ({4}) - {5} - {6} #{7} since program start",
                tpNumber, step == Step.Reboot ? "REBOOT" : "PROJECTRESTART", ip, ConsolePort, reason, result,
                step == Step.Reboot ? "reboot" : "restart", count);
            CrestronConsole.PrintLine("{0} {1}", DateTime.Now.ToString("HH:mm:ss.fff"), msg);
            try { ErrorLog.Warn(msg); } catch { }
            return sent;
        }

        /// <summary>The panel as TryAct's idle check sees it, for the status line. Takes
        /// CameraManager's lock via _isPageActive: never call with _lock held.</summary>
        private string DescribeIdle(ushort tpNumber)
        {
            UI.TouchpanelUI tp;
            if (_cs.manager == null || !_cs.manager.touchpanelZ.TryGetValue(tpNumber, out tp) ||
                tp == null || tp.UserInterface == null)
            {
                return "panel not loaded";
            }
            if (!tp.UserInterface.IsOnline) { return "offline"; }

            string page = _isPageActive(tpNumber) ? "on the Cameras page" : "off the Cameras page";
            if (tp.LastInteraction == DateTime.MinValue) { return page + ", not touched since program start"; }
            double s = (DateTime.Now - tp.LastInteraction).TotalSeconds;
            string ago = s >= 3600 ? (s / 3600).ToString("F1") + " h"
                : (s >= 120 ? ((int)(s / 60)) + " min" : ((int)s) + " s");
            return string.Format("{0}, untouched {1}", page, ago);
        }

        private string IpFor(ushort tpNumber, UI.TouchpanelUI tp)
        {
            Entry e;
            lock (_lock) { _enabled.TryGetValue(tpNumber, out e); }
            if (e != null && !string.IsNullOrEmpty(e.Ip)) { return e.Ip.Trim(); }
            try
            {
                foreach (var c in tp.UserInterface.ConnectedIpList)
                {
                    if (c != null && !string.IsNullOrEmpty(c.DeviceIpAddress)) { return c.DeviceIpAddress; }
                }
            }
            catch { }
            return null;
        }

        /// <summary>One line on the panel's console (TCP 41795, no login on a TSW), then
        /// disconnect. PROJECTRESTART answers nothing before the project goes down, so "delivered"
        /// only means it was sent; the [PANELMEM] "web page RESTARTED" line is the proof it took.
        /// REBOOT answers "Rebooting system.  Please wait..." (11/24), checked via `expect`.</summary>
        private static string SendConsoleCommand(string ip, string command, string expect)
        {
            try
            {
                using (var client = new TcpClient())
                {
                    IAsyncResult ar = client.BeginConnect(ip, ConsolePort, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(5000)) { return "FAILED: connect timed out"; }
                    client.EndConnect(ar);

                    NetworkStream s = client.GetStream();
                    s.ReadTimeout = 2000;
                    // Let the banner and prompt arrive first, as a person at the console would.
                    CrestronEnvironment.Sleep(800);
                    var buf = new byte[2048];
                    while (s.DataAvailable) { s.Read(buf, 0, buf.Length); }

                    byte[] cmd = Encoding.ASCII.GetBytes(command + "\r\n");
                    s.Write(cmd, 0, cmd.Length);
                    CrestronEnvironment.Sleep(1500);

                    if (expect == null) { return "delivered"; }
                    var reply = new StringBuilder();
                    while (s.DataAvailable)
                    {
                        int n = s.Read(buf, 0, buf.Length);
                        if (n <= 0) { break; }
                        reply.Append(Encoding.ASCII.GetString(buf, 0, n));
                    }
                    return reply.ToString().IndexOf(expect, StringComparison.OrdinalIgnoreCase) >= 0
                        ? "confirmed by the panel"
                        : "delivered (panel did not confirm)";
                }
            }
            catch (Exception ex)
            {
                return "FAILED: " + ex.Message;
            }
        }

        /// <summary>Console `panelrecovery [restart|reboot &lt;tp&gt;]`.</summary>
        public void Command(string args)
        {
            string[] parts = (args ?? "").Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            ushort tpNumber;
            if (parts.Length == 2 && ushort.TryParse(parts[1], out tpNumber) &&
                (parts[0].ToLower() == "restart" || parts[0].ToLower() == "reboot"))
            {
                Step step = parts[0].ToLower() == "reboot" ? Step.Reboot : Step.Restart;
                if (!TryAct(tpNumber, step, "manual"))
                {
                    CrestronConsole.PrintLine("Cameras: TP-{0} {1} not sent (unknown panel, no IP, or the panel did not answer)",
                        tpNumber, parts[0].ToLower());
                }
                return;
            }

            // What the idle check sees right now. Gathered before taking _lock: _isPageActive takes
            // CameraManager's lock, and Suspect takes them in the other order (see Poll). On 12-07
            // a restart had waited two days because TP-1 never looked idle, and nothing showed it.
            List<ushort> tps;
            lock (_lock) { tps = new List<ushort>(_enabled.Keys); }
            var idleNow = new Dictionary<ushort, string>();
            foreach (ushort n in tps) { idleNow[n] = DescribeIdle(n); }

            lock (_lock)
            {
                if (_enabled.Count == 0)
                {
                    CrestronConsole.PrintLine("Panel recovery: no panels enabled (\"panelRecovery\" in cameraConfig.json)");
                    return;
                }
                DateTime now = DateTime.Now;
                foreach (var kv in _enabled)
                {
                    PanelState st = StateFor(kv.Key);
                    string idle;
                    if (!idleNow.TryGetValue(kv.Key, out idle)) { idle = "?"; }
                    string last = st.LastActionStep == Step.None
                        ? "never"
                        : string.Format("{0} {1} ({2}) {3}", st.LastActionAt.ToString("MM-dd HH:mm"),
                            st.LastActionStep == Step.Reboot ? "reboot" : "restart",
                            st.LastActionReason, st.LastActionResult);
                    string next = st.PendingStep != Step.None
                        ? string.Format("{0} queued ({1}), waits for idle = off the Cameras page and untouched {2} min",
                            st.PendingStep == Step.Reboot ? "REBOOT" : "restart", st.PendingReason,
                            (st.PendingStep == Step.Reboot ? RebootIdleMs : RestartIdleMs) / 60000)
                        : (now < st.PausedUntil ? string.Format("PAUSED until {0}: {1}", st.PausedUntil.ToString("MM-dd HH:mm"), st.PausedWhy) : "-");
                    CrestronConsole.PrintLine("TP-{0}: ip {1} | {2} | last action {3} | picture since: {4} | next: {5} | now: {6} | restarts {7}, reboots {8} since program start",
                        kv.Key, string.IsNullOrEmpty(kv.Value.Ip) ? "(from connection)" : kv.Value.Ip,
                        kv.Value.RebootAllowed ? "restart, then reboot" : "restart only", last,
                        st.LastActionStep == Step.None ? "-" : (st.OkSinceAction ? "yes" : "NO"),
                        next, idle, st.Restarts, st.Reboots);
                }
            }
            CrestronConsole.PrintLine("'panelrecovery restart <tp>' / 'panelrecovery reboot <tp>' act now (skip idle and limits).");
        }
    }
}
