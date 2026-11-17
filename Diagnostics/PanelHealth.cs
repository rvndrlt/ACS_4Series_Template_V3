using System;
using System.Collections.Generic;
using Crestron.SimplSharp;
using Newtonsoft.Json.Linq;

namespace ACS_4Series_Template_V3.Diagnostics
{
    /// <summary>
    /// The panel-side twin of <see cref="RamMonitor"/>: logs what each HTML panel's web app
    /// reports about itself, and asks a panel to reload its page.
    ///
    /// Why (2026-09-29): camera video on TP-1 died and a panel REBOOT fixed it, twice. A reboot
    /// restarts the HTML web app too, so it could never say whether the fault is the panel's
    /// native video stack or the HTML project. And the panel's own `uptime` is the OS — loading
    /// a new HTML project restarts the page without rebooting the OS — so nobody knew how long
    /// the web app had actually been running when it broke.
    ///
    ///   [PANELMEM] lines: page uptime, JS heap (with drift since the page loaded), DOM node
    ///   count, ch5-button count. Hourly, plus one at every page load. Read them like the
    ///   [RAM] lines:
    ///       heap climbs, dom flat   -> detached nodes / closures leaking (the observedButtons
    ///                                  Set was one — every ch5-button ever created, retained)
    ///       dom climbs              -> something keeps appending to the page
    ///       pageUp resets           -> the web app restarted (HTML load, reload, or reboot)
    ///
    ///   `reloadpanel N`: reload TP-N's web page WITHOUT rebooting the panel. When video next
    ///   dies, try this first. Fixed by a reload = the fault is in the HTML project, and the
    ///   'before-reload' sample shows its state. Only fixed by a reboot = the fault is native.
    ///
    /// Joins: 1558 serial HTML→C# (report), 1559 serial C#→HTML (command, seq-guarded).
    /// Logged at Warn for the same reason as RamMonitor: the trace must still be there when
    /// someone comes back to it days later.
    /// </summary>
    public class PanelHealth
    {
        public const ushort ReportJoin = 1558;   // serial HTML→C#
        public const ushort CommandJoin = 1559;  // serial C#→HTML
        public const ushort TraceJoin = 1571;    // serial HTML→C# (tapTrace.js) — see TapTrace
        public const ushort BootJoin = 1572;     // serial HTML→C# (bootTimeline.js) — see LogBoot
        public const ushort ImageJoin = 1573;    // serial HTML→C# (roomListWithFloors.js) — [IMG] image-load log, see docs/RoomImagesTroubleshooting.md

        /// <summary>
        /// [IMG] console lines are off by default; 'imglog on' turns them on until the next
        /// program restart. The page always reports on 1573. This only gates printing.
        /// </summary>
        public static bool ImageLogEnabled;

        /// <summary>Console: imglog on|off (no argument shows the current state).</summary>
        public static void ImageLogCommand(string parms)
        {
            string p = (parms ?? "").Trim().ToLower();
            if (p == "on") ImageLogEnabled = true;
            else if (p == "off") ImageLogEnabled = false;
            else if (p.Length > 0) { CrestronConsole.ConsoleCommandResponse("Usage: imglog on|off\r\n"); return; }
            CrestronConsole.ConsoleCommandResponse("[IMG] room image logging is {0}\r\n", ImageLogEnabled ? "ON" : "OFF");
        }

        private const string Tag = "[PANELMEM]";

        /// <summary>Tap trace log. Commands to it still go out on 1559 via SendCommand.</summary>
        public readonly TapTrace Taps = new TapTrace();

        private readonly ControlSystem _cs;
        private readonly object _lock = new object();
        private int _seq;

        private class PanelBaseline
        {
            public double Heap = -1;   // MB at page load, for drift
            public long LastUp = -1;   // seconds, to spot a page restart
            public int Samples;
        }

        private readonly Dictionary<ushort, PanelBaseline> _baselines = new Dictionary<ushort, PanelBaseline>();

        public PanelHealth(ControlSystem cs)
        {
            _cs = cs;
            // Seed from the clock so a program restart can never re-send a seq the panel has
            // already obeyed (the same trap App03's popup seq fell into).
            _seq = (int)(DateTime.Now.Ticks / TimeSpan.TicksPerSecond % 1000000);
        }

