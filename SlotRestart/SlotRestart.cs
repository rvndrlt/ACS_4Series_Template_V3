using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Crestron.SimplSharp;
using Crestron.SimplSharp.CrestronIO;

namespace ACSSlotRestart
{
    /// <summary>
    /// Restarts ONE program slot on a schedule (progreset -p:N), to give back memory a program
    /// leaks, and logs that slot's memory every hour. Nothing else on the processor is touched.
    ///
    /// Why (30 BPT, 2026-11-25): the Tyba thermostat program (SIMPL + "Tyba TY-K-TURN Crestron IP
    /// 3.0.11" module, 19 thermostats) grows about 52 MB a day and leaks CLOSE_WAIT sockets. On the
    /// main CP4 it reached 263 MB in 3.6 days; moving it off freed 295 MB. It now runs on the Sub
    /// CP4 (.11, slot 6) next to HVAC, Theater, BarcoAlchemy, Pool and StormAudio, so a reboot
    /// would interrupt all of those - a slot restart frees the slot's memory and sockets and costs
    /// about 30 s of thermostat control (the thermostats keep running on their own).
    ///
    /// Defaults: slot 6, Mondays 05:00-05:30, at most once per 6 days. Files in \user\slotrestart:
    ///   config.txt     optional, key=value lines: slot=6  day=Monday  time=05:00  mindays=6
    ///   DISABLED       present = never restart (logging continues)
    ///   RESTART_NOW    present = restart once within a minute, then the file is deleted (testing)
    ///   last.txt       time of the last restart (written before the command, so it can't loop)
    ///   status.txt     rewritten every hour
    ///   slotrestart-YYYYMMDD.log   hourly MEM lines, restarts, results (kept 60 days)
    /// After a restart it checks the slot's processes come back with new PIDs within 3 min, and
    /// writes an error-log entry if they don't. It never reboots and never retries on its own.
    /// </summary>
    public class SlotRestart
    {
        private const int DefaultSlot = 6;
        private const DayOfWeek DefaultDay = DayOfWeek.Monday;
        private static readonly TimeSpan DefaultAt = new TimeSpan(5, 0, 0);
        private const int DefaultMinDays = 6;
        private static readonly TimeSpan Window = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(90);
        private static readonly TimeSpan VerifyFor = TimeSpan.FromMinutes(3);
        private const int LoopMs = 30000;

        private class Settings
        {
            public int Slot = DefaultSlot;
            public DayOfWeek Day = DefaultDay;
            public TimeSpan At = DefaultAt;
            public int MinDays = DefaultMinDays;
            public string Note = "defaults";
            public override string ToString()
            {
                return string.Format("slot {0}, {1}s {2:hh\\:mm}-{3:hh\\:mm}, at most once per {4} days ({5})",
                    Slot, Day, At, At + Window, MinDays, Note);
            }
        }

        private class Proc { public int Pid; public string Cmd; public double RssMb; public string Threads; }

        private readonly object _logLock = new object();
        private System.Threading.Thread _thread;
        private volatile bool _stop;
        private Settings _settings = new Settings();
        private string _settingsText = "";
        private int _lastLoggedHour = -1;
        private DateTime _doneDate = DateTime.MinValue;
        private string _lastResult = "none since program start";

        public int OwnSlot { get; private set; }

        public SlotRestart()
        {
            try { OwnSlot = (int)InitialParametersClass.ApplicationNumber; } catch { OwnSlot = 0; }
        }

        public int TargetSlot { get { return _settings.Slot; } }

        public void Start()
        {
            EnsureDir();
            LoadSettings(true);
            Log("START ACSSlotRestart in slot {0}: {1}. Last restart: {2}. Kill switch: {3}.",
                OwnSlot, _settings, LastRestartText(), File.Exists(Files.Disabled) ? "DISABLED file present" : "off");
            Log("NEXT scheduled restart window: {0}", NextWindow(DateTime.Now).ToString("ddd yyyy-MM-dd HH:mm"));
            _thread = new System.Threading.Thread(Loop) { IsBackground = true, Name = "ACSSlotRestart" };
            _thread.Start();
        }

        public void Stop()
        {
            _stop = true;
            Log("STOP program stopping");
        }

