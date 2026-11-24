using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ACSWatchdog
{
    /// <summary>
    /// Socket evidence from the processor's `netstat` (2026-11-24). It only reads and logs; it
    /// never acts. It runs on its own thread, so a slow netstat can never delay the watchdog's
    /// restart/reboot decisions. Lines go to the same watchdog-yyyyMMdd.log.
    ///
    /// Why: at 30 BPT on 11-21, two short slot-1 stalls (2-3 s) ended in the same second that
    /// Crestron closed a sleeping TST-1080's socket ("Socket not writeable ... Closing socket"),
    /// and the lock-ups began with a TST-1080 session that was never closed. What we couldn't see
    /// is whether that panel's socket had data stuck in it. netstat's Send-Q shows exactly that.
    ///
    ///   QUEUES     every QueueEvery: ESTABLISHED connections with bytes waiting. Send-Q = sent by
    ///              the processor, not yet acknowledged by the device (a sleeping panel keeps it
    ///              full). Recv-Q = arrived, not yet read by the processor. Nothing is written
    ///              when every queue is empty.
    ///   ECHO LATE  App01 hasn't answered the watchdog's probe for EchoLateAfter: a stall is in
    ///              progress. The queues are written straight away and every LateEvery while it
    ///              lasts, at most LateMaxSnapshots per episode. ECHO BACK when it ends.
    ///   SOCKETS    every SummaryEvery: socket counts by state, CLOSE_WAIT by remote port, and
    ///              how many devices are connected to the processor (local port 41794). Slot 3's
    ///              Tyba thermostat module leaks CLOSE_WAIT sockets to port 55555 (about 2,000 an
    ///              hour on 11-23), and all three lock-ups came 17-20 days after a processor
    ///              reboot. This line shows whether the leak keeps growing and where it stands
    ///              when the next one happens.
    ///
    ///   PROCS      every ProcEvery: memory (RSS, MB) and threads of each program slot and of
    ///              Crestron's router processes, from `taskstat`. Over the 11-02 boot, RAM in use
    ///              rose from ~43% to ~83%; restarting slot 1 gave back only App01's share
    ///              (11-19: 77.5% -> 64.4%) and only a reboot cleared the rest. This line shows
    ///              which process is growing.
    ///
    /// netstat lists every socket, leaked ones included, so its output grows with the leak. If a
    /// run is too big or too slow it backs off (BackoffEvery) and says so once.
    /// </summary>
    public class NetWatch
    {
        private static readonly TimeSpan QueueEvery = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan SummaryEvery = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan FirstSummaryAfter = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan EchoLateAfter = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan LateEvery = TimeSpan.FromSeconds(10);
        private const int LateMaxSnapshots = 30;
        private static readonly TimeSpan BackoffEvery = TimeSpan.FromMinutes(10);
        private const int MaxOutputChars = 2 * 1024 * 1024;   // ~20,000 sockets
        private static readonly TimeSpan SlowRun = TimeSpan.FromSeconds(20);
        private const int MaxRowsQueues = 12;
        private const int MaxRowsLate = 30;
        private static readonly TimeSpan ProcEvery = TimeSpan.FromMinutes(60);
        private static readonly TimeSpan FirstProcAfter = TimeSpan.FromMinutes(2);

        private readonly Watchdog _wd;
        private System.Threading.Thread _thread;
        private volatile bool _running;
        private bool _backedOff;
        private bool _noSourceLogged;
        private string _sourceLogged = "";

        public NetWatch(Watchdog wd) { _wd = wd; }

        public void Start()
        {
            if (_running) return;
            _running = true;
            _thread = new System.Threading.Thread(Loop) { IsBackground = true, Name = "ACSWatchdogNet" };
            _thread.Start();
        }

        public void Stop() { _running = false; }

        private class Row
        {
            public int RecvQ, SendQ;
            public string Local, Remote, State;
            public string LocalPort { get { return PortOf(Local); } }
            public string RemotePort { get { return PortOf(Remote); } }
        }

        private void Loop()
        {
            DateTime started = DateTime.Now;
            DateTime nextQueues = started.Add(QueueEvery);
            DateTime nextSummary = started.Add(FirstSummaryAfter);
            DateTime nextProcs = started.Add(FirstProcAfter);
            DateTime lateSince = DateTime.MinValue, nextLate = DateTime.MinValue;
            int lateSnapshots = 0;

            _wd.Log("NET start: QUEUES every {0:0} s (only when a queue is non-empty), SOCKETS every {1:0} min, ECHO LATE after {2:0} s",
                QueueEvery.TotalSeconds, SummaryEvery.TotalMinutes, EchoLateAfter.TotalSeconds);

            while (_running)
            {
                try { System.Threading.Thread.Sleep(1000); } catch { }
                DateTime now = DateTime.Now;
                try
                {
                    DateTime probeSent, realEcho;
                    bool linkOnline;
                    _wd.GetProbeTimes(out probeSent, out realEcho, out linkOnline);
                    bool late = linkOnline && probeSent != DateTime.MinValue && probeSent > realEcho
                                && now - probeSent >= EchoLateAfter;

                    if (late)
                    {
                        if (lateSince == DateTime.MinValue)
                        {
                            lateSince = probeSent;
                            lateSnapshots = 0;
                            nextLate = now;
                        }
                        if (now >= nextLate && lateSnapshots < LateMaxSnapshots)
                        {
                            lateSnapshots++;
                            nextLate = now.Add(LateEvery);
                            Sample(string.Format("ECHO LATE {0:0} s (probe sent {1:HH:mm:ss}) #{2}", (now - lateSince).TotalSeconds, lateSince, lateSnapshots),
                                MaxRowsLate, lateSnapshots == 1, true);
                            if (lateSnapshots == LateMaxSnapshots)
                                _wd.Log("NET ECHO LATE: {0} snapshots taken, no more for this episode", LateMaxSnapshots);
                        }
                        continue;   // during an episode the snapshots replace the routine samples
                    }
                    if (lateSince != DateTime.MinValue)
                    {
                        _wd.Log("NET ECHO BACK after {0:0.0} s ({1} snapshots)", (now - lateSince).TotalSeconds, lateSnapshots);
                        lateSince = DateTime.MinValue;
                    }

                    if (now >= nextProcs)
                    {
                        nextProcs = now.Add(ProcEvery);
                        LogProcs();
                    }

                    if (now >= nextSummary)
                    {
                        nextSummary = now.Add(_backedOff ? BackoffEvery : SummaryEvery);
                        nextQueues = now.Add(_backedOff ? BackoffEvery : QueueEvery);
                        Sample("SOCKETS", MaxRowsQueues, true, false);
                    }
                    else if (now >= nextQueues)
                    {
                        nextQueues = now.Add(_backedOff ? BackoffEvery : QueueEvery);
                        Sample("QUEUES", MaxRowsQueues, false, false);
                    }
                }
                catch (Exception ex)
                {
                    _wd.Log("NET error: {0}", ex.Message);
                }
            }
        }

        /// <summary>Run netstat once and log what matters. summary = also write the SOCKETS counts;
        /// always = write the queue line even when every queue is empty.</summary>
        private void Sample(string tag, int maxRows, bool summary, bool always)
        {
            // Source: the kernel's own socket table first. `netstat` from a program came back
            // nearly empty on 11-24 (tcp=0, 0 KB) although it works from the SSH console.
            DateTime t0 = DateTime.Now;
            int size;
            string procWhy;
            string src = "/proc/net/tcp";
            List<Row> rows = ReadProcNet(out size, out procWhy);
            if (rows.Count == 0)
            {
                string resp;
                bool ok = Watchdog.RunCommand("netstat", out resp);
                src = "netstat";
                size = resp == null ? 0 : resp.Length;
                rows = ok && !string.IsNullOrEmpty(resp) ? Parse(resp) : new List<Row>();
                if (rows.Count == 0)
                {
                    if (!_noSourceLogged)
                    {
                        _noSourceLogged = true;
                        _wd.Log("NET {0}: no socket list available. /proc/net/tcp: {1} | netstat replied: \"{2}\"",
                            tag, procWhy.Length > 0 ? procWhy : "no rows", Watchdog.Short(resp, 200));
                    }
                    return;
                }
            }
            if (src != _sourceLogged) { _sourceLogged = src; _wd.Log("NET reading sockets from {0}", src); }
            TimeSpan took = DateTime.Now - t0;
            if (!_backedOff && (size > MaxOutputChars || took > SlowRun))
            {
                _backedOff = true;
                _wd.Log("NET socket list is big or slow ({0:0.0} MB, {1:0.0} s): routine samples backed off to every {2:0} min. ECHO LATE snapshots still run.",
                    size / 1048576.0, took.TotalSeconds, BackoffEvery.TotalMinutes);
            }
            var est = rows.Where(r => r.State == "ESTABLISHED").ToList();
            var queued = est.Where(r => (r.SendQ > 0 || r.RecvQ > 0) && r.LocalPort != "22").OrderByDescending(r => r.SendQ + r.RecvQ).ToList();

            if (summary)
            {
                var byState = rows.GroupBy(r => r.State).OrderByDescending(g => g.Count()).Select(g => g.Key + "=" + g.Count());
                var cw = rows.Where(r => r.State == "CLOSE_WAIT").ToList();
                var cwPorts = cw.GroupBy(r => r.RemotePort).OrderByDescending(g => g.Count()).Take(3).Select(g => ":" + g.Key + " " + g.Count());
                int devices = est.Count(r => r.LocalPort == "41794");
                _wd.Log("NET SOCKETS tcp={0} | {1} | CLOSE_WAIT by remote port: {2} | devices connected on 41794: {3} | {4} {5:0.0} s, {6} KB",
                    rows.Count, string.Join(" ", byState.ToArray()), cw.Count == 0 ? "none" : string.Join(", ", cwPorts.ToArray()),
                    devices, src, took.TotalSeconds, size / 1024);
            }

            if (queued.Count == 0 && !always) return;
            var sb = new StringBuilder();
            sb.AppendFormat("NET {0}: {1} of {2} established with bytes waiting", tag, queued.Count, est.Count);
            foreach (var r in queued.Take(maxRows))
            {
                sb.AppendFormat(" | {0} (local :{1}) send={2}{3}", Bare(r.Remote), r.LocalPort, r.SendQ, r.RecvQ > 0 ? " recv=" + r.RecvQ : "");
            }
            if (queued.Count > maxRows) sb.AppendFormat(" | ... {0} more", queued.Count - maxRows);
            _wd.Log(sb.ToString());
        }

        /// <summary>
        /// One PROCS line from `taskstat`. Its columns: pid ppid st user% sys% core pri nice thd rss
        /// vsz pss name command. rss is KB, or MB with an "m" suffix ("173m"), or GB with "g".
        /// Only program slots and Crestron's router processes are listed, largest first.
        /// </summary>
        private void LogProcs()
        {
            string resp;
            if (!Watchdog.RunCommand("taskstat", out resp) || string.IsNullOrEmpty(resp))
            {
                _wd.Log("NET PROCS: taskstat failed: {0}", Watchdog.Short(resp, 120));
                return;
            }
            var procs = new List<KeyValuePair<string, double>>();
            var threads = new Dictionary<string, string>();
            foreach (string raw in resp.Split('\n'))
            {
                string[] f = raw.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (f.Length < 14) continue;
                int pid;
                if (!int.TryParse(f[0], out pid)) continue;
                string cmd = string.Join(" ", f, 13, f.Length - 13);
                string label = ProcLabel(cmd);
                if (label == null) continue;
                double mb = RssMb(f[9]);
                if (mb < 0) continue;
                procs.Add(new KeyValuePair<string, double>(label, mb));
                threads[label] = f[8];
            }
            if (procs.Count == 0)
            {
                _wd.Log("NET PROCS: no program or router processes found in taskstat ({0} chars)", resp.Length);
                return;
            }
            var sb = new StringBuilder("NET PROCS rss MB (threads):");
            foreach (var p in procs.OrderByDescending(x => x.Value))
                sb.AppendFormat(" {0}={1:0}({2})", p.Key, p.Value, threads[p.Key]);
            _wd.Log(sb.ToString());
        }

        private static string ProcLabel(string cmd)
        {
            // SimplSharpPro[App01] -> App01 | SimplPlus[App03] -> S+App03 | LogicEngine_2 -> Logic2
            if (cmd.StartsWith("SimplSharpPro[", StringComparison.Ordinal)) return cmd.Substring(14).TrimEnd(']');
            if (cmd.StartsWith("SimplPlus[", StringComparison.Ordinal)) return "S+" + cmd.Substring(10).TrimEnd(']');
            if (cmd.StartsWith("LogicEngine_", StringComparison.Ordinal)) return "Logic" + cmd.Substring(12);
            if (cmd == "CIPCommandProcessor") return "CIP";
            if (cmd == "TLDM") return "TLDM";
            return null;
        }

        private static double RssMb(string s)
        {
            if (string.IsNullOrEmpty(s)) return -1;
            double mult = 1.0 / 1024;   // plain number = KB
            char last = char.ToLowerInvariant(s[s.Length - 1]);
            if (last == 'm') { mult = 1; s = s.Substring(0, s.Length - 1); }
            else if (last == 'g') { mult = 1024; s = s.Substring(0, s.Length - 1); }
            double v;
            return double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v) ? v * mult : -1;
        }

        /// <summary>
        /// The kernel's socket tables, /proc/net/tcp and /proc/net/tcp6 (System.IO: these are real
        /// Linux paths, not Crestron's mapped /user). Columns: sl local rem st tx_queue:rx_queue ...
        /// Addresses are hex, IPv4 in little-endian; tx_queue = Send-Q, rx_queue = Recv-Q.
        /// </summary>
        private static List<Row> ReadProcNet(out int size, out string why)
        {
            var list = new List<Row>();
            size = 0;
            why = "";
            foreach (string path in new[] { "/proc/net/tcp", "/proc/net/tcp6" })
            {
                string[] lines;
                try { lines = System.IO.File.ReadAllLines(path); }
                catch (Exception ex) { why += path + ": " + ex.Message + "; "; continue; }
                for (int i = 1; i < lines.Length; i++)
                {
                    size += lines[i].Length + 1;
                    string[] f = lines[i].Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (f.Length < 5) continue;
                    string[] q = f[4].Split(':');
                    int tx, rx;
                    if (q.Length != 2
                        || !int.TryParse(q[0], System.Globalization.NumberStyles.HexNumber, null, out tx)
                        || !int.TryParse(q[1], System.Globalization.NumberStyles.HexNumber, null, out rx)) continue;
                    try { list.Add(new Row { Local = HexAddr(f[1]), Remote = HexAddr(f[2]), State = StateName(f[3]), SendQ = tx, RecvQ = rx }); }
                    catch { }
                }
            }
            return list;
        }

        private static string HexAddr(string s)
        {
            int c = s.IndexOf(':');
            if (c < 0) return s;
            string a = s.Substring(0, c);
            int port = Convert.ToInt32(s.Substring(c + 1), 16);
            string ip;
            if (a.Length == 8) ip = V4(a);
            else if (a.Length == 32 && a.StartsWith("0000000000000000FFFF0000", StringComparison.OrdinalIgnoreCase)) ip = V4(a.Substring(24));
            else if (a.Length == 32 && a.Trim('0').Length == 0) ip = "::";
            else ip = "v6:" + a;
            return ip + ":" + port;
        }

        private static string V4(string hexLittleEndian)
        {
            uint v = Convert.ToUInt32(hexLittleEndian, 16);
            return string.Format("{0}.{1}.{2}.{3}", v & 0xFF, (v >> 8) & 0xFF, (v >> 16) & 0xFF, (v >> 24) & 0xFF);
        }

        private static string StateName(string hex)
        {
            switch (hex.ToUpperInvariant())
            {
                case "01": return "ESTABLISHED";
                case "02": return "SYN_SENT";
                case "03": return "SYN_RECV";
                case "04": return "FIN_WAIT1";
                case "05": return "FIN_WAIT2";
                case "06": return "TIME_WAIT";
                case "07": return "CLOSE";
                case "08": return "CLOSE_WAIT";
                case "09": return "LAST_ACK";
                case "0A": return "LISTEN";
                case "0B": return "CLOSING";
                default: return "STATE_" + hex;
            }
        }

        /// <summary>"tcp  Recv-Q Send-Q Local Foreign State" rows; anything else is skipped.</summary>
        private static List<Row> Parse(string resp)
        {
            var list = new List<Row>();
            foreach (string raw in resp.Split('\n'))
            {
                string line = raw.Trim();
                if (!line.StartsWith("tcp", StringComparison.Ordinal)) continue;
                string[] f = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (f.Length < 6) continue;
                int rq, sq;
                if (!int.TryParse(f[1], out rq) || !int.TryParse(f[2], out sq)) continue;
                list.Add(new Row { RecvQ = rq, SendQ = sq, Local = f[3], Remote = f[4], State = f[5] });
            }
            return list;
        }

        private static string PortOf(string addr)
        {
            if (string.IsNullOrEmpty(addr)) return "";
            int i = addr.LastIndexOf(':');
            return i >= 0 ? addr.Substring(i + 1) : "";
        }

        private static string Bare(string addr)
        {
            return addr != null && addr.StartsWith("::ffff:", StringComparison.Ordinal) ? addr.Substring(7) : addr;
        }
    }
}
