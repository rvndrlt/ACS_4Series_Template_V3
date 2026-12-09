//-----------------------------------------------------------------------
// <copyright file="TouchpanelUI.Core.cs" company="Crestron">
//     Copyright (c) Crestron Electronics. All rights reserved.
// </copyright>
//-----------------------------------------------------------------------
using System;
using System.Collections.Generic;
using ACS_4Series_Template_V3.Room;
using Ch5_Sample_Contract;
using Crestron.SimplSharp;
using Crestron.SimplSharp.CrestronIO;
using Crestron.SimplSharp.Reflection;
using Crestron.SimplSharpPro;
using Crestron.SimplSharpPro.DeviceSupport;
using Crestron.SimplSharpPro.UI;

namespace ACS_4Series_Template_V3.UI
{
    /// <summary>
    /// Allows us to instantiate and register a touchpanel dynamically
    /// </summary>
    public partial class TouchpanelUI
    {
        #region Private Fields
        private CTimer _sleepFormatLiftTimer;
        private CTimer _connectionStatusCheckTimer;
        private DeviceExtender _ethernetExtender;
        private CTimer _sharingMenuTimer;
        private CTimer _volumePopupTimer;
        private CTimer _volumeRampTimer;
        private CTimer _reconnectTimer;
        private CTimer _climateDelayTimer;
        private Action<ushort> _currentSetpointHandler;
        // Kept so Dispose() can detach the idle-timer hook from every smart object.
        private SmartObjectSigChangeEventHandler _idleSmartObjectHook;
        private ControlSystem _parent;
        private const string LogHeader = "[UI] ";
        private Dictionary<ushort, Action<ushort, ushort, ushort, string, ushort>> _musicSharingChangeHandlers = new Dictionary<ushort, Action<ushort, ushort, ushort, string, ushort>>();

        // Scoped subscription tracker. Each room-event subscription records its exact inverse
        // (() => room.Event -= handler) under a named scope; ClearScope(scope) runs them all.
        // This replaces the old hand-maintained per-event cleanup dictionaries, which leaked
        // whenever a Clear routine forgot an event type (e.g. ShadeStatusChanged) or two paths
        // shared one dictionary with incompatible keys.
        private readonly Dictionary<string, List<Action>> _subscriptionScopes = new Dictionary<string, List<Action>>();

        // Idle timeout: an inactive panel is returned to its home page, which releases all of its
        // transient room subscriptions. This keeps a large fleet (50-60 panels, most idle) from
        // each holding subscriptions for rooms/lists they last viewed. Reset on every interaction.
        private CTimer _idleTimer;

        /// <summary>Last time ResetIdleTimer ran, i.e. someone used the panel. Read by
        /// Cameras.PanelRecovery so a project restart never lands on a person mid-use.</summary>
        public DateTime LastInteraction { get; private set; }
        // 1 minute. Set to 0 to disable the idle timeout. Static so it can be tuned at runtime for
        // the whole fleet (e.g. via a console command) without rebuilding.
        private static long IdleTimeoutMs = 60000;

        /// <summary>
        /// True while this panel has a live intercom call (ringing / incoming / active).
        /// Set and cleared by IntercomManager. While true the idle timeout re-arms instead
        /// of sending the panel home, because a call generates no panel sigs at all and
        /// would otherwise look exactly like an idle panel.
        ///
        /// ⚠ This flag is cleared only by a VOIP state TRANSITION back out of a call. If that
        /// transition is ever missed — and the VOIP sigs behind it are momentary pulses latched
        /// in software, so a missed edge is a real possibility — the flag sticks true and the
        /// idle timeout is disabled FOREVER, silently. The panel then just never returns home,
        /// which looks like an unrelated fault and is very hard to attribute.
        ///
        /// So the suppression is time-bounded: see IntercomSuppressionMaxMs. Setting the flag
        /// stamps the time, and the idle handler gives up on it after that long.
        /// </summary>
        public bool IntercomCallActive
        {
            get { return _intercomCallActive; }
            set
            {
                if (value && !_intercomCallActive) { _intercomCallActiveSince = DateTime.Now; }
                _intercomCallActive = value;
            }
        }
        private bool _intercomCallActive;
        private DateTime _intercomCallActiveSince = DateTime.MinValue;

        /// <summary>
        /// Longest the idle timeout will stay suppressed for a supposedly-live intercom call.
        /// Well beyond any real door call, so it never cuts a genuine one short; its only job is
        /// to stop a stuck flag from disabling the idle timeout for the life of the program.
        /// </summary>
        private const double IntercomSuppressionMaxMs = 15 * 60 * 1000;
        #endregion

        /// <summary>
        /// Records the inverse of a subscription under a named scope so it can be torn down later
        /// by ClearScope. Call immediately after the matching '+=' with the exact '-=' as unsubscribe.
        /// </summary>
        private void TrackSubscription(string scope, Action unsubscribe)
        {
            if (!_subscriptionScopes.TryGetValue(scope, out var list))
            {
                list = new List<Action>();
                _subscriptionScopes[scope] = list;
            }
            list.Add(unsubscribe);
        }

        /// <summary>
        /// Runs every recorded unsubscribe for a scope, then empties it. Safe to call when the
        /// scope is empty or unknown. Each unsubscribe is isolated so one failure can't strand the rest.
        /// </summary>
        public void ClearScope(string scope)
        {
            if (_subscriptionScopes.TryGetValue(scope, out var list))
            {
                foreach (var unsubscribe in list)
                {
                    try { unsubscribe(); }
                    catch (Exception ex) { CrestronConsole.PrintLine("ClearScope({0}) error: {1}", scope, ex.Message); }
                }
                list.Clear();
            }
        }

        /// <summary>
        /// Releases every transient room subscription this panel holds — subsystem buttons, room
        /// list, whole-house list, music/video menus, climate detail, and music-sharing vol/mute.
        /// Does NOT touch the home-page music status subscriptions, so an idle panel still shows
        /// audio status. Called when the panel goes to its home page (including the idle timeout).
        /// </summary>
        public void ReleaseTransientSubscriptions()
        {
            ClearScope("subsystem");
            ClearScope("roomList");
            ClearScope("wholeHouse");
            ClearScope("musicMenu");
            ClearScope("videoMenu");
            ClearScope("climate");
            UnsubscribeTouchpanelFromAllVolMuteChanges();
        }

