using System;
using Crestron.SimplSharp;
using Crestron.SimplSharpPro;
using Crestron.SimplSharpPro.EthernetCommunication;

namespace ACS_4Series_Template_V3.Diagnostics
{
    /// <summary>
    /// App01's end of the heartbeat link to the ACSWatchdog program (Watchdog/ in this repo),
    /// which runs in another slot and restarts this one, within hard caps, when it jams the way
    /// it did at 30 BPT on 2026-11-19. This end does three things on EISC 0xC8:
    ///
    ///   analog 1 in  -> analog 1 out   ECHO. The watchdog's probe number, copied back from
    ///                                  inside the SigChange handler. That is the whole path that
    ///                                  jams (TLDM -> App01 callback thread -> join write -> TLDM),
    ///                                  so an echo that stops coming back is the symptom itself,
    ///                                  not a guess at it.
    ///   analog 2 out                   ALIVE. Counts up every 5 s from a CTimer. If the echo stops
    ///                                  but this keeps counting, App01's timers and outbound path
    ///                                  work and only inbound delivery is stuck. If both stop, it's
    ///                                  the full jam.
    ///   serial 1 out                   STATUS. One short line every 30 s for the watchdog's log:
    ///                                  in-flight handlers and the oldest one's age.
    ///
    /// If no watchdog program is loaded, the EISC simply stays offline and writes to it go nowhere.
    /// The IPID must match ACSWatchdog's EiscIpid. 0xC8 was free on 2026-11-19 (this program uses
    /// 0x89-0x8C, 0x8E, 0x90, 0x9A-0x9B, 0x9D-0x9E, 0xB2-0xB6, 0xC0; panels 0x03-0x43).
    /// </summary>
    public class WatchdogLink
    {
        public const uint EiscIpid = 0xC8;
        public const uint JoinProbe = 1;     // analog, watchdog -> here
        public const uint JoinEcho = 1;      // analog, here -> watchdog
        public const uint JoinAlive = 2;     // analog, here -> watchdog
        public const uint JoinStatus = 1;    // serial, here -> watchdog

        private readonly ThreeSeriesTcpIpEthernetIntersystemCommunications _eisc;
        private CTimer _aliveTimer;
        private ushort _alive;
        private int _ticks;
        private ushort _lastProbe;
        private DateTime _lastProbeAt = DateTime.MinValue;

        public WatchdogLink(ControlSystem cs)
        {
            _eisc = new ThreeSeriesTcpIpEthernetIntersystemCommunications(EiscIpid, "127.0.0.2", cs);
            _eisc.SigChange += DispatchMonitor.Wrap("WDOG EISC C8", OnSig);
            _eisc.OnlineStatusChange += DispatchMonitor.Wrap("WDOG EISC C8", (dev, args) =>
            {
                DispatchMonitor.Line("WDOG link {0}", args.DeviceOnLine ? "ONLINE" : "OFFLINE");
            });
            var resp = _eisc.Register();
            if (resp != eDeviceRegistrationUnRegistrationResponse.Success)
            {
                ErrorLog.Error("WatchdogLink: EISC 0x{0:X2} failed registration: {1}", EiscIpid, _eisc.RegistrationFailureReason);
            }
        }

        public void Start()
        {
            if (_aliveTimer != null) return;
            _aliveTimer = new CTimer(o => DispatchMonitor.Run("WDOG alive timer", "tick", Tick), null, 5000, 5000);
        }

        private void Tick()
        {
            _alive = (ushort)(_alive == ushort.MaxValue ? 1 : _alive + 1);
            _eisc.UShortInput[JoinAlive].UShortValue = _alive;
            if (++_ticks % 6 == 0)
            {
                _eisc.StringInput[JoinStatus].StringValue = DispatchMonitorShortStatus();
            }
        }

        private void OnSig(GenericBase dev, SigEventArgs args)
        {
            if (args.Sig.Type == eSigType.UShort && args.Sig.Number == JoinProbe)
            {
                _lastProbe = args.Sig.UShortValue;
                _lastProbeAt = DateTime.Now;
                _eisc.UShortInput[JoinEcho].UShortValue = _lastProbe;
            }
        }

        private static string DispatchMonitorShortStatus()
        {
            // Keep it short: it goes over the same queue we are worried about.
            string s = DispatchMonitor.Status();
            int nl = s.IndexOf("in flight now=", StringComparison.Ordinal);
            if (nl < 0) return "ok";
            int end = s.IndexOf('\r', nl);
            return end > nl ? s.Substring(nl, end - nl) : s.Substring(nl);
        }

        public string Status()
        {
            return string.Format("WatchdogLink EISC 0x{0:X2}: {1}, last probe {2} at {3}, alive counter {4}",
                EiscIpid, _eisc.IsOnline ? "ONLINE (watchdog loaded)" : "offline (no watchdog loaded?)",
                _lastProbe, _lastProbeAt == DateTime.MinValue ? "never" : _lastProbeAt.ToString("HH:mm:ss"), _alive);
        }
    }
}
