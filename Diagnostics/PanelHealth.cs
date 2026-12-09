using System;
using System.Collections.Generic;
using System.Text;
using Crestron.SimplSharp;
using Crestron.SimplSharp.CrestronIO;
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
    ///
    /// 2026-12-07:
    ///   - Every report also goes to User/diag/diag-yyyyMMdd.log as a PANELMEM line (21 days),
    ///     which is now where the history lives. Pages report by the wall clock now, so every
    ///     awake panel reports hourly (the wireless ones used to manage a few a week) - too many
    ///     for the error log. Only page loads, reloads and alerts still go there.
    ///   - New fields from panelHealth.js: freezes (>=250 ms, >=1 s, worst), awake time,
    ///     reconnects since page load, tracing on, btnreset off. See the top of that file.
    ///   - Alert-only warnings, never an automatic reload: heap up HeapAlertStepMb since the
    ///     page's lowest sample (again at every further step), or FreezeAlertCount+ freezes over
    ///     1 s in one report.
    ///   - `panelmem` with no argument prints one line per HTML panel from the latest reports.
    ///   - tracetaps / btnreset settings are kept in User/taptrace/panel-settings.txt and put
    ///     back when a report shows a page reload lost them: the page's own localStorage copy
    ///     did not survive a reload on the TSW-1070s/TST-1080s (TP-1/TP-2 tracing, 11-25 and 12-02).
    ///   - Numbers are converted, not cast: Crestron's Newtonsoft throws "Specified cast is not
    ///     valid" on (double?) of a whole number - every [BOOT] report and any heap of exactly
    ///     N.0 MB was rejected until now.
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

        private const double HeapAlertStepMb = 25;   // the 2.17.2 leak: TP-15 +38 MB at 5 days, +54 at 8
        private const int FreezeAlertCount = 3;      // freezes over 1 s in one report
        private const int ReapplyMinutes = 10;       // don't re-send a lost setting more often than this

        private class PanelState
        {
            // This page life - reset when the page restarts.
            public double Heap = -1;        // MB, first sample, for the drift shown on each line
            public double MinHeap = -1;     // MB, lowest sample: the alert baseline. The first
                                            // sample after a reload can still be the old page's
                                            // (Chromium caches performance.memory).
            public double MaxHeap = -1;
            public double AlertedGrowth;    // MB of growth already warned about
            public long LastUp = -1;        // seconds, to spot a page restart
            public int Samples;
            public long Freezes, Freezes1s, WorstFreezeMs, AwakeSec;
            public bool HasCounters;        // a 2026-12-07 page; older pages send none of this
            // The latest report.
            public DateTime LastAt = DateTime.MinValue;
            public string LastReason = "";
            public double? LastHeap;
            public int LastDom = -1;
            public long Reconnects = -1;
            public bool? TraceOn;           // null = older page, can't tell
            public bool? BtnResetOff;
            public DateTime LastReapply = DateTime.MinValue;
        }

        private readonly Dictionary<ushort, PanelState> _states = new Dictionary<ushort, PanelState>();

        // tracetaps / btnreset settings the processor keeps (see the class summary).
        private readonly HashSet<ushort> _traced = new HashSet<ushort>();
        private readonly HashSet<ushort> _btnResetOff = new HashSet<ushort>();

        public PanelHealth(ControlSystem cs)
        {
            _cs = cs;
            // Seed from the clock so a program restart can never re-send a seq the panel has
            // already obeyed (the same trap App03's popup seq fell into).
            _seq = (int)(DateTime.Now.Ticks / TimeSpan.TicksPerSecond % 1000000);
            LoadSettings();
            // [PRESS] lines for traced panels from the first press, not from their next report.
            foreach (ushort tp in _traced) { Taps.SetTraced(tp, true); }
        }

        // ─── JSON numbers ──────────────────────────────────────────────────

        /// <summary>A JSON number (or numeric string) as double. Never cast: Crestron's
        /// Newtonsoft throws "Specified cast is not valid" for (double?) of a whole number.</summary>
        internal static double? Num(JToken t)
        {
            var v = t as JValue;
            if (v == null || v.Value == null) { return null; }
            try { return Convert.ToDouble(v.Value, System.Globalization.CultureInfo.InvariantCulture); }
            catch { return null; }
        }

        internal static long? Whole(JToken t)
        {
            double? d = Num(t);
            if (!d.HasValue) { return null; }
            return (long)Math.Round(d.Value);
        }

        // ─── tracetaps / btnreset settings ─────────────────────────────────

        private string SettingsPath { get { return Taps.LogDirectory + "/panel-settings.txt"; } }

        /// <summary>
        /// Remember `tracetaps tp on|off` / `btnreset tp on|off` so a page reload can't undo it.
        /// setting is "tracetaps" or "btnreset"; on = the console's on/off.
        /// </summary>
        public void Remember(string setting, ushort tpNumber, bool on)
        {
            var targets = new List<ushort>();
            if (tpNumber != 0) { targets.Add(tpNumber); }
            else
            {
                foreach (var kv in _cs.manager.touchpanelZ)
                {
                    var tp = kv.Value;
                    if (tp != null && tp.HTML_UI && tp.UserInterface != null && tp.UserInterface.IsOnline) { targets.Add(kv.Key); }
                }
            }
            lock (_lock)
            {
                foreach (ushort n in targets)
                {
                    if (setting == "tracetaps") { if (on) { _traced.Add(n); } else { _traced.Remove(n); } }
                    else if (setting == "btnreset") { if (on) { _btnResetOff.Remove(n); } else { _btnResetOff.Add(n); } }
                }
            }
            if (setting == "tracetaps") { foreach (ushort n in targets) { Taps.SetTraced(n, on); } }
            SaveSettings();
        }

        /// <summary>`tracetaps` / `btnreset` with no argument: what is kept, and what the pages last said.</summary>
        public void PrintSetting(string setting)
        {
            var sb = new StringBuilder();
            lock (_lock)
            {
                var kept = setting == "tracetaps" ? _traced : _btnResetOff;
                var list = new List<ushort>(kept);
                list.Sort();
                sb.AppendFormat("{0}: kept {1} for TP {2}  (file {3})\r\n", setting,
                    setting == "tracetaps" ? "ON" : "OFF", list.Count == 0 ? "-" : string.Join(", ", list.ConvertAll(n => n.ToString()).ToArray()),
                    SettingsPath);
                foreach (ushort n in list)
                {
                    PanelState st;
                    bool? live = _states.TryGetValue(n, out st) && st != null
                        ? (setting == "tracetaps" ? st.TraceOn : (st.BtnResetOff.HasValue ? (bool?)!st.BtnResetOff.Value : null))
                        : null;
                    sb.AppendFormat("  TP-{0}: page last said {1}\r\n", n,
                        live.HasValue ? (live.Value ? "on" : "off") : "nothing yet (no new-format report since program start)");
                }
            }
            PrintLines(sb.ToString());
        }

        private void LoadSettings()
        {
            try
            {
                if (!File.Exists(SettingsPath)) { return; }
                string all;
                using (var r = new StreamReader(SettingsPath)) { all = r.ReadToEnd(); }
                foreach (string raw in all.Split('\n'))
                {
                    string[] parts = raw.Trim().Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2) { continue; }
                    var set = parts[0] == "tracetaps" ? _traced : parts[0] == "btnreset-off" ? _btnResetOff : null;
                    if (set == null) { continue; }
                    for (int i = 1; i < parts.Length; i++)
                    {
                        ushort n;
                        if (ushort.TryParse(parts[i], out n) && n > 0) { set.Add(n); }
                    }
                }
                CrestronConsole.PrintLine("{0} settings: tracetaps on for [{1}], btnreset off for [{2}]", Tag,
                    Join(_traced), Join(_btnResetOff));
            }
            catch (Exception ex)
            {
                ErrorLog.Error("{0} can't read {1}: {2}", Tag, SettingsPath, ex.Message);
            }
        }

        private void SaveSettings()
        {
            string text;
            lock (_lock)
            {
                text = "# Kept by the program (PanelHealth.cs) - set with tracetaps / btnreset on the console.\n" +
                       "tracetaps " + Join(_traced) + "\n" +
                       "btnreset-off " + Join(_btnResetOff) + "\n";
            }
            try
            {
                if (!Directory.Exists(Taps.LogDirectory)) { Directory.CreateDirectory(Taps.LogDirectory); }
                using (var fs = new FileStream(SettingsPath, FileMode.Create))
                using (var w = new StreamWriter(fs, Encoding.UTF8)) { w.Write(text); }
            }
            catch (Exception ex)
            {
                ErrorLog.Error("{0} can't save {1}: {2}", Tag, SettingsPath, ex.Message);
            }
        }

        private static string Join(IEnumerable<ushort> set)
        {
            var list = new List<ushort>(set);
            list.Sort();
            return string.Join(" ", list.ConvertAll(n => n.ToString()).ToArray());
        }

        /// <summary>Entry point from TouchpanelUI.SigChange for serial 1558.</summary>
        public void LogReport(ushort tpNumber, string json)
        {
            if (string.IsNullOrEmpty(json)) { return; }
            try
            {
                JObject o = JObject.Parse(json);
                // Pages from 2026-12-07 send short keys (panelHealth.js); older ones the long ones.
                bool compact = o["r"] != null;
                string reason = compact ? ExpandReason((string)o["r"]) : ((string)o["reason"] ?? "?");
                long up = Whole(o[compact ? "u" : "up"]) ?? -1;
                double? heap = Num(o[compact ? "h" : "heap"]);
                double? heapLimit = Num(o[compact ? "hl" : "heapLimit"]);
                int dom = (int)(Whole(o[compact ? "d" : "dom"]) ?? -1);
                int btns = (int)(Whole(o[compact ? "b" : "btns"]) ?? -1);
                long rc = compact ? (Whole(o["rc"]) ?? -1) : -1;
                bool counters = compact && o["f"] != null;
                long f = Whole(o["f"]) ?? 0, f1 = Whole(o["f1"]) ?? 0, fm = Whole(o["fm"]) ?? 0, aw = Whole(o["aw"]) ?? 0;
                bool? traceOn = compact ? (bool?)((Whole(o["tr"]) ?? 0) == 1) : null;
                bool? btnOff = compact ? (bool?)((Whole(o["bo"]) ?? 1) == 0) : null;

                string drift = "";
                string restarted = null;
                var alerts = new List<string>();
                var reapply = new List<string>();
                int sample;
                lock (_lock)
                {
                    PanelState b;
                    if (!_states.TryGetValue(tpNumber, out b) || b == null)
                    {
                        b = new PanelState();
                        _states[tpNumber] = b;
                    }

                    // Uptime going backwards means the page restarted: new baseline, and say so,
                    // because "when did the web app last restart" is half the question.
                    if (b.LastUp >= 0 && up >= 0 && up < b.LastUp)
                    {
                        restarted = string.Format("{0} TP-{1} web page RESTARTED (uptime {2} -> {3})",
                            Tag, tpNumber, FormatUp(b.LastUp), FormatUp(up));
                        b.Heap = b.MinHeap = b.MaxHeap = -1;
                        b.AlertedGrowth = 0;
                        b.Freezes = b.Freezes1s = b.WorstFreezeMs = b.AwakeSec = 0;
                    }
                    b.LastUp = up;
                    b.Samples++;
                    sample = b.Samples;
                    b.LastAt = DateTime.Now;
                    b.LastReason = reason;
                    b.LastHeap = heap;
                    b.LastDom = dom;
                    b.Reconnects = rc;
                    b.TraceOn = traceOn;
                    b.BtnResetOff = btnOff;

                    if (heap.HasValue)
                    {
                        if (b.Heap < 0) { b.Heap = heap.Value; }
                        else { drift = string.Format(" (drift {0:+0.0;-0.0}MB)", heap.Value - b.Heap); }
                        if (b.MinHeap < 0 || heap.Value < b.MinHeap) { b.MinHeap = heap.Value; }
                        if (heap.Value > b.MaxHeap) { b.MaxHeap = heap.Value; }
                        double growth = heap.Value - b.MinHeap;
                        if (growth >= b.AlertedGrowth + HeapAlertStepMb)
                        {
                            b.AlertedGrowth = Math.Floor(growth / HeapAlertStepMb) * HeapAlertStepMb;
                            alerts.Add(string.Format("{0} ALERT TP-{1} page memory up {2:0}MB since its lowest this page life " +
                                "({3:0.0} -> {4:0.0}MB, page up {5}). A leak? `reloadpanel {1}` resets it.",
                                Tag, tpNumber, growth, b.MinHeap, heap.Value, FormatUp(up)));
                        }
                    }

                    if (counters)
                    {
                        b.HasCounters = true;
                        b.Freezes += f;
                        b.Freezes1s += f1;
                        if (fm > b.WorstFreezeMs) { b.WorstFreezeMs = fm; }
                        b.AwakeSec += aw;
                        if (f1 >= FreezeAlertCount)
                        {
                            alerts.Add(string.Format("{0} ALERT TP-{1} froze {2} times over 1 s in {3} awake (worst {4} ms) - sluggish?",
                                Tag, tpNumber, f1, FormatUp(aw), fm));
                        }
                    }

                    // Put back what a page reload lost (only pages that report it; see the summary).
                    if ((DateTime.Now - b.LastReapply).TotalMinutes >= ReapplyMinutes)
                    {
                        if (traceOn == false && _traced.Contains(tpNumber)) { reapply.Add("trace-on"); }
                        if (btnOff == false && _btnResetOff.Contains(tpNumber)) { reapply.Add("btnreset-off"); }
                        if (reapply.Count > 0) { b.LastReapply = DateTime.Now; }
                    }
                }

                string body = string.Format(
                    "TP-{0} #{1} {2} pageUp={3} heap={4}{5} limit={6} dom={7} ch5-buttons={8}",
                    tpNumber, sample, reason, FormatUp(up),
                    heap.HasValue ? heap.Value.ToString("0.0") + "MB" : "n/a", drift,
                    heapLimit.HasValue ? heapLimit.Value.ToString("0") + "MB" : "n/a",
                    dom, btns);
                if (compact)
                {
                    body += string.Format(" | reconnects {0}", rc);
                    if (counters) { body += string.Format(" awake {0} freezes {1} (>1s {2}, worst {3}ms)", FormatUp(aw), f, f1, fm); }
                    if (traceOn == true) { body += " trace=on"; }
                    if (btnOff == true) { body += " btnreset=off"; }
                }
                string line = Tag + " " + body;

                if (restarted != null) { Out(restarted, true); }
                // Hourly and on-request lines: console + diag file. Page loads and reloads also go
                // to the error log, as before - they are rare and they mark page restarts.
                bool toErrorLog = reason != "hourly" && reason != "request";
                Out(line, toErrorLog);
                foreach (string a in alerts) { Out(a, true); }
                foreach (string cmd in reapply)
                {
                    Out(string.Format("{0} TP-{1} page reports {2} lost (page reload) - sending '{3}' again (kept setting)",
                        Tag, tpNumber, cmd == "trace-on" ? "tracing" : "btnreset off", cmd), false);
                    SendCommand(tpNumber, cmd);
                }
            }
            catch (Exception ex)
            {
                ErrorLog.Error("{0} bad report from TP-{1}: {2} ({3})", Tag, tpNumber, ex.Message, json);
            }
        }

        /// <summary>Console, the diag file (as "PANELMEM ..."/"BOOT ..."), and optionally the error log.</summary>
        private static void Out(string line, bool errorLog)
        {
            CrestronConsole.PrintLine(line);
            string fileLine = line.StartsWith("[") && line.IndexOf(']') > 0
                ? line.Substring(1, line.IndexOf(']') - 1) + line.Substring(line.IndexOf(']') + 1)
                : line;
            DispatchMonitor.Line(fileLine);
            if (errorLog) { ErrorLog.Warn(line); }
        }

        private static string ExpandReason(string code)
        {
            switch (code)
            {
                case "l": return "load";
                case "h": return "hourly";
                case "q": return "request";
                case "br": return "before-reload";
                case "rr": return "reload-refused-page-just-loaded";
                default: return code ?? "?";
            }
        }

        /// <summary>`panelmem` with no argument: one line per HTML panel, from the latest reports.</summary>
        public void PrintSummary()
        {
            var sb = new StringBuilder();
            sb.Append("HTML panel health (latest report each; history in User/diag/diag-*.log, PANELMEM lines)\r\n");
            var rows = new List<KeyValuePair<ushort, UI.TouchpanelUI>>();
            foreach (var kv in _cs.manager.touchpanelZ)
            {
                if (kv.Value != null && kv.Value.HTML_UI) { rows.Add(new KeyValuePair<ushort, UI.TouchpanelUI>(kv.Key, kv.Value)); }
            }
            rows.Sort((a, b) => a.Key.CompareTo(b.Key));
            lock (_lock)
            {
                foreach (var row in rows)
                {
                    var tp = row.Value;
                    bool online = tp.UserInterface != null && tp.UserInterface.IsOnline;
                    sb.AppendFormat("TP-{0,-3} {1,-16} {2,-7} ", row.Key, Trim(tp.Name, 16), online ? "online" : "OFFLINE");
                    PanelState st;
                    if (!_states.TryGetValue(row.Key, out st) || st == null || st.LastAt == DateTime.MinValue)
                    {
                        sb.Append("no report since program start\r\n");
                        continue;
                    }
                    sb.AppendFormat("{0} ago ({1}) page up {2} heap {3}", FormatUp((long)(DateTime.Now - st.LastAt).TotalSeconds),
                        st.LastReason, FormatUp(st.LastUp),
                        st.LastHeap.HasValue ? st.LastHeap.Value.ToString("0.0") + "MB" : "n/a");
                    if (st.MinHeap >= 0) { sb.AppendFormat(" (low {0:0.0} high {1:0.0})", st.MinHeap, st.MaxHeap); }
                    sb.AppendFormat(" dom {0}", st.LastDom);
                    if (st.HasCounters)
                    {
                        sb.AppendFormat(" | awake {0} freezes {1} (>1s {2}, worst {3}ms) reconnects {4}",
                            FormatUp(st.AwakeSec), st.Freezes, st.Freezes1s, st.WorstFreezeMs, st.Reconnects);
                    }
                    else { sb.Append(" | older page: no freeze/reconnect counters"); }
                    if (st.TraceOn == true) { sb.Append(" trace=on"); }
                    if (st.BtnResetOff == true) { sb.Append(" btnreset=off"); }
                    sb.Append("\r\n");
                }
            }
            sb.Append("Freeze/awake totals count from the page's last restart, as seen by this program run.\r\n");
            PrintLines(sb.ToString());
        }

        /// <summary>One PrintLine per line, like taplog - no single huge console response.</summary>
        private static void PrintLines(string text)
        {
            foreach (string l in text.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries)) { CrestronConsole.PrintLine(l); }
        }

        private static string Trim(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) { return "-"; }
            return s.Length <= max ? s : s.Substring(0, max);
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
                    double? d = Num(o[s[0]]);
                    if (!d.HasValue) { continue; }
                    string name = s[0] == "pj" && o["j"] != null ? "join" + Whole(o["j"]) : s[1];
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

                double? shownAt = Num(o["vs"]);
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
                    Whole(o["p"]) ?? 0, online);

                Out(line, true);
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