        private void Loop()
        {
            // First MEM line right away, so the log has a starting point.
            try { LogMem("start"); WriteStatus(); _lastLoggedHour = DateTime.Now.Hour; } catch (Exception ex) { Log("MEM failed: {0}", ex.Message); }
            while (!_stop)
            {
                try
                {
                    DateTime now = DateTime.Now;
                    LoadSettings(false);
                    if (now.Hour != _lastLoggedHour) { _lastLoggedHour = now.Hour; LogMem("hourly"); WriteStatus(); PruneLogs(now); }

                    if (File.Exists(Files.RestartNow))
                    {
                        try { File.Delete(Files.RestartNow); } catch { }
                        DoRestart("RESTART_NOW file");
                    }
                    else if (ScheduledNow(now))
                    {
                        _doneDate = now.Date;
                        DoRestart("weekly schedule");
                    }
                }
                catch (Exception ex)
                {
                    Log("LOOP error: {0}", ex.Message);
                }
                for (int i = 0; i < LoopMs / 1000 && !_stop; i++) System.Threading.Thread.Sleep(1000);
            }
        }

        private bool ScheduledNow(DateTime now)
        {
            var s = _settings;
            if (now.DayOfWeek != s.Day || now.TimeOfDay < s.At || now.TimeOfDay >= s.At + Window) return false;
            if (_doneDate == now.Date) return false;
            if (File.Exists(Files.Disabled))
            {
                _doneDate = now.Date;
                Log("SKIP scheduled restart: DISABLED file present");
                return false;
            }
            DateTime last = LastRestart();
            if (last != DateTime.MinValue && now - last < TimeSpan.FromDays(s.MinDays) - TimeSpan.FromHours(1))
            {
                _doneDate = now.Date;
                Log("SKIP scheduled restart: last one was {0:yyyy-MM-dd HH:mm} (at most once per {1} days)", last, s.MinDays);
                return false;
            }
            return true;
        }

        private void DoRestart(string why)
        {
            int slot = _settings.Slot;
            if (slot == OwnSlot)
            {
                Log("REFUSED restart of slot {0}: that is this program's own slot", slot);
                return;
            }
            var before = SlotProcs(slot);
            string ram = RamText();
            Log("RESTART slot {0} ({1}): before {2} | {3}", slot, why, ProcText(before), ram);
            try { Files.WriteText(Files.Last, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), false); }
            catch (Exception ex) { Log("could not write last.txt: {0}", ex.Message); }

            string resp;
            bool ok = RunCommand("progreset -p:" + slot, out resp);
            Log("RESTART command {0}: {1}", ok ? "returned" : "FAILED", Short(resp, 160));

            // Verify: the slot's processes come back with new PIDs.
            var oldPids = new HashSet<int>(before.Select(p => p.Pid));
            DateTime start = DateTime.Now;
            List<Proc> after = null;
            while (DateTime.Now - start < VerifyFor && !_stop)
            {
                System.Threading.Thread.Sleep(10000);
                after = SlotProcs(slot);
                if (after.Count > 0 && after.All(p => !oldPids.Contains(p.Pid)) && after.Count >= before.Count) break;
            }
            bool back = after != null && after.Count > 0 && after.All(p => !oldPids.Contains(p.Pid));
            string result;
            if (back)
            {
                result = string.Format("OK {0:yyyy-MM-dd HH:mm}: slot {1} back after {2:0} s, {3} | {4}",
                    DateTime.Now, slot, (DateTime.Now - start).TotalSeconds, ProcText(after), RamText());
                Log("RESTART {0}", result);
            }
            else
            {
                result = string.Format("PROBLEM {0:yyyy-MM-dd HH:mm}: slot {1} not back with new processes after {2:0} s ({3}) - check it",
                    DateTime.Now, slot, VerifyFor.TotalSeconds, after == null ? "no check" : ProcText(after));
                Log("RESTART {0}", result);
                try { ErrorLog.Error("[SLOTRESTART] {0}", result); } catch { }
            }
            _lastResult = result;
            WriteStatus();
        }

        // ── readings ──────────────────────────────────────────────────────────

        private void LogMem(string why)
        {
            var procs = SlotProcs(_settings.Slot);
            Log("MEM slot {0}: {1} | {2}", _settings.Slot, ProcText(procs), RamText());
        }

