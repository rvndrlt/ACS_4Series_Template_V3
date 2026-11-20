using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Crestron.SimplSharp;
using Crestron.SimplSharp.CrestronIO;
using Crestron.SimplSharpPro;
using Crestron.SimplSharpPro.DeviceSupport;

namespace ACS_4Series_Template_V3.Diagnostics
{
    /// <summary>
    /// Flight recorder for the event-handler threads. Built after the 2026-11-19 30 BPT lock-up
    /// (and 10-29 before it, and three at PBM): App01 and TLDM's IPC queues filled in both
    /// directions, panels and NVX receivers were dropped for hours, and NO log said what started
    /// it. This class exists so the next one does.
    ///
    /// What it records, all to User/diag/diag-yyyyMMdd.log:
    ///
    ///   SLOW   a handler that took longer than SlowMs. A write that blocks on a full TLDM queue
    ///          shows up here as ~10000 or ~20000 ms.
    ///   STUCK  handlers still running after StuckMs, or more than StuckInflight running at once,
    ///          listed oldest first with their thread ids. The FIRST STUCK of an episode is
    ///          followed by a HISTORY dump: the last RingSize events before it, newest last, with
    ///          how long each took. That dump is the answer to "what started it".
    ///   CLEAR  the episode is over, and how long it lasted.
    ///   TIMER  Crestron's CTimer threads stopped firing for TimerLateMs (thread-pool starvation:
    ///          every callback thread is busy or blocked).
    ///   LATE   this monitor's own thread woke up late: the whole process stalled.
    ///   RATE   once a minute: events per source, handler-time per source, peak in-flight, slow
    ///          count, thread counts. A burst before an incident shows up here.
    ///
    /// Rules this class keeps, because breaking them would make it part of the problem:
    ///   - Enter/Exit do no I/O and hold one short lock. They never block.
    ///   - The file is written by the monitor's own System.Threading.Thread, not a CTimer, so it
    ///     keeps writing while Crestron's thread pool is starved.
    ///   - Nothing here calls CrestronConsole or ErrorLog on the monitor thread. Those may go
    ///     through the same IPC that jams. ErrorLog copies of the rare headline lines (STUCK,
    ///     TIMER, LATE onsets) go through a separate throwaway thread that is allowed to block.
    ///
    /// Coverage: every SigChange / OnlineStatusChange / BaseEvent / StreamChange / extender /
    /// smart-object handler this program registers is wrapped. NOT covered: the CH5 contract's
    /// own events (Contract/ComponentMediator.g.cs, which is editor-owned and must not be edited).
    /// Those run on the panel's smart-object thread, so a stuck one still shows up as TIMER/LATE
    /// and in that panel's RATE count, just without a name.
    /// </summary>
    public static class DispatchMonitor
    {
        public const int SlowMs = 1000;
        public const int StuckMs = 5000;
        public const int StuckInflight = 8;
        public const int TimerLateMs = 4000;
        public const int RingSize = 400;
        public const int RetainDays = 21;

        private static readonly object _lock = new object();
        private static readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private static readonly Dictionary<int, Rec> _inflight = new Dictionary<int, Rec>();
        private static readonly Rec[] _ring = new Rec[RingSize];
        private static int _ringNext;
        private static int _nextToken;

        // Per-minute counters, swapped out by the monitor thread.
        private static Dictionary<string, SourceStat> _minute = new Dictionary<string, SourceStat>();
        private static int _minutePeakInflight;
        private static int _minuteSlow;

        // Totals since start, for the `diag` console command.
        private static long _totalEvents;
        private static long _totalSlow;
        private static int _episodes;
        private static int _worstMs;
        private static string _worstWhat = "";

        private static readonly ConcurrentQueue<string> _fileQueue = new ConcurrentQueue<string>();
        private static readonly ConcurrentQueue<string> _errorLogQueue = new ConcurrentQueue<string>();
        private static System.Threading.Thread _monitorThread;
        private static System.Threading.Thread _errorLogThread;
        private static volatile bool _running;
        private static CTimer _timerProbe;
        private static long _lastTimerTickMs;
        private static string _dir;
        private static string _currentDay = "";
        private static string _lastFileError;

        private class Rec
        {
            public long StartMs;
            public int DurMs = -1;     // -1 while still running
            public string Src;
            public string What;        // sig/event description, built at Enter
            public int Thread;
        }

        private class SourceStat
        {
            public int Count;
            public long TotalMs;
            public int MaxMs;
        }

        private static long NowMs { get { return _clock.ElapsedMilliseconds; } }

        // ─── start / stop ──────────────────────────────────────────────────

