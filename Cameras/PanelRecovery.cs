using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Text;
using Crestron.SimplSharp;
using Newtonsoft.Json;

namespace ACS_4Series_Template_V3.Cameras
{
    /// <summary>
    /// Restarts a panel's user project (its HTML web app) when its camera video locks up,
    /// without a reboot and without anyone noticing first.
    ///
    /// Why (2026-10-28): TP-1 (TSW-1060) locked up on 10/24 11:31 — one stream hung connecting
    /// (state 4), a later one hung stopping (state 3), then every attempt died with 56529 — and
    /// stayed dead for four days until someone tried the doorbell. Measured that day while it
    /// was broken:
    ///     reloadpanel 1 (page reload)          -> still broken
    ///     PROJECTRESTART on the panel console  -> fixed, next popup a real picture
    /// So the broken state lives below the page, in the panel's web-app / video process, and
    /// it is not predictable (~40 stream starts and 4 days one time, ~250 and 9.5 days the
    /// other; heap, DOM and panel RAM all flat). The panel is discontinued — no firmware fix
    /// is coming — so the remedy is automated instead.
    ///
    /// How: CameraManager reports a lockup signature (an attempt that ended FAILED/STALLED
    /// hung in state 3/4, or on a 56529/56532 session error). The restart is then held until
    /// nobody is using the panel — off the Cameras page and untouched for IdleBeforeRestartMs —
    /// and sent as "PROJECTRESTART" to the panel's own console (TCP 41795, no auth on a TSW).
    /// At most once per MinIntervalMin; if the last restart did not produce a real picture
    /// before the next lockup, the panel is probably not the problem (camera/network down),
    /// so it backs off to BackoffHours instead of restarting a healthy panel every hour.
    ///
    /// OPT-IN per panel via "panelRecovery" in \NVRAM\cameraConfig.json — absent = inert:
    ///     "panelRecovery": [ { "tp": 1 }, { "tp": 5, "ip": "192.168.1.241" } ]
    /// "ip" is optional; without it the address the panel is connected from is used. That is
    /// wrong for an XPanel or a Crestron One / remote connection, which is why it is opt-in.
    /// </summary>
    public class PanelRecovery
    {
        public class Entry
        {
            [JsonProperty("tp")]
            public ushort Tp { get; set; }

            [JsonProperty("ip")]
            public string Ip { get; set; }
        }

        private const int ConsolePort = 41795;
        private const long PollMs = 30000;
        private const double IdleBeforeRestartMs = 120000;
        private const double MinIntervalMin = 60;
        private const double BackoffHours = 6;

        private readonly ControlSystem _cs;
        private readonly Func<ushort, bool> _isPageActive;
        private readonly object _lock = new object();

        private readonly Dictionary<ushort, Entry> _enabled = new Dictionary<ushort, Entry>();
        private readonly Dictionary<ushort, string> _pendingReason = new Dictionary<ushort, string>();
        private readonly Dictionary<ushort, DateTime> _lastRestart = new Dictionary<ushort, DateTime>();
        private readonly Dictionary<ushort, bool> _okSinceRestart = new Dictionary<ushort, bool>();
        private readonly Dictionary<ushort, int> _restarts = new Dictionary<ushort, int>();
        private CTimer _poll;

        public PanelRecovery(ControlSystem cs, Func<ushort, bool> isPageActive)
        {
            _cs = cs;
            _isPageActive = isPageActive;
        }

        /// <summary>Apply the config's panel list (cameraConfig.json load / reloadcameras).</summary>
        public void Configure(List<Entry> entries)
        {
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
            }
            if (entries != null && entries.Count > 0)
            {
                CrestronConsole.PrintLine("Cameras: auto panel-project restart enabled for TP {0}",
                    string.Join(", ", new List<ushort>(_enabled.Keys).ConvertAll(k => k.ToString()).ToArray()));
            }
        }

        /// <summary>A stream attempt ended with the lockup signature. Queues a restart for
        /// when the panel is idle; does nothing for a panel that has not opted in.</summary>
        public void Suspect(ushort tpNumber, string reason)
        {
            lock (_lock)
            {
                if (!_enabled.ContainsKey(tpNumber) || _pendingReason.ContainsKey(tpNumber)) { return; }
                _pendingReason[tpNumber] = reason;
            }
            CrestronConsole.PrintLine("{0} Cameras: TP-{1} lockup signature ({2}) - project restart queued for when the panel is idle",
                DateTime.Now.ToString("HH:mm:ss.fff"), tpNumber, reason);
        }

        /// <summary>A real picture: the panel works, and any restart before it worked.</summary>
        public void NoteOk(ushort tpNumber)
        {
            lock (_lock)
            {
                _okSinceRestart[tpNumber] = true;
                _pendingReason.Remove(tpNumber);
            }
        }

        private void Poll()
        {
            var due = new List<KeyValuePair<ushort, string>>();
            lock (_lock)
            {
                foreach (var kv in _pendingReason) { due.Add(kv); }
            }

            // Evaluated outside _lock: _isPageActive takes CameraManager's lock, which is held
            // while it calls Suspect — taking them in the other order here would deadlock.
            foreach (var kv in due)
            {
                try { TryRestart(kv.Key, kv.Value, false); }
                catch (Exception ex)
                {
                    CrestronConsole.PrintLine("Cameras: TP-{0} project restart error: {1}", kv.Key, ex.Message);
                }
            }
        }