        /// <summary>
        /// Restarts the inactivity countdown. Called on every panel interaction. When it expires the
        /// panel is sent to its home page (which releases its transient subscriptions). No-op when
        /// IdleTimeoutMs is 0.
        ///
        /// GOTCHA: this only fires from the interaction points that call ResetIdleTimer() —
        /// UserInterfaceObject_SigChange (base device sigs), SmartObject_SigChange, the HTML
        /// contract smart-object hook in the constructor, and the RoomButtonPress / SelectSubsystem
        /// navigation methods. If a panel (especially HTML/iPad, whose buttons route through the
        /// contract) ever jumps to its home page WHILE SOMEONE IS ACTIVELY USING IT, the screen/
        /// action they were on is reaching a handler that does NOT call ResetIdleTimer(). The fix is
        /// to add a ResetIdleTimer() call on that interaction path — not to lengthen the timeout.
        /// This failure is easy to misread as a flaky panel, so check here first.
        /// </summary>
        // ⚠ NOT EVERY SIGNAL FROM A PANEL IS A PERSON. The HTML page and its CH5 components send
        // things by themselves, and when those reset the idle timer the panel never goes idle.
        // Measured 2026-12-07 on TP-1 (TSW-1060): the media player sent 3 CRPC packets every 10 s,
        // around the clock. In 25,985 minutes there were only 2 without one. Consequences:
        //   - the 60 s idle timeout never fired, so a camera popup parked TP-1 on the Cameras page
        //     for good;
        //   - LastInteraction was never more than 10 s old, so Cameras.PanelRecovery (which waits
        //     for "off the Cameras page and untouched 2 min") never sent the restart it queued
        //     on 12-05 15:47. The camera lockup sat unrecovered for two days.
        // These two tests pick out that traffic so it stays out of the idle timer. Everything else
        // still counts. A new report join the page sends by itself belongs in IsPanelTelemetry.

        /// <summary>The media player's smart object (Contract.g.cs: MediaPlayerObject, 471).</summary>
        private const uint MediaPlayerSmartObjectId = 471;

        /// <summary>Packets of one CRPC message arrive together (3 within 0.1 s on TP-1); only the
        /// first carries the method name, so the rest are matched by arriving right after it.</summary>
        private const double MediaPlayerRegisterTailMs = 2000;
        private DateTime _mediaPlayerRegisterAt = DateTime.MinValue;
        private bool _mediaPlayerRegisterLogged;

        /// <summary>
        /// True for the media player's registration retries, which are not touches.
        ///
        /// ch5-media-player (CrComLib) sends "Crpc.Register" on its CRPC channel and, until the
        /// music system answers, sends it again every 10 s forever (startRegistrationResendTimer).
        /// A player that is not registered shows nothing anyone can use, so this traffic is never
        /// a person. Only that is skipped. Everything else on 471 is the player's own commands
        /// (play, browse, select), which ARE taps on the player and still count. Ignoring the
        /// whole smart object would send a panel home while someone browses the player.
        /// </summary>
        private bool IsBackgroundSmartObject(SmartObjectEventArgs a)
        {
            if (a == null || a.SmartObjectArgs == null || a.SmartObjectArgs.ID != MediaPlayerSmartObjectId) { return false; }
            if (a.Sig == null || a.Sig.Type != eSigType.String) { return false; }

            DateTime now = DateTime.Now;
            string v = a.Sig.StringValue ?? string.Empty;
            if (v.IndexOf("Crpc.Register", StringComparison.Ordinal) >= 0)
            {
                _mediaPlayerRegisterAt = now;
                if (!_mediaPlayerRegisterLogged)
                {
                    // Once per program start per panel: the player is not registered, and that
                    // is worth knowing on its own (a TSW-x60 should not be running it at all).
                    _mediaPlayerRegisterLogged = true;
                    CrestronConsole.PrintLine("TP-{0} media player is retrying Crpc.Register (not registered) - not counted as activity by the idle timer",
                        this.Number);
                }
                return true;
            }
            return (now - _mediaPlayerRegisterAt).TotalMilliseconds < MediaPlayerRegisterTailMs;
        }

        /// <summary>Base-device joins the HTML page sends by itself: ch5-video status from the
        /// Cameras and Intercom pages, health/trace/boot/image reports, the camera play-gate and
        /// chime reports, and the page-ready pull on load. Join numbers repeat across types, so
        /// each is checked with its type.</summary>
        private bool IsPanelTelemetry(Sig sig)
        {
            if (!this.HTML_UI || sig == null) { return false; }
            uint join = sig.Number;
            switch (sig.Type)
            {
                case eSigType.String:
                    return join == Cameras.CameraManager.GateReportJoin
                        || join == Cameras.CameraManager.ChimeReportJoin
                        || Cameras.CameraManager.IsVideoDiagSerialJoin(join)
                        || Intercom.IntercomManager.IsVideoDiagSerialJoin(join)
                        || join == Diagnostics.PanelHealth.ReportJoin
                        || join == Diagnostics.PanelHealth.TraceJoin
                        || join == Diagnostics.PanelHealth.BootJoin
                        || join == Diagnostics.PanelHealth.ImageJoin;
                case eSigType.UShort:
                    return Cameras.CameraManager.IsVideoDiagAnalogJoin(join)
                        || Intercom.IntercomManager.IsVideoDiagAnalogJoin(join);
                case eSigType.Bool:
                    return join == PageReadyJoin;
                default:
                    return false;
            }
        }