        public static void Start()
        {
            if (_running) return;
            _running = true;
            try { _dir = string.Format(@"{0}/User/diag", Directory.GetApplicationRootDirectory()); }
            catch { _dir = "/user/diag"; }

            _lastTimerTickMs = NowMs;
            // Fires on Crestron's CTimer threads. If those are all busy, this stops updating and
            // the monitor thread reports TIMER. 1 s is cheap: it only stores a number.
            _timerProbe = new CTimer(o => { _lastTimerTickMs = NowMs; }, null, 1000, 1000);

            _monitorThread = new System.Threading.Thread(MonitorLoop) { IsBackground = true, Name = "DispatchMonitor" };
            _monitorThread.Start();
            _errorLogThread = new System.Threading.Thread(ErrorLogLoop) { IsBackground = true, Name = "DispatchMonitorErr" };
            _errorLogThread.Start();

            Line("START program monitor (slow>{0}ms stuck>{1}ms or >{2} in flight, history {3})",
                SlowMs, StuckMs, StuckInflight, RingSize);
        }

        public static void Stop()
        {
            _running = false;
            try { if (_timerProbe != null) { _timerProbe.Stop(); _timerProbe.Dispose(); } } catch { }
            _timerProbe = null;
        }

        // ─── the hot path ──────────────────────────────────────────────────

        /// <summary>Call at the top of a handler; pass the token to Exit in a finally.</summary>
        public static int Enter(string src, string what)
        {
            var r = new Rec
            {
                StartMs = NowMs,
                Src = src ?? "?",
                What = what ?? "",
                Thread = System.Threading.Thread.CurrentThread.ManagedThreadId
            };
            lock (_lock)
            {
                int token = ++_nextToken;
                _inflight[token] = r;
                if (_inflight.Count > _minutePeakInflight) _minutePeakInflight = _inflight.Count;
                _ring[_ringNext] = r;
                _ringNext = (_ringNext + 1) % RingSize;
                return token;
            }
        }

        public static void Exit(int token)
        {
            Rec r;
            long now = NowMs;
            lock (_lock)
            {
                if (!_inflight.TryGetValue(token, out r)) return;
                _inflight.Remove(token);
                r.DurMs = (int)(now - r.StartMs);
                _totalEvents++;

                SourceStat s;
                if (!_minute.TryGetValue(r.Src, out s)) { s = new SourceStat(); _minute[r.Src] = s; }
                s.Count++;
                s.TotalMs += r.DurMs;
                if (r.DurMs > s.MaxMs) s.MaxMs = r.DurMs;

                if (r.DurMs >= SlowMs)
                {
                    _minuteSlow++;
                    _totalSlow++;
                    if (r.DurMs > _worstMs) { _worstMs = r.DurMs; _worstWhat = r.Src + " " + r.What + " @" + DateTime.Now.ToString("MM-dd HH:mm:ss"); }
                }
            }
            if (r.DurMs >= SlowMs)
            {
                Line("SLOW {0}ms {1} {2} thread {3}", r.DurMs, r.Src, r.What, r.Thread);
            }
        }

        public static string Describe(Sig sig)
        {
            if (sig == null) return "";
            try
            {
                switch (sig.Type)
                {
                    case eSigType.Bool: return "d" + sig.Number + "=" + (sig.BoolValue ? "1" : "0");
                    case eSigType.UShort: return "a" + sig.Number + "=" + sig.UShortValue;
                    case eSigType.String:
                        string v = sig.StringValue ?? "";
                        return "s" + sig.Number + " len " + v.Length;
                    default: return sig.Type + " " + sig.Number;
                }
            }
            catch { return "sig ?"; }
        }

        // ─── wrappers for each delegate type the program registers ─────────

        public static SigEventHandler Wrap(string src, SigEventHandler h)
        {
            return (dev, args) =>
            {
                int t = Enter(src, args != null ? Describe(args.Sig) : "");
                try { h(dev, args); } finally { Exit(t); }
            };
        }

        public static OnlineStatusChangeEventHandler Wrap(string src, OnlineStatusChangeEventHandler h)
        {
            return (dev, args) =>
            {
                int t = Enter(src, args != null && args.DeviceOnLine ? "ONLINE" : "OFFLINE");
                try { h(dev, args); } finally { Exit(t); }
            };
        }

        public static BaseEventHandler Wrap(string src, BaseEventHandler h)
        {
            return (dev, args) =>
            {
                int t = Enter(src, args != null ? "base event " + args.EventId + " idx " + args.Index : "base event");
                try { h(dev, args); } finally { Exit(t); }
            };
        }

        public static StreamEventHandler Wrap(string src, StreamEventHandler h)
        {
            return (stream, args) =>
            {
                int t = Enter(src, args != null ? "stream event " + args.EventId : "stream event");
                try { h(stream, args); } finally { Exit(t); }
            };
        }

        /// <summary>For CTimer callbacks and other plain work worth timing.</summary>
        public static void Run(string src, string what, Action a)
        {
            int t = Enter(src, what);
            try { a(); } finally { Exit(t); }
        }