        /// <summary>Entry point from TouchpanelUI.SigChange for serial 1558.</summary>
        public void LogReport(ushort tpNumber, string json)
        {
            if (string.IsNullOrEmpty(json)) { return; }
            try
            {
                JObject o = JObject.Parse(json);
                string reason = (string)o["reason"] ?? "?";
                long up = (long?)o["up"] ?? -1;
                double? heap = (double?)o["heap"];
                double? heapLimit = (double?)o["heapLimit"];
                int dom = (int?)o["dom"] ?? -1;
                int btns = (int?)o["btns"] ?? -1;

                string drift = "";
                int sample;
                lock (_lock)
                {
                    PanelBaseline b;
                    if (!_baselines.TryGetValue(tpNumber, out b) || b == null)
                    {
                        b = new PanelBaseline();
                        _baselines[tpNumber] = b;
                    }

                    // Uptime going backwards means the page restarted: new baseline, and say so,
                    // because "when did the web app last restart" is half the question.
                    if (b.LastUp >= 0 && up >= 0 && up < b.LastUp)
                    {
                        CrestronConsole.PrintLine("{0} TP-{1} web page RESTARTED (uptime {2} -> {3})",
                            Tag, tpNumber, FormatUp(b.LastUp), FormatUp(up));
                        b.Heap = -1;
                    }
                    b.LastUp = up;
                    b.Samples++;
                    sample = b.Samples;

                    if (heap.HasValue)
                    {
                        if (b.Heap < 0) { b.Heap = heap.Value; }
                        else { drift = string.Format(" (drift {0:+0.0;-0.0}MB)", heap.Value - b.Heap); }
                    }
                }

                string line = string.Format(
                    "{0} TP-{1} #{2} {3} pageUp={4} heap={5}{6} limit={7} dom={8} ch5-buttons={9}",
                    Tag, tpNumber, sample, reason, FormatUp(up),
                    heap.HasValue ? heap.Value.ToString("0.0") + "MB" : "n/a", drift,
                    heapLimit.HasValue ? heapLimit.Value.ToString("0") + "MB" : "n/a",
                    dom, btns);

                CrestronConsole.PrintLine(line);
                ErrorLog.Warn(line);
            }
            catch (Exception ex)
            {
                ErrorLog.Error("{0} bad report from TP-{1}: {2} ({3})", Tag, tpNumber, ex.Message, json);
            }
        }

        // bootTimeline.js step keys -> names for the log, in the order they normally happen.
        private static readonly string[][] BootSteps =
        {
            new[] { "sc", "script" }, new[] { "dm", "dom" }, new[] { "ld", "load" },
            new[] { "sh", "shell" }, new[] { "hd", "homeDom" }, new[] { "ln", "link" },
            new[] { "ds", "descriptor" }, new[] { "pj", "pageJoin" }, new[] { "vs", "shown" },
            new[] { "lo", "loaderOff" }, new[] { "tr", "templateReady" }
        };