        public void ResetIdleTimer()
        {
            LastInteraction = DateTime.Now;
            if (IdleTimeoutMs <= 0) return;
            if (_idleTimer != null)
            {
                _idleTimer.Reset(IdleTimeoutMs);
                return;
            }
            _idleTimer = new CTimer(_ =>
            {
                // A live intercom call is activity even though nobody is touching the
                // screen — watching the door camera and talking generates no sigs, so
                // without this the panel would be yanked to its home page mid-call.
                // Re-arm instead of navigating; IntercomManager clears the flag when the
                // call ends and the next expiry then behaves normally.
                if (this.IntercomCallActive)
                {
                    // Bounded, so a missed "call ended" transition cannot disable the idle
                    // timeout permanently. Logged loudly, because reaching this branch means the
                    // flag leaked and that is a bug worth seeing rather than silently papering
                    // over.
                    double suppressedMs = (DateTime.Now - _intercomCallActiveSince).TotalMilliseconds;
                    if (suppressedMs < IntercomSuppressionMaxMs)
                    {
                        if (_idleTimer != null) { _idleTimer.Reset(IdleTimeoutMs); }
                        return;
                    }

                    CrestronConsole.PrintLine(
                        "TP-{0} intercom idle-suppression expired after {1:F0} min - clearing a stuck IntercomCallActive and going home",
                        Number, suppressedMs / 60000.0);
                    ErrorLog.Warn(
                        "TP-{0}: IntercomCallActive was stuck true for {1:F0} min; idle timeout had been suppressed. Missed a VOIP call-ended transition.",
                        Number, suppressedMs / 60000.0);
                    this.IntercomCallActive = false;
                }

                // Idle panels go to their configured default page. Home releases all
                // transient subscriptions; the default-room page keeps only that room's
                // subsystem-list subscriptions (inherent to displaying it).
                //
                // Logged so an idle-driven navigation is distinguishable from a user pressing
                // Home — both end in "homebuttonpress" and the console cannot otherwise tell
                // them apart, which makes "why is this panel still on the intercom page?"
                // impossible to answer from a log.
                CrestronConsole.PrintLine("TP-{0} idle timeout ({1}s) -> default page",
                    this.Number, IdleTimeoutMs / 1000);
                try { _parent.GoToDefaultPage(this.Number, false); }
                catch (Exception ex) { CrestronConsole.PrintLine("idle timeout error TP-{0}: {1}", this.Number, ex.Message); }
            }, IdleTimeoutMs);
        }

        /// <summary>
        /// Tears this panel down completely. MUST be called before the panel is dropped on a reload,
        /// and before UserInterface.UnRegister().
        ///
        /// WHY THIS EXISTS: a running CTimer is a GC root. Reload used to unregister and dispose only
        /// UserInterface, leaving every timer on this object alive — so the whole previous panel graph
        /// (contract, subscription scopes, handler dictionaries) was pinned forever AND kept executing.
        /// The orphaned _idleTimer resolved _parent.manager.touchpanelZ, which is the NEW dictionary,
        /// so each reload added another full set of idle timers and 2-second connection pollers all
        /// driving the live panels. N reloads meant N+1 copies of everything, permanently.
        ///
        /// Anything added to this class that owns a timer, an event subscription, or a native handle
        /// needs a line here.
        /// </summary>
        public void Dispose()
        {
            // Timers first: stop the things that can re-enter while we are tearing down.
            KillTimer(ref _idleTimer);
            KillTimer(ref _connectionStatusCheckTimer);
            KillTimer(ref _reconnectTimer);
            KillTimer(ref _sharingMenuTimer);
            KillTimer(ref _volumePopupTimer);
            KillTimer(ref _volumeRampTimer);
            KillTimer(ref _climateDelayTimer);
            KillTimer(ref _sleepFormatLiftTimer);

            // Room-event subscriptions recorded in the scope tracker, plus the vol/mute and
            // music-sharing handler dictionaries.
            try { ReleaseTransientSubscriptions(); } catch (Exception ex) { Warn("subscriptions", ex); }
            try { UnsubscribeFromMusicSharingChanges(); } catch (Exception ex) { Warn("musicSharing", ex); }

            // Media player handlers live on the shared musicEISC1 (0x8B) and on the contract, so they
            // outlive this panel unless explicitly detached.
            try
            {
                if (_mpVolumeEiscHandler != null && _parent != null && _parent.musicEISC1 != null)
                    _parent.musicEISC1.SigChange -= _mpVolumeEiscHandler;
                if (_HTMLContract != null)
                {
                    if (_mpCrpcTxHandler != null) _HTMLContract.MediaPlayerObject.CRPC_TX -= _mpCrpcTxHandler;
                    if (_mpMessageTxHandler != null) _HTMLContract.MediaPlayerObject.MESSAGE_TX -= _mpMessageTxHandler;
                }
            }
            catch (Exception ex) { Warn("mediaPlayer", ex); }
            _mpVolumeEiscHandler = null;
            _mpCrpcTxHandler = null;
            _mpMessageTxHandler = null;

            // Device-level events.
            try
            {
                if (this.UserInterface != null)
                {
                    this.UserInterface.SigChange -= this.UserInterfaceObject_SigChange;
                    this.UserInterface.OnlineStatusChange -= this.ConnectionStatusChange;

                    if (this.UserInterface is IButton buttonPanel)
                        buttonPanel.ButtonStateChange -= this.HardKey_StateChange;

                    foreach (var smartObject in this.UserInterface.SmartObjects)
                    {
                        if (_idleSmartObjectHook != null)
                            smartObject.Value.SigChange -= _idleSmartObjectHook;
                        if (!this.HTML_UI)
                            smartObject.Value.SigChange -= new SmartObjectSigChangeEventHandler(this.SmartObject_SigChange);
                    }
                }
            }
            catch (Exception ex) { Warn("deviceEvents", ex); }
            _idleSmartObjectHook = null;

            try
            {
                if (_ethernetExtender != null)
                    _ethernetExtender.DeviceExtenderSigChange -= this.RemoteAddressConnectionStatusChange;
            }
            catch (Exception ex) { Warn("ethernetExtender", ex); }
            _ethernetExtender = null;

            // VOIP/audio/system/screensaver extenders + the VOIP sig hook.
            try { TeardownVoipExtenders(); } catch (Exception ex) { Warn("voipExtenders", ex); }
            try { TeardownDockExtender(); } catch (Exception ex) { Warn("dockExtender", ex); }

            // The contract holds its own SmartObject SigChange hooks through ComponentMediator.
            try
            {
                if (_HTMLContract != null) _HTMLContract.Dispose();
            }
            catch (Exception ex) { Warn("contract", ex); }
            _HTMLContract = null;

            try
            {
                WholeHouseRoomList.Clear();
                MusicRoomsToShareSourceTo.Clear();
                MusicRoomsToShareCheckbox.Clear();
                ChangeGroupSourceCommonSrcs.Clear();
                _subscriptionScopes.Clear();
            }
            catch (Exception ex) { Warn("collections", ex); }
        }

