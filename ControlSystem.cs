using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Crestron.SimplSharp;                          	// For Basic SIMPL# Classes
using System.Timers;
using Crestron.SimplSharpPro;                       	// For Basic SIMPL#Pro classes
using Crestron.SimplSharpPro.CrestronThread;        	// For Threading
using Crestron.SimplSharpPro.Diagnostics;		    	// For System Monitor Access
using Crestron.SimplSharpPro.DeviceSupport;         	// For Generic Device Support
using Crestron.SimplSharpPro.UI;
using Crestron.SimplSharp.CrestronIO;
using Crestron.SimplSharpPro.Lighting;
using Crestron.SimplSharpPro.EthernetCommunication;
using Newtonsoft.Json;
using Crestron.SimplSharp.CrestronDataStore;
using ACS_4Series_Template_V3.Music;
using System.Net;
using System.CodeDom.Compiler;
using Crestron.SimplSharpPro.AudioDistribution;
using ACS_4Series_Template_V3.UI;
using static Crestron.SimplSharpPro.Keypads.C2nLcdBXXBaseClass;
using ACS_4Series_Template_V3.Video;
using ACS_4Series_Template_V3.Climate;
using ACS_4Series_Template_V3.UserInterface;

namespace ACS_4Series_Template_V3
{
    /// <summary>
    /// Main ControlSystem class - split into partial classes for maintainability.
    /// - ControlSystem.cs: Core fields, constructor, initialization
    /// - ControlSystem.ConsoleCommands.cs: Console command methods
    /// - ControlSystem.SigHandlers.cs: EISC signal change handlers
    /// - ControlSystem.Navigation.cs: Floor/Zone/Room navigation
    /// - ControlSystem.Subsystems.cs: Subsystem selection and updates
    /// - ControlSystem.HomePageMusic.cs: Home page music zone methods
    /// </summary>
    public partial class ControlSystem : CrestronControlSystem
    {
        #region Fields

        // 0x8D (musicEISC3), 0x8F (videoEISC2), 0x91 (imageEISC) and 0x9C (VOLUMEEISC) were deleted
        // 2026-11-03; their live signals moved to 0x8B and 0x8E (join map in ControlSystem.Video.cs).
        public ThreeSeriesTcpIpEthernetIntersystemCommunications roomSelectEISC, subsystemEISC, musicEISC1, musicEISC2, videoEISC1, videoEISC3;
        public ThreeSeriesTcpIpEthernetIntersystemCommunications HVACEISC, lightingEISC, subsystemControlEISC, subsystemControlEISC2, securityEISC;
        // Camera popup: an external program says "show camera X on the panels now".
        // Far end is the VizioTVControl program (App03), which watches UniFi Protect for
        // doorbell rings / person detection. This program stays UniFi-agnostic — it only
        // receives "pop this camera by name". See Cameras/CameraManager.HandlePopupCommand.
        public ThreeSeriesTcpIpEthernetIntersystemCommunications cameraPopupEISC;
        private Configuration.ConfigManager config;
        public QuickActions.QuickActionXML quickActionXML;
        private static CCriticalSection configLock = new CCriticalSection();
        public NAX nax;
        public SWAMP swamp;
        public MusicSigChange musicSigChange;
        public VideoSigChange videoSigChange;
        public MusicSystemControl musicSystemControl;
        public VideoSystemControl videoSystemControl;
        public ChannelSettings channelSettings;
        public ClimateControl climateControl;
        public UserInterfaceControl userInterfaceControl;
        public QuickActions.QuickActionControl quickActionControl;
        public QuickActions.QuickActionManager quickActionManager;
        public Cameras.CameraManager cameraManager;
        public Diagnostics.PanelHealth panelHealth;
        // Remembers TV / music state across restarts and keeps the usage log. See AvState/AvStateManager.cs.
        public AvState.AvStateManager avState;

        // Relay between the Sonos controller in App03 and the HTML panels. Panels are registered
        // to THIS program, so App03 cannot reach them - see Sonos/SonosRelay.cs. This program
        // forwards strings and never parses them; all Sonos logic stays in App03.
        public Sonos.SonosRelay sonosRelay;
        public Intercom.IntercomManager intercomManager;

        // Bridge to the barcoAlchemy program (its media EISC, IPID 0xA1) and from there to the
        // theater's DCI server page and warming/cooling overlays. See Alchemy/AlchemyRelay.cs.
        public Alchemy.AlchemyRelay alchemyRelay;

        public static bool initComplete = false;
        public static bool NAXsystem = false;

        public ushort[] volumes = new ushort[100];

        public string IPaddress, httpPort, httpsPort;
        public SystemManager manager;
        private readonly uint appID;
        public List<ushort> roomList = new List<ushort>();
        public List<ushort> HomePageMusicRooms = new List<ushort>();
        public List<ushort> FavoriteRooms = new List<ushort>();
        private CTimer _favoriteSaveTimer;
        private static readonly string FavoritesFilePath = @"\NVRAM\favorites.json";
        public bool logging = false;

        public CTimer InitCompleteTimer;
        public static Timer xtimer;

        public ushort lastMusicSrc, lastSwitcherInput, lastSwitcherOutput;
        public CrestronApp app;
        private ConfigEditor.ConfigEditorServer _configEditorServer;
        // Backs the config up to removable media (USB/SD) after the Config Editor goes idle.
        public ConfigEditor.ConfigBackupManager ConfigBackup { get; private set; }
        public LightingScenario2Control lightingScenario2Control;
        public ShadesScenario2Control shadesScenario2Control;
        // Hourly unattended memory trace written to the error log. See Diagnostics/RamMonitor.cs
        // for how to read a sample line.
        public Diagnostics.RamMonitor RamMonitor { get; private set; }
        // App01 end of the ACSWatchdog heartbeat (EISC 0xC8). See Diagnostics/WatchdogLink.cs.
        public Diagnostics.WatchdogLink watchdogLink;
        public UI.TsrRecovery tsrRecovery;   // reboots a stuck TSR-310 over SSH (opt-in, UI/TsrRecovery.cs)

        #endregion

        #region Constructor

        /// <summary>
        /// ControlSystem Constructor. Starting point for the SIMPL#Pro program.
        /// Use the constructor to:
        /// * Initialize the maximum number of threads (max = 400)
        /// * Register devices
        /// * Register event handlers
        /// * Add Console Commands
        /// 
        /// Please be aware that the constructor needs to exit quickly; if it doesn't
        /// exit in time, the SIMPL#Pro program will exit.
        /// 
        /// You cannot send / receive data in the constructor
        /// </summary>
        public ControlSystem()
            : base()
        {
            // First, before any handler is registered: the flight recorder for the event threads.
            // See Diagnostics/DispatchMonitor.cs (30 BPT TLDM lock-up, 2026-11-19).
            try { Diagnostics.DispatchMonitor.Start(); }
            catch (Exception e) { ErrorLog.Error("DispatchMonitor failed to start: {0}", e.Message); }

            if (this.SupportsEthernet)
            {
                roomSelectEISC = new ThreeSeriesTcpIpEthernetIntersystemCommunications(0x89, "127.0.0.2", this);
                subsystemEISC = new ThreeSeriesTcpIpEthernetIntersystemCommunications(0x8A, "127.0.0.2", this);
                musicEISC1 = new ThreeSeriesTcpIpEthernetIntersystemCommunications(0x8B, "127.0.0.2", this);
                musicEISC2 = new ThreeSeriesTcpIpEthernetIntersystemCommunications(0x8C, "127.0.0.2", this);
                videoEISC1 = new ThreeSeriesTcpIpEthernetIntersystemCommunications(0x8E, "127.0.0.2", this);
                videoEISC3 = new ThreeSeriesTcpIpEthernetIntersystemCommunications(0x90, "127.0.0.2", this);
                subsystemControlEISC = new ThreeSeriesTcpIpEthernetIntersystemCommunications(0x9D, "127.0.0.2", this);
                subsystemControlEISC2 = new ThreeSeriesTcpIpEthernetIntersystemCommunications(0x9E, "127.0.0.2", this);
                // 0xC0 is clear of everything: this program uses 0x89-0x8C, 0x8E, 0x90, 0x9A-0x9B, 0x9D-0x9E and
                // 0xB2-0xB4, and the VizioTVControl program's own EISC is 0xAF.
                cameraPopupEISC = new ThreeSeriesTcpIpEthernetIntersystemCommunications(0xC0, "127.0.0.2", this);
                sonosRelay = new Sonos.SonosRelay(this);
                nax = new NAX(this);
                swamp = new SWAMP(this);
                musicSystemControl = new MusicSystemControl(this);
                videoSystemControl = new VideoSystemControl(this);
                channelSettings = new ChannelSettings(this);
                climateControl = new ClimateControl(this);
                userInterfaceControl = new UserInterfaceControl(this);
                quickActionControl = new QuickActions.QuickActionControl(this);
                quickActionManager = new QuickActions.QuickActionManager(this);
                cameraManager = new Cameras.CameraManager(this);
                panelHealth = new Diagnostics.PanelHealth(this);
                avState = new AvState.AvStateManager(this);
                intercomManager = new Intercom.IntercomManager(this);
                alchemyRelay = new Alchemy.AlchemyRelay(this);
                musicSigChange = new MusicSigChange(this);
                videoSigChange = new VideoSigChange(this);

                watchdogLink = new Diagnostics.WatchdogLink(this);
                tsrRecovery = new UI.TsrRecovery(this);

                roomSelectEISC.SigChange += Diagnostics.DispatchMonitor.Wrap("EISC 89 roomSelect", MainsigChangeHandler);
                subsystemEISC.SigChange += Diagnostics.DispatchMonitor.Wrap("EISC 8A subsystem", SubsystemSigChangeHandler);
                musicEISC1.SigChange += Diagnostics.DispatchMonitor.Wrap("EISC 8B music1", musicSigChange.Music1SigChangeHandler);
                musicEISC2.SigChange += Diagnostics.DispatchMonitor.Wrap("EISC 8C music2", musicSigChange.Music2SigChangeHandler);
                videoEISC1.SigChange += Diagnostics.DispatchMonitor.Wrap("EISC 8E video1", videoSigChange.Video1SigChangeHandler);
                videoEISC3.SigChange += Diagnostics.DispatchMonitor.Wrap("EISC 90 video3", videoSigChange.Video3SigChangeHandler);
                cameraPopupEISC.SigChange += Diagnostics.DispatchMonitor.Wrap("EISC C0 cameraPopup", CameraPopupSigChangeHandler);

                // Digitals 1001-1100 / 1101-1200 are the per-panel "current subsystem is video /
                // audio" flags SIMPL binds each panel's volume with. They are mutually exclusive, so
                // BOTH low is an impossible state - yet that is exactly what the whole bank reads
                // after this EISC drops and reconnects, or after the SIMPL side restarts: the far end
                // resets to defaults and nothing re-drives it, leaving every panel unbound until
                // someone navigates it by hand. Re-drive the whole bank on every online transition.
                videoEISC1.OnlineStatusChange += Diagnostics.DispatchMonitor.Wrap("EISC 8E video1", (dev, onlineArgs) =>
                {
                    if (!onlineArgs.DeviceOnLine) return;
                    try
                    {
                        RefreshAllVolumeSubsystemFlags();
                        CrestronConsole.PrintLine("videoEISC1 (0x8E) ONLINE - re-drove volume subsystem flags for {0} panels",
                            manager != null ? manager.touchpanelZ.Count : 0);
                    }
                    catch (Exception ex) { CrestronConsole.PrintLine("videoEISC1 online refresh error: {0}", ex.Message); }
                });

                // The zone and NAX source names used to go out only when SIMPL asked for them
                // (0x8D digital 1). Send them whenever the link comes up instead, so a restarted
                // SIMPL program gets them without asking; they are also sent at the end of init.
                musicEISC1.OnlineStatusChange += Diagnostics.DispatchMonitor.Wrap("EISC 8B music1", (dev, onlineArgs) =>
                {
                    if (!onlineArgs.DeviceOnLine || manager == null || musicSystemControl == null) return;
                    musicSystemControl.RequestMusicSources();
                });

                // Both ends of the 0xC0 link report their view of it. App03 reporting the link
                // down is only readable if App03 is the half that is still alive — so this end
                // reports it too, and the two lines together say which program went away.
                cameraPopupEISC.OnlineStatusChange += Diagnostics.DispatchMonitor.Wrap("EISC C0 cameraPopup", (dev, onlineArgs) =>
                {
                    string msg = onlineArgs.DeviceOnLine
                        ? "Cameras: App03 link (EISC 0xC0) ONLINE - doorbell popups can arrive"
                        : "Cameras: App03 link (EISC 0xC0) OFFLINE - NO doorbell popups will arrive (is VizioTVControl running?)";
                    CrestronConsole.PrintLine(msg);
                    try { ErrorLog.Notice(msg); } catch { }
                    // Arms the replay window: the EISC re-asserts App03's LAST payload on link-up.
                    if (onlineArgs.DeviceOnLine && cameraManager != null) { cameraManager.NoteLinkOnline(); }
                });

                if (roomSelectEISC.Register() != eDeviceRegistrationUnRegistrationResponse.Success)
                    ErrorLog.Error("roomSelectEISC failed registration. Cause: {0}", roomSelectEISC.RegistrationFailureReason);
                if (subsystemEISC.Register() != eDeviceRegistrationUnRegistrationResponse.Success)
                    ErrorLog.Error("subsystemEISC failed registration. Cause: {0}", subsystemEISC.RegistrationFailureReason);
                if (musicEISC1.Register() != eDeviceRegistrationUnRegistrationResponse.Success)
                    ErrorLog.Error("musicEISC1 failed registration. Cause: {0}", musicEISC1.RegistrationFailureReason);
                if (musicEISC2.Register() != eDeviceRegistrationUnRegistrationResponse.Success)
                    ErrorLog.Error("musicEISC2 failed registration. Cause: {0}", musicEISC2.RegistrationFailureReason);
                if (videoEISC1.Register() != eDeviceRegistrationUnRegistrationResponse.Success)
                    ErrorLog.Error("videoEISC1 failed registration. Cause: {0}", videoEISC1.RegistrationFailureReason);
                if (videoEISC3.Register() != eDeviceRegistrationUnRegistrationResponse.Success)
                    ErrorLog.Error("videoEISC3 failed registration. Cause: {0}", videoEISC3.RegistrationFailureReason);
                if (cameraPopupEISC.Register() != eDeviceRegistrationUnRegistrationResponse.Success)
                    ErrorLog.Error("cameraPopupEISC failed registration. Cause: {0}", cameraPopupEISC.RegistrationFailureReason);
                if (subsystemControlEISC.Register() != eDeviceRegistrationUnRegistrationResponse.Success)
                    ErrorLog.Error("subsystemControlEISC failed registration. Cause: {0}", subsystemControlEISC.RegistrationFailureReason);
                if (subsystemControlEISC2.Register() != eDeviceRegistrationUnRegistrationResponse.Success)
                    ErrorLog.Error("subsystemControlEISC2 failed registration. Cause: {0}", subsystemControlEISC2.RegistrationFailureReason);
                subsystemControlEISC.SigChange += Diagnostics.DispatchMonitor.Wrap("EISC 9D subsystemControl", this.subysystemControl_SigChange);
                subsystemControlEISC2.SigChange += Diagnostics.DispatchMonitor.Wrap("EISC 9E subsystemControl2", this.subysystemControl_SigChange);
            }
            try
            {
                Thread.MaxNumberOfUserThreads = 20;

                CrestronEnvironment.SystemEventHandler += new SystemEventHandler(ControlSystem_ControllerSystemEventHandler);
                CrestronEnvironment.ProgramStatusEventHandler += new ProgramStatusEventHandler(ControlSystem_ControllerProgramEventHandler);
                CrestronEnvironment.EthernetEventHandler += new EthernetEventHandler(ControlSystem_ControllerEthernetEventHandler);
                this.appID = InitialParametersClass.ApplicationNumber;

                // Register console commands
                RegisterConsoleCommands();

                // Start the hourly memory trace here rather than in InitializeSystem so it still
                // runs (and still captures a boot baseline) if initialization throws.
                RamMonitor = new Diagnostics.RamMonitor(this);
                RamMonitor.Start();

                CrestronConsole.PrintLine("starting program {0}", this.ProgramNumber);
            }
            catch (Exception e)
            {
                ErrorLog.Error("Error in the constructor: {0}", e.Message);
            }
        }