        /// <summary>
        /// Entry point from TouchpanelUI.SigChange for serial 1572: one [BOOT] line per page load,
        /// saying how long each step took from the start of the load to a page on screen.
        ///
        /// Why (2026-10-26): Crestron One iPhones sat on the loader for 10-17s and nothing said
        /// whether the time went to the web app, the link, or this program. The line names the
        /// biggest gap, and "panel online Xs before" splits the two halves: a large value means
        /// the link was up long before the page asked for anything (the page side was slow); a
        /// small one means the page was waiting on the connection.
        /// </summary>
        public void LogBoot(ushort tpNumber, string json)
        {
            if (string.IsNullOrEmpty(json)) { return; }
            try
            {
                JObject o = JObject.Parse(json);
                var steps = new List<KeyValuePair<string, double>>();
                foreach (var s in BootSteps)
                {
                    double? d = (double?)o[s[0]];
                    if (!d.HasValue) { continue; }
                    string name = s[0] == "pj" && o["j"] != null ? "join" + (int)o["j"] : s[1];
                    steps.Add(new KeyValuePair<string, double>(name, d.Value / 10.0));
                }
                steps.Sort((a, b) => a.Value.CompareTo(b.Value));

                var sb = new System.Text.StringBuilder();
                string slowest = "";
                double slowestGap = -1;
                for (int i = 0; i < steps.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(", ");
                        double gap = steps[i].Value - steps[i - 1].Value;
                        if (gap > slowestGap)
                        {
                            slowestGap = gap;
                            slowest = string.Format("{0}->{1} {2:0.0}s", steps[i - 1].Key, steps[i].Key, gap);
                        }
                    }
                    sb.AppendFormat("{0} {1:0.0}", steps[i].Key, steps[i].Value);
                }

                double? shownAt = (double?)o["vs"];
                string panel = "TP-" + tpNumber;
                string online = "";
                UI.TouchpanelUI tp;
                if (_cs.manager != null && _cs.manager.touchpanelZ.TryGetValue(tpNumber, out tp) && tp != null)
                {
                    panel += string.Format(" {0} ({1})", tp.Name, tp.IsConnectedRemotely ? "remote" : "local");
                    if (tp.OnlineSince != DateTime.MinValue)
                    {
                        online = string.Format(" | panel online {0:0.0}s before this report",
                            (DateTime.Now - tp.OnlineSince).TotalSeconds);
                    }
                }

                string line = string.Format("[BOOT] {0} page on screen at {1} | {2} | slowest: {3} | {4} page-ready pulls{5}",
                    panel,
                    shownAt.HasValue ? (shownAt.Value / 10.0).ToString("0.0") + "s" : "?",
                    sb, slowest.Length > 0 ? slowest : "n/a",
                    (int?)o["p"] ?? 0, online);

                CrestronConsole.PrintLine(line);
                ErrorLog.Warn(line);
            }
            catch (Exception ex)
            {
                ErrorLog.Error("[BOOT] bad report from TP-{0}: {1} ({2})", tpNumber, ex.Message, json);
            }
        }

        /// <summary>Ask a panel's web app to reload itself (cmd "reload") or report now ("report").
        /// tpNumber 0 = every online HTML panel.</summary>
        public void SendCommand(ushort tpNumber, string cmd)
        {
            int sent = 0;
            foreach (var kv in _cs.manager.touchpanelZ)
            {
                if (tpNumber != 0 && kv.Key != tpNumber) { continue; }
                var tp = kv.Value;
                if (tp == null || !tp.HTML_UI || tp.UserInterface == null) { continue; }
                if (!tp.UserInterface.IsOnline)
                {
                    CrestronConsole.PrintLine("{0} TP-{1} offline - '{2}' not sent", Tag, kv.Key, cmd);
                    continue;
                }

                int seq;
                lock (_lock) { seq = ++_seq; }
                tp.UserInterface.StringInput[CommandJoin].StringValue =
                    "{\"seq\":" + seq + ",\"cmd\":\"" + cmd + "\"}";
                ClearCommandLater(tp);
                sent++;
                CrestronConsole.PrintLine("{0} TP-{1} '{2}' sent", Tag, kv.Key, cmd);
            }
            if (sent == 0)
            {
                CrestronConsole.PrintLine("{0} '{1}': no online HTML panel matched TP-{2}", Tag, cmd, tpNumber);
            }
        }

        /// <summary>
        /// Return the command join to "" after a moment, so a page load or panel reconnect has
        /// nothing stale to receive. Without it the join holds the last command forever — a
        /// 'reload' among them — and the page has to guess whether what it sees on connect is
        /// a request or a leftover (2026-10-20: it guessed wrong and dropped a real reloadpanel).
        /// Self-disposing CTimer: an undisposed one is a GC root.
        /// </summary>
        private static void ClearCommandLater(UI.TouchpanelUI tp)
        {
            CTimer t = null;
            t = new CTimer(o =>
            {
                try
                {
                    if (tp.UserInterface != null) { tp.UserInterface.StringInput[CommandJoin].StringValue = string.Empty; }
                }
                catch { /* panel gone; nothing to clear */ }
                finally
                {
                    if (t != null) { t.Dispose(); }
                }
            }, 1500);
        }

        private static string FormatUp(long seconds)
        {
            if (seconds < 0) { return "?"; }
            TimeSpan t = TimeSpan.FromSeconds(seconds);
            return t.Days > 0
                ? string.Format("{0}d{1:00}h{2:00}m", t.Days, t.Hours, t.Minutes)
                : string.Format("{0}h{1:00}m", t.Hours, t.Minutes);
        }
    }
}