        private void KillTimer(ref CTimer timer)
        {
            if (timer == null) return;
            try { timer.Stop(); timer.Dispose(); }
            catch (Exception ex) { Warn("timer", ex); }
            timer = null;
        }

        private void Warn(string stage, Exception ex)
        {
            CrestronConsole.PrintLine(LogHeader + "TP-{0} Dispose({1}) error: {2}", this.Number, stage, ex.Message);
        }

        #region Public Fields
        public Contract _HTMLContract;
        public BasicTriListWithSmartObject UserInterface;
        public Assembly TpAssembly;
        public CrestronControlSystem CS;
        public List<ushort> WholeHouseRoomList = new List<ushort>();
        public List<ushort> MusicRoomsToShareSourceTo = new List<ushort>();
        public List<bool> MusicRoomsToShareCheckbox = new List<bool>();
        // When non-zero, the "Add room to this group" menu is active on this TP and
        // selectMusicZone toggles route the target room onto this source (or off).
        public ushort AddToGroupTargetSource = 0;
        // When non-zero, the "Change music source for this group" menu is active;
        // holds the current group source, and the common-sources list drives
        // musicSourceSelect[] button-index -> source-number resolution.
        public ushort ChangeGroupSourceCurrentSrc = 0;
        public List<ushort> ChangeGroupSourceCommonSrcs = new List<ushort>();
        // When true, the "initiate music" flow is active: source picker shown
        // because no zones were playing. After source selection, chains to
        // AddToGroup, and after Done opens homeMusicControlScenario2.
        public bool InitiateMusicMode = false;
        public TSR_310 TSR310;
        #endregion

        #region Enums
        public enum CurrentPageType
        {
            Home = 0,
            RoomList = 1,
            RoomSubsystemList = 2,
            SubsystemPage = 3,
        }

        public enum CurrentSubsystemType
        {
            Audio = 1,
            Video = 2,
            Lights = 3,
            Shades = 4,
            Climate = 5,
            Security = 6,
            Spa = 7,
            Pool = 8,
            Camera = 9,
            Other = 10
        }

        public enum SmartObjectIDs
        {
            mediaPlayer = 1,
            subsystemSelect = 2,
            floorSelect = 3,
            zoneSelect = 4,
            videoSources = 5,
            musicSources = 6,
            musicMenu = 7,
            lightingButtons = 8,
            musicFloorSelect = 9,
            wholeHouseZoneList = 10,
            dpad = 11,
            cameraKeypad = 12,
            xmKeypad = 13,
            wholeHouseSubsystems = 14,
            quickActions = 15,
            kscapeKeypad = 16,
            lightingModes = 18,
            shadeButtons = 19,
            securityKeypad = 20,
            securityZoneList = 21,
            securityPartitions = 22,
            poolTab = 23,
            TVpresets = 24,
            DVRKeypad = 25,
            DVRTab = 26,
            quickViewSubsystems = 27,
            quickActionViewStatus = 28,
            quickActionSaveCheckbox = 29,
            quickActionMusic = 30,
            quickActionClimate = 31,
            cameraSelect = 33,
            videoDisplays = 34,
            homePageMusicZoneList = 35,
            // 36 is LIGHTS_LOADS in TSR-310.sgd, handled outside this enum.
            tsrMovieList = 37,      // TSR-310.sgd MOVIE_LIST, the D-Cinema titles (Alchemy/AlchemyRelay.cs)
        }
        #endregion

        #region Properties
        public Action<ushort, string> CurrentClimateSubscription { get; set; }
        public ushort Number { get; set; }
        public uint Ipid { get; set; }
        public string Type { get; set; }
        public string Name { get; set; }
        public bool HTML_UI { get; set; }
        // NOMENCLATURE: "HomePageScenario" indexes into WholeHouseSubsystemScenarios
        // (manager.WholeHouseSubsystemScenarioZ / config.RoomConfig.WholeHouseSubsystemScenarios).
        // i.e. HomePageScenario == the panel's whole-house-subsystem scenario number. The name is
        // historical and non-intuitive; read it as "WholeHouseSubsystemScenario" wherever it's used
        // to pick this panel's whole-house subsystem set + per-subsystem IncludedFloors.
        // NOTE: this is DIFFERENT from SubSystemScenario below, which is the per-ROOM "room controls"
        // subsystem menu (which subsystem buttons show for a given room).
        public ushort HomePageScenario { get; set; }
        public ushort SubSystemScenario { get; set; }
        public ushort FloorScenario { get; set; }
        public ushort DefaultRoom { get; set; }
        /// <summary>"home" | "room" | "" (legacy default) — see ConfigData.TouchpanelsItem.DefaultPage.</summary>
        public string DefaultPage { get; set; } = "";
        public ushort DefaultDisplay { get; set; }
        public ushort CurrentFloorNum { get; set; }
        public ushort CurrentClimateID { get; set; }
        public ushort CurrentMusicFloorNum { get; set; }
        /// <summary>
        /// The room this panel is on. A real change is written to the usage log ("PANEL ROOM") so a
        /// TV that turns on can be matched against which panels were on its room at the time; see
        /// ControlSystem.UsageNote. Startup's seeding (before initComplete) is not logged.
        /// </summary>
        public ushort CurrentRoomNum
        {
            get { return _currentRoomNum; }
            set
            {
                ushort old = _currentRoomNum;
                _currentRoomNum = value;
                if (old != value && ControlSystem.initComplete && _parent != null)
                {
                    _parent.UsageNote(string.Format("PANEL ROOM {0} | {1} -> {2}",
                        _parent.PanelLabel(this.Number), _parent.RoomLabel(old), _parent.RoomLabel(value)));
                }
            }
        }
        private ushort _currentRoomNum;
        public bool ChangeRoomButtonEnable { get; set; }
        public string ChangeRoomButtonText { get; set; }
        public ushort CurrentDisplayNumber { get; set; }
        public bool UseAnalogModes { get; set; }