        // ─── monitor thread ────────────────────────────────────────────────

        private static void MonitorLoop()
        {
            long lastLoop = NowMs;
            long nextMinute = NowMs + 60000;
            bool inEpisode = false;
            long episodeStart = 0;
            long lastStuckLine = 0;
            bool timerLate = false;
            long timerLateSince = 0;

            while (_running)
            {
                try { System.Threading.Thread.Sleep(1000); } catch { }
                long now = NowMs;

                // LATE: this thread itself didn't run for a while.
                long loopGap = now - lastLoop;
                lastLoop = now;
                if (loopGap > 3000)
                {
                    Line("LATE monitor thread slept {0} ms instead of 1000: the whole program stalled", loopGap);
                    ToErrorLog(string.Format("[DIAG] LATE monitor thread stalled {0} ms", loopGap));
                }

                // TIMER: CTimer callbacks stopped (Crestron thread pool starved).
                long timerGap = now - _lastTimerTickMs;
                if (!timerLate && timerGap > TimerLateMs)
                {
                    timerLate = true;
                    timerLateSince = now - timerGap;
                    Line("TIMER CTimer callbacks have not run for {0} ms - Crestron's thread pool is starved", timerGap);
                    ToErrorLog(string.Format("[DIAG] TIMER CTimer threads starved {0} ms - see User/diag", timerGap));
                    DumpInflight("TIMER");
                    if (!inEpisode) DumpHistory("TIMER");
                }
                else if (timerLate && timerGap <= TimerLateMs)
                {
                    timerLate = false;
                    Line("TIMER CTimer callbacks running again after {0} s", (now - timerLateSince) / 1000);
                }

                // STUCK / CLEAR
                int count;
                long oldest;
                lock (_lock)
                {
                    count = _inflight.Count;
                    oldest = 0;
                    foreach (var r in _inflight.Values)
                    {
                        long age = now - r.StartMs;
                        if (age > oldest) oldest = age;
                    }
                }
                bool stuck = oldest >= StuckMs || count >= StuckInflight;
                if (stuck && !inEpisode)
                {
                    inEpisode = true;
                    _episodes++;
                    episodeStart = now;
                    lastStuckLine = now;
                    Line("STUCK episode #{0} begins: {1} in flight, oldest {2} ms", _episodes, count, oldest);
                    ToErrorLog(string.Format("[DIAG] STUCK episode #{0}: {1} handlers in flight, oldest {2} ms - see User/diag", _episodes, count, oldest));
                    DumpInflight("STUCK");
                    DumpHistory("STUCK");
                }
                else if (stuck && now - lastStuckLine >= 10000)
                {
                    lastStuckLine = now;
                    Line("STUCK episode #{0} continues ({1} s): {2} in flight, oldest {3} ms", _episodes, (now - episodeStart) / 1000, count, oldest);
                    DumpInflight("STUCK");
                }
                else if (!stuck && inEpisode)
                {
                    inEpisode = false;
                    Line("CLEAR episode #{0} over after {1} s", _episodes, (now - episodeStart) / 1000);
                }

                if (now >= nextMinute)
                {
                    nextMinute = now + 60000;
                    WriteRateLine();
                }

                FlushFile();
            }
        }

        private static void WriteRateLine()
        {
            Dictionary<string, SourceStat> m;
            int peak, slow;
            lock (_lock)
            {
                m = _minute;
                _minute = new Dictionary<string, SourceStat>();
                peak = _minutePeakInflight;
                _minutePeakInflight = _inflight.Count;
                slow = _minuteSlow;
                _minuteSlow = 0;
            }

            int total = 0;
            long totalMs = 0;
            foreach (var s in m.Values) { total += s.Count; totalMs += s.TotalMs; }

            int workers = -1, io = -1, maxWorkers = -1, maxIo = -1, procThreads = -1;
            try { System.Threading.ThreadPool.GetAvailableThreads(out workers, out io); System.Threading.ThreadPool.GetMaxThreads(out maxWorkers, out maxIo); } catch { }
            try { procThreads = System.Diagnostics.Process.GetCurrentProcess().Threads.Count; } catch { }

            var sb = new StringBuilder();
            sb.AppendFormat("RATE events={0} handlerMs={1} peakInflight={2} slow={3} threads={4} pool={5}/{6} |",
                total, totalMs, peak, slow, procThreads, maxWorkers - workers, maxWorkers);
            foreach (var kv in m.OrderByDescending(x => x.Value.Count).Take(15))
            {
                sb.AppendFormat(" {0}={1}/{2}ms/max{3}", kv.Key, kv.Value.Count, kv.Value.TotalMs, kv.Value.MaxMs);
            }
            Line(sb.ToString());
        }

