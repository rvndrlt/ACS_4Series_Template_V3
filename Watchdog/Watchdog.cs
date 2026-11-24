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
    /// Recovers slot 1 (the ACS template) when it jams the way it did at 30 BPT on 2026-11-19
    /// and 2026-11-21: App01 and TLDM's IPC queues full in both directions, every panel and NVX
    /// dropped, until someone steps in. Read README.md before changing a number here.
    ///
    /// Step 1, `progreset -p:1`, only when ALL of these hold at once:
    ///   1. The heartbeat EISC to App01 is ONLINE. Offline means App01 isn't running: it was
    ///      stopped on purpose, or it's loading. That is never this program's business.
    ///   2. Both App01's start and this program's start are more than Grace ago.
    ///   3. App01 has not echoed a probe for Silence. The echo goes TLDM -> App01 callback thread
    ///      -> join write -> TLDM, the exact path that jams.
    ///   4. App01's own CTimer counter has not moved for Silence either.
    ///   5. The processor's `err` log shows at least ErrMinHits queue-full (0xb) errors naming
    ///      App01 or App1Queue in the last ErrWindow. If `err` can't be read, it does NOT act.
    ///   6. The kill switch file is absent and the latch is not set.
    ///   7. The caps allow it: no restart in the last MinGap, and fewer than MaxPer24h in the
    ///      last 24 h. Reaching the cap sets the latch.
    ///
    /// Step 2, `reboot` of the whole processor, only when the restart has FAILED:
    ///   - Fast: `err` shows RestartFailedHits "Unable to get registration response" lines from
    ///     App01, or TLDM's "App Specific Rx Thread has not exited", timestamped after the restart.
    ///     On 11-21 the restart failed because TLDM's own thread for slot 1 stayed stuck; both lines
    ///     appeared 5-6 min after the restart. Neither appeared in any normal start (10-29, 11-02,
    ///     11-18, 11-19 after a restart that worked, 11-20, 11-21 after the reboot).
    ///   - Fallback: App01 still isn't echoing RestartTimeout after the restart AND `err` shows
    ///     some evidence of the jam since the restart. No evidence = no reboot; it waits for a person.
    ///   - The kill switch, the latch, and at most MaxReboots24h reboots in 24 h all apply. A reboot
    ///     that doesn't bring App01 back, or a second one needed inside 24 h, sets the latch.
    ///
    /// Every restart and reboot is recorded in \user\watchdog\restarts.txt BEFORE the command is
    /// sent, so it counts against the caps even if what follows hangs or reboots this program.
    /// Reboot lines end in " reboot". `wdog clear` (App01 console) deletes the file and the latch.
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
        private const int MaxPer24h = 2;                   // progresets
        private const int MaxReboots24h = 1;
        private static readonly TimeSpan ErrWindow = TimeSpan.FromMinutes(10);
        private const int ErrMinHits = 3;
        private const int RestartFailedHits = 3;           // registration failures after the restart
        private static readonly TimeSpan RestartCheckEvery = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan RestartTimeout = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan RebootNoEffect = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan RebootVerifyWindow = TimeSpan.FromMinutes(20);  // from the reboot, boot included
        private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan SuspectLogEvery = TimeSpan.FromMinutes(5);

        private const string RegFailText = "Unable to get registration response";
        private const string RxStuckText = "App Specific Rx Thread has not exited";
        private const string RebootTag = "reboot";
        private const string ScheduledTag = "scheduled";

        // Scheduled reboot (2026-11-24, see README). Only while \user\watchdog\SCHEDULED_REBOOT
        // exists; the number in it is the minimum uptime in days. Every lock-up at 30 BPT came
        // 17-20 days after a reboot. 5 = every Monday; 8 = every other Monday, never more than 14 days up.
        private const DayOfWeek ScheduledDay = DayOfWeek.Monday;
        private static readonly TimeSpan ScheduledAt = new TimeSpan(4, 45, 0);   // after the last late-night use seen (03:51), before the first morning use (06:12)
        private static readonly TimeSpan ScheduledWindow = TimeSpan.FromMinutes(30);
        private const int DefaultMinUptimeDays = 5;
        private const int MinUptimeDaysFloor = 2, MinUptimeDaysCeiling = 30;

        // ── state ─────────────────────────────────────────────────────────────
        private readonly ThreeSeriesTcpIpEthernetIntersystemCommunications _eisc;
        private readonly object _lock = new object();
        private readonly DateTime _startedAt = DateTime.Now;
        private DateTime _linkOnlineSince = DateTime.MinValue;
        private ushort _probe;
        private ushort _prevProbe;
        private DateTime _lastProbeSent = DateTime.MinValue;
        private DateTime _lastEchoOk = DateTime.MinValue;        // reset when the link comes online, for the Silence clock
        private DateTime _lastRealEcho = DateTime.MinValue;      // only a real echo; used to judge recovery
        private ushort _lastAlive;
        private DateTime _lastAliveChange = DateTime.MinValue;
        private string _appStatus = "";
        private DateTime _appStatusAt = DateTime.MinValue;

        private DateTime _restartIssuedAt = DateTime.MinValue;   // MinValue = no restart pending
        private bool _sawOfflineSinceRestart;
        private DateTime _lastRestartCheck = DateTime.MinValue;
        private string _lastRestartCheckDetail = "";
        private DateTime _rebootIssuedAt = DateTime.MinValue;    // set in this run; we should die soon after
        private DateTime _verifyRebootOf = DateTime.MinValue;    // a watchdog reboot found at start, being verified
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
            Log("START ACSWatchdog: slot {0}, EISC 0x{1:X2}. Restart: link online + no echo AND no alive for {2} min + err shows 0xb; grace {3} min; caps 1 per {4} min, {5} per 24 h. Reboot: only if the restart failed; max {6} per 24 h. Over a cap = latch.",
                TargetSlot, EiscIpid, Silence.TotalMinutes, Grace.TotalMinutes, MinGap.TotalMinutes, MaxPer24h, MaxReboots24h);

            int minDays;
            Log(ScheduledMinUptimeDays(out minDays)
                ? string.Format("SCHEDULED REBOOT is ON: {0}s {1:hh\\:mm}-{2:hh\\:mm} when the processor has been up at least {3} days", ScheduledDay, ScheduledAt, ScheduledAt + ScheduledWindow, minDays)
                : "SCHEDULED REBOOT is off (no SCHEDULED_REBOOT file)");

            // Did this program just come back from a reboot it caused (recovery or scheduled)?
            // Then confirm App01 recovers.
            var lastReboot = LoadHistory().Where(h => h.IsReboot || h.IsScheduled).Select(h => h.At).DefaultIfEmpty(DateTime.MinValue).Max();
            if (lastReboot != DateTime.MinValue && _startedAt - lastReboot >= TimeSpan.Zero && _startedAt - lastReboot < RebootVerifyWindow)
            {
                _verifyRebootOf = lastReboot;
                Log("START after the watchdog's reboot at {0:HH:mm:ss}: checking that App01 comes back", lastReboot);
            }

            _loop = new System.Threading.Thread(Loop) { IsBackground = true, Name = "ACSWatchdog" };
            _loop.Start();

            // Evidence only; never acts. Its own thread, so a slow netstat can't delay decisions.
            _net = new NetWatch(this);
            _net.Start();
        }

        public void Stop()
        {
            _running = false;
            if (_net != null) _net.Stop();
        }

        private NetWatch _net;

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
                    if (v != 0 && (v == _probe || v == _prevProbe)) _lastEchoOk = _lastRealEcho = DateTime.Now;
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
                        string[] lines; string fail;
                        if (ReadErrLines(out lines, out fail))
                        {
                            _errSelfTest = string.Format("err readable ({0} queue-full errors for App{1:00} in the last {2} min, {3} lines read)",
                                CountQueueFull(lines, now, now - ErrWindow), TargetSlot, ErrWindow.TotalMinutes, lines.Length);
                        }
                        else
                        {
                            _errSelfTest = "err NOT readable: " + fail + " - restarts will never be confirmed";
                        }
                        Log("SELFTEST {0}", _errSelfTest);
                    }

                    SendProbeIfDue(now);
                    Evaluate(now);
                    CheckScheduledReboot(now);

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
            DateTime linkSince, echoOk, realEcho, aliveChange, restartAt;
            bool sawOffline;
            lock (_lock)
            {
                linkSince = _linkOnlineSince;
                echoOk = _lastEchoOk;
                realEcho = _lastRealEcho;
                aliveChange = _lastAliveChange;
                restartAt = _restartIssuedAt;
                sawOffline = _sawOfflineSinceRestart;
            }
            bool online = _eisc.IsOnline;

            // We sent a reboot. If we are still here long after, it didn't happen.
            if (_rebootIssuedAt != DateTime.MinValue)
            {
                if (now - _rebootIssuedAt > RebootNoEffect)
                {
                    Latch(now, string.Format("the reboot sent at {0:HH:mm:ss} did not reboot the processor", _rebootIssuedAt));
                    Log("REBOOT DID NOT HAPPEN: still running {0:0} s after sending it. Latched - needs a person.", (now - _rebootIssuedAt).TotalSeconds);
                    ErrorLog.Error("[WDOG] the processor did not reboot when asked - App01 is probably still jammed - manual attention needed");
                    _rebootIssuedAt = DateTime.MinValue;
                    _state = "reboot command had no effect - LATCHED, needs a person";
                }
                else
                {
                    _state = string.Format("reboot sent {0:0} s ago, waiting for the processor to go down", (now - _rebootIssuedAt).TotalSeconds);
                }
                return;
            }

            // Back from our own reboot: confirm App01 recovered. Never act during this window.
            if (_verifyRebootOf != DateTime.MinValue)
            {
                bool back = online && realEcho > _startedAt && now - realEcho < TimeSpan.FromMinutes(1);
                if (back)
                {
                    Log("RECOVERED after the reboot: App01 is echoing again, {0:0} min after the reboot", (now - _verifyRebootOf).TotalMinutes);
                    ErrorLog.Notice("[WDOG] App01 recovered after the watchdog's processor reboot");
                    _verifyRebootOf = DateTime.MinValue;
                    _state = "healthy (recovered after reboot)";
                }
                else if (now - _verifyRebootOf > RebootVerifyWindow)
                {
                    Latch(now, "App01 did not recover after the watchdog's reboot");
                    Log("NOT RECOVERED {0:0} min after the reboot (link {1}). Latched - needs a person.",
                        (now - _verifyRebootOf).TotalMinutes, online ? "online" : "offline");
                    ErrorLog.Error("[WDOG] App01 did NOT recover after the watchdog's processor reboot - manual attention needed");
                    _verifyRebootOf = DateTime.MinValue;
                    _state = "reboot did not recover App01 - LATCHED, needs a person";
                }
                else
                {
                    _state = string.Format("checking App01 after the reboot ({0:0} min since the reboot)", (now - _verifyRebootOf).TotalMinutes);
                }
                return;
            }

            // A restart is pending: watch for recovery or for proof it failed.
            if (restartAt != DateTime.MinValue)
            {
                EvaluatePendingRestart(now, restartAt, online, sawOffline, realEcho);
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
            string[] lines; string fail;
            int hits = 0;
            string errDetail;
            if (ReadErrLines(out lines, out fail))
            {
                hits = CountQueueFull(lines, now, now - ErrWindow);
                errDetail = string.Format("{0} queue-full errors for App{1:00} in the last {2} min, {3} lines read", hits, TargetSlot, ErrWindow.TotalMinutes, lines.Length);
            }
            else
            {
                errDetail = "could not read err (" + fail + ")";
            }
            if (lines == null || hits < ErrMinHits)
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

            List<DateTime> restarts = LoadHistory().Where(h => h.IsRestart).Select(h => h.At).ToList();
            DateTime last = restarts.Count > 0 ? restarts.Max() : DateTime.MinValue;
            int in24h = restarts.Count(t => now - t < TimeSpan.FromHours(24));
            if (last != DateTime.MinValue && now - last < MinGap)
            {
                _state = string.Format("WOULD RESTART but the last one was {0:0} min ago (min gap {1} min)", (now - last).TotalMinutes, MinGap.TotalMinutes);
                if (logNow) { _lastSuspectLog = now; Log("JAMMED - inside the {0} min gap since the last restart, not acting", MinGap.TotalMinutes); }
                return;
            }
            if (in24h >= MaxPer24h)
            {
                Latch(now, string.Format("{0} restarts in 24 h and App01 jammed again", in24h));
                _state = "LATCHED just now (caps reached)";
                Log("LATCH {0} restarts in the last 24 h and App01 is jammed again. Not acting; latched until 'wdog clear'.", in24h);
                ErrorLog.Error("[WDOG] latched: App01 jammed again after {0} restarts in 24 h - needs a person", in24h);
                return;
            }

            Restart(now, echoAge, aliveAge, errDetail, in24h);
        }

        private void EvaluatePendingRestart(DateTime now, DateTime restartAt, bool online, bool sawOffline, DateTime realEcho)
        {
            bool recovered = online && sawOffline && now - realEcho < TimeSpan.FromMinutes(1) && realEcho > restartAt;
            if (recovered)
            {
                Log("RECOVERED App01 is echoing again {0:0} s after the restart", (now - restartAt).TotalSeconds);
                ErrorLog.Notice("[WDOG] App01 recovered {0:0} s after the watchdog restart", (now - restartAt).TotalSeconds);
                ClearPendingRestart();
                _state = "healthy (recovered after restart)";
                return;
            }

            bool timedOut = now - restartAt > RestartTimeout;
            if (now - _lastRestartCheck < RestartCheckEvery && !timedOut)
            {
                _state = string.Format("restart issued {0:0} s ago, waiting for App01 ({1})", (now - restartAt).TotalSeconds, _lastRestartCheckDetail);
                return;
            }
            _lastRestartCheck = now;

            string[] lines; string fail;
            int regFails = 0, jamHits = 0;
            bool rxStuck = false, errRead = ReadErrLines(out lines, out fail);
            if (errRead)
            {
                ScanRestartFailure(lines, restartAt, out regFails, out rxStuck);
                jamHits = CountQueueFull(lines, now, restartAt);
            }
            string detail = errRead
                ? string.Format("since the restart: {0} registration failures, Rx thread stuck: {1}, {2} queue-full errors", regFails, rxStuck ? "yes" : "no", jamHits)
                : "could not read err (" + fail + ")";
            _lastRestartCheckDetail = detail;

            if (regFails >= RestartFailedHits || rxStuck)
            {
                Log("RESTART FAILED {0:0} s after the restart: {1}", (now - restartAt).TotalSeconds, detail);
                TryReboot(now, restartAt, "the restart failed (" + detail + ")");
                return;
            }

            if (timedOut)
            {
                if (regFails >= 1 || jamHits >= ErrMinHits)
                {
                    Log("NOT RECOVERED {0:0} min after the restart (link {1}, saw offline: {2}); {3}",
                        (now - restartAt).TotalMinutes, online ? "online" : "offline", sawOffline, detail);
                    TryReboot(now, restartAt, "no recovery " + RestartTimeout.TotalMinutes + " min after the restart (" + detail + ")");
                }
                else
                {
                    // No sign of the jam: something else is going on (a person stopped it, a load...).
                    Log("NOT RECOVERED {0:0} min after the restart (link {1}, saw offline: {2}) but err shows no sign of the jam ({3}). NOT rebooting - needs a person.",
                        (now - restartAt).TotalMinutes, online ? "online" : "offline", sawOffline, detail);
                    ErrorLog.Error("[WDOG] App01 did NOT recover {0:0} min after the watchdog restart, no sign of the jam - not rebooting - manual attention needed", (now - restartAt).TotalMinutes);
                    ClearPendingRestart();
                    _state = "restart did not recover App01, no sign of the jam - waiting for a person";
                }
                return;
            }

            _state = string.Format("restart issued {0:0} s ago, waiting for App01 ({1})", (now - restartAt).TotalSeconds, detail);
        }

        private void ClearPendingRestart()
        {
            lock (_lock) { _restartIssuedAt = DateTime.MinValue; _sawOfflineSinceRestart = false; }
            _lastRestartCheck = DateTime.MinValue;
            _lastRestartCheckDetail = "";
        }

        private void Restart(DateTime now, TimeSpan echoAge, TimeSpan aliveAge, string errDetail, int in24h)
        {
            // Record FIRST, so this restart counts against the caps even if what follows hangs.
            AppendHistory(now, null);
            string status; DateTime statusAt;
            lock (_lock) { status = _appStatus; statusAt = _appStatusAt; _restartIssuedAt = now; _sawOfflineSinceRestart = false; }
            _lastRestartCheck = DateTime.MinValue;
            _lastRestartCheckDetail = "";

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

        private void TryReboot(DateTime now, DateTime restartAt, string reason)
        {
            // Whatever happens next, this restart is resolved.
            ClearPendingRestart();

            if (File.Exists(WatchdogFiles.Disabled))
            {
                Log("WOULD REBOOT ({0}) but the kill switch is OFF. Not acting - needs a person.", reason);
                ErrorLog.Error("[WDOG] App01's restart failed and a reboot is needed, but the watchdog is switched off - manual attention needed");
                _state = "restart failed; would reboot but the kill switch is OFF - needs a person";
                return;
            }
            if (File.Exists(WatchdogFiles.Latched))
            {
                Log("WOULD REBOOT ({0}) but LATCHED. Not acting - needs a person.", reason);
                ErrorLog.Error("[WDOG] App01's restart failed and a reboot is needed, but the watchdog is latched - manual attention needed");
                _state = "restart failed; would reboot but LATCHED - needs a person";
                return;
            }
            int reboots24h = LoadHistory().Count(h => h.IsReboot && now - h.At < TimeSpan.FromHours(24));
            if (reboots24h >= MaxReboots24h)
            {
                Latch(now, string.Format("restart failed and {0} reboot(s) already in 24 h", reboots24h));
                Log("LATCH restart failed ({0}) and there has already been {1} reboot in the last 24 h. Not rebooting; latched until 'wdog clear'.", reason, reboots24h);
                ErrorLog.Error("[WDOG] latched: App01's restart failed and the reboot cap is used - needs a person");
                _state = "restart failed; reboot cap reached - LATCHED, needs a person";
                return;
            }

            // Record FIRST: after the reboot this program starts fresh and only the file remembers.
            try { AppendHistory(now, RebootTag); }
            catch
            {
                Latch(now, "could not record the reboot, so the caps can't be trusted");
                _state = "could not record the reboot - LATCHED instead of rebooting";
                return;
            }

            Log("REBOOT processor: {0}. App01 restart at {1:HH:mm:ss} did not recover it. Reboot {2} of max {3} in 24 h.",
                reason, restartAt, reboots24h + 1, MaxReboots24h);
            ErrorLog.Error("[WDOG] rebooting the processor: App01's restart at {0:HH:mm:ss} failed", restartAt);
            _rebootIssuedAt = now;
            _state = "reboot issued";

            string resp;
            bool ok = RunCommand("reboot", out resp);
            // Usually never reached: the processor goes down first.
            Log("REBOOT sent 'reboot': {0} {1}", ok ? "returned" : "FAILED/TIMED OUT", Short(resp, 300));
        }

        // ── scheduled reboot ──────────────────────────────────────────────────
        // Separate from jam recovery: it doesn't need App01 to be jammed, it isn't counted
        // against the jam caps, and it ignores the latch (a latch means recovery gave up; a
        // reboot once a week or two can't loop). The kill switch still stops it.

        private DateTime _schedWindowDone = DateTime.MinValue;    // date whose window is handled
        private DateTime _lastSchedCheck = DateTime.MinValue;
        private bool _schedUptimeFailLogged;

        /// <summary>True when \user\watchdog\SCHEDULED_REBOOT exists. minDays = the first number in
        /// it (DefaultMinUptimeDays if there is none), kept within the floor and ceiling.</summary>
        private static bool ScheduledMinUptimeDays(out int minDays)
        {
            minDays = DefaultMinUptimeDays;
            try
            {
                if (!File.Exists(WatchdogFiles.Scheduled)) return false;
                var m = Regex.Match(WatchdogFiles.ReadText(WatchdogFiles.Scheduled), @"\d+");
                int d;
                if (m.Success && int.TryParse(m.Value, out d))
                    minDays = Math.Max(MinUptimeDaysFloor, Math.Min(MinUptimeDaysCeiling, d));
                return true;
            }
            catch { return false; }
        }

        private void CheckScheduledReboot(DateTime now)
        {
            if (now.DayOfWeek != ScheduledDay) return;
            TimeSpan tod = now.TimeOfDay;
            if (tod < ScheduledAt || tod >= ScheduledAt + ScheduledWindow) return;
            if (_schedWindowDone == now.Date || now - _lastSchedCheck < TimeSpan.FromMinutes(1)) return;
            _lastSchedCheck = now;

            int minDays;
            if (!ScheduledMinUptimeDays(out minDays)) { _schedWindowDone = now.Date; _schedUptimeFailLogged = false; return; }

            if (File.Exists(WatchdogFiles.Disabled))
            {
                _schedWindowDone = now.Date;
                Log("SCHEDULED REBOOT skipped: the kill switch is OFF");
                return;
            }
            DateTime restartAt;
            lock (_lock) { restartAt = _restartIssuedAt; }
            if (_rebootIssuedAt != DateTime.MinValue || _verifyRebootOf != DateTime.MinValue || restartAt != DateTime.MinValue)
            {
                _schedWindowDone = now.Date;
                Log("SCHEDULED REBOOT skipped: a recovery is in progress ({0})", _state);
                return;
            }

            TimeSpan up;
            string why;
            if (!ReadUptime(out up, out why))
            {
                // Try again next minute, for the rest of the window. Log only the first failure.
                if (!_schedUptimeFailLogged) { _schedUptimeFailLogged = true; Log("SCHEDULED REBOOT: can't read uptime ({0}) - retrying until {1:hh\\:mm}", why, ScheduledAt + ScheduledWindow); }
                return;
            }
            _schedUptimeFailLogged = false;
            if (up < TimeSpan.FromDays(minDays))
            {
                _schedWindowDone = now.Date;
                Log("SCHEDULED REBOOT not due: up {0:0.0} days, minimum {1}", up.TotalDays, minDays);
                return;
            }
            DateTime lastSched = LoadHistory().Where(h => h.IsScheduled).Select(h => h.At).DefaultIfEmpty(DateTime.MinValue).Max();
            if (lastSched != DateTime.MinValue && now - lastSched < TimeSpan.FromHours(20))
            {
                _schedWindowDone = now.Date;
                Log("SCHEDULED REBOOT skipped: one already ran at {0:yyyy-MM-dd HH:mm}", lastSched);
                return;
            }

            _schedWindowDone = now.Date;
            // Record FIRST, like every other action, so the next start knows to verify App01.
            try { AppendHistory(now, ScheduledTag); }
            catch
            {
                Log("SCHEDULED REBOOT skipped: could not record it in restarts.txt");
                return;
            }
            Log("SCHEDULED REBOOT processor: up {0:0.0} days (minimum {1})", up.TotalDays, minDays);
            ErrorLog.Notice("[WDOG] scheduled reboot: processor up {0:0.0} days", up.TotalDays);
            _rebootIssuedAt = now;    // Evaluate latches if the processor doesn't actually go down
            _state = "scheduled reboot issued";

            string resp;
            bool ok = RunCommand("reboot", out resp);
            Log("SCHEDULED REBOOT sent 'reboot': {0} {1}", ok ? "returned" : "FAILED/TIMED OUT", Short(resp, 300));
        }

        private static readonly Regex UptimeRx = new Regex(@"running for\s+(\d+)\s+days?\s+(\d+):(\d+):(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>Processor uptime from the `uptime` console command:
        /// "The system has been running for 0 days 16:24:25.48".</summary>
        private static bool ReadUptime(out TimeSpan up, out string why)
        {
            up = TimeSpan.Zero;
            string resp;
            if (!RunCommand("uptime", out resp) || string.IsNullOrEmpty(resp)) { why = Short(resp, 80); return false; }
            var m = UptimeRx.Match(resp);
            if (!m.Success) { why = "unexpected reply: " + Short(resp, 80); return false; }
            up = new TimeSpan(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), int.Parse(m.Groups[4].Value));
            why = "";
            return true;
        }

        private void Latch(DateTime now, string why)
        {
            SafeWrite(WatchdogFiles.Latched, string.Format("Latched {0:yyyy-MM-dd HH:mm:ss}: {1}. 'wdog clear' on the App01 console to re-arm.\n", now, why));
        }

        // ── err reading ───────────────────────────────────────────────────────

        private static readonly Regex ErrTime = new Regex(@"#\s*(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\s*#", RegexOptions.Compiled);
        private static readonly string AppTag = string.Format("App{0:00}]", TargetSlot);       // SimplSharpPro[App01]
        private static readonly string QueueTag = string.Format("App{0}Queue", TargetSlot);    // App1Queue

        private static bool ReadErrLines(out string[] lines, out string fail)
        {
            string resp;
            if (!RunCommand("err", out resp) || string.IsNullOrEmpty(resp))
            {
                lines = null;
                fail = Short(resp, 80);
                return false;
            }
            lines = resp.Split('\n');
            fail = "";
            return true;
        }

        private static bool TryLineTime(string line, out DateTime t)
        {
            t = DateTime.MinValue;
            var m = ErrTime.Match(line);
            return m.Success && DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t);
        }

        /// <summary>Queue-full (0xb) errors naming the target slot, timestamped from `since` to now.</summary>
        private static int CountQueueFull(string[] lines, DateTime now, DateTime since)
        {
            int hits = 0;
            foreach (string line in lines)
            {
                if (line.IndexOf("0xb", StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (line.IndexOf(QueueTag, StringComparison.Ordinal) < 0 && line.IndexOf(AppTag, StringComparison.Ordinal) < 0) continue;
                DateTime t;
                if (!TryLineTime(line, out t)) continue;
                if (t >= since.AddSeconds(-1) && t <= now.AddMinutes(1)) hits++;
            }
            return hits;
        }

        /// <summary>
        /// The two signs of a restart that can't work because TLDM itself is stuck (11-21):
        /// App01's "Unable to get registration response" (one per device it tries to register,
        /// 20 s apart) and TLDM's "App Specific Rx Thread has not exited". Only lines after `since`.
        /// Note "Unable to get unregistration response" (App01 failing to stop) is NOT counted.
        /// </summary>
        private static void ScanRestartFailure(string[] lines, DateTime since, out int regFails, out bool rxStuck)
        {
            regFails = 0;
            rxStuck = false;
            foreach (string line in lines)
            {
                bool reg = line.IndexOf(RegFailText, StringComparison.Ordinal) >= 0 && line.IndexOf(AppTag, StringComparison.Ordinal) >= 0;
                bool rx = line.IndexOf(RxStuckText, StringComparison.Ordinal) >= 0;
                if (!reg && !rx) continue;
                DateTime t;
                if (!TryLineTime(line, out t) || t < since.AddSeconds(-1)) continue;
                if (reg) regFails++;
                if (rx) rxStuck = true;
            }
        }

        /// <summary>Runs a console command on its own thread so a hung command can't stop the loop.</summary>
        internal static bool RunCommand(string cmd, out string response)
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

        private class HistoryEntry
        {
            public DateTime At;
            public bool IsReboot;      // jam recovery reboot: counts against MaxReboots24h
            public bool IsScheduled;   // scheduled reboot: never counts against the jam caps
            public bool IsRestart { get { return !IsReboot && !IsScheduled; } }
        }

        /// <summary>restarts.txt: one line per action, "yyyy-MM-dd HH:mm:ss", "... reboot" or "... scheduled".</summary>
        private static List<HistoryEntry> LoadHistory()
        {
            var list = new List<HistoryEntry>();
            try
            {
                if (!File.Exists(WatchdogFiles.Restarts)) return list;
                foreach (string raw in WatchdogFiles.ReadText(WatchdogFiles.Restarts).Split('\n'))
                {
                    string line = raw.Trim().TrimStart('﻿');
                    if (line.Length < 19) continue;
                    DateTime t;
                    if (!DateTime.TryParseExact(line.Substring(0, 19), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) continue;
                    string tag = line.Substring(19).Trim();
                    list.Add(new HistoryEntry { At = t, IsReboot = tag == RebootTag, IsScheduled = tag == ScheduledTag });
                }
            }
            catch (Exception ex) { ErrorLog.Error("[WDOG] can't read restart history: {0}", ex.Message); }
            return list;
        }

        /// <summary>tag: null for a slot restart, RebootTag or ScheduledTag for a reboot.</summary>
        private void AppendHistory(DateTime t, string tag)
        {
            try
            {
                EnsureDir();
                WatchdogFiles.WriteText(WatchdogFiles.Restarts,
                    t.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + (tag != null ? " " + tag : "") + "\n", true);
            }
            catch (Exception ex)
            {
                // If the history can't be written, the caps can't be trusted: don't act blind.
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
            var hist = LoadHistory();
            var restarts = hist.Where(h => h.IsRestart).Select(h => h.At).ToList();
            var reboots = hist.Where(h => h.IsReboot).Select(h => h.At).ToList();
            var scheduled = hist.Where(h => h.IsScheduled).Select(h => h.At).ToList();
            var sb = new StringBuilder();
            sb.AppendFormat("ACSWatchdog status at {0:yyyy-MM-dd HH:mm:ss} (running since {1:yyyy-MM-dd HH:mm:ss})\n", now, _startedAt);
            sb.AppendFormat("state: {0}\n", _state);
            sb.AppendFormat("link to App01 (EISC 0x{0:X2}): {1}\n", EiscIpid, _eisc.IsOnline ? "online since " + (linkSince == DateTime.MinValue ? "?" : linkSince.ToString("MM-dd HH:mm:ss")) : "OFFLINE");
            sb.AppendFormat("last echo: {0}\n", echoOk == DateTime.MinValue ? "never" : string.Format("{0:0} s ago", (now - echoOk).TotalSeconds));
            sb.AppendFormat("last alive tick: {0}\n", aliveChange == DateTime.MinValue ? "never" : string.Format("{0:0} s ago", (now - aliveChange).TotalSeconds));
            sb.AppendFormat("App01 says: \"{0}\" ({1})\n", status, statusAt == DateTime.MinValue ? "never" : statusAt.ToString("HH:mm:ss"));
            sb.AppendFormat("restarts in last 24 h: {0} of {1}; last: {2}\n", restarts.Count(t => now - t < TimeSpan.FromHours(24)), MaxPer24h,
                restarts.Count > 0 ? restarts.Max().ToString("yyyy-MM-dd HH:mm:ss") : "never");
            sb.AppendFormat("reboots in last 24 h: {0} of {1}; last: {2}\n", reboots.Count(t => now - t < TimeSpan.FromHours(24)), MaxReboots24h,
                reboots.Count > 0 ? reboots.Max().ToString("yyyy-MM-dd HH:mm:ss") : "never");
            int minDays;
            sb.AppendFormat("scheduled reboot: {0}; last: {1}\n",
                ScheduledMinUptimeDays(out minDays)
                    ? string.Format("ON, {0}s {1:hh\\:mm} when up at least {2} days", ScheduledDay, ScheduledAt, minDays)
                    : "off (no SCHEDULED_REBOOT file)",
                scheduled.Count > 0 ? scheduled.Max().ToString("yyyy-MM-dd HH:mm:ss") : "never");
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

        internal void Log(string fmt, params object[] args)
        {
            string text;
            try { text = args == null || args.Length == 0 ? fmt : string.Format(fmt, args); } catch { text = fmt; }
            DateTime now = DateTime.Now;
            // Two threads write this file (the loop and NetWatch): one append at a time.
            lock (_logLock)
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
        private readonly object _logLock = new object();

        /// <summary>For NetWatch: when the last probe went out and when App01 last really echoed one.</summary>
        internal void GetProbeTimes(out DateTime probeSent, out DateTime realEcho, out bool linkOnline)
        {
            lock (_lock) { probeSent = _lastProbeSent; realEcho = _lastRealEcho; }
            linkOnline = _eisc.IsOnline;
        }

        internal static string Short(string s, int max)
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
        public static string Scheduled { get { return Dir + "/SCHEDULED_REBOOT"; } }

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