        /// <summary>
        /// The panel's subSystemScenario EXACTLY as configured, never overwritten.
        /// SubSystemScenario above is the panel's LIVE scenario and gets replaced with the
        /// selected room's whenever this is 0, so the configured intent has to be kept
        /// separately or it is lost the first time a room is selected.
        /// Non-zero here means "this panel always shows this menu, whatever room it is on".
        /// </summary>
        public ushort ConfiguredSubSystemScenario { get; set; }

        /// <summary>
        /// DEPRECATED — no longer read anywhere. A non-zero ConfiguredSubSystemScenario is now
        /// what stops the panel inheriting the room's scenario, which is the same thing this
        /// flag used to say but without the two settings being able to contradict each other.
        /// Kept so existing config files keep deserializing; ConfigValidator reports panels
        /// that still set it.
        /// </summary>
        public bool DontInheritSubsystemScenario { get; set; }
        public bool IsConnectedRemotely { get; set; }
        /// <summary>When the panel last came online; MinValue while offline. Read by the [BOOT] log.</summary>
        public DateTime OnlineSince { get; set; } = DateTime.MinValue;
        public bool SrcSharingButtonFB { get; set; }
        public ushort CurrentVSrcGroupNum { get; set; }
        public ushort CurrentChannelGroupNum { get; set; } = 1;
        public ushort CurrentVSrcNum { get; set; }
        public ushort CurrentVideoPageNumber { get; set; }
        public ushort CurrentASrcGroupNum { get; set; }
        public ushort CurrentPageNumber { get; set; }
        public ushort CurrentSubsystemNumber { get; set; }
        public bool CurrentSubsystemIsVideo { get; set; }
        public bool CurrentSubsystemIsAudio { get; set; }
        public bool CurrentSubsystemIsLights { get; set; }
        public bool CurrentSubsystemIsShades { get; set; }
        public bool CurrentSubsystemIsClimate { get; set; }
        public Dictionary<RoomConfig, EventHandler> MuteChangeHandlers { get; } = new Dictionary<RoomConfig, EventHandler>();
        public Dictionary<RoomConfig, EventHandler> VolumeChangeHandlers { get; } = new Dictionary<RoomConfig, EventHandler>();
        #endregion

        #region Constructor
        public TouchpanelUI(ushort number, uint ipid, string type, string name, bool HTML_UI, ushort homePageScenario, ushort subSystemScenario, ushort floorScenario, ushort defaultRoom, ushort defaultDisplay, bool changeRoomButtonEnable, string changeRoomButtonText, bool useAnalogModes, bool dontInheritSubsystemScenario, CrestronControlSystem cs)
        {
            this.Number = number;
            this.Ipid = ipid;
            this.Type = type;
            this.Name = name;
            this.HTML_UI = HTML_UI;
            this.HomePageScenario = homePageScenario;
            this.SubSystemScenario = subSystemScenario;
            // Snapshot before anything can overwrite SubSystemScenario (see the property docs).
            this.ConfiguredSubSystemScenario = subSystemScenario;
            this.FloorScenario = floorScenario;
            this.DefaultRoom = defaultRoom;
            this.DefaultDisplay = defaultDisplay;
            this.ChangeRoomButtonEnable = changeRoomButtonEnable;
            this.ChangeRoomButtonText = changeRoomButtonText;
            this.UseAnalogModes = useAnalogModes;
            this.DontInheritSubsystemScenario = dontInheritSubsystemScenario;
            this.CS = cs;
        }
        #endregion