        /// <summary>taskstat columns: pid ppid st user% sys% core pri nice thd rss vsz pss name command.
        /// rss is KB, or MB with an "m" suffix, or GB with "g".</summary>
        private static List<Proc> SlotProcs(int slot)
        {
            var list = new List<Proc>();
            string resp;
            if (!RunCommand("taskstat", out resp) || string.IsNullOrEmpty(resp)) return list;
            string app = string.Format("[App{0:00}]", slot);
            string logic = "LogicEngine_" + slot;
            foreach (string raw in resp.Split('\n'))
            {
                string[] f = raw.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (f.Length < 14) continue;
                int pid;
                if (!int.TryParse(f[0], out pid)) continue;
                string cmd = string.Join(" ", f, 13, f.Length - 13);
                if (!(cmd.EndsWith(app, StringComparison.Ordinal) || cmd == logic)) continue;
                list.Add(new Proc { Pid = pid, Cmd = cmd, RssMb = RssMb(f[9]), Threads = f[8] });
            }
            return list;
        }

        private static string ProcText(List<Proc> procs)
        {
            if (procs == null || procs.Count == 0) return "no processes";
            return string.Join(", ", procs.OrderByDescending(p => p.RssMb)
                .Select(p => string.Format("{0}={1:0}MB({2} thr, pid {3})", p.Cmd, p.RssMb, p.Threads, p.Pid)).ToArray());
        }

        private static double RssMb(string s)
        {
            if (string.IsNullOrEmpty(s)) return -1;
            double mult = 1.0 / 1024;
            char last = char.ToLowerInvariant(s[s.Length - 1]);
            if (last == 'm') { mult = 1; s = s.Substring(0, s.Length - 1); }
            else if (last == 'g') { mult = 1024; s = s.Substring(0, s.Length - 1); }
            double v;
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v * mult : -1;
        }

        private static readonly Regex PctRx = new Regex(@"(\d+)\s+percent of memory in use", RegexOptions.IgnoreCase);
        private static readonly Regex FreeRx = new Regex(@"(\d+)\s+bytes free", RegexOptions.IgnoreCase);

        private static string RamText()
        {
            string resp;
            if (!RunCommand("ramfree", out resp) || string.IsNullOrEmpty(resp)) return "ramfree failed";
            var p = PctRx.Match(resp);
            var f = FreeRx.Match(resp);
            long free;
            return string.Format("system {0}% used, {1} MB free",
                p.Success ? p.Groups[1].Value : "?",
                f.Success && long.TryParse(f.Groups[1].Value, out free) ? (free / 1048576).ToString() : "?");
        }

        // ── settings ──────────────────────────────────────────────────────────