        private static void DumpInflight(string tag)
        {
            List<Rec> list;
            long now = NowMs;
            lock (_lock) { list = _inflight.Values.ToList(); }
            foreach (var r in list.OrderBy(x => x.StartMs).Take(20))
            {
                Line("  {0} in flight {1} ms: {2} {3} thread {4}", tag, now - r.StartMs, r.Src, r.What, r.Thread);
            }
            if (list.Count > 20) Line("  {0} ... and {1} more in flight", tag, list.Count - 20);
        }

        private static void DumpHistory(string tag)
        {
            Rec[] copy = new Rec[RingSize];
            int start;
            lock (_lock)
            {
                Array.Copy(_ring, copy, RingSize);
                start = _ringNext;
            }
            long now = NowMs;
            Line("HISTORY ({0}) last {1} handler calls, oldest first; t = seconds before now, ms = duration (RUNNING = not finished):", tag, RingSize);
            for (int i = 0; i < RingSize; i++)
            {
                var r = copy[(start + i) % RingSize];
                if (r == null) continue;
                Line("  t-{0:0.0} {1} {2} {3} thread {4}",
                    (now - r.StartMs) / 1000.0, r.DurMs < 0 ? "RUNNING" : r.DurMs + "ms", r.Src, r.What, r.Thread);
            }
            Line("HISTORY end");
        }

        // ─── output ────────────────────────────────────────────────────────

        public static void Line(string fmt, params object[] args)
        {
            string text;
            try { text = args == null || args.Length == 0 ? fmt : string.Format(fmt, args); }
            catch { text = fmt; }
            _fileQueue.Enqueue(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff ") + text);
        }

        private static void ToErrorLog(string text)
        {
            _errorLogQueue.Enqueue(text);
        }

        private static void ErrorLogLoop()
        {
            while (_running)
            {
                try { System.Threading.Thread.Sleep(500); } catch { }
                string s;
                while (_errorLogQueue.TryDequeue(out s))
                {
                    // May block if the logger is jammed. That's this thread's whole job.
                    try { ErrorLog.Warn(s); } catch { }
                }
            }
        }

        private static void FlushFile()
        {
            if (_fileQueue.IsEmpty) return;
            DateTime now = DateTime.Now;
            try
            {
                string day = now.ToString("yyyyMMdd");
                if (day != _currentDay)
                {
                    if (!Directory.Exists(_dir)) Directory.CreateDirectory(_dir);
                    _currentDay = day;
                    Prune(now);
                }
                using (var fs = new FileStream(string.Format("{0}/diag-{1}.log", _dir, day), FileMode.Append))
                using (var w = new StreamWriter(fs, Encoding.UTF8))
                {
                    string s;
                    int n = 0;
                    while (n < 5000 && _fileQueue.TryDequeue(out s)) { w.Write(s); w.Write("\n"); n++; }
                }
                _lastFileError = null;
            }
            catch (Exception ex)
            {
                if (_lastFileError != ex.Message)
                {
                    _lastFileError = ex.Message;
                    ToErrorLog("[DIAG] can't write diag file: " + ex.Message);
                }
                // Don't let the queue grow without bound if the disk is gone.
                string drop;
                while (_fileQueue.Count > 20000 && _fileQueue.TryDequeue(out drop)) { }
            }
        }

        private static void Prune(DateTime now)
        {
            try
            {
                foreach (string f in Directory.GetFiles(_dir, "diag-*.log"))
                {
                    if (File.GetLastWriteTime(f) < now.AddDays(-RetainDays)) File.Delete(f);
                }
            }
            catch { }
        }

        // ─── console ───────────────────────────────────────────────────────

        public static string Status()
        {
            int count;
            long oldest = 0;
            long now = NowMs;
            lock (_lock)
            {
                count = _inflight.Count;
                foreach (var r in _inflight.Values) { long age = now - r.StartMs; if (age > oldest) oldest = age; }
            }
            return string.Format(
                "DispatchMonitor: {0}\r\n  events={1} slow={2} stuck episodes={3}\r\n  in flight now={4} oldest={5} ms\r\n  CTimer last tick {6} ms ago\r\n  worst handler: {7} ms {8}\r\n  file: {9}/diag-{10:yyyyMMdd}.log{11}",
                _running ? "running" : "STOPPED", _totalEvents, _totalSlow, _episodes, count, oldest,
                now - _lastTimerTickMs, _worstMs, _worstWhat, _dir, DateTime.Now,
                _lastFileError != null ? "\r\n  FILE ERROR: " + _lastFileError : "");
        }

        /// <summary>For the console: write the in-flight list and the history ring to the file now.</summary>
        public static void DumpNow()
        {
            Line("DUMP requested from console");
            DumpInflight("DUMP");
            DumpHistory("DUMP");
        }
    }
}