        #region Registration
        public bool Register()
        {
            try
            {
                _parent = this.CS as ControlSystem;
                var uiObject = this.RetrieveUiObject(this.Type, this.Ipid);
                this.UserInterface = uiObject;
                if (this.UserInterface == null)
                {
                    return false;
                }
                this.UserInterface.Description = this.Name;

                if (this.Type.Equals("CrestronApp", StringComparison.OrdinalIgnoreCase))
                {
                    SetupCrestronApp();
                }
                if (this.Type.Equals("CrestronOne", StringComparison.OrdinalIgnoreCase))
                {
                    SetupCrestronOne();
                }
                // VOIP / audio / wake extenders for the Intercom page. MUST run before
                // UserInterface.Register() below — a DeviceExtender that has not had Use()
                // called prior to registration is not usable afterwards. No-ops (with a log
                // line) on panel types that have no VOIP extender, e.g. xpanel.
                SetupVoipExtenders();
                // Dock/battery for TSR-310 and TST-1080 (usage log). Same before-Register rule.
                SetupDockExtender();

                this.UserInterface.SigChange += this.UserInterfaceObject_SigChange;
                this.UserInterface.OnlineStatusChange += this.ConnectionStatusChange;

                // Hard keys (Power/Home/Lights/Up/Down) do NOT ride the UI joins — they arrive via
                // the panel's ButtonStateChange event, a separate signal path. This covers BOTH the
                // TSW-x60's PHYSICAL hard keys AND the TST-1080's on-screen drop-down buttons that
                // emulate them: both panel types implement IButton (the TST-1080 is NOT TswFt5Button-
                // derived, so we key off the shared IButton interface, not a concrete base). Subscribe
                // so the Home key drives the same home navigation as the on-screen bottom-bar Home
                // button. The cast is null for panels without buttons (iPad/CrestronOne/xpanel) → no-op.
                if (this.UserInterface is IButton buttonPanel)
                {
                    buttonPanel.ButtonStateChange += this.HardKey_StateChange;
                }

                if (this.HTML_UI)
                {
                    _HTMLContract = new Contract();
                    _HTMLContract.AddDevice(this.UserInterface);
                    _parent.userInterfaceControl.SubscribeToContractEvents(this);
                    // HTML panels route button presses through the contract's smart objects rather
                    // than the base device SigChange, so also count those as activity for the idle
                    // timer. Additive handler — does not interfere with contract handling.
                    try
                    {
                        // Held in a field rather than written inline so Dispose() can detach it —
                        // an anonymous lambda cannot be removed with '-=' later.
                        // Also the DispatchMonitor's only view of CH5 contract events (the contract's
                        // own handler is editor-owned and can't be wrapped): this records that the
                        // event ARRIVED, by smart object and join, so it is counted per panel and
                        // appears in the HISTORY dump. It does not time the contract's handler.
                        // Recorded for every smart object, including the media player, but only
                        // touches reset the idle timer (IsBackgroundSmartObject).
                        _idleSmartObjectHook = (dev, a) =>
                        {
                            int diagToken = Diagnostics.DispatchMonitor.Enter(DiagSrc,
                                "CH5 contract so " + (a.SmartObjectArgs != null ? a.SmartObjectArgs.ID.ToString() : "?") + " " + Diagnostics.DispatchMonitor.Describe(a.Sig) + " (not timed)");
                            try { if (!IsBackgroundSmartObject(a)) { ResetIdleTimer(); } }
                            finally { Diagnostics.DispatchMonitor.Exit(diagToken); }
                        };
                        foreach (var smartObject in this.UserInterface.SmartObjects)
                        {
                            smartObject.Value.SigChange += _idleSmartObjectHook;
                        }
                    }
                    catch (Exception ex) { CrestronConsole.PrintLine("idle SO hook error TP-{0}: {1}", this.Number, ex.Message); }
                }
                else
                {
                    string sgdPath = Path.Combine(Directory.GetApplicationDirectory(), "TSW-770-DARK.sgd");
                    if (this.Type.ToUpper().Contains("TSR")){
                        CrestronConsole.PrintLine(LogHeader + "TSR panel detected, loading TSR-310.sgd");
                        sgdPath = Path.Combine(Directory.GetApplicationDirectory(), "TSR-310.sgd");
                    }
                    
                    this.UserInterface.LoadSmartObjects(sgdPath);
                    foreach (KeyValuePair<uint, SmartObject> smartObject in this.UserInterface.SmartObjects)
                    {
                        smartObject.Value.SigChange += new SmartObjectSigChangeEventHandler(this.SmartObject_SigChange);
                    }
                }

                if (this.UserInterface.Register() != eDeviceRegistrationUnRegistrationResponse.Success)
                {
                    ErrorLog.Error(LogHeader + "Error registring UI {0}", this.Name);
                    return false;
                }
                else
                {
                    this.CurrentPageNumber = 2;
                    this.UserInterface.BooleanInput[12].BoolValue = true;
                    return true;
                }
            }
            catch (Exception e)
            {
                ErrorLog.Error(LogHeader + "Exception when trying to register UI {0}: {1}\nInner Exception: {2}", this.Name, e.Message, e.InnerException != null ? e.InnerException.Message : "No inner exception");
                CrestronConsole.PrintLine(LogHeader + "Exception when trying to register UI {0}: {1}\nInner Exception: {2}", this.Name, e.Message, e.InnerException != null ? e.InnerException.Message : "No inner exception");
                return false;
            }
        }
        private void SetupCrestronOne()
        {
            // Handle any specific setup for Crestron One touchpanels here
            CrestronConsole.PrintLine("Crestron One detected, performing specific setup if needed.");
            if (this.UserInterface is BasicTriListWithSmartObject uiWithSmartObject)
            {
                //CrestronConsole.PrintLine("BasicTriListWithSmartObject detected: {0}", uiWithSmartObject.Name);
                var app = this.UserInterface as CrestronOne;
                if (app != null)
                {
                    // Must call Use() on all extenders before registration
                    _ethernetExtender = app.ExtenderEthernetReservedSigs;
                    if (_ethernetExtender != null)
                    {
                        _ethernetExtender.Use();
                    }
                    
                    // Also need to call Use() on ExtenderEthernet2ReservedSigs before accessing it
                    if (app.ExtenderEthernet2ReservedSigs != null)
                    {
                        app.ExtenderEthernet2ReservedSigs.Use();
                    }

                    if (_ethernetExtender != null)
                    {
                        _ethernetExtender.DeviceExtenderSigChange += this.RemoteAddressConnectionStatusChange;
                        //CrestronConsole.PrintLine(LogHeader + "Subscribed to DeviceExtenderSigChange - extender: {0}", _ethernetExtender.GetHashCode());
                        //CrestronConsole.PrintLine(LogHeader + "Initial connection states - Address1: {0}, Address2: {1}",
                          //  app.ExtenderEthernet2ReservedSigs.ConnectedToAddress1Feedback.BoolValue,
                          //  app.ExtenderEthernet2ReservedSigs.ConnectedToAddress2Feedback.BoolValue);
                        _connectionStatusCheckTimer = new CTimer(PollConnectionStatus, null, 2000, 2000);
                    }
                    else
                    {
                        CrestronConsole.PrintLine(LogHeader + "ERROR: ExtenderEthernetReservedSigs is null!");
                    }
                }
            }
            else { 
                CrestronConsole.PrintLine("ExtenderEthernetReservedSigs is not applicable for this type.");
            }
            try
            {
                CrestronConsole.PrintLine("CrestronOne detected, getting all properties: {0}-{1}", this.UserInterface.Description, this.UserInterface.Name);
                foreach (var prop in this.UserInterface.GetType().GetProperties())
                {
                    try
                    {
                        var value = prop.GetValue(this.UserInterface);
                    }
                    catch
                    {
                        CrestronConsole.PrintLine("- {0} = [error retrieving value]", prop.Name);
                    }
                }

                var paramProjectName = this.UserInterface.GetType().GetProperty("ParameterProjectName");
                if (paramProjectName != null)
                {
                    var projectNameValue = paramProjectName.GetValue(this.UserInterface);
                    //CrestronConsole.PrintLine("ParameterProjectName before setting: {0}", projectNameValue);

                    var valueProperty = projectNameValue.GetType().GetProperty("Value");
                    if (valueProperty != null)
                    {
                        valueProperty.SetValue(projectNameValue, "ch5-ui");

                        var afterValue = valueProperty.GetValue(projectNameValue);
                        //CrestronConsole.PrintLine("ParameterProjectName.Value after setting: {0}", afterValue);
                    }
                    else
                    {
                        CrestronConsole.PrintLine("Value property not found on {0}", projectNameValue.GetType().Name);
                        foreach (var p in projectNameValue.GetType().GetProperties())
                        {
                            CrestronConsole.PrintLine("Available property: {0}", p.Name);
                        }
                    }
                }
                else
                {
                    CrestronConsole.PrintLine("ParameterProjectName property not found.");
                }
            }
            catch (Exception ex)
            {
                CrestronConsole.PrintLine("Error setting project name: " + ex.Message);
            }
        }
        private void SetupCrestronApp()
        {
            if (this.UserInterface is BasicTriListWithSmartObject uiWithSmartObject)
            {
                //CrestronConsole.PrintLine("BasicTriListWithSmartObject detected: {0}", uiWithSmartObject.Name);
                var app = this.UserInterface as CrestronApp;
                if (app != null)
                {
                    _ethernetExtender = app.ExtenderEthernetReservedSigs;
                    if (_ethernetExtender != null)
                    {
                        _ethernetExtender.DeviceExtenderSigChange += this.RemoteAddressConnectionStatusChange;
                        _ethernetExtender.Use();
                        //CrestronConsole.PrintLine(LogHeader + "Subscribed to DeviceExtenderSigChange - extender: {0}", _ethernetExtender.GetHashCode());
                        //CrestronConsole.PrintLine(LogHeader + "Initial connection states - Address1: {0}, Address2: {1}",
                        //    app.ExtenderEthernetReservedSigs.ConnectedToAddress1Feedback.BoolValue,
                        //    app.ExtenderEthernetReservedSigs.ConnectedToAddress2Feedback.BoolValue);
                        _connectionStatusCheckTimer = new CTimer(PollConnectionStatus, null, 2000, 2000);
                    }
                    else
                    {
                        CrestronConsole.PrintLine(LogHeader + "ERROR: ExtenderEthernetReservedSigs is null!");
                    }
                }
            }
            else
            {
                CrestronConsole.PrintLine("ExtenderEthernetReservedSigs is not applicable for this type.");
            }

            try
            {
                //CrestronConsole.PrintLine("CrestronApp detected, getting all properties: {0}-{1}", this.UserInterface.Description, this.UserInterface.Name);
                foreach (var prop in this.UserInterface.GetType().GetProperties())
                {
                    try
                    {
                        var value = prop.GetValue(this.UserInterface);
                    }
                    catch
                    {
                        CrestronConsole.PrintLine("- {0} = [error retrieving value]", prop.Name);
                    }
                }

                var paramProjectName = this.UserInterface.GetType().GetProperty("ParameterProjectName");
                if (paramProjectName != null)
                {
                    var projectNameValue = paramProjectName.GetValue(this.UserInterface);
                    //CrestronConsole.PrintLine("ParameterProjectName before setting: {0}", projectNameValue);

                    var valueProperty = projectNameValue.GetType().GetProperty("Value");
                    if (valueProperty != null)
                    {
                        if (this.UserInterface.Description.ToUpper().Contains("IPHONE"))
                        {
                            valueProperty.SetValue(projectNameValue, "IPHONE-DARK");
                        }
                        else
                        {
                            valueProperty.SetValue(projectNameValue, "IPAD-DARK");
                        }

                        var afterValue = valueProperty.GetValue(projectNameValue);
                        CrestronConsole.PrintLine("ParameterProjectName.Value after setting: {0}", afterValue);
                    }
                    else
                    {
                        CrestronConsole.PrintLine("Value property not found on {0}", projectNameValue.GetType().Name);
                        foreach (var p in projectNameValue.GetType().GetProperties())
                        {
                            CrestronConsole.PrintLine("Available property: {0}", p.Name);
                        }
                    }
                }
                else
                {
                    CrestronConsole.PrintLine("ParameterProjectName property not found.");
                }
            }
            catch (Exception ex)
            {
                CrestronConsole.PrintLine("Error setting project name: " + ex.Message);
            }
        }