        private void LoadSettings(bool first)
        {
            string text = "";
            try { if (File.Exists(Files.Config)) text = Files.ReadText(Files.Config); }
            catch (Exception ex) { text = ""; if (first) Log("config.txt unreadable: {0}", ex.Message); }
            if (!first && text == _settingsText) return;
            _settingsText = text;

            var s = new Settings();
            var notes = new List<string>();
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (line.Length == 0 || line.StartsWith("#") || eq < 1) continue;
                string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                string v = line.Substring(eq + 1).Trim();
                int n;
                DayOfWeek d;
                TimeSpan t;
                if (k == "slot" && int.TryParse(v, out n) && n >= 1 && n <= 10) { s.Slot = n; notes.Add(line); }
                else if (k == "day" && TryDay(v, out d)) { s.Day = d; notes.Add(line); }
                else if (k == "time" && TimeSpan.TryParse(v, CultureInfo.InvariantCulture, out t) && t >= TimeSpan.Zero && t < TimeSpan.FromHours(24)) { s.At = t; notes.Add(line); }
                else if (k == "mindays" && int.TryParse(v, out n) && n >= 1 && n <= 60) { s.MinDays = n; notes.Add(line); }
                else Log("config.txt: ignored '{0}'", line);
            }
            s.Note = notes.Count == 0 ? "defaults" : "config.txt: " + string.Join(" ", notes.ToArray());
            _settings = s;
            if (!first) Log("SETTINGS changed: {0}; next window {1:ddd yyyy-MM-dd HH:mm}", s, NextWindow(DateTime.Now));
        }

        private static bool TryDay(string v, out DayOfWeek d)
        {
            foreach (DayOfWeek x in Enum.GetValues(typeof(DayOfWeek)))
            {
                if (x.ToString().StartsWith(v, StringComparison.OrdinalIgnoreCase) && v.Length >= 3) { d = x; return true; }
            }
            d = DayOfWeek.Monday;
            return false;
        }

        private DateTime NextWindow(DateTime now)
        {
            for (int i = 0; i < 8; i++)
            {
                DateTime d = now.Date.AddDays(i) + _settings.At;
                if (d.DayOfWeek == _settings.Day && d + Window > now) return d;
            }
            return now;
        }

        private static DateTime LastRestart()
        {
            try
            {
                if (!File.Exists(Files.Last)) return DateTime.MinValue;
                DateTime t;
                return DateTime.TryParse(Files.ReadText(Files.Last).Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out t) ? t : DateTime.MinValue;
            }
            catch { return DateTime.MinValue; }
        }

        private static string LastRestartText()
        {
            DateTime t = LastRestart();
            return t == DateTime.MinValue ? "never" : t.ToString("yyyy-MM-dd HH:mm");
        }

        private void WriteStatus()
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendFormat("ACSSlotRestart status at {0:yyyy-MM-dd HH:mm:ss} (slot {1})\n", DateTime.Now, OwnSlot);
                sb.AppendFormat("schedule: {0}\n", _settings);
                sb.AppendFormat("kill switch: {0}\n", File.Exists(Files.Disabled) ? "DISABLED file present - no restarts" : "off");
                sb.AppendFormat("next window: {0:ddd yyyy-MM-dd HH:mm}\n", NextWindow(DateTime.Now));
                sb.AppendFormat("last restart: {0}\n", LastRestartText());
                sb.AppendFormat("last result: {0}\n", _lastResult);
                Files.WriteText(Files.Status, sb.ToString(), false);
            }
            catch (Exception ex) { Log("status.txt not written: {0}", ex.Message); }
        }

        // ── plumbing ──────────────────────────────────────────────────────────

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
            }) { IsBackground = true, Name = "ACSSlotRestartCmd" };
            t.Start();
            bool finished = t.Join(CommandTimeout);
            response = finished ? (result ?? "") : "timed out after " + CommandTimeout.TotalSeconds + " s";
            return finished && returned;
        }

        internal void Log(string fmt, params object[] args)
        {
            string line;
            try { line = args.Length == 0 ? fmt : string.Format(fmt, args); }
            catch { line = fmt; }
            DateTime now = DateTime.Now;
            lock (_logLock)
            {
                try
                {
                    EnsureDir();
                    Files.WriteText(string.Format("{0}/slotrestart-{1:yyyyMMdd}.log", Files.Dir, now),
                        now.ToString("yyyy-MM-dd HH:mm:ss ", CultureInfo.InvariantCulture) + line + "\r\n", true);
                }
                catch (Exception ex)
                {
                    try { ErrorLog.Warn("[SLOTRESTART] log write failed: {0} | {1}", ex.Message, line); } catch { }
                }
            }
            try { CrestronConsole.PrintLine("[SLOTRESTART] " + line); } catch { }
        }

        private static void EnsureDir()
        {
            try { if (!Directory.Exists(Files.Dir)) Directory.CreateDirectory(Files.Dir); } catch { }
        }

        private void PruneLogs(DateTime now)
        {
            try
            {
                foreach (string f in Directory.GetFiles(Files.Dir, "slotrestart-*.log"))
                    if (File.GetLastWriteTime(f) < now.AddDays(-60)) File.Delete(f);
            }
            catch { }
        }

        private static string Short(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "(no reply)";
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length <= max ? s : s.Substring(0, max) + "...";
        }
    }

    /// <summary>
    /// ALL file access goes through Crestron's FileStream (Crestron.SimplSharp.CrestronIO), never
    /// System.IO.File: Crestron maps "/User/..." to the real /user folder; System.IO takes "/User"
    /// literally, a different root-owned folder on a CP4 (ACSWatchdog, 30 BPT, 2026-11-20).
    /// </summary>
    public static class Files
    {
        public static string Dir
        {
            get
            {
                try { return string.Format(@"{0}/User/slotrestart", Directory.GetApplicationRootDirectory()); }
                catch { return "/user/slotrestart"; }
            }
        }
        public static string Config { get { return Dir + "/config.txt"; } }
        public static string Disabled { get { return Dir + "/DISABLED"; } }
        public static string RestartNow { get { return Dir + "/RESTART_NOW"; } }
        public static string Last { get { return Dir + "/last.txt"; } }
        public static string Status { get { return Dir + "/status.txt"; } }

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