        /// <summary>Send PROJECTRESTART if the panel is idle and its cooldown has passed.
        /// force = console command: skip the idle and cooldown checks.</summary>
        private bool TryRestart(ushort tpNumber, string reason, bool force)
        {
            UI.TouchpanelUI tp;
            if (_cs.manager == null || !_cs.manager.touchpanelZ.TryGetValue(tpNumber, out tp) ||
                tp == null || tp.UserInterface == null)
            {
                return false;
            }

            if (!force)
            {
                if (!tp.UserInterface.IsOnline) { return false; }
                if (_isPageActive(tpNumber)) { return false; }
                if ((DateTime.Now - tp.LastInteraction).TotalMilliseconds < IdleBeforeRestartMs) { return false; }

                lock (_lock)
                {
                    DateTime last;
                    bool ok;
                    if (_lastRestart.TryGetValue(tpNumber, out last))
                    {
                        // A restart that was never followed by a picture did not help, so the
                        // fault is probably the camera or network: back off hard.
                        bool helped = _okSinceRestart.TryGetValue(tpNumber, out ok) && ok;
                        double waitMin = helped ? MinIntervalMin : BackoffHours * 60;
                        if ((DateTime.Now - last).TotalMinutes < waitMin) { return false; }
                    }
                }
            }

            string ip = IpFor(tpNumber, tp);
            if (string.IsNullOrEmpty(ip))
            {
                CrestronConsole.PrintLine("Cameras: TP-{0} project restart skipped - no IP (add \"ip\" to its panelRecovery entry)", tpNumber);
                return false;
            }

            string result = SendProjectRestart(ip);
            int count;
            lock (_lock)
            {
                _pendingReason.Remove(tpNumber);
                _lastRestart[tpNumber] = DateTime.Now;
                _okSinceRestart[tpNumber] = false;
                _restarts.TryGetValue(tpNumber, out count);
                _restarts[tpNumber] = ++count;
            }

            string msg = string.Format("Cameras: TP-{0} PROJECTRESTART sent to {1}:{2} ({3}) - {4} - restart #{5} since program start",
                tpNumber, ip, ConsolePort, reason, result, count);
            CrestronConsole.PrintLine("{0} {1}", DateTime.Now.ToString("HH:mm:ss.fff"), msg);
            try { ErrorLog.Warn(msg); } catch { }
            return true;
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

        /// <summary>One line on the panel's console, then disconnect. The panel answers with
        /// nothing before it goes down, so success here only means the command was delivered;
        /// the [PANELMEM] "web page RESTARTED" line is the proof it took.</summary>
        private static string SendProjectRestart(string ip)
        {
            try
            {
                using (var client = new TcpClient())
                {
                    IAsyncResult ar = client.BeginConnect(ip, ConsolePort, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(5000)) { return "connect timed out"; }
                    client.EndConnect(ar);

                    NetworkStream s = client.GetStream();
                    s.ReadTimeout = 2000;
                    // Let the banner and prompt arrive first, as a person at the console would.
                    CrestronEnvironment.Sleep(800);
                    var buf = new byte[1024];
                    while (s.DataAvailable) { s.Read(buf, 0, buf.Length); }

                    byte[] cmd = Encoding.ASCII.GetBytes("PROJECTRESTART\r\n");
                    s.Write(cmd, 0, cmd.Length);
                    CrestronEnvironment.Sleep(1000);
                    return "delivered";
                }
            }
            catch (Exception ex)
            {
                return "FAILED: " + ex.Message;
            }
        }

        /// <summary>Console `panelrecovery [restart &lt;tp&gt;]`.</summary>
        public void Command(string args)
        {
            string[] parts = (args ?? "").Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            ushort tpNumber;
            if (parts.Length == 2 && parts[0].ToLower() == "restart" && ushort.TryParse(parts[1], out tpNumber))
            {
                if (!TryRestart(tpNumber, "manual", true))
                {
                    CrestronConsole.PrintLine("Cameras: TP-{0} restart not sent (unknown panel or no IP)", tpNumber);
                }
                return;
            }

            lock (_lock)
            {
                if (_enabled.Count == 0)
                {
                    CrestronConsole.PrintLine("Panel recovery: no panels enabled (\"panelRecovery\" in cameraConfig.json)");
                    return;
                }
                foreach (var kv in _enabled)
                {
                    DateTime last;
                    bool ok;
                    int count;
                    string pending;
                    _restarts.TryGetValue(kv.Key, out count);
                    CrestronConsole.PrintLine("TP-{0}: ip {1} | restarts {2} | last {3} | picture since: {4} | pending: {5}",
                        kv.Key, string.IsNullOrEmpty(kv.Value.Ip) ? "(from connection)" : kv.Value.Ip, count,
                        _lastRestart.TryGetValue(kv.Key, out last) ? last.ToString("MM-dd HH:mm") : "never",
                        _okSinceRestart.TryGetValue(kv.Key, out ok) ? (ok ? "yes" : "NO") : "-",
                        _pendingReason.TryGetValue(kv.Key, out pending) ? pending : "-");
                }
            }
            CrestronConsole.PrintLine("'panelrecovery restart <tp>' sends PROJECTRESTART now.");
        }
    }
}