        public BasicTriListWithSmartObject RetrieveUiObject(string touchpanelType, uint deviceId)
        {
            try
            {
                string assemblyPath = Path.Combine(Directory.GetApplicationDirectory(), "Crestron.SimplSharpPro.UI.dll");
                this.TpAssembly = Assembly.LoadFrom(assemblyPath);
                string assembly = string.Format("Crestron.SimplSharpPro.UI.{0}", touchpanelType);
                CType cswitcher = this.TpAssembly.GetType(assembly);
                if (cswitcher == null)
                {
                    CrestronConsole.PrintLine(LogHeader + "Unable to find type: {0}", assembly);
                    CrestronConsole.PrintLine(LogHeader + "SDK version may be too old. Assembly version: {0}", this.TpAssembly.GetName().Version);
                    return null;
                }

                CType[] constructorTypes = new CType[] { typeof(uint), typeof(CrestronControlSystem) };
                ConstructorInfo cinfo = cswitcher.GetConstructor(constructorTypes);
                if (cinfo != null) { }
                //CrestronConsole.PrintLine("---cinfo.Attributes:{0} name:{1} reflected:{2} || ID{3}", cinfo.Attributes, cinfo.Name, cinfo.ReflectedType, deviceId);
                else
                    CrestronConsole.PrintLine("cinfo NULL");

                if (this.CS == null)
                {
                    CrestronConsole.PrintLine(LogHeader + "CrestronControlSystem (this.CS) is null");
                    return null;
                }

                var instance = (BasicTriListWithSmartObject)cinfo.Invoke(new object[] { deviceId, this.CS });
                return instance;
            }
            catch (Exception e)
            {
                ErrorLog.Error(LogHeader + "Unable to create TP: {0}\nInner Exception: {1}", e.Message, e.InnerException != null ? e.InnerException.Message : "No inner exception");
                CrestronConsole.PrintLine(LogHeader + "Unable to create TP: {0}\nInner Exception: {1}", e.Message, e.InnerException != null ? e.InnerException.Message : "No inner exception");
                return null;
            }
        }
        #endregion

        #region Connection Status
        private void RemoteAddressConnectionStatusChange(DeviceExtender currentDevice, SigEventArgs args)
        {
            CrestronConsole.PrintLine("~~~~Remote Address Connection Status Changed: {0} {1}", currentDevice, args.Sig.Number);

            var app = this.UserInterface as CrestronApp;
            if (app != null && _ethernetExtender != null)
            {
                CrestronConsole.PrintLine(LogHeader + "Connection Status - Address1: {0}, Address2: {1}",
                    app.ExtenderEthernetReservedSigs.ConnectedToAddress1Feedback?.BoolValue,
                    app.ExtenderEthernetReservedSigs.ConnectedToAddress2Feedback?.BoolValue);

                this.IsConnectedRemotely = app.ExtenderEthernetReservedSigs.ConnectedToAddress2Feedback?.BoolValue ?? false;
                CrestronConsole.PrintLine(LogHeader + "App {0} is {1} connected remotely",
                    this.Name, this.IsConnectedRemotely ? "now" : "NOT");
            }
        }