        private void RegisterConsoleCommands()
        {
            CrestronConsole.AddNewConsoleCommand(ReinitializeSystem, "reloadjson", "reload the json file", ConsoleAccessLevelEnum.AccessOperator);
            // Help string must stay under 79 bytes (see project note on AddNewConsoleCommand).
            CrestronConsole.AddNewConsoleCommand(IrTapCommand, "irtap", "set IR volume tap ms live; irtap off to revert", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(TestingPageNumber, "currentpage", "set the page number for all panels", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(ReportHVAC, "reporthvac", "show current temps for all rooms", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(ReportQuickAction, "reportquick", "show sources for quick action", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(TestWriteXML, "testwrite", "test writing to the xml file", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(ReportIP, "reportip", "report ip information", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(ReportHome, "reporthome", "report home image path", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(numFloors, "numFloors", "change the number of floors", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(numZones, "numZones", "change the number of zones", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(StartupPanelCommand, "startuppanels", "startup the panels", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(EnableLogging, "logging", "verbose diagnostics: logging on|off (off by default)", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(ReportAlchemy, "reportalchemy", "show the barcoAlchemy relay state", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(ReloadAlchemyConfig, "alchemyconfig", "re-read \\NVRAM\\alchemyConfig.json", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(ForceAlchemyOverlay, "alchemyoverlay", "force the theater overlay: alchemyoverlay warm|cool|off [tp]", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(BarcoTestModeCommand, "barcotestmode", "theater test mode, no dowser for 1h: barcotestmode [exit|status]", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(QueryLights, "querylights", "report the status of lights in all rooms", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(TestImageUrl, "testimage", "send test image URL to TP 3 and 6. Usage: testimage <url>", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(Diagnostics.PanelHealth.ImageLogCommand, "imglog", "room image load log: imglog on|off (off by default)", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(BackupConfigNow, "backupconfig", "back up config to removable media now", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(
                (s) =>
                {
                    CrestronConsole.PrintLine(
                        "Git Commit: {0}\r\nGit Branch: {1}\r\nGit Date: {2}",
                        ACS_4Series_Template_V3.GitVersionInfo.CommitHash,
                        ACS_4Series_Template_V3.GitVersionInfo.Branch,
                        ACS_4Series_Template_V3.GitVersionInfo.CommitDate
                    );
                },
                "gitinfo",
                "Displays the current Git commit, branch, and date for this build.",
                ConsoleAccessLevelEnum.AccessOperator
            );
            CrestronConsole.AddNewConsoleCommand(ReportMemory, "gcmem", "report managed heap; 'gcmem collect' forces a GC and reports reclaimed bytes", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(ReportSubscriptionCounts, "subcounts", "report per-room event subscriber counts to localize a handler leak", ConsoleAccessLevelEnum.AccessOperator);
            // Help string must stay under 79 bytes or AddNewConsoleCommand throws and the command
            // silently never registers ("Bad or Incomplete Command" when you try to run it).
            CrestronConsole.AddNewConsoleCommand(RamLogCommand, "ramlog", "sample RAM now; 'ramlog 15' every 15 min; 'ramlog off' stops", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(ShadeStatusCommand, "shadestatus", "shade status text from lighting; 'shadestatus log on|off'", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(LutronRelayCommand, "lutron", "run a Lutron program command, e.g. 'lutron shadestatus'", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(s => Diagnostics.ConfigValidator.Report(this, null), "checkconfig", "list config numbers that don't resolve (rooms, scenarios, displays)", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(
                (s) =>
                {
                    if (cameraManager == null)
                    {
                        CrestronConsole.PrintLine("Cameras: manager not initialized");
                        return;
                    }
                    cameraManager.Reload();
                },
                "reloadcameras",
                "re-read \\NVRAM\\cameraConfig.json and re-push catalog to all panels",
                ConsoleAccessLevelEnum.AccessOperator
            );
            // Per-camera / per-panel tallies of how often a stream actually reached a
            // picture. The CAMSTREAM console lines say what happened once; this says how
            // often — which is the only way to tell a degrading system from a bad night.
            // Help string stays under 79 bytes (see the note above).
            CrestronConsole.AddNewConsoleCommand(
                (s) =>
                {
                    if (cameraManager == null)
                    {
                        CrestronConsole.PrintLine("Cameras: manager not initialized");
                        return;
                    }
                    cameraManager.PrintStats(s);
                },
                "camerastats",
                "stream success/fail tallies; 'camerastats clear' resets",
                ConsoleAccessLevelEnum.AccessOperator
            );
            // Rings the chime with no doorbell press. The webview's autoplay rule can only be
            // exercised on real panel hardware, and a trip to the front door per attempt is a
            // poor way to test it. Help string under 79 bytes.
            CrestronConsole.AddNewConsoleCommand(
                (s) =>
                {
                    if (cameraManager == null)
                    {
                        CrestronConsole.PrintLine("Cameras: manager not initialized");
                        return;
                    }
                    cameraManager.TestChime();
                },
                "testchime",
                "ring the doorbell chime on the panels, no doorbell needed",
                ConsoleAccessLevelEnum.AccessOperator
            );
            // Reload an HTML panel's web page WITHOUT rebooting the panel. When camera video
            // dies, try this before a reboot: fixed by a reload means the fault is in the HTML
            // project, not the panel's native video stack. Help strings under 79 bytes.
            CrestronConsole.AddNewConsoleCommand(
                (s) =>
                {
                    ushort tp;
                    if (panelHealth == null || string.IsNullOrEmpty(s) || !ushort.TryParse(s.Trim(), out tp))
                    {
                        CrestronConsole.PrintLine("usage: reloadpanel <tp number>   (0 = all online HTML panels)");
                        return;
                    }
                    panelHealth.SendCommand(tp, "reload");
                },
                "reloadpanel",
                "reload a panel's HTML page, no reboot: reloadpanel <tp>",
                ConsoleAccessLevelEnum.AccessOperator
            );
            // Auto video-lockup recovery status, or restart a panel's project now (the remedy
            // proven 2026-10-28; reloadpanel is not enough). Help string under 79 bytes.
            CrestronConsole.AddNewConsoleCommand(
                (s) =>
                {
                    if (cameraManager == null)
                    {
                        CrestronConsole.PrintLine("Cameras: manager not initialized");
                        return;
                    }
                    cameraManager.RecoveryCommand(s);
                },
                "panelrecovery",
                "video lockup recovery; 'panelrecovery restart|reboot <tp>' acts now",
                ConsoleAccessLevelEnum.AccessOperator
            );
            CrestronConsole.AddNewConsoleCommand(
                (s) =>
                {
                    if (panelHealth == null) { return; }
                    // No argument: the summary from the latest reports (no panel traffic).
                    // A number: ask that panel (0 = every online HTML panel) to report now.
                    if (string.IsNullOrEmpty(s) || s.Trim().Length == 0) { panelHealth.PrintSummary(); return; }
                    ushort tp;
                    if (!ushort.TryParse(s.Trim(), out tp))
                    {
                        CrestronConsole.PrintLine("usage: panelmem            summary of every HTML panel");
                        CrestronConsole.PrintLine("       panelmem <tp>|0     ask a panel (0 = all online) to report now");
                        return;
                    }
                    panelHealth.SendCommand(tp, "report");
                },
                "panelmem",
                "HTML panel health: panelmem = summary, panelmem <tp> (0=all) = report",
                ConsoleAccessLevelEnum.AccessOperator
            );
            // Per-tap trace from HTML panels - for presses that do nothing. Diagnostics/TapTrace.cs
            // explains the lines; everything lands in User/taptrace/taptrace-yyyyMMdd.log.
            // Both settings are kept by PanelHealth and put back after a page reload.
            AddPanelOnOffCommand("tracetaps", "trace-on", "trace-off",
                "trace HTML panel taps (kept over reloads): tracetaps [<tp> on|off]");
            AddPanelOnOffCommand("btnreset", "btnreset-on", "btnreset-off",
                "panel stuck-button cleanup: btnreset [<tp> on|off]");
            CrestronConsole.AddNewConsoleCommand(
                (s) =>
                {
                    ushort tp;
                    if (panelHealth == null || string.IsNullOrEmpty(s) || !ushort.TryParse(s.Trim(), out tp))
                    {
                        CrestronConsole.PrintLine("usage: tapdump <tp number>   (0 = all online HTML panels)");
                        return;
                    }
                    // Wake first: a sleeping TST-1080's page timers are frozen, and the dump is
                    // paced by a timer - it sends one entry and then waits for the screen to wake.
                    foreach (var kv in manager.touchpanelZ)
                    {
                        if ((tp == 0 || kv.Key == tp) && kv.Value != null && kv.Value.HTML_UI
                            && kv.Value.UserInterface != null && kv.Value.UserInterface.IsOnline)
                        {
                            kv.Value.WakePanel("tapdump");
                        }
                    }
                    panelHealth.SendCommand(tp, "trace-dump");
                },
                "tapdump",
                "replay a panel's on-panel tap buffer: tapdump <tp>",
                ConsoleAccessLevelEnum.AccessOperator
            );
            CrestronConsole.AddNewConsoleCommand(
                (s) =>
                {
                    int lines = 40;
                    if (!string.IsNullOrEmpty(s)) { int.TryParse(s.Trim(), out lines); }
                    if (panelHealth != null) { panelHealth.Taps.PrintTail(lines > 0 ? lines : 40); }
                },
                "taplog",
                "tail today's tap trace file: taplog [lines]",
                ConsoleAccessLevelEnum.AccessOperator
            );
            CrestronConsole.AddNewConsoleCommand(
                (s) =>
                {
                    if (panelHealth == null) { return; }
                    panelHealth.Taps.Mark(string.IsNullOrEmpty(s) ? "mark" : s.Trim());
                    CrestronConsole.PrintLine("[TAP] marked");
                },
                "tapmark",
                "write a note into the tap trace log: tapmark <text>",
                ConsoleAccessLevelEnum.AccessOperator
            );
            // TV / music state that survives restarts, and the usage log (AvState/AvStateManager.cs).
            CrestronConsole.AddNewConsoleCommand(
                (s) => { if (avState != null) { avState.PrintState(); } },
                "avstate",
                "TV/music state the program remembers across restarts",
                ConsoleAccessLevelEnum.AccessOperator
            );
            CrestronConsole.AddNewConsoleCommand(
                (s) =>
                {
                    int lines = 40;
                    if (!string.IsNullOrEmpty(s)) { int.TryParse(s.Trim(), out lines); }
                    if (avState != null) { avState.PrintUsageTail(lines > 0 ? lines : 40); }
                },
                "usagelog",
                "tail today's TV/music usage log: usagelog [lines]",
                ConsoleAccessLevelEnum.AccessOperator
            );
            // Wake panels remotely (screensaver off + backlight on, the same wake the doorbell
            // and intercom use). By TP number, by panel type, or all.
            CrestronConsole.AddNewConsoleCommand(
                WakePanelsCommand,
                "wakepanel",
                "wake panels: wakepanel <tp number | all | type e.g. tst1080>",
                ConsoleAccessLevelEnum.AccessOperator
            );
            // Help text stays well under 79 bytes — AddNewConsoleCommand throws above
            // that and the throw is swallowed, so the command just never registers.
            CrestronConsole.AddNewConsoleCommand(
                (s) =>
                {
                    if (intercomManager == null)
                    {
                        CrestronConsole.PrintLine("Intercom: manager not initialized");
                        return;
                    }
                    intercomManager.Reload();
                },
                "reloadintercom",
                "re-read \\NVRAM\\intercomConfig.json and re-push to all panels",
                ConsoleAccessLevelEnum.AccessOperator
            );
            CrestronConsole.AddNewConsoleCommand(
                (s) =>
                {
                    // On-demand version of the startup extender dump. The boot dump scrolls
                    // past, and you only need it once a control turns out not to work — at
                    // which point a restart is the last thing you want.
                    ushort only = 0;
                    if (!string.IsNullOrEmpty(s)) { ushort.TryParse(s.Trim(), out only); }
                    foreach (var kv in manager.touchpanelZ)
                    {
                        if (kv.Value == null) { continue; }
                        if (only > 0 && kv.Key != only) { continue; }
                        try { kv.Value.DumpVoipDiagnostics(); }
                        catch (Exception ex)
                        {
                            CrestronConsole.PrintLine("intercomdump TP-{0} failed: {1}", kv.Key, ex.Message);
                        }
                    }
                },
                "intercomdump",
                "dump VOIP/audio extender members: intercomdump [tp number]",
                ConsoleAccessLevelEnum.AccessOperator
            );
            // Fires the camera-popup path with no external trigger involved, so the ACS half
            // is testable on its own before the UniFi watcher exists. Accepts an optional
            // quoted name for cameras with spaces.
            CrestronConsole.AddNewConsoleCommand(
                (s) =>
                {
                    if (cameraManager == null)
                    {
                        CrestronConsole.PrintLine("Cameras: manager not initialized");
                        return;
                    }
                    string name = (s ?? string.Empty).Trim().Trim('"');
                    if (name.Length == 0)
                    {
                        CrestronConsole.PrintLine("usage: popupcamera <camera name>");
                        return;
                    }
                    cameraManager.PopupCameraOnAllPanels(name, "manual");
                },
                "popupcamera",
                "show a camera on all HTML panels: popupcamera <name>",
                ConsoleAccessLevelEnum.AccessOperator
            );

            // Exercises the intercom VIDEO WINDOW with no call involved. The door video is
            // the unfinished half of this subsystem and every way it fails needs eyes on a
            // real panel — without this, each look costs a walk to the door and a button
            // press, and the ring is over before you have finished looking.
            //
            //   intercomvideo 12                 configured url -> TP-12, page opens
            //   intercomvideo 12 rtsp://a/b      an explicit url (isolates 2N vs. program)
            //   intercomvideo 12 off             clear the url, leave the page up
            //   intercomvideo                    all HTML panels, configured url
            CrestronConsole.AddNewConsoleCommand(
                (s) =>
                {
                    if (intercomManager == null)
                    {
                        CrestronConsole.PrintLine("Intercom: manager not initialized");
                        return;
                    }
                    string[] parts = (s ?? string.Empty).Trim().Split(new[] { ' ' }, 2,
                        StringSplitOptions.RemoveEmptyEntries);

                    // `status` first: it must not be mistaken for a panel number and start
                    // pushing streams at panels, which is the opposite of what someone
                    // asking "who is holding a session?" wants.
                    if (parts.Length > 0 &&
                        parts[0].Trim().Equals("status", StringComparison.OrdinalIgnoreCase))
                    {
                        intercomManager.ReportVideoHolders();
                        return;
                    }

                    ushort only = 0;
                    string url = null;
                    if (parts.Length > 0) { ushort.TryParse(parts[0], out only); }
                    if (parts.Length > 1) { url = parts[1].Trim().Trim('"'); }
                    // "off" is spelled out rather than being an empty argument, so clearing
                    // the url can never be something you did by accident.
                    if (url != null && url.Equals("off", StringComparison.OrdinalIgnoreCase))
                    {
                        url = string.Empty;
                    }
                    intercomManager.TestVideo(only, url);
                },
                "intercomvideo",
                "door video: intercomvideo [tp|status] [url|off]",
                ConsoleAccessLevelEnum.AccessOperator
            );

            // Fires the VOIP extender's Preview() — the last unexplored video lead on this
            // hardware. Run it DURING a live call; there is nothing to preview when idle.
            // Watch the PANEL, not the console: it takes no arguments and returns nothing,
            // so whatever it does happens on the panel itself.
            CrestronConsole.AddNewConsoleCommand(
                (s) =>
                {
                    ushort only = 0;
                    if (!string.IsNullOrEmpty(s)) { ushort.TryParse(s.Trim(), out only); }
                    foreach (var kv in manager.touchpanelZ)
                    {
                        if (kv.Value == null || !kv.Value.HasVoip) { continue; }
                        if (only > 0 && kv.Key != only) { continue; }
                        CrestronConsole.PrintLine("intercompreview TP-{0}: {1}",
                            kv.Key, kv.Value.VoipPreview() ? "fired - watch the panel" : "no Preview member");
                    }
                },
                "intercompreview",
                "fire the VOIP extender Preview(): intercompreview [tp]",
                ConsoleAccessLevelEnum.AccessOperator
            );

            // Reports / sets Do Not Disturb per panel.
            //
            // WHY THIS IS NOT JUST A CONVENIENCE: DND is PER PANEL and every panel in the
            // 2N's call group answers the same call. One panel left on DND declines the
            // call instantly, and a SIP decline reaches the door as BUSY - so a single
            // forgotten panel makes the doorbell sound busy for the whole house even though
            // the other panels ring perfectly. Diagnosed exactly that way on 2026-08-06:
            // TP-1 sat at dnd=1 and emitted a `term` pulse ~300ms before TP-12 rang.
            //
            // The extender exposes DoNotDisturb() as a TOGGLE with no absolute set, so
            // reaching a known state means reading the feedback first - which is the whole
            // reason this is worth a command rather than "go and press the button".
            CrestronConsole.AddNewConsoleCommand(
                (s) =>
                {
                    string[] parts = (s ?? string.Empty).Trim().Split(new[] { ' ' },
                        StringSplitOptions.RemoveEmptyEntries);
                    ushort only = 0;
                    string want = null;
                    if (parts.Length > 0) { ushort.TryParse(parts[0], out only); }
                    if (parts.Length > 1) { want = parts[1].Trim().ToLower(); }
                    if (want != null && want != "on" && want != "off")
                    {
                        CrestronConsole.PrintLine("usage: intercomdnd [tp] [on|off]");
                        return;
                    }

                    foreach (var kv in manager.touchpanelZ)
                    {
                        var tp = kv.Value;
                        if (tp == null || !tp.HasVoip) { continue; }
                        if (only > 0 && kv.Key != only) { continue; }

                        bool isOn = intercomManager != null && intercomManager.IsDnd(kv.Key);
                        // The panel's own flag is reported alongside ours purely as a
                        // health check: software DND forces it off, so anything other
                        // than `native=off` means a panel is still able to decline calls
                        // on the whole house's behalf.
                        bool nativeOn = tp.VoipDndActive;

                        // Repair it on sight. A stuck native flag is the whole-house busy
                        // bug, so the command that REPORTS it should also fix it — waiting
                        // for the next call to clear it means the next call is the one that
                        // busies the door.
                        if (nativeOn && intercomManager != null)
                        {
                            intercomManager.ClearNativeDnd(kv.Key);
                        }

                        if (want == null)
                        {
                            CrestronConsole.PrintLine("TP-{0} DND {1}   (native={2}){3}", kv.Key,
                                isOn ? "ON" : "off",
                                nativeOn ? "ON" : "off",
                                nativeOn ? "  <- NATIVE DND WAS SET (declines calls, door hears BUSY) - clearing it now, re-run to confirm" : "");
                            continue;
                        }

                        bool target = (want == "on");
                        if (isOn == target)
                        {
                            CrestronConsole.PrintLine("TP-{0} DND already {1}", kv.Key, isOn ? "ON" : "off");
                            continue;
                        }
                        if (intercomManager != null) { intercomManager.SetDnd(kv.Key, target); }
                    }
                },
                "intercomdnd",
                "DND per panel: intercomdnd [tp] [on|off]; bare = report",
                ConsoleAccessLevelEnum.AccessOperator
            );

            // Per-event raw VOIP sig logging, off by default because it buries other console
            // output on this fleet. See IntercomManager.RawSigLogging.
            CrestronConsole.AddNewConsoleCommand(
                (s) =>
                {
                    string arg = (s ?? string.Empty).Trim().ToLower();
                    if (arg == "on") { Intercom.IntercomManager.RawSigLogging = true; }
                    else if (arg == "off") { Intercom.IntercomManager.RawSigLogging = false; }
                    else if (arg.Length > 0) { CrestronConsole.PrintLine("usage: intercomraw on|off"); return; }
                    CrestronConsole.PrintLine("intercom raw sig logging is {0}",
                        Intercom.IntercomManager.RawSigLogging ? "ON" : "off");
                },
                "intercomraw",
                "per-event raw VOIP sig logging: intercomraw on|off",
                ConsoleAccessLevelEnum.AccessOperator
            );

            // ── Console bridge to the UniFi watcher in App03 (VizioTVControl) ──────────
            //
            // WHY THIS EXISTS: console commands registered by App03 are NOT reachable from
            // the processor's prompt — only App01's are. Typing `unifi status` there gives
            // "Bad or Incomplete Command" even though the command registered successfully in
            // App03 (verified: its constructor runs past every registration, both its EISCs
            // come up, and it reports no registration failures). So the command TEXT is
            // forwarded over the 0xC0 EISC and executed on the App03 side.
            //
            // Output needs no bridging: App03's CrestronConsole.PrintLine output DOES reach an
            // attached session — its boot lines are visible — so its replies simply print.
            //
            // Carried as "<seq>|<command text>" rather than JSON: the payload is arbitrary
            // free text (an API key, a camera name with spaces) and a plain separator cannot
            // be broken by a character that would need escaping. `seq` is here for the same
            // reason as on serial 1 — re-sending an identical serial raises no sig change, so
            // without it the same command could never be run twice.
            CrestronConsole.AddNewConsoleCommand(
                (s) => SendUnifiCommand(s),
                "unifi",
                "UniFi doorbell (App03). Run 'unifi' alone for subcommands",
                ConsoleAccessLevelEnum.AccessOperator
            );

            // Same bridge, same reason, for the Sonos zone controller in App03. Serial 3 on the
            // 0xC0 EISC; serial 2 is the UniFi relay above.
            CrestronConsole.AddNewConsoleCommand(
                (s) => SendSonosCommand(s),
                "sonos",
                "Sonos zones (App03). Run 'sonos' alone for subcommands",
                ConsoleAccessLevelEnum.AccessOperator
            );

            // Flight recorder for the event threads (Diagnostics/DispatchMonitor.cs).
            CrestronConsole.AddNewConsoleCommand(
                (s) => DiagCommand(s),
                "diag",
                "handler flight recorder: diag | diag dump",
                ConsoleAccessLevelEnum.AccessOperator
            );

            // ACSWatchdog (another slot) status and its kill switch. Watchdog/README.md.
            CrestronConsole.AddNewConsoleCommand(
                (s) => WatchdogCommand(s),
                "wdog",
                "watchdog: wdog | wdog off | wdog on | wdog clear",
                ConsoleAccessLevelEnum.AccessOperator
            );

            // Stuck TSR-310 reboot over SSH (UI/TsrRecovery.cs). Help text must stay < 79 bytes.
            CrestronConsole.AddNewConsoleCommand(
                (s) => { if (tsrRecovery != null) tsrRecovery.Command(s); },
                "tsrreboot",
                "stuck TSR-310 reboot: tsrreboot [setup|on|off|now <tp>]",
                ConsoleAccessLevelEnum.AccessOperator
            );
        }

        /// <summary>
        /// Sequence number stamped on each relayed command. SEEDED FROM THE CLOCK, not 0.
        ///
        /// ⚠ App03 drops any payload whose seq equals the last one it saw — that is its
        /// EISC link-up replay guard, and it has to keep working. But a counter that restarts
        /// at 1 on every App01 restart COLLIDES with that guard: restart App01, type one
        /// `unifi` command (App03 records seq 1), redeploy App01, type another — it goes out
        /// as seq 1 again and App03 silently discards it. The console shows "unifi -> App03"
        /// and then nothing, which is indistinguishable from a dead link or a dead watcher.
        /// Observed exactly that way after a day of App01 redeploys.
        ///
        /// A clock-derived seed can never repeat across a restart, so the guard only ever
        /// fires on a real replay.
        /// </summary>
        private int unifiCmdSeq = (int)(DateTime.Now.Ticks / TimeSpan.TicksPerSecond % 1000000);

        /// <summary>
        /// `wakepanel 3` wakes TP-3; `wakepanel tst1080` / `wakepanel tsr310` every panel of
        /// that type (matched against the panel class, ignoring case and dashes, so "TST-1080"
        /// and "tsw" work too); `wakepanel all` every panel. One result line per panel.
        /// A TSR-310 that has gone to sleep usually drops off Wi-Fi as well - it shows as
        /// offline here and cannot be woken from the processor.
        /// </summary>
        private void WakePanelsCommand(string args)
        {
            string arg = (args ?? "").Trim();
            if (arg.Length == 0)
            {
                CrestronConsole.PrintLine("usage: wakepanel <tp number | all | type e.g. tst1080, tsr310, tsw1070>");
                return;
            }

            ushort tpNumber;
            bool byNumber = ushort.TryParse(arg, out tpNumber);
            bool all = arg.Equals("all", StringComparison.OrdinalIgnoreCase);
            string typeKey = NormalizePanelType(arg);

            int matched = 0, woke = 0;
            foreach (var kv in manager.touchpanelZ)
            {
                UI.TouchpanelUI tp = kv.Value;
                if (tp == null) { continue; }
                bool match = all
                    || (byNumber && kv.Key == tpNumber)
                    || (!byNumber && NormalizePanelType(tp.Type).Contains(typeKey));
                if (!match) { continue; }
                matched++;

                string who = string.Format("TP-{0} {1} ({2})", kv.Key, tp.Name, tp.Type);
                if (tp.UserInterface == null || !tp.UserInterface.IsOnline)
                {
                    CrestronConsole.PrintLine("  {0}: offline - not sent", who);
                    continue;
                }
                // The panel's real address. ipt -t is no help here: every panel shows
                // as a Gway at 127.0.0.1, so this is the only place the program sees it.
                try
                {
                    var ips = new List<string>();
                    foreach (var c in tp.UserInterface.ConnectedIpList)
                    {
                        if (c != null && !string.IsNullOrEmpty(c.DeviceIpAddress)) { ips.Add(c.DeviceIpAddress); }
                    }
                    who += " ip " + (ips.Count > 0 ? string.Join(", ", ips.ToArray()) : "unknown");
                }
                catch (Exception ex) { who += " ip error: " + ex.Message; }
                try
                {
                    if (tp.WakePanel("console"))
                    {
                        woke++;
                        CrestronConsole.PrintLine("  {0}: wake sent", who);
                    }
                    else
                    {
                        CrestronConsole.PrintLine("  {0}: no wake command on this panel type", who);
                    }
                }
                catch (Exception ex)
                {
                    CrestronConsole.PrintLine("  {0}: wake failed - {1}", who, ex.Message);
                }
            }

            CrestronConsole.PrintLine(matched == 0
                ? string.Format("wakepanel: no panel matched '{0}'", arg)
                : string.Format("wakepanel: {0} of {1} matching panel(s) sent a wake", woke, matched));
        }

        private static string NormalizePanelType(string s)
        {
            var sb = new System.Text.StringBuilder();
            foreach (char c in s ?? "")
            {
                if (char.IsLetterOrDigit(c)) { sb.Append(char.ToLowerInvariant(c)); }
            }
            return sb.ToString();
        }

        /// <summary>
        /// A `name &lt;tp&gt; on|off` console command that sends onCmd/offCmd to HTML panels over the
        /// PanelHealth command join. Help text must stay under 79 bytes or it never registers.
        /// </summary>
        private void AddPanelOnOffCommand(string name, string onCmd, string offCmd, string help)
        {
            CrestronConsole.AddNewConsoleCommand(
                (s) =>
                {
                    string[] parts = (s ?? "").Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (panelHealth == null) { return; }
                    if (parts.Length == 0) { panelHealth.PrintSetting(name); return; }
                    ushort tp;
                    if (parts.Length != 2 || !ushort.TryParse(parts[0], out tp)
                        || (parts[1] != "on" && parts[1] != "off"))
                    {
                        CrestronConsole.PrintLine("usage: {0} <tp number> on|off   (0 = all online HTML panels; no argument = show)", name);
                        return;
                    }
                    // Kept first (a file on the processor), then sent: a page reload loses the page's
                    // own copy, and PanelHealth puts the kept one back from the next report.
                    panelHealth.Remember(name, tp, parts[1] == "on");
                    panelHealth.SendCommand(tp, parts[1] == "on" ? onCmd : offCmd);
                },
                name,
                help,
                ConsoleAccessLevelEnum.AccessOperator
            );
        }

        /// <summary>
        /// Forwards a console command to the UniFi watcher in App03 over the 0xC0 EISC,
        /// serial 2. See the comment at its registration for why this indirection is needed.
        /// </summary>
        private void SendUnifiCommand(string args)
        {
            if (cameraPopupEISC == null || !cameraPopupEISC.IsOnline)
            {
                CrestronConsole.PrintLine(
                    "unifi: the App03 link (EISC 0xC0) is {0} - is the VizioTVControl program running?",
                    cameraPopupEISC == null ? "not constructed" : "offline");
                return;
            }

            string cmd = (args ?? string.Empty).Trim();
            unifiCmdSeq++;
            cameraPopupEISC.StringInput[2].StringValue = unifiCmdSeq + "|" + cmd;
            CrestronConsole.PrintLine("unifi -> App03: \"{0}\"  (reply prints below, from [UniFi])",
                cmd.Length == 0 ? "(help)" : cmd);
        }

        /// <summary>Its own clock-seeded counter, for the same collision reason as unifiCmdSeq.</summary>
        private int sonosCmdSeq = (int)(DateTime.Now.Ticks / TimeSpan.TicksPerSecond % 1000000);

        /// <summary>
        /// Forwards a console command to the Sonos controller in App03 over the 0xC0 EISC,
        /// serial 3. Same indirection, same reason as SendUnifiCommand.
        /// </summary>
        private void SendSonosCommand(string args)
        {
            if (cameraPopupEISC == null || !cameraPopupEISC.IsOnline)
            {
                CrestronConsole.PrintLine(
                    "sonos: the App03 link (EISC 0xC0) is {0} - is the VizioTVControl program running?",
                    cameraPopupEISC == null ? "not constructed" : "offline");
                return;
            }

            string cmd = (args ?? string.Empty).Trim();
            sonosCmdSeq++;
            cameraPopupEISC.StringInput[3].StringValue = sonosCmdSeq + "|" + cmd;
            CrestronConsole.PrintLine("sonos -> App03: \"{0}\"  (reply prints below, from [Sonos])",
                cmd.Length == 0 ? "(help)" : cmd);
        }

        /// <summary>
        /// Localization diagnostic. Prints the number of subscribers attached to each room's events,
        /// plus the size of each touchpanel's handler dictionaries. Run it after a reboot to get a
        /// baseline, then again after exercising the UI. Whichever number CLIMBS identifies the leak:
        ///   - A room event subscriber count that grows (e.g. MusicVolumeChanged=47) -> a subscribe
        ///     path is missing its '-=' unsubscribe. The event name + which UI action you were doing
        ///     points at the exact code (room subsystem nav, music sharing, climate, etc.).
        ///   - A touchpanel MuteChangeHandlers/VolumeChangeHandlers count above the room count -> the
        ///     music-sharing unsubscribe-before-subscribe ordering is being violated.
        /// Healthy system: counts stay flat (bounded by number of panels currently viewing each room).
        /// </summary>
        private void ReportSubscriptionCounts(string parms)
        {
            try
            {
                CrestronConsole.PrintLine("--- subcounts ---");

                if (manager == null || manager.RoomZ == null)
                {
                    CrestronConsole.PrintLine("manager/RoomZ not ready.");
                    return;
                }

                int grandTotal = 0;
                int worstCount = 0;
                string worstWhere = "none";

                foreach (var kvp in manager.RoomZ)
                {
                    if (kvp.Value == null) continue;
                    string breakdown;
                    int total = kvp.Value.GetEventSubscriberCounts(out breakdown);
                    grandTotal += total;
                    if (total > 0)
                        CrestronConsole.PrintLine("Room {0,-3} \"{1}\": {2} subs  [{3}]", kvp.Key, kvp.Value.Name, total, breakdown);
                    if (total > worstCount)
                    {
                        worstCount = total;
                        worstWhere = string.Format("Room {0} ({1})", kvp.Key, kvp.Value.Name);
                    }
                }

                CrestronConsole.PrintLine("Total room event subscribers across all rooms: {0}", grandTotal);
                CrestronConsole.PrintLine("Highest single room: {0} = {1} subs", worstWhere, worstCount);

                // Touchpanel-level handler dictionaries (music sharing vol/mute).
                if (manager.touchpanelZ != null)
                {
                    foreach (var kvp in manager.touchpanelZ)
                    {
                        if (kvp.Value == null) continue;
                        int mute = kvp.Value.MuteChangeHandlers != null ? kvp.Value.MuteChangeHandlers.Count : 0;
                        int vol = kvp.Value.VolumeChangeHandlers != null ? kvp.Value.VolumeChangeHandlers.Count : 0;
                        if (mute > 0 || vol > 0)
                            CrestronConsole.PrintLine("TP {0,-3}: MuteChangeHandlers={1} VolumeChangeHandlers={2}", kvp.Key, mute, vol);
                    }
                }

                CrestronConsole.PrintLine("Tip: run after reboot for a baseline, then again after banging on the UI. A climbing number is the leak.");
                CrestronConsole.PrintLine("-----------------");
            }
            catch (Exception ex)
            {
                CrestronConsole.PrintLine("subcounts error: {0}", ex.Message);
            }
        }

        /// <summary>
        /// Memory diagnostic. Distinguishes a true managed leak from GC headroom and from
        /// unmanaged growth.
        ///   gcmem          - print current managed heap (no forced collect), GC counts, and processor RAM
        ///   gcmem collect  - force a full GC, then print before/after managed heap and reclaimed bytes
        ///
        /// How to read it:
        ///   - If 'gcmem collect' returns the heap near its post-reboot baseline -> GC headroom, not a leak.
        ///   - If the post-collect heap keeps climbing across repeated runs -> a real managed leak.
        ///   - If the managed heap is flat but the processor RAM% still climbs -> unmanaged (timers/EISC/sockets).
        /// </summary>
        private void ReportMemory(string parms)
        {
            try
            {
                bool collect = !string.IsNullOrEmpty(parms) && parms.Trim().ToLower() == "collect";

                long before = GC.GetTotalMemory(false);
                CrestronConsole.PrintLine("--- gcmem ---");
                CrestronConsole.PrintLine("Managed heap (no collect): {0:N0} bytes ({1:N1} KB)", before, before / 1024.0);

                if (collect)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    long after = GC.GetTotalMemory(true);
                    CrestronConsole.PrintLine("Managed heap (post-collect): {0:N0} bytes ({1:N1} KB)", after, after / 1024.0);
                    CrestronConsole.PrintLine("Reclaimed by forced GC: {0:N0} bytes ({1:N1} KB)", before - after, (before - after) / 1024.0);
                }

                CrestronConsole.PrintLine("GC.MaxGeneration: {0}", GC.MaxGeneration);
                for (int gen = 0; gen <= GC.MaxGeneration; gen++)
                {
                    CrestronConsole.PrintLine("  Gen {0} collections: {1}", gen, GC.CollectionCount(gen));
                }

                // Processor-wide RAM (best effort; API/units may vary by firmware).
                try
                {
                    long totalRam = SystemMonitor.TotalRAMSize;
                    long freeRam = SystemMonitor.RAMFree;
                    CrestronConsole.PrintLine("Processor RAM total: {0:N0}  free: {1:N0}  used: {2:N1}%",
                        totalRam, freeRam,
                        totalRam > 0 ? (totalRam - freeRam) * 100.0 / totalRam : 0.0);
                    CrestronConsole.PrintLine("Processor RAM free minimum (since boot): {0:N0}", SystemMonitor.RAMFreeMinimum);
                }
                catch (Exception ramEx)
                {
                    CrestronConsole.PrintLine("Processor RAM stats unavailable: {0}", ramEx.Message);
                }

                CrestronConsole.PrintLine("-------------");
            }
            catch (Exception ex)
            {
                CrestronConsole.PrintLine("gcmem error: {0}", ex.Message);
            }
        }

        // Wrapper for console command
        private void StartupPanelCommand(string parms)
        {
            StartupPanel(parms);
        }

        /// <summary>
        /// Test image URL command - sends URL to StringInput[5] on touchpanels 3 (XPanel) and 6 (CrestronOne)
        /// Usage: testimage [url]
        /// Examples:
        ///   testimage http://192.168.1.100:80/HOME.JPG
        ///   testimage https://192.168.1.100:443/KITCHEN.jpg
        ///   testimage /html/HOME.JPG
        ///   testimage clear  (clears the image URL)
        /// </summary>
        private void TestImageUrl(string parms)
        {
            try
            {
                if (string.IsNullOrEmpty(parms))
                {
                    CrestronConsole.PrintLine("Usage: testimage <url>");
                    CrestronConsole.PrintLine("Examples:");
                    CrestronConsole.PrintLine("  testimage http://{0}:{1}/HOME.JPG", IPaddress, httpPort);
                    CrestronConsole.PrintLine("  testimage https://{0}:{1}/HOME.JPG", IPaddress, httpsPort);
                    CrestronConsole.PrintLine("  testimage /html/HOME.JPG");
                    CrestronConsole.PrintLine("  testimage clear");
                    CrestronConsole.PrintLine("");
                    CrestronConsole.PrintLine("Current values:");
                    if (manager.touchpanelZ.ContainsKey(3))
                        CrestronConsole.PrintLine("  TP3 (XPanel): {0}", manager.touchpanelZ[3].UserInterface.StringInput[5].StringValue);
                    if (manager.touchpanelZ.ContainsKey(5))
                        CrestronConsole.PrintLine("  TP5 (CrestronApp): {0}", manager.touchpanelZ[5].UserInterface.StringInput[5].StringValue);
                    if (manager.touchpanelZ.ContainsKey(6))
                        CrestronConsole.PrintLine("  TP6 (CrestronOne): {0}", manager.touchpanelZ[6].UserInterface.StringInput[5].StringValue);
                    return;
                }

                string url = parms.Trim();
                
                // Handle "clear" command
                if (url.ToLower() == "clear")
                {
                    url = "";
                }

                // Send to TP3 (XPanel)
                if (manager.touchpanelZ.ContainsKey(3))
                {
                    manager.touchpanelZ[3].UserInterface.StringInput[5].StringValue = url;
                    CrestronConsole.PrintLine("TP3 (XPanel) StringInput[5] set to: {0}", url);
                }
                else
                {
                    CrestronConsole.PrintLine("TP3 not found in touchpanelZ");
                }

                // Send to TP5 (CrestronApp)
                if (manager.touchpanelZ.ContainsKey(5))
                {
                    manager.touchpanelZ[5].UserInterface.StringInput[5].StringValue = url;
                    CrestronConsole.PrintLine("TP5 (CrestronApp) StringInput[5] set to: {0}", url);
                    // Also send to SmartObject 4 first item image slot for testing room list images
                    manager.touchpanelZ[5].UserInterface.SmartObjects[4].StringInput[14].StringValue = url;
                    CrestronConsole.PrintLine("TP5 SmartObjects[4].StringInput[14] set to: {0}", url);
                }
                else
                {
                    CrestronConsole.PrintLine("TP5 not found in touchpanelZ");
                }

                // Send to TP6 (CrestronOne)
                if (manager.touchpanelZ.ContainsKey(6))
                {
                    manager.touchpanelZ[6].UserInterface.StringInput[5].StringValue = url;
                    CrestronConsole.PrintLine("TP6 (CrestronOne) StringInput[5] set to: {0}", url);
                }
                else
                {
                    CrestronConsole.PrintLine("TP6 not found in touchpanelZ");
                }
            }
            catch (Exception ex)
            {
                CrestronConsole.PrintLine("Error in TestImageUrl: {0}", ex.Message);
            }
        }

        #endregion
        public void SetASRCGroup(ushort TPNumber, ushort group)
        {
            ushort currentRoomNumber = manager.touchpanelZ[TPNumber].CurrentRoomNum;
            ushort asrcScenario = manager.RoomZ[currentRoomNumber].AudioSrcScenario;
            ushort numASrcs = (ushort)manager.AudioSrcScenarioZ[asrcScenario].IncludedSources.Count;
            ushort numMusicGroups = (ushort)(numASrcs / 6);
            ushort modMusic = (ushort)(numASrcs % 6);

            if (modMusic > 0) { numMusicGroups++; }
            else if (numMusicGroups == 0) { numMusicGroups++; }

            if (group <= numMusicGroups) { manager.touchpanelZ[TPNumber].CurrentASrcGroupNum = group; }
            else { manager.touchpanelZ[TPNumber].CurrentASrcGroupNum = 1; }

            // Clear all 6 positions
            for (ushort i = 0; i < 6; i++)
            {
                manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[(ushort)(541 + i)].BoolValue = false;
                manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[(ushort)(531 + i)].BoolValue = false;
                manager.touchpanelZ[TPNumber].UserInterface.UShortInput[(ushort)(211 + i)].UShortValue = 0;
                manager.touchpanelZ[TPNumber].UserInterface.StringInput[(ushort)(211 + i)].StringValue = "";
            }

            // Populate current group
            for (ushort i = 0; i < 6; i++)
            {
                if ((ushort)((manager.touchpanelZ[TPNumber].CurrentASrcGroupNum - 1) * 6 + i) >= numASrcs) { break; }
                ushort srcNum = manager.AudioSrcScenarioZ[asrcScenario].IncludedSources[(ushort)((manager.touchpanelZ[TPNumber].CurrentASrcGroupNum - 1) * 6 + i)];
                if (srcNum > 0)
                {
                    manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[(ushort)(541 + i)].BoolValue = true;
                    manager.touchpanelZ[TPNumber].UserInterface.UShortInput[(ushort)(211 + i)].UShortValue = manager.MusicSourceZ[srcNum].AnalogModeNumber;
                    manager.touchpanelZ[TPNumber].UserInterface.StringInput[(ushort)(211 + i)].StringValue = manager.MusicSourceZ[srcNum].Name;
                    if (srcNum == manager.RoomZ[currentRoomNumber].CurrentMusicSrc)
                    {
                        manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[(ushort)(531 + i)].BoolValue = true;
                    }
                }
            }
        }
        public void StartupRooms()
        {
            CrestronConsole.PrintLine("~~~~~~~~~~~~~~StartupRooms called~~~~~~~~~~~~~~");
            HomePageMusicRooms.Clear();
            bool audioFound = false;
            foreach (var room in manager.RoomZ)
            {
                ushort subsystemScenario = room.Value.SubSystemScenario;
                // Same defensive rule as the display->room lookups: a config number that doesn't
                // resolve must not abort the loop. Before this guard, one room pointing at a
                // non-existent subSystemScenario killed StartupRooms for every room after it.
                if (!manager.SubsystemScenarioZ.ContainsKey(subsystemScenario))
                {
                    CrestronConsole.PrintLine("StartupRooms: room {0} \"{1}\" has subSystemScenario {2} which does not exist - skipping",
                        room.Key, room.Value.Name, subsystemScenario);
                    continue;
                }
                ushort numSubsystems = (ushort)manager.SubsystemScenarioZ[subsystemScenario].IncludedSubsystems.Count;


                //find out if the room has music. if not then default to last used system video.
                for (ushort i = 0; i < numSubsystems; i++)
                {
                    ushort j = manager.SubsystemScenarioZ[subsystemScenario].IncludedSubsystems[i];
                    if (manager.SubsystemZ[j].DisplayName.ToUpper() == "AUDIO" || manager.SubsystemZ[j].DisplayName.ToUpper() == "MUSIC")
                    {
                        audioFound = true;
                    }

                }
                if (!audioFound)
                {
                    room.Value.LastSystemVid = true;
                }
                //update the lighting status
                if (room.Value.LightsID > 0 && room.Value.Name.ToUpper() != "GLOBAL")
                {
                    //get the status of the lights (scenario-1 EISC only; null under scenario 2)
                    if (lightingEISC != null)
                        room.Value.LightsAreOff = lightingEISC.BooleanOutput[room.Value.LightsID].BoolValue;
                }
                if (room.Value.AudioID > 0)
                {
                    HomePageMusicRooms.Add(room.Value.Number);
                    // NOTE: the MusicSrcStatusChanged -> HomePageMusicStatusText() subscription that
                    // used to live here was a duplicate. InitializeHomePageMusicZones already makes
                    // exactly that subscription for every room with an AudioID
                    // (ControlSystem.HomePageMusic.cs), so both fired and the entire home-page music
                    // list was rebuilt twice on every single source change.
                }
            }
            //set the video source scenario and other settings for each room
            foreach (var display in manager.VideoDisplayZ)
            {
                ushort assignedRoomNum = display.Value.AssignedToRoomNum;
                // Some displays (e.g. AVRs) are intentionally assigned to placeholder room
                // numbers that don't exist in RoomZ. Skip them — otherwise the first such display
                // throws KeyNotFoundException and ABORTS this loop, leaving every later display
                // unassigned. Those rooms then have VideoSrcScenario = 0, so their video sources
                // never populate (UpdateTPVideoMenu's guard fails).
                if (!manager.RoomZ.ContainsKey(assignedRoomNum))
                {
                    CrestronConsole.PrintLine("display {0} assigned to room {1} which is not in RoomZ - skipping", display.Value.DisplayName, assignedRoomNum);
                    continue;
                }
                var assignedRoom = manager.RoomZ[assignedRoomNum];
                CrestronConsole.PrintLine("display{0} assigned to room{1} {2}", display.Value.DisplayName, assignedRoomNum, assignedRoom.Name);
                assignedRoom.VideoSrcScenario = display.Value.VideoSourceScenario;
                assignedRoom.CurrentDisplayNumber = display.Value.Number;
                assignedRoom.VideoOutputNum = display.Value.VideoOutputNum;
                assignedRoom.FormatScenario = display.Value.FormatScenario;
                assignedRoom.LiftScenario = display.Value.LiftScenario;
                assignedRoom.TvOutToAudioInputNumber = display.Value.TvOutToAudioInputNumber;
                assignedRoom.ConfigurationScenario = display.Value.VidConfigurationScenario;
                assignedRoom.NumberOfDisplays++;
                assignedRoom.ListOfDisplays.Add(display.Value.Number);
            }
            //set the panels on their configured default page (home or default room).
            foreach (var tp in manager.touchpanelZ)
            {
                GoToDefaultPage(tp.Value.Number, true);//from startup rooms
            }
        }

        /// <summary>
        /// Re-send the direct-join state an HTML page cannot rebuild by itself: quick-actions
        /// descriptor (1530), camera catalog (1541) + this panel's active stream/highlight,
        /// intercom state (1560/1565), and the home-page music tile status + zone list.
        ///
        /// ⚠ Called from TWO places, and must stay that way (2026-10-21). StartupPanel covers
        /// boot and panel-online. But an HTML page can also reload WITHOUT the panel going
        /// offline — `reloadpanel`, and any future automatic recovery built on it — and then
        /// StartupPanel never runs. The first such reload left the Cameras page with NO camera
        /// buttons and no stream url: a serial join holds one value, a fresh page has seen none
        /// of them, and nothing re-sent the catalog. So the HTML page-ready handler
        /// (TouchpanelUI.SigChange, PageReadyJoin) calls this too. Anything a fresh page needs
        /// pushed belongs HERE, not inline in StartupPanel, or reloads will silently miss it.
        /// </summary>
        public void ResendHtmlPanelState(ushort TPNumber, Diagnostics.StepTimer st = null)
        {
            UI.TouchpanelUI tp;
            if (manager == null || !manager.touchpanelZ.TryGetValue(TPNumber, out tp) ||
                tp == null || !tp.HTML_UI) { return; }

            if (quickActionManager != null) { quickActionManager.SendDescriptorTo(tp); }
            if (st != null) st.Mark("qa");
            if (cameraManager != null)
            {
                cameraManager.NotePageLoaded(TPNumber);
                cameraManager.SendCatalogTo(tp);
            }
            if (st != null) st.Mark("cam");
            if (intercomManager != null) { intercomManager.SendStateTo(tp); }
            if (st != null) st.Mark("icom");

            // Home-page music: the audio tile's "Playing in N rooms" and the zone list's count
            // (HomeNumberOfMusicZones) are only written when a room's music changes, and
            // InitializeHomePageMusicZones runs once per panel. Seen 2026-10-25 on Crestron One
            // iPhones (TP-8, TP-9): freshly loaded page, live connection, light feedback fine —
            // but a blank tile and an empty list until someone turned a zone on/off. The rebuild
            // writes the tile text to every panel and keeps group order (_lastRoomGroupPosition).
            // The zone list itself now goes only to panels with the music menu open, and is
            // pushed when a menu opens (MusicSystemControl.PanelWantsHomeList, 2026-12-02).
            if (musicSystemControl != null) { musicSystemControl.HomePageMusicStatusText(); }
            if (st != null) st.Mark("hmtext");
        }

        /// <summary>
        /// Full (re)send of one panel's state: at boot, on every panel-online, and from the
        /// console. Writes one PANELSEND line to the diag log with how long each step took
        /// (2026-11-24). Short TLDM stalls at 30 BPT ended exactly when a sleeping TST-1080's
        /// socket was closed, and this re-send is the burst of writes that goes out right as a
        /// panel wakes, so its timing is evidence: a step that blocked shows up by name.
        /// </summary>
        public void StartupPanel(string parms)
        {
            var st = new Diagnostics.StepTimer();
            string failed = "";
            try { StartupPanelCore(parms, st); }
            catch (Exception ex) { failed = " EXCEPTION " + ex.Message; throw; }
            finally
            {
                Diagnostics.DispatchMonitor.Line("PANELSEND TP-{0} {1} {2}ms:{3}{4}",
                    parms, initComplete ? "online" : "boot", st.TotalMs, st, failed);
            }
        }

        private void StartupPanelCore(string parms, Diagnostics.StepTimer st)
        {
            ushort TPNumber = Convert.ToUInt16(parms);
            ushort floorScenarioNum = manager.touchpanelZ[TPNumber].FloorScenario;

            // Validate floor scenario exists
            if (!manager.FloorScenarioZ.ContainsKey(floorScenarioNum))
            {
                CrestronConsole.PrintLine("WARNING: TP-{0} has floorScenario {1} which does not exist. Falling back to first available.", TPNumber, floorScenarioNum);
                ErrorLog.Warn("TP-{0} has floorScenario {1} which does not exist.", TPNumber, floorScenarioNum);
                if (manager.FloorScenarioZ.Count > 0)
                {
                    floorScenarioNum = manager.FloorScenarioZ.Keys.First();
                    manager.touchpanelZ[TPNumber].FloorScenario = floorScenarioNum;
                }
                else
                {
                    CrestronConsole.PrintLine("ERROR: No floor scenarios defined. Skipping TP-{0} startup.", TPNumber);
                    return;
                }
            }

            //VOLUME BINDING - only a Video/Audio selection may change these joins: videoEISC1.BooleanInput[(ushort)(ControlSystem.CurrentSubsystemIsAudioJoinBase + TPNumber)].BoolValue = false;//current subsystem is NOT audio
            manager.touchpanelZ[TPNumber].CurrentSubsystemIsAudio = false;

            ResendHtmlPanelState(TPNumber, st);
            ushort currentRoomNumber = manager.touchpanelZ[TPNumber].CurrentRoomNum;
            ushort asrcScenarioNum = manager.RoomZ[currentRoomNumber].AudioSrcScenario;
            // A panel with its OWN subSystemScenario configured keeps it; 0 means "follow the
            // room". Previously this was gated on the separate dontInheritSubsystemScenario
            // flag, which meant a configured scenario was silently overwritten unless the flag
            // was also set — two settings that had to agree, and no way to tell from the config
            // which one was the intent. The value alone now says it.
            if (manager.touchpanelZ[TPNumber].ConfiguredSubSystemScenario == 0)
            {
                manager.touchpanelZ[TPNumber].SubSystemScenario = manager.RoomZ[currentRoomNumber].SubSystemScenario;
            }
            //initialize the current floor for the panel since we can't do it when the panel is instantiated as it comes before the floor scenarios.
            manager.touchpanelZ[TPNumber].CurrentFloorNum = manager.FloorScenarioZ[floorScenarioNum].IncludedFloors[0];
            //Update the number of floors, current room number, room name
            if (manager.touchpanelZ[TPNumber].HTML_UI)
            {
                manager.touchpanelZ[TPNumber]._HTMLContract.FloorList.NumberOfFloors(
                        (sig, wh) => sig.UShortValue = (ushort)manager.FloorScenarioZ[floorScenarioNum].IncludedFloors.Count);
            }
            else
            {
                manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[3].UShortInput[4].UShortValue = (ushort)manager.FloorScenarioZ[floorScenarioNum].IncludedFloors.Count;
                manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[9].UShortInput[4].UShortValue = (ushort)manager.FloorScenarioZ[floorScenarioNum].IncludedFloors.Count;//music page
            }
            subsystemEISC.UShortInput[(ushort)((TPNumber - 1) * 10 + 301)].UShortValue = manager.RoomZ[currentRoomNumber].AudioID;
            st.Mark("floors");
            UpdateSubsystems(TPNumber);//from startup panels
            st.Mark("subsys");
            videoSystemControl.UpdateTPVideoMenu(TPNumber);//from startup panels
            st.Mark("video");
            //CrestronConsole.PrintLine("111TP-{0} current subsystem is audio {1}", TPNumber, manager.touchpanelZ[TPNumber].CurrentSubsystemIsAudio);

            //update music sources to select from
            if (asrcScenarioNum > 0)
            {
                ushort numASrcs = (ushort)manager.AudioSrcScenarioZ[asrcScenarioNum].IncludedSources.Count;
                if (manager.touchpanelZ[TPNumber].HTML_UI)
                {
                    manager.touchpanelZ[TPNumber]._HTMLContract.musicSourceList.numberOfMusicSources(
                            (sig, wh) => sig.UShortValue = numASrcs);
                }
                else
                {
                    manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[6].UShortInput[4].UShortValue = numASrcs;// Number of sources to show
                }
                for (ushort i = 0; i < numASrcs; i++)
                {
                    ushort srcNum = manager.AudioSrcScenarioZ[asrcScenarioNum].IncludedSources[i];
                    if (manager.touchpanelZ[TPNumber].HTML_UI)
                    {
                        manager.touchpanelZ[TPNumber]._HTMLContract.musicSourceSelect[i].musicSourceName(
                                (sig, wh) => sig.StringValue = manager.MusicSourceZ[srcNum].Name);
                        manager.touchpanelZ[TPNumber]._HTMLContract.musicSourceSelect[i].musicSourceIcon(
                                (sig, wh) => sig.StringValue = manager.MusicSourceZ[srcNum].IconHTML);
                    }
                    else
                    {
                        manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[6].StringInput[(ushort)(i + 11)].StringValue = BuildHTMLString(TPNumber, manager.MusicSourceZ[srcNum].Name, "26");//set the font size to 26
                        manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[6].StringInput[(ushort)(i + 2011)].StringValue = manager.MusicSourceZ[srcNum].IconSerial;

                        if (i < 6 && manager.touchpanelZ[TPNumber].UseAnalogModes)
                        {
                            manager.touchpanelZ[TPNumber].UserInterface.UShortInput[(ushort)(i + 211)].UShortValue = manager.MusicSourceZ[srcNum].AnalogModeNumber;
                        }
                    }
                }
            }

            else
            {
                if (manager.touchpanelZ[TPNumber].HTML_UI)
                {
                    manager.touchpanelZ[TPNumber]._HTMLContract.musicSourceList.numberOfMusicSources(
                            (sig, wh) => sig.UShortValue = 0);
                }
                else
                {
                    manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[6].UShortInput[4].UShortValue = 0;// no sources to display
                }
            }
            st.Mark("msrc");
            musicSystemControl.UpdateTPMusicMenu(TPNumber);//from startup panels
            manager.touchpanelZ[TPNumber].SubscribeToMusicMenuEvents(currentRoomNumber);//from startup panels
            manager.touchpanelZ[TPNumber].SubscribeToVideoMenuEvents(currentRoomNumber);//from startup panels
            st.Mark("mmenu");
            if (manager.FloorScenarioZ[floorScenarioNum].IncludedFloors.Count > 1)
            {
                UpdateTPFloorNames(TPNumber);//from startup panels
            }
            else
            {
                //there is only 1 floor in this scenario
                ushort currentNumberOfZones = (ushort)manager.Floorz[manager.FloorScenarioZ[floorScenarioNum].IncludedFloors[0]].IncludedRooms.Count;
                if (manager.touchpanelZ[TPNumber].HTML_UI)
                {
                    manager.touchpanelZ[TPNumber]._HTMLContract.roomList.numberOfZones(
                            (sig, wh) => sig.UShortValue = currentNumberOfZones);
                }
                else
                {
                    manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[4].UShortInput[3].UShortValue = currentNumberOfZones;//set the room list size
                }
                CrestronConsole.PrintLine("TP-{0}, number of zones{1}", TPNumber, currentNumberOfZones);
                for (ushort i = 0; i < currentNumberOfZones; i++)
                {
                    ushort zoneTemp = manager.Floorz[manager.FloorScenarioZ[floorScenarioNum].IncludedFloors[0]].IncludedRooms[i];
                    if (manager.touchpanelZ[TPNumber].HTML_UI)
                    {
                        manager.touchpanelZ[TPNumber]._HTMLContract.Room[i].zoneName(
                                (sig, wh) => sig.StringValue = manager.RoomZ[zoneTemp].Name);
                        //TODO - add room status and image
                    }
                    else
                    {
                        manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[4].StringInput[(ushort)(4 * i + 1)].StringValue = manager.RoomZ[zoneTemp].Name;
                        //TSR-310's don't have the whole house zone list
                        if (!manager.touchpanelZ[TPNumber].Type.ToUpper().Contains("TSR"))
                        {
                            manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[10].StringInput[(ushort)(3 * i + 1)].StringValue = manager.RoomZ[zoneTemp].Name;//whole house zone list
                        }
                    }
                }
            }
            st.Mark("rooms");
            InitializeHomePageMusicZones(TPNumber);
            st.Mark("hmzones");
            if (manager.touchpanelZ[TPNumber].HTML_UI)
            {

                manager.touchpanelZ[TPNumber].SubscribeToMediaPlayer();
            }
            UpdateEquipIDsForSubsystems(TPNumber, currentRoomNumber);//from startup panels
            st.Mark("equip");
            // Subscribe to LightsScenario2 contract events for HTML panels
            if (lightingScenario2Control != null && manager.touchpanelZ[TPNumber].HTML_UI)
            {
                lightingScenario2Control.SubscribeContractEvents(TPNumber);
            }
            // Register TSR-310 panels for direct-join lighting control
            if (lightingScenario2Control != null && manager.touchpanelZ[TPNumber].TSR310 != null)
            {
                lightingScenario2Control.SubscribeTSRPanel(TPNumber);
            }
            // Subscribe to ShadesScenario2 contract events for HTML panels
            if (shadesScenario2Control != null && manager.touchpanelZ[TPNumber].HTML_UI)
            {
                shadesScenario2Control.SubscribeContractEvents(TPNumber);
            }
            // Register TSR-310 panels for SmartObject 19 shade control. ShadesScenario2 was
            // HTML-only, so without this a TSR gets a shades page with nothing on it.
            if (shadesScenario2Control != null && manager.touchpanelZ[TPNumber].TSR310 != null)
            {
                shadesScenario2Control.SubscribeTSRPanel(TPNumber);
            }
            st.Mark("subs");
            // Land the panel on its configured default page. StartupPanel runs at boot AND
            // on panel-online (reconnect), so this also cures the blank page a panel shows
            // after a program reload — page flips sent while it was offline never arrived.
            if (ControlSystem.initComplete)
            {
                GoToDefaultPage(TPNumber, true);
            }
            st.Mark("page");
            if (logging) CrestronConsole.PrintLine("TP-{0} complete!!", (TPNumber));
        }

        public void UpdateRoomAVConfig()
        {
            ushort videoOutNumber = 0;
            ushort roomNumber = 0;
            CrestronConsole.PrintLine("Updating Room AV Configurations");
            for (ushort i = 1; i <= manager.VideoDisplayZ.Count; i++)
            {
                ushort vidConfigNum = manager.VideoDisplayZ[i].VidConfigurationScenario;
                //CrestronConsole.PrintLine("Room#{0} vidconfignum{1}", i, vidConfigNum);
                if (vidConfigNum > 0)
                {
                    videoOutNumber = manager.VideoDisplayZ[i].VideoOutputNum;
                    //CrestronConsole.PrintLine("Room#{0} videoOutNumber{1}", i, videoOutNumber);
                    if (videoOutNumber > 0)
                    {
                        roomNumber = manager.VideoDisplayZ[i].AssignedToRoomNum;

                        //BOOLEANS
                        //Informational for SIMPL since 2026-11-05: the template picks the volume device
                        //itself (ResolveVideoVolumeTarget) and sends to the TV / AVR / zone joins, so SIMPL
                        //no longer needs the receiver / feedback / dist-audio / send-to-speakers flags to
                        //route volume. Still sent so ROOM_CONTROL logic that reads them keeps working.
                        videoEISC3.BooleanInput[i].BoolValue = manager.VideoConfigScenarioZ[vidConfigNum].HasReceiver;
                        //CrestronConsole.PrintLine("Room#{0} hasRec={1} vidconfignum{2}", i, manager.VideoConfigScenarioZ[vidConfigNum].HasReceiver, vidConfigNum);
                        videoEISC3.BooleanInput[(ushort)(i + 100)].BoolValue = manager.VideoConfigScenarioZ[vidConfigNum].ReceiverHasVolFB;
                        videoEISC3.BooleanInput[(ushort)(i + 200)].BoolValue = manager.VideoConfigScenarioZ[vidConfigNum].MusicHasVolFB;
                        videoEISC3.BooleanInput[(ushort)(i + 300)].BoolValue = manager.VideoConfigScenarioZ[vidConfigNum].TvHasVolFB;
                        //CrestronConsole.PrintLine("{0} TvHasVolFB={1} vidconfignum{2}", manager.VideoDisplayZ[i].DisplayName, manager.VideoConfigScenarioZ[vidConfigNum].TvHasVolFB, vidConfigNum);
                        videoEISC3.BooleanInput[(ushort)(i + 400)].BoolValue = manager.VideoConfigScenarioZ[vidConfigNum].VideoVolThroughDistAudio;
                        videoEISC3.BooleanInput[(ushort)(i + 500)].BoolValue = manager.VideoConfigScenarioZ[vidConfigNum].SendToSpeakers;
                        videoEISC3.BooleanInput[(ushort)(i + 600)].BoolValue = manager.VideoConfigScenarioZ[vidConfigNum].ReceiverHasBreakawayAudio;
                        //ANALOGS
                        videoEISC3.UShortInput[(ushort)(i + 300)].UShortValue = GetVideoAudioID(roomNumber);//swamp output number - video audio zone (VideoAudioID when a room has a separate TV output, else the room AudioID)
                        videoEISC3.UShortInput[(ushort)(i + 400)].UShortValue = videoOutNumber;
                        videoEISC3.UShortInput[(ushort)(i + 500)].UShortValue = manager.VideoConfigScenarioZ[vidConfigNum].ReceiverInputDelay;
                        videoEISC3.UShortInput[(ushort)(i + 600)].UShortValue = manager.VideoConfigScenarioZ[vidConfigNum].DisplayInputDelay;
                        videoEISC3.UShortInput[(ushort)(i + 700)].UShortValue = manager.VideoDisplayZ[i].TvOutToAudioInputNumber;
                        videoEISC3.UShortInput[(ushort)(i + 800)].UShortValue = manager.VideoConfigScenarioZ[vidConfigNum].OffSubScenarioNum;
                        videoEISC3.UShortInput[(ushort)(i + 1100)].UShortValue = manager.VideoConfigScenarioZ[vidConfigNum].MusicThroughReceiver; //TODO this should probably be deleted because audioSrcScenarios has receiverInputs
                        //ROOM NAMES FOR VIDEO - indexed by display number, like the rest of this block
                        videoEISC1.StringInput[(ushort)(i + DisplayNameJoinBase)].StringValue = manager.VideoDisplayZ[i].DisplayName;

                        //LIFT
                        ushort liftScenarioNum = manager.VideoDisplayZ[i].LiftScenario;
                        if (liftScenarioNum > 0)
                        {
                            videoEISC3.UShortInput[(ushort)(i + 900)].UShortValue = manager.LiftScenarioZ[liftScenarioNum].OpenWithOnCmdNum;
                            videoEISC3.UShortInput[(ushort)(i + 1000)].UShortValue = manager.LiftScenarioZ[liftScenarioNum].CloseWithOffCmdNum;
                            for (ushort j = 0; j < manager.LiftScenarioZ[liftScenarioNum].LiftCmds.Count; j++)
                            {
                                ushort cmdNum = manager.LiftScenarioZ[liftScenarioNum].LiftCmds[j];
                                videoEISC3.UShortInput[(ushort)((i - 1) * 25 + 1200 + (j + 1))].UShortValue = manager.LiftCmdZ[cmdNum].CmdNum;
                                videoEISC3.UShortInput[(ushort)((i - 1) * 25 + 1205 + (j + 1))].UShortValue = manager.LiftCmdZ[cmdNum].PulseTime;
                            }
                        }
                        // ⚠ A display's AssignedToRoomNum is INTENTIONALLY allowed to be a room
                        // that does not exist: that is how a display is made to track a source
                        // without appearing in any room's list (AVRs, tied DM outputs). So every
                        // RoomZ lookup keyed on it must be guarded — this one was not, and a
                        // placeholder room number threw KeyNotFoundException here, aborting
                        // UpdateRoomAVConfig and (before init steps were isolated) the whole of
                        // InitializeSystem, which left every panel dead. The sibling lookups in
                        // ControlSystem.Video.cs and the display loop in StartupRooms already
                        // guard for the same reason; keep any new one consistent.
                        // Reported, not silent. A placeholder room is usually intentional, but 88
                        // might genuinely be a typo — so the program must carry on AND say what it
                        // skipped. Bounded: once per display at init, not per interaction.
                        ushort sleepScenarioNum = 0;
                        if (manager.RoomZ.ContainsKey(roomNumber))
                        {
                            sleepScenarioNum = manager.RoomZ[roomNumber].SleepScenario;
                        }
                        else
                        {
                            CrestronConsole.PrintLine(
                                "display {0} ({1}) assigned to room {2} which is not in RoomZ - skipping sleep scenario",
                                i, manager.VideoDisplayZ[i].DisplayName, roomNumber);
                        }
                        if (sleepScenarioNum > 0)
                        {
                            for (ushort j = 0; j < manager.SleepScenarioZ[sleepScenarioNum].SleepCmds.Count; j++)
                            {
                                ushort sleepCmd = manager.SleepScenarioZ[sleepScenarioNum].SleepCmds[j];
                                videoEISC3.UShortInput[(ushort)((i - 1) * 25 + 1210 + (j + 1))].UShortValue = manager.SleepCmdZ[sleepCmd].Length;
                            }
                        }
                        ushort formatScenarioNum = manager.VideoDisplayZ[i].FormatScenario;
                        if (formatScenarioNum > 0)
                        {
                            for (ushort j = 0; j < manager.FormatScenarioZ[formatScenarioNum].FormatCmds.Count; j++)
                            {
                                ushort formatCmd = manager.FormatScenarioZ[formatScenarioNum].FormatCmds[j];
                                videoEISC3.UShortInput[(ushort)((i - 1) * 25 + 1215 + (j + 1))].UShortValue = manager.FormatCmdZ[formatCmd].CmdNum;
                            }
                        }
                    }
                }
            }
        }
        /// <summary>
        /// Event Handler for Ethernet events: Link Up and Link Down. 
        /// Use these events to close / re-open sockets, etc. 
        /// </summary>
        /// <param name="ethernetEventArgs">This parameter holds the values 
        /// such as whether it's a Link Up or Link Down event. It will also indicate 
        /// wich Ethernet adapter this event belongs to.
        /// </param>
        void ControlSystem_ControllerEthernetEventHandler(EthernetEventArgs ethernetEventArgs)
        {
            switch (ethernetEventArgs.EthernetEventType)
            {//Determine the event type Link Up or Link Down
                case (eEthernetEventType.LinkDown):
                    //Next need to determine which adapter the event is for. 
                    //LAN is the adapter is the port connected to external networks.
                    if (ethernetEventArgs.EthernetAdapter == EthernetAdapterType.EthernetLANAdapter)
                    {
                        //
                    }
                    break;
                case (eEthernetEventType.LinkUp):
                    if (ethernetEventArgs.EthernetAdapter == EthernetAdapterType.EthernetLANAdapter)
                    {

                    }
                    break;
            }
        }

        /// <summary>
        /// Event Handler for Programmatic events: Stop, Pause, Resume.
        /// Use this event to clean up when a program is stopping, pausing, and resuming.
        /// This event only applies to this SIMPL#Pro program, it doesn't receive events
        /// for other programs stopping
        /// </summary>
        /// <param name="programStatusEventType"></param>
        void ControlSystem_ControllerProgramEventHandler(eProgramStatusEventType programStatusEventType)
        {
            switch (programStatusEventType)
            {
                case (eProgramStatusEventType.Paused):
                    //The program has been paused.  Pause all user threads/timers as needed.
                    break;
                case (eProgramStatusEventType.Resumed):
                    //The program has been resumed. Resume all the user threads/timers as needed.
                    break;
                case (eProgramStatusEventType.Stopping):
                    //The program has been stopped.
                    //Close all threads. 
                    //Shutdown all Client/Servers in the system.
                    //General cleanup.
                    //Unsubscribe to all System Monitor events
                    SaveFavorites();
                    if (RamMonitor != null) RamMonitor.Stop();
                    if (watchdogLink != null) watchdogLink.Stop();   // ends the write-probe thread
                    break;
            }

        }

        #region Favorites Persistence

        public void LoadFavorites()
        {
            try
            {
                if (File.Exists(FavoritesFilePath))
                {
                    string json = File.ReadToEnd(FavoritesFilePath, Encoding.UTF8);
                    var list = JsonConvert.DeserializeObject<List<ushort>>(json);
                    if (list != null)
                        FavoriteRooms = list;
                    CrestronConsole.PrintLine("Loaded {0} favorite rooms", FavoriteRooms.Count);
                }
            }
            catch (Exception ex)
            {
                ErrorLog.Error("LoadFavorites error: {0}", ex.Message);
            }
        }

        public void SaveFavorites()
        {
            try
            {
                string json = JsonConvert.SerializeObject(FavoriteRooms);
                using (var fs = new FileStream(FavoritesFilePath, FileMode.Create))
                using (var writer = new StreamWriter(fs))
                {
                    writer.Write(json);
                }
            }
            catch (Exception ex)
            {
                ErrorLog.Error("SaveFavorites error: {0}", ex.Message);
            }
        }

        public void ScheduleFavoritesSave()
        {
            // Dispose, not just Stop — a stopped-but-undisposed CTimer keeps its native handle and
            // its captured closure alive, so debouncing without the Dispose leaks one timer per call.
            if (_favoriteSaveTimer != null)
            {
                _favoriteSaveTimer.Stop();
                _favoriteSaveTimer.Dispose();
            }
            _favoriteSaveTimer = new CTimer(o => SaveFavorites(), 5000);
        }

        #endregion

        /// <summary>
        /// Event Handler for system events, Disk Inserted/Ejected, and Reboot
        /// Use this event to clean up when someone types in reboot, or when your SD /USB
        /// removable media is ejected / re-inserted.
        /// </summary>
        /// <param name="systemEventType"></param>
        void ControlSystem_ControllerSystemEventHandler(eSystemEventType systemEventType)
        {
            switch (systemEventType)
            {
                case (eSystemEventType.DiskInserted):
                    //Removable media was detected on the system
                    if (ConfigBackup != null) ConfigBackup.OnMediaInserted();
                    break;
                case (eSystemEventType.DiskRemoved):
                    //Removable media was detached from the system
                    if (ConfigBackup != null) ConfigBackup.OnMediaRemoved();
                    break;
                case (eSystemEventType.Rebooting):
                    //The system is rebooting. 
                    //Very limited time to preform clean up and save any settings to disk.
                    break;
            }

        }
        #region EISC Registration

        private void CreateAndRegisterEISCs()
        {
            foreach (var kv in manager.SubsystemZ)
            {
                var sub = kv.Value;
                if (sub.Name.ToUpper().Contains("LIGHT"))
                {
                    uint ipid = sub.IPID != 0 ? sub.IPID : 0x9Au;
                    string address = !string.IsNullOrWhiteSpace(sub.IPaddress) ? sub.IPaddress : "127.0.0.2";

                    // Route the configured IPID/address to whichever lighting UI this subsystem
                    // uses — they are mutually exclusive, so only ONE claims the IPID (avoids the
                    // IP-ID collision that happens if both grab the same id, e.g. 0xB3).
                    //   guiScenarioNumber 2 = room-based LightsScenario2 (lightingEISC2)
                    //   default / anything else = classic SIMPL-bridge lightingEISC (scenario 1)
                    if (sub.GuiScenarioNumber == 2)
                    {
                        // LightsScenario2 EISC — room-based lighting with scenes and per-load control
                        lightingScenario2Control = new LightingScenario2Control(this);
                        lightingScenario2Control.Initialize(ipid, sub.ExtraIPIDs, address);
                        lightingScenario2Control.HouseSceneMetadataChanged += () => quickActionManager.OnHouseSceneMetadataChanged("lights");
                    }
                    else
                    {
                        //this is the scenario1 EISC that routes to the main simpl windows program.
                        lightingEISC = new ThreeSeriesTcpIpEthernetIntersystemCommunications(ipid, address, this);
                        lightingEISC.SigChange += Diagnostics.DispatchMonitor.Wrap("EISC " + ipid.ToString("X2") + " lighting1", LightingSigChangeHandler);

                        var resp = lightingEISC.Register();
                        if (resp != eDeviceRegistrationUnRegistrationResponse.Success)
                            ErrorLog.Error("EISC for subsystem {0} failed registration: {1}", sub.Number, lightingEISC.RegistrationFailureReason);
                    }

                    // ShadesScenario2 EISC (0xB4) — room-based shade control.
                    // Independent of the lights scenario, so always created.
                    shadesScenario2Control = new ShadesScenario2Control(this);
                    shadesScenario2Control.Initialize(sub.ShadesIPID, sub.ShadesExtraIPIDs, address);
                    shadesScenario2Control.HouseSceneMetadataChanged += () => quickActionManager.OnHouseSceneMetadataChanged("shades");
                }
                else if (sub.Name.ToUpper().Contains("HVAC") || (sub.Name.ToUpper().Contains("CLIMATE")))
                {
                    uint ipid = sub.IPID != 0 ? sub.IPID : 0x9Bu;
                    string address = !string.IsNullOrWhiteSpace(sub.IPaddress) ? sub.IPaddress : "127.0.0.2";

                    HVACEISC = new ThreeSeriesTcpIpEthernetIntersystemCommunications(ipid, address, this);
                    HVACEISC.SigChange += Diagnostics.DispatchMonitor.Wrap("EISC " + ipid.ToString("X2") + " HVAC", HVACSigChangeHandler);

                    var resp = HVACEISC.Register();
                    if (resp != eDeviceRegistrationUnRegistrationResponse.Success)
                        ErrorLog.Error("EISC for subsystem {0} failed registration: {1}", sub.Number, HVACEISC.RegistrationFailureReason);
                }
                else if (sub.Name.ToUpper().Contains("SECURITY"))
                {
                    uint ipid = sub.IPID != 0 ? sub.IPID : 0xB2u;
                    string address = !string.IsNullOrWhiteSpace(sub.IPaddress) ? sub.IPaddress : "127.0.0.2";
                    securityEISC = new ThreeSeriesTcpIpEthernetIntersystemCommunications(ipid, address, this);
                    securityEISC.SigChange += Diagnostics.DispatchMonitor.Wrap("EISC " + ipid.ToString("X2") + " security", securitySigChangeHandler);
                    var resp = securityEISC.Register();
                    if (resp != eDeviceRegistrationUnRegistrationResponse.Success)
                        ErrorLog.Error("EISC for security {0} failed registration: {1}", sub.Number, securityEISC.RegistrationFailureReason);
                }
            }
        }

        #endregion

        #region Initialization

        /// <summary>
        /// Unregister all devices from the previous initialization so that
        /// IPIDs are freed before re-creating them on reload.
        /// Safe to call on first boot (manager will be null).
        /// </summary>
        private void CleanupForReload()
        {
            if (manager == null) return; // First boot — nothing to clean up

            CrestronConsole.PrintLine("[Reload] Cleaning up previous devices...");

            // Unregister and dispose touchpanels
            if (manager.touchpanelZ != null)
            {
                foreach (var kv in manager.touchpanelZ)
                {
                    try
                    {
                        // Dispose the TouchpanelUI itself BEFORE unregistering the device. Its timers
                        // (idle, connection poll, reconnect, sharing, volume, climate, sleep) are GC
                        // roots — without this the entire previous panel graph stays alive and keeps
                        // running, and each reload stacks another copy on top. See TouchpanelUI.Dispose.
                        kv.Value?.Dispose();

                        if (kv.Value?.UserInterface != null)
                        {
                            kv.Value.UserInterface.UnRegister();
                            kv.Value.UserInterface.Dispose();
                        }
                    }
                    catch (Exception ex)
                    {
                        CrestronConsole.PrintLine("[Reload] Error unregistering TP {0}: {1}", kv.Key, ex.Message);
                    }
                }
                manager.touchpanelZ.Clear();
            }

            // Unregister and dispose NVX receivers
            if (manager.dmDestinationZ != null)
            {
                foreach (var kv in manager.dmDestinationZ)
                {
                    try
                    {
                        if (kv.Value?.DmDevice != null)
                        {
                            kv.Value.DmDevice.UnRegister();
                            kv.Value.DmDevice.Dispose();
                        }
                    }
                    catch (Exception ex)
                    {
                        CrestronConsole.PrintLine("[Reload] Error unregistering DM receiver {0}: {1}", kv.Key, ex.Message);
                    }
                }
                manager.dmDestinationZ.Clear();
            }

            // Unregister and dispose NVX transmitters
            if (manager.dmSourceZ != null)
            {
                foreach (var kv in manager.dmSourceZ)
                {
                    try
                    {
                        if (kv.Value?.DmNvx35X_BOX != null)
                        {
                            kv.Value.DmNvx35X_BOX.UnRegister();
                            kv.Value.DmNvx35X_BOX.Dispose();
                        }
                    }
                    catch (Exception ex)
                    {
                        CrestronConsole.PrintLine("[Reload] Error unregistering DM transmitter {0}: {1}", kv.Key, ex.Message);
                    }
                }
                manager.dmSourceZ.Clear();
            }

            // Clear IPID-to-number map so new registrations don't conflict
            if (manager.ipidToNumberMap != null)
            {
                manager.ipidToNumberMap.Clear();
            }

            // These "already done, skip it" guards are keyed by room/TP NUMBER, but SystemSetup builds
            // a brand new SystemManager with brand new RoomConfig and TouchpanelUI objects. Left
            // populated, InitializeHomePageMusicZones early-returned for every panel and skipped every
            // room, so after any reloadjson (or a reload from the Config Editor) the home-page music
            // zone controls and status were dead until a full program restart.
            _homePageMusicSubscribedRooms.Clear();
            _homePageMusicInitializedTPs.Clear();

            // Unregister and dispose EISCs
            try
            {
                if (lightingEISC != null) { lightingEISC.UnRegister(); lightingEISC.Dispose(); lightingEISC = null; }
                if (lightingScenario2Control != null) { lightingScenario2Control.Dispose(); lightingScenario2Control = null; }
                if (shadesScenario2Control != null) { shadesScenario2Control.Dispose(); shadesScenario2Control = null; }
                if (HVACEISC != null) { HVACEISC.UnRegister(); HVACEISC.Dispose(); HVACEISC = null; }
                if (securityEISC != null) { securityEISC.UnRegister(); securityEISC.Dispose(); securityEISC = null; }
            }
            catch (Exception ex)
            {
                CrestronConsole.PrintLine("[Reload] Error unregistering EISCs: {0}", ex.Message);
            }

            // Stop the init complete timer if it's still running
            if (InitCompleteTimer != null)
            {
                try { InitCompleteTimer.Stop(); InitCompleteTimer.Dispose(); }
                catch { }
                InitCompleteTimer = null;
            }

            initComplete = false;
            CrestronConsole.PrintLine("[Reload] Cleanup complete, waiting for IPID release...");
            Thread.Sleep(2000); // Allow runtime to fully release IPIDs
            CrestronConsole.PrintLine("[Reload] Ready to re-initialize.");
        }

        /// <summary>
        /// Runs one initialization step, contained.
        ///
        /// ⚠ WHY THIS EXISTS: InitializeSystem used to be one big try/catch, so **any** throw in
        /// any step abandoned every step after it. On 2026-08-06 a single bad config number
        /// ("The given key '88' was not present in the dictionary") aborted init partway, which
        /// meant `subsystemEISC` never got its init-complete flag and `InitCompleteTimer` never
        /// started — so the whole system appeared dead, with one unattributable line in the error
        /// log. A config typo must never be able to do that; see the placeholder-room-number rule.
        ///
        /// Also logs the STACK TRACE. The old handler logged only e.Message, which named neither
        /// the step nor the line — the reason that failure could not be diagnosed from the log.
        /// </summary>
        private bool InitStep(string name, Action work)
        {
            try
            {
                work();
                return true;
            }
            catch (Exception ex)
            {
                CrestronConsole.PrintLine("ERROR: init step '{0}' FAILED: {1}", name, ex.Message);
                CrestronConsole.PrintLine("  at: {0}", ex.StackTrace);
                ErrorLog.Error("Init step '{0}' failed: {1} | {2}", name, ex.Message, ex.StackTrace);
                return false;
            }
        }

        public override void InitializeSystem()
        {
            try
            {
                // Write any pending TV/music state now, and ignore changes until the restore below:
                // building the rooms zeroes every source, and that must not be saved or logged.
                if (avState != null) { avState.Suspend(); }

                if (watchdogLink != null) { watchdogLink.Start(); }

                // Cleanup previous devices if this is a reload (not first boot)
                CleanupForReload();

                // Bring up ConfigEditor API early so it is available even if later init steps fail.
                EnsureConfigEditorServerStarted("InitializeSystem-start");

                CrestronConsole.PrintLine("system setup start");
                this.SystemSetup();
                CrestronConsole.PrintLine("system setup complete");

                // Run the config validator EARLY, not only at the end. It is read-only and
                // self-guarded, and it names config numbers that don't resolve — which is exactly
                // the class of problem that throws mid-init. Running it only at the end meant that
                // when a bad number DID throw, the one report that would have identified it was
                // the thing that got skipped.
                InitStep("ConfigValidator (early)", () => Diagnostics.ConfigValidator.Report(this, null));
                LoadFavorites();
                quickActionManager.Load();
                cameraManager.Load();
                intercomManager.Load();
                CreateAndRegisterEISCs();
                // Straight after registration, before the links connect: SIMPL's first update from
                // this program must carry the real NAX routing and TV/receiver inputs, not a
                // restarted program's zeros (0 on both makes the SIMPL room module switch the TV off).
                if (avState != null) { avState.RestoreEiscRouting(); }
                // Same for each panel's video/audio flags and source equip ID (both 0x8E), and
                // each room's volume owner, which the panel startup below reads.
                if (avState != null) { avState.RestorePanels(); }
                CrestronConsole.PrintLine("EISC setup complete");
                // At boot the LAN adapter hasn't always acquired its DHCP address yet, so GET_CURRENT_IP_ADDRESS
                // returns the literal sentinel "invalid value" (the web-port params are static config, so those
                // come back immediately - that's why ports were valid while the IP wasn't). That bad IP was ending
                // up as the host in local-path room image URLs (https://invalid value:444/HOME.JPG). Retry until the
                // adapter reports a real dotted IP. The XPanel is always local, so a valid LAN IP is the only correct
                // value here - there is intentionally no DDNS fallback (DDNS is only for the remote iPad app path).
                IPaddress = ResolveLanIpAddress(retries: 10, delayMs: 1000);
                httpPort = CrestronEthernetHelper.GetEthernetParameter(CrestronEthernetHelper.ETHERNET_PARAMETER_TO_GET.GET_WEB_PORT, CrestronEthernetHelper.GetAdapterdIdForSpecifiedAdapterType(EthernetAdapterType.EthernetLANAdapter));
                httpsPort = CrestronEthernetHelper.GetEthernetParameter(CrestronEthernetHelper.ETHERNET_PARAMETER_TO_GET.GET_SECURE_WEB_PORT, CrestronEthernetHelper.GetAdapterdIdForSpecifiedAdapterType(EthernetAdapterType.EthernetLANAdapter));
                CrestronConsole.PrintLine("IP address: {0} HTTP port: {1} HTTPS port: {2}", IPaddress, httpPort, httpsPort);
                subsystemEISC.BooleanInput[1].BoolValue = false;
                foreach (var src in manager.MusicSourceZ)
                {
                    ushort srcNum = src.Key;
                    if (manager.MusicSourceZ[srcNum].NaxBoxNumber > 0)
                    {
                        NAXsystem = true;
                    }
                }

                foreach (var tp in manager.touchpanelZ)
                {
                    ushort tpNum = tp.Key;
                    try
                    {
                        string startupNum = Convert.ToString(tpNum);
                        StartupPanel(startupNum);
                        //CrestronConsole.PrintLine("tpNum: {0}", tpNum);
                        if (manager.touchpanelZ[tpNum].ChangeRoomButtonEnable)
                        {
                            manager.touchpanelZ[tpNum].UserInterface.BooleanInput[49].BoolValue = true;
                            manager.touchpanelZ[tpNum].UserInterface.StringInput[6].StringValue = manager.ProjectInfoZ[0].ProjectName;
                            if (manager.touchpanelZ[tpNum].HTML_UI)
                            {
                            }
                            else
                            {
                                manager.touchpanelZ[tpNum].UserInterface.SmartObjects[15].UShortInput[4].UShortValue = (ushort)quickActionXML.NumberOfPresets;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        CrestronConsole.PrintLine("ERROR: StartupPanel failed for TP-{0}: {1}", tpNum, ex.Message);
                        ErrorLog.Error("StartupPanel failed for TP-{0}: {1}", tpNum, ex.Message);
                    }
                }

                // Every panel now has a room and a volume target, so define the whole
                // video/audio flag bank rather than leaving untouched panels at both-low.
                try { RefreshAllVolumeSubsystemFlags(); }
                catch (Exception ex) { CrestronConsole.PrintLine("RefreshAllVolumeSubsystemFlags failed: {0}", ex.Message); }
                if (NAXsystem)
                {
                    CrestronConsole.PrintLine("this system has NAX ---------------------------");
                }
                else
                {
                    CrestronConsole.PrintLine("this is not an NAX system---------------------");
                }

                // Each step is isolated so a bad config number cannot abandon the rest of
                // initialization — in particular the init-complete signalling at the end, without
                // which the whole system looks dead. See InitStep.
                InitStep("StartupRooms", () => StartupRooms());

                // Put every TV and music zone back the way it was before the restart. After
                // StartupRooms (displays are bound to rooms) and before the panel steps below (so
                // they show the restored state). Program state only - nothing is sent to NVX/NAX.
                InitStep("Restore AV state", () => avState.Restore());

                InitStep("UpdateRoomAVConfig", () => UpdateRoomAVConfig());

                foreach (var tp in manager.touchpanelZ)
                {
                    ushort TPNumber = tp.Value.Number;
                    InitStep("UpdateRoomOptions TP-" + TPNumber, () => UpdateRoomOptions(TPNumber));
                }

                InitStep("quickAction preset names", () =>
                {
                    for (ushort i = 0; i <= quickActionXML.NumberOfPresets; i++)
                    {
                        foreach (var tp in manager.touchpanelZ)
                        {
                            if (tp.Value.HTML_UI)
                            {
                            }
                            else
                            {
                                tp.Value.UserInterface.SmartObjects[15].StringInput[(ushort)(i + 1)].StringValue = quickActionXML.PresetName[i];
                            }
                        }
                    }
                });

                InitStep("PushMusicSourceCatalog", () => PushMusicSourceCatalog());
                // Zone / NAX source names to SIMPL (musicEISC1 serials 200+, 500+). Also re-sent on link-up.
                InitStep("RequestMusicSources", () => musicSystemControl.RequestMusicSources());

                // MUST run even if a step above failed. This is the signal the rest of the system
                // waits on; skipping it is what turned one bad config key into a dead system.
                subsystemEISC.BooleanInput[1].BoolValue = true;
                InitCompleteTimer = new CTimer(InitCompleteCallback, 0, 20000);

                // Retry once at end in case a prior reload/unregister path changed state.
                EnsureConfigEditorServerStarted("InitializeSystem-end");

                // Report any config number that doesn't resolve. Every case is tolerated at runtime
                // (some, like AVR displays on placeholder room numbers, are deliberate) — this just
                // makes them visible instead of leaving them to be discovered by a crash.
                Diagnostics.ConfigValidator.Report(this, null);
            }
            catch (Exception e)
            {
                // Stack trace included deliberately: a bare e.Message ("The given key '88' was not
                // present in the dictionary") names neither the step nor the line, and cost a full
                // debug round because it read as "nothing interesting in the log".
                CrestronConsole.PrintLine("Error in InitializeSystem: {0}", e.Message);
                CrestronConsole.PrintLine("  at: {0}", e.StackTrace);
                ErrorLog.Error("Error in InitializeSystem: {0} | {1}", e.Message, e.StackTrace);

                // Keep ConfigEditor API available for diagnostics and recovery even on init errors.
                EnsureConfigEditorServerStarted("InitializeSystem-catch");

                // Signal init-complete anyway. A partly-initialized system that responds is far
                // more useful — and far more diagnosable — than one that silently does nothing,
                // and this is the path that left every panel dead.
                try
                {
                    if (subsystemEISC != null) { subsystemEISC.BooleanInput[1].BoolValue = true; }
                    if (InitCompleteTimer == null) { InitCompleteTimer = new CTimer(InitCompleteCallback, 0, 20000); }
                }
                catch (Exception ex2)
                {
                    ErrorLog.Error("Error signalling init-complete after init failure: {0}", ex2.Message);
                }
            }
        }

        /// <summary>
        /// Reads the LAN adapter's current IP address, retrying while the platform returns the
        /// "invalid value" sentinel (or anything that isn't a valid dotted IP) - typically because the
        /// adapter hasn't finished acquiring its DHCP address yet at boot. The XPanel is always local, so a
        /// valid LAN IP is the only correct host for local-path image URLs; there is no DDNS fallback here.
        /// </summary>
        private string ResolveLanIpAddress(int retries, int delayMs)
        {
            string ip = string.Empty;
            for (int attempt = 1; attempt <= retries; attempt++)
            {
                ip = CrestronEthernetHelper.GetEthernetParameter(
                    CrestronEthernetHelper.ETHERNET_PARAMETER_TO_GET.GET_CURRENT_IP_ADDRESS,
                    CrestronEthernetHelper.GetAdapterdIdForSpecifiedAdapterType(EthernetAdapterType.EthernetLANAdapter));

                if (IsValidIpAddress(ip))
                {
                    if (attempt > 1)
                        CrestronConsole.PrintLine("LAN IP resolved on attempt {0}: {1}", attempt, ip);
                    return ip;
                }

                CrestronConsole.PrintLine("LAN IP not ready (attempt {0}/{1}), got '{2}' - retrying in {3}ms",
                    attempt, retries, ip, delayMs);
                if (attempt < retries)
                    Thread.Sleep(delayMs);
            }

            CrestronConsole.PrintLine("ERROR: LAN IP never resolved after {0} attempts (last value '{1}'). Room image URLs will be invalid.", retries, ip);
            ErrorLog.Error("LAN IP never resolved after {0} attempts (last value '{1}').", retries, ip);
            return ip;
        }

        /// <summary>Returns true only for a well-formed dotted IPv4/IPv6 address (rejects "invalid value", empty, etc.).</summary>
        private static bool IsValidIpAddress(string value)
        {
            System.Net.IPAddress parsed;
            return !string.IsNullOrEmpty(value)
                && value.IndexOf(' ') < 0
                && System.Net.IPAddress.TryParse(value, out parsed);
        }

        private void EnsureConfigEditorServerStarted(string phase)
        {
            try
            {
                if (_configEditorServer == null)
                {
                    _configEditorServer = new ConfigEditor.ConfigEditorServer(this);
                }
                if (ConfigBackup == null)
                {
                    ConfigBackup = new ConfigEditor.ConfigBackupManager();
                }

                _configEditorServer.Start();
                CrestronConsole.PrintLine("[ConfigEditor] Ensure start requested ({0})", phase);
            }
            catch (Exception ex)
            {
                CrestronConsole.PrintLine("[ConfigEditor] Ensure start failed ({0}): {1}", phase, ex.Message);
                ErrorLog.Error("[ConfigEditor] Ensure start failed ({0}): {1}", phase, ex.Message);
            }
        }

        private void InitCompleteCallback(object obj)
        {
            CrestronConsole.PrintLine("##############     INIT COMPLETE CALLBACK {0}:{1}", DateTime.Now.Second, DateTime.Now.Millisecond);
            InitCompleteTimer.Stop();
            InitCompleteTimer.Dispose();
            initComplete = true;
        }

        public object SystemSetup()
        {
            this.config = new Configuration.ConfigManager();
            this.quickActionXML = new QuickActions.QuickActionXML(this);

            string configFilePath = this.config.FindLatestConfigFile();

            // If no config file was found, fall back to the default path
            if (string.IsNullOrEmpty(configFilePath))
            {
                configFilePath = @"\nvram\ACSconfig.json";
                CrestronConsole.PrintLine("No config files found, falling back to default: {0}", configFilePath);
            }

            // Try to read the config
            if (this.config.ReadConfig(configFilePath, true))
            {
                CrestronConsole.PrintLine("read config - starting manager");
                this.manager = new SystemManager(this.config.RoomConfig, this);
                CrestronConsole.PrintLine("read config ok");
            }
            else
            {
                ErrorLog.Error("Unable to read config!!!!");
                CrestronConsole.PrintLine("unable to read config");
            }
            try
            {
                this.quickActionXML.readXML(@"\nvram\quickActionConfig.xml");
                for (ushort x = 0; x < quickActionXML.NumberOfPresets; x++)
                {
                    CrestronConsole.PrintLine("no whammy = {0} {1}", this.quickActionXML.PresetName[x], this.quickActionXML.Sources[x, 2]);
                }
            }
            catch (Exception e) {
                ErrorLog.Error("Error reading quick action xml: {0}", e.Message);
                CrestronConsole.PrintLine("Error reading quick action xml: {0}", e.Message);
            }
            return null;
        }
        #endregion
    }
}