        /// <summary>DispatchMonitor source name for this panel's handlers.</summary>
        private string DiagSrc { get { return "TP-" + this.Number; } }

        private void ConnectionStatusChange(GenericBase currentDevice, OnlineOfflineEventArgs args)
        {
            int diagToken = Diagnostics.DispatchMonitor.Enter(DiagSrc, args.DeviceOnLine ? "ONLINE" : "OFFLINE");
            try { ConnectionStatusChangeCore(currentDevice, args); }
            finally { Diagnostics.DispatchMonitor.Exit(diagToken); }
        }

        private void ConnectionStatusChangeCore(GenericBase currentDevice, OnlineOfflineEventArgs args)
        {
            CrestronConsole.PrintLine(LogHeader + "Connection Status Changed: {0} {1}", currentDevice.Name, args.DeviceOnLine);
            this.OnlineSince = args.DeviceOnLine ? DateTime.Now : DateTime.MinValue;
            if (_parent != null)
            {
                // Every panel type, TSR-310s included: a remote or panel that connects just before a
                // TV turns on, with no press logged, is worth knowing about.
                _parent.UsageNote(string.Format("PANEL {0} {1} | on {2}",
                    args.DeviceOnLine ? "ONLINE " : "OFFLINE", _parent.PanelLabel(this.Number), _parent.RoomLabel(this.CurrentRoomNum)));
            }
            if (this.HTML_UI && _parent != null && _parent.panelHealth != null)
            {
                _parent.panelHealth.Taps.NoteOnline(this.Number, this.Name, args.DeviceOnLine);
            }
            // Starts a new wake for TsrRecovery (it reboots a stuck remote only on an idle wake).
            if (args.DeviceOnLine && this.TSR310 != null && _parent != null && _parent.tsrRecovery != null)
            {
                _parent.tsrRecovery.OnOnline(this);
            }
            if (args.DeviceOnLine)
            {
                try { ResyncMusicMenusOnFirstConnect(); }
                catch (Exception ex) { ErrorLog.Error("TP-{0} music menu resync failed: {1}", this.Number, ex.Message); }
            }

            // When the panel comes online, re-send all the initialization data
            if (args.DeviceOnLine && this.HTML_UI && _parent != null && ControlSystem.initComplete)
            {
                CrestronConsole.PrintLine(LogHeader + "Panel {0} came online - reinitializing data", this.Name);

                // Use a short delay to allow the connection to stabilize
                // Dispose previous reconnect timer if panel bounces rapidly
                if (_reconnectTimer != null)
                {
                    _reconnectTimer.Stop();
                    _reconnectTimer.Dispose();
                }
                _reconnectTimer = new CTimer(_ =>
                {
                    try
                    {
                        // Timed: this is the full re-send of the panel's state on every reconnect.
                        Diagnostics.DispatchMonitor.Run(DiagSrc, "StartupPanel (reconnect)", () => _parent.StartupPanel(this.Number.ToString()));
                    }
                    catch (Exception ex)
                    {
                        CrestronConsole.PrintLine(LogHeader + "Error reinitializing panel {0}: {1}", this.Name, ex.Message);
                    }
                }, 500);
            }
        }

        private void PollConnectionStatus(object userObject)
        {
            try
            {
                // Try CrestronApp first
                var crestronApp = this.UserInterface as CrestronApp;
                if (crestronApp != null && _ethernetExtender != null)
                {
                    bool isRemote = crestronApp.ExtenderEthernetReservedSigs.ConnectedToAddress2Feedback?.BoolValue ?? false;
                    if (this.IsConnectedRemotely != isRemote)
                    {
                        this.IsConnectedRemotely = isRemote;
                        CrestronConsole.PrintLine(LogHeader + "Connection status changed detected by polling: {0} is {1} connected remotely",
                            this.Name, isRemote ? "now" : "NOT");
                    }
                    return;
                }

                // Try CrestronOne
                var crestronOne = this.UserInterface as CrestronOne;
                if (crestronOne != null && _ethernetExtender != null)
                {
                    bool isRemote = crestronOne.ExtenderEthernet2ReservedSigs.ConnectedToAddress2Feedback?.BoolValue ?? false;
                    if (this.IsConnectedRemotely != isRemote)
                    {
                        this.IsConnectedRemotely = isRemote;
                        CrestronConsole.PrintLine(LogHeader + "Connection status changed detected by polling: {0} is {1} connected remotely",
                            this.Name, isRemote ? "now" : "NOT");
                    }
                    return;
                }

                // Only log if neither type matches and we have an extender (meaning we expected to poll)
                if (_ethernetExtender != null)
                {
                    CrestronConsole.PrintLine(LogHeader + "PollConnectionStatus: Unsupported UI type for {0}", this.Name);
                    // Stop the timer since this device type isn't supported for polling
                    _connectionStatusCheckTimer?.Stop();
                    _connectionStatusCheckTimer?.Dispose();
                    _connectionStatusCheckTimer = null;
                }
            }
            catch (Exception ex)
            {
                ErrorLog.Error(LogHeader + "Error in connection polling: {0}", ex.Message);
            }
        }
        #endregion

        #region Helper Classes
        public class TrackedValue<T>
        {
            public T Value { get; set; }

            public TrackedValue(T initialValue)
            {
                Value = initialValue;
            }
        }
        #endregion

        #region Utility Methods
        private string stripHTMLTags(string input)
        {
            return System.Text.RegularExpressions.Regex.Replace(input, "<.*?>", string.Empty);
        }

        public ushort calculateRampTime(ushort startValue, ushort endValue, ushort time)
        {
            ushort rampTime = 0;
            if (startValue > endValue)
            {
                rampTime = (ushort)((startValue - endValue) * time / 65535);
            }
            else
            {
                rampTime = (ushort)((endValue - startValue) * time / 65535);
            }
            return rampTime;
        }
        #endregion
    }
}
