//-----------------------------------------------------------------------
// <copyright file="TouchpanelUI.SigChange.cs" company="Crestron">
//     Copyright (c) Crestron Electronics. All rights reserved.
// </copyright>
//-----------------------------------------------------------------------
using System;
using Crestron.SimplSharp;
using Crestron.SimplSharpPro;
using Crestron.SimplSharpPro.CrestronThread;
using Crestron.SimplSharpPro.DeviceSupport;

namespace ACS_4Series_Template_V3.UI
{
    /// <summary>
    /// UserInterface signal change handling for TouchpanelUI.
    ///
    /// **Joins handled here are easy to miss when someone goes looking for a free number.** Most
    /// are matched inline against a literal or a range rather than declared as a named constant,
    /// so a grep for `= 1234;` finds nothing. `html/DIRECT-JOINS.md` calls this file out by name
    /// for exactly that reason. If you add a join here, add its row there in the same commit.
    ///
    /// Low joins are worse: `UI/TouchpanelUI.PageFlips.cs` claims scattered numbers across
    /// 121-200 by arithmetic (`pageNumber + 120`, `140 + subpageScenario`, `170 + scenario`,
    /// `190 + scenario`) and no table lists them. Read that file before reusing anything under 200.
    /// </summary>
    public partial class TouchpanelUI
    {
        // Timed by the DispatchMonitor flight recorder; the body is UserInterfaceObject_SigChangeCore.
        private void UserInterfaceObject_SigChange(BasicTriList currentDevice, SigEventArgs args)
        {
            int diagToken = Diagnostics.DispatchMonitor.Enter(DiagSrc, Diagnostics.DispatchMonitor.Describe(args.Sig));
            try { UserInterfaceObject_SigChangeCore(currentDevice, args); }
            finally { Diagnostics.DispatchMonitor.Exit(diagToken); }
        }

        private void UserInterfaceObject_SigChangeCore(BasicTriList currentDevice, SigEventArgs args)
        {
            // Any panel signal counts as activity, except what the page sends by itself (status,
            // reports): see IsPanelTelemetry in TouchpanelUI.Core.cs.
            if (!IsPanelTelemetry(args.Sig)) { ResetIdleTimer(); }
            if (args.Sig.Type == eSigType.Bool)
            {
                HandleBooleanSigChange(currentDevice, args);
            }
            else if (args.Sig.Type == eSigType.UShort)
            {
                HandleUShortSigChange(currentDevice, args);
            }
            else if (args.Sig.Type == eSigType.String)
            {
                _parent.manager.ipidToNumberMap.TryGetValue(currentDevice.ID, out ushort tpNumber);
                //CrestronConsole.PrintLine("Serial Event: join {0}, TP Number: {1}, Value: \"{2}\"",
                    //args.Sig.Number, tpNumber, args.Sig.StringValue);

                // Quick-actions command channel (raw serial 1531, JSON) from HTML panels
                if (args.Sig.Number == QuickActions.QuickActionManager.CommandJoin && this.HTML_UI)
                {
                    _parent.quickActionManager.HandleCommand(this.Number, args.Sig.StringValue);
                    return;
                }

                // Fireplace command (raw serial 1601, "<index>:on" / "<index>:off") from HTML panels
                if (args.Sig.Number == LightingScenario2Control.FireplaceCommandJoin
                    && this.HTML_UI && _parent.lightingScenario2Control != null)
                {
                    _parent.lightingScenario2Control.HandleFireplaceCommand(
                        this.Number, args.Sig.StringValue);
                    return;
                }

                // Heater command (raw serial 1651, "<heater>:<button>") from HTML panels
                if (args.Sig.Number == LightingScenario2Control.HeaterCommandJoin
                    && this.HTML_UI && _parent.lightingScenario2Control != null)
                {
                    _parent.lightingScenario2Control.HandleHeaterCommand(
                        this.Number, args.Sig.StringValue);
                    return;
                }

                // DCI server / projector commands (raw serials 1624 and 1626) from HTML panels.
                // Forwarded to the barcoAlchemy EISC - see Alchemy/AlchemyRelay.cs.
                if (this.HTML_UI && _parent.alchemyRelay != null)
                {
                    if (args.Sig.Number == Alchemy.AlchemyRelay.MediaCommandJoin)
                    {
                        _parent.alchemyRelay.HandleMediaCommand(this.Number, args.Sig.StringValue);
                        return;
                    }
                    if (args.Sig.Number == Alchemy.AlchemyRelay.ProjectorCommandJoin)
                    {
                        _parent.alchemyRelay.HandleProjectorCommand(this.Number, args.Sig.StringValue);
                        return;
                    }
                }

                // Sonos media player (raw serials 1591/1593, JSON) from HTML panels. The relay
                // stamps this panel's current AudioID and forwards to App03 - see
                // Sonos/SonosRelay.cs. Nothing here parses the payload.
                if (this.HTML_UI && _parent.sonosRelay != null
                    && _parent.sonosRelay.HandlePanelSig(this, args))
                {
                    return;
                }

                // Music menu state report (raw serial 1527, JSON) from HTML panels.
                // The panel telling us what is actually on screen — see TouchpanelUI.Menus.cs.
                if (args.Sig.Number == MenuStateJoin && this.HTML_UI)
                {
                    HandleMenuState(args.Sig.StringValue);
                    return;
                }

                // Cameras select channel (raw serial 1542, JSON) from HTML panels
                if (args.Sig.Number == Cameras.CameraManager.SelectJoin && this.HTML_UI)
                {
                    _parent.cameraManager.HandleSelect(this.Number, args.Sig.StringValue);
                    return;
                }

                // ch5-video play-gate report (raw serial 1555) from HTML panels. Diagnostic
                // only: the gate is HTML-owned and this says what HTML asked of it, which the
                // decoder state joins cannot tell us.
                if (args.Sig.Number == Cameras.CameraManager.GateReportJoin && this.HTML_UI
                    && _parent.cameraManager != null)
                {
                    _parent.cameraManager.LogGateReport(this.Number, args.Sig.StringValue);
                    return;
                }

                // Web-app health report (raw serial 1558) from HTML panels — [PANELMEM].
                if (args.Sig.Number == Diagnostics.PanelHealth.ReportJoin && this.HTML_UI
                    && _parent.panelHealth != null)
                {
                    _parent.panelHealth.LogReport(this.Number, args.Sig.StringValue);
                    return;
                }

                // Tap / main-thread-freeze trace (raw serial 1571) from HTML panels — [TAP] / [STALL].
                if (args.Sig.Number == Diagnostics.PanelHealth.TraceJoin && this.HTML_UI
                    && _parent.panelHealth != null)
                {
                    _parent.panelHealth.Taps.Handle(this.Number, args.Sig.StringValue);
                    return;
                }

                // Boot timeline (raw serial 1572) from HTML panels — [BOOT], one per page load.
                if (args.Sig.Number == Diagnostics.PanelHealth.BootJoin && this.HTML_UI
                    && _parent.panelHealth != null)
                {
                    _parent.panelHealth.LogBoot(this.Number, args.Sig.StringValue);
                    return;
                }

                // Room image load results (raw serial 1573) — [IMG] lines, printed only after
                // 'imglog on'. Kept for diagnosis: see docs/RoomImagesTroubleshooting.md.
                if (args.Sig.Number == Diagnostics.PanelHealth.ImageJoin && this.HTML_UI)
                {
                    if (Diagnostics.PanelHealth.ImageLogEnabled)
                        CrestronConsole.PrintLine("[IMG] TP-{0} remote={1} {2}", this.Number, this.IsConnectedRemotely, args.Sig.StringValue);
                    return;
                }

                // Doorbell chime report (raw serial 1557) from HTML panels.
                if (args.Sig.Number == Cameras.CameraManager.ChimeReportJoin && this.HTML_UI
                    && _parent.cameraManager != null)
                {
                    _parent.cameraManager.LogChimeReport(this.Number, args.Sig.StringValue);
                    return;
                }

                // Intercom command channel (raw serial 1561, JSON) from HTML panels
                if (args.Sig.Number == Intercom.IntercomManager.CommandJoin && this.HTML_UI
                    && _parent.intercomManager != null)
                {
                    _parent.intercomManager.HandleCommand(this.Number, args.Sig.StringValue);
                    return;
                }

                // ch5-video diagnostics from the Cameras page (raw serials 1552/1553)
                if (this.HTML_UI && _parent.cameraManager != null
                    && Cameras.CameraManager.IsVideoDiagSerialJoin(args.Sig.Number))
                {
                    _parent.cameraManager.LogVideoDiag(this.Number, args.Sig.Number, args.Sig.StringValue);
                    return;
                }

                // ch5-video diagnostics from the Intercom page (raw serials 1568/1569).
                // Its own joins, not the Cameras ones, so the console line names the page
                // the stream actually belongs to.
                if (this.HTML_UI && _parent.intercomManager != null
                    && Intercom.IntercomManager.IsVideoDiagSerialJoin(args.Sig.Number))
                {
                    _parent.intercomManager.LogVideoDiag(this.Number, args.Sig.Number, args.Sig.StringValue);
                    return;
                }

                // TSR-310 voice/speech recognition result → route to subsystem EISC for Apple TV module Voice_Data
                if (args.Sig.Number == 29000 && this.TSR310 != null && !string.IsNullOrEmpty(args.Sig.StringValue))
                {
                    CrestronConsole.PrintLine("TP-{0} Voice command: \"{1}\"", this.Number, args.Sig.StringValue);
                    ushort eiscJoin = (ushort)((this.Number - 1) * 100 + 2);
                    if (this.Number <= 20)
                    {
                        _parent.subsystemControlEISC.StringInput[eiscJoin].StringValue = args.Sig.StringValue;
                    }
                    else
                    {
                        ushort adjustedJoin = (ushort)(eiscJoin - (20 * 100));
                        _parent.subsystemControlEISC2.StringInput[adjustedJoin].StringValue = args.Sig.StringValue;
                    }
                }
            }
        }

        private void HandleUShortSigChange(BasicTriList currentDevice, SigEventArgs args)
        {
            // Fireplace page opened and is asking for the current catalog (raw analog 1603).
            if (args.Sig.Number == LightingScenario2Control.FireplaceRepublishJoin
                && this.HTML_UI && _parent.lightingScenario2Control != null)
            {
                _parent.lightingScenario2Control.HandleFireplaceRepublish(this.Number);
                return;
            }

            // Heater page opened and is asking for the current catalog (raw analog 1653).
            if (args.Sig.Number == LightingScenario2Control.HeaterRepublishJoin
                && this.HTML_UI && _parent.lightingScenario2Control != null)
            {
                _parent.lightingScenario2Control.HandleHeaterRepublish(this.Number);
                return;
            }

            // DCI server page opened and is asking for the current state (raw analog 1622).
            if (args.Sig.Number == Alchemy.AlchemyRelay.RepublishJoin
                && this.HTML_UI && _parent.alchemyRelay != null)
            {
                _parent.alchemyRelay.HandleRepublish(this.Number);
                return;
            }

            // ch5-video diagnostics from the Cameras page (raw analogs 1550/1551/1554).
            if (this.HTML_UI && _parent.cameraManager != null
                && Cameras.CameraManager.IsVideoDiagAnalogJoin(args.Sig.Number))
            {
                _parent.cameraManager.LogVideoDiag(this.Number, args.Sig.Number, args.Sig.UShortValue.ToString());
                return;
            }

            // ch5-video diagnostics from the Intercom page (raw analogs 1566/1567/1570).
            if (this.HTML_UI && _parent.intercomManager != null
                && Intercom.IntercomManager.IsVideoDiagAnalogJoin(args.Sig.Number))
            {
                _parent.intercomManager.LogVideoDiag(this.Number, args.Sig.Number, args.Sig.UShortValue.ToString());
                return;
            }

            // Intercom panel-speaker volume slider (raw analog 1564) from HTML panels.
            if (this.HTML_UI && _parent.intercomManager != null
                && args.Sig.Number == Intercom.IntercomManager.VolumeSetJoin)
            {
                _parent.intercomManager.HandleVolume(this.Number, args.Sig.UShortValue);
                return;
            }

            // Audio source page volume slider (AUDIO_SUB1) — raw analog join 2.
            // Feedback also uses join 2 (UShortInput[2] set by MusicSigChange.ZoneVolumeChanged).
            if (args.Sig.Number == 2)
            {
                if (this.CurrentSubsystemIsAudio &&
                    _parent.manager.RoomZ.ContainsKey(this.CurrentRoomNum))
                {
                    ushort audioID = _parent.manager.RoomZ[this.CurrentRoomNum].AudioID;
                    _parent.musicEISC1.UShortInput[audioID].UShortValue = args.Sig.UShortValue;
                }
            }
        }

        // HTML "page ready" pull. The HTML app pulses this digital join when it (re)loads to
        // ask the program to (re)drive its page. Needed because a CH5/HTML-only reload does NOT
        // raise a panel offline->online event (the CIP device stays online), so the reconnect
        // path (ConnectionStatusChange -> StartupPanel -> GoToDefaultPage) never fires and the
        // top-level home/room page bools — reset to false by the reload — are never re-asserted,
        // leaving the panel blank until a full program restart.
        private const ushort PageReadyJoin = 1521;
        private DateTime _lastPageReady = DateTime.MinValue;

        private void HandleBooleanSigChange(BasicTriList currentDevice, SigEventArgs args)
        {
            if (args.Sig.BoolValue) NoteTsrActivity(args.Sig.Number, "join " + args.Sig.Number);
            // Tap trace: every press that arrives, so a [TAP] the panel says it sent can be
            // checked against it (LOST). Before anything that returns early.
            if (args.Sig.BoolValue && this.HTML_UI && _parent.panelHealth != null)
            {
                _parent.panelHealth.Taps.NotePress(this.Number, args.Sig.Number);
            }
            // HTML page-ready pull (see PageReadyJoin). Handle before anything else and return.
            if (args.Sig.Number == PageReadyJoin && this.HTML_UI && args.Sig.BoolValue)
            {
                // Debounce: the HTML retries a few times to beat the connect race, and each
                // retry that lands would otherwise re-drive the page redundantly.
                if ((DateTime.Now - _lastPageReady).TotalMilliseconds >= 1500)
                {
                    _lastPageReady = DateTime.Now;
                    CrestronConsole.PrintLine(LogHeader + "TP-{0} HTML page-ready -> GoToDefaultPage", this.Number);

                    // A reload wipes every menu off the screen without the panel ever
                    // reporting them closed — it has no memory of having opened them. Without
                    // this, the open-set keeps entries for menus that no longer exist and
                    // AnyMusicMenuOpen() suppresses the media player forever. The panel is
                    // showing nothing at this instant, so the empty set is the truth.
                    ForgetOpenMenus();

                    // A page that reloads while the panel stays online (`reloadpanel`) never
                    // gets StartupPanel, so it would come back with no camera buttons, no
                    // intercom state — anything only pushed on panel-online. Re-push it here.
                    _parent.ResendHtmlPanelState(this.Number);

                    // The fresh page has lost its copy of the top-level page joins, but this side
                    // still holds them true, and a bool only goes on the wire when it CHANGES. So
                    // GoToDefaultPage writing 11 (home) or 100 (room) true again sent nothing, and
                    // the page-ready pull could not re-drive the very page it exists for. Seen
                    // 2026-10-26 on Crestron One iPhones: black loader, then blank white, until
                    // Room List (which drops 11) made the next Home a real change. Dropping both
                    // here makes the re-assert below a real false->true transition.
                    this.UserInterface.BooleanInput[11].BoolValue = false;
                    this.UserInterface.BooleanInput[100].BoolValue = false;

                    _parent.GoToDefaultPage(this.Number, true);
                }
                return;
            }
            //TSR-310 VOLUME — joins 6 (up), 7 (down), 8 (mute).
            //Target (audio vs video) comes from RouteVolume, NOT from CurrentSubsystemIsAudio:
            //that flag is cleared by navigation, so browsing to Lights used to silently hand the
            //buttons to video. See ControlSystem.ResolveVolumeTargetIsAudio.
            if (args.Sig.Number == 6)
            {
                if (this.TSR310 != null)
                {
                    ShowVolumePopup(args.Sig.BoolValue);
                    RouteVolume(eVolumeCommand.Up, args.Sig.BoolValue, "TSR join6");
                }
            }
            else if (args.Sig.Number == 7)
            {
                if (this.TSR310 != null)
                {
                    ShowVolumePopup(args.Sig.BoolValue);
                    RouteVolume(eVolumeCommand.Down, args.Sig.BoolValue, "TSR join7");
                }
            }
            else if (args.Sig.Number == 8 && args.Sig.BoolValue)
            {
                if (this.TSR310 != null)
                {
                    CrestronConsole.PrintLine("[VolIR] TP-{0} MUTE from TSR-310 hard key (join 8)", this.Number);
                    RouteVolume(eVolumeCommand.Mute, true, "TSR join8");
                }
            }
            // TSR-310 mic/voice button
            else if (args.Sig.Number == 31 && args.Sig.BoolValue)
            {
                if (this.TSR310 != null)
                {
                    CrestronConsole.PrintLine("TP-{0} Mic button pressed", this.Number);
                    SendToSubsystemEISC((ushort)(((Number - 1) * 200) + 157), true);
                    SendToSubsystemEISC((ushort)(((Number - 1) * 200) + 157), false);
                }
            }
            // Video volume buttons (from iPad / HTML / touchpanel).
            // 154/155/156 go through RouteVolume so every volume input path — these, the TSR-310
            // raw joins 6/7/8, and the hard keys — lands on the same dedicated video joins (or on
            // musicEISC1 when the room's last selected subsystem is audio). The rest of the
            // 151-159 block is unrelated and still rides the subsystem EISC.
            else if (args.Sig.Number > 150 && args.Sig.Number < 160)
            {
                if (args.Sig.Number == 154) { RouteVolume(eVolumeCommand.Up, args.Sig.BoolValue, "panel join154"); }
                else if (args.Sig.Number == 155) { RouteVolume(eVolumeCommand.Down, args.Sig.BoolValue, "panel join155"); }
                else if (args.Sig.Number == 156) { if (args.Sig.BoolValue) { CrestronConsole.PrintLine("[VolIR] TP-{0} MUTE from panel join 156", this.Number); RouteVolume(eVolumeCommand.Mute, true, "panel join156"); } }
                else
                {
                    SendToSubsystemEISC((ushort)(((Number - 1) * 200) + args.Sig.Number), args.Sig.BoolValue);
                }
            }
            // 160 is the sleep button 180 is the format button
            else if (args.Sig.Number > 180 && args.Sig.Number <= 200)
            {
                SendToSubsystemEISC((ushort)(((Number - 1) * 200) + args.Sig.Number), args.Sig.BoolValue);
            }
            else if (args.Sig.Number > 200 && args.Sig.Number <= 350)
            {
                SendToSubsystemEISC((ushort)(((Number - 1) * 200) + args.Sig.Number - 200), args.Sig.BoolValue);
            }
            else if (args.Sig.Number >= 351 && args.Sig.Number <= 361)
            {
                //CrestronConsole.PrintLine("[ChannelSettings] TP-{0} join {1} val={2} TSR310={3} HTML_UI={4} chanSettings={5}",
                  //  this.Number, args.Sig.Number, args.Sig.BoolValue,
                    //this.TSR310 != null, this.HTML_UI, _parent.channelSettings != null);

                // These joins are dual-purpose: on a TSR-310 they are the favorite-channel
                // buttons (351-356) and "More" (357); on an HTML panel the same joins are
                // display-select slots. Split on panel type, not on join number alone.
                if (this.TSR310 != null && args.Sig.BoolValue && _parent.channelSettings != null && args.Sig.Number <= 357)
                {
                    if (args.Sig.Number == 357)
                    {
                        _parent.channelSettings.HandleMoreButtonPress(this.Number);
                    }
                    else
                    {
                        _parent.channelSettings.HandleChannelButtonPress(this.Number, (ushort)args.Sig.Number);
                    }
                }
                else if (this.HTML_UI && args.Sig.BoolValue)
                {
                    // Join 351 (open/close the select-display panel) is no longer sent by HTML
                    // panels — that is local state now, like the lift/format/sleep dropdowns,
                    // and its contents are kept fresh by UpdateDisplaysAvailableForSelection on
                    // every room/source change rather than on open. Only the SELECTION
                    // (352-361) still reaches the program, because picking a display is a real
                    // command. The panel closes its own menu afterwards.
                    if (args.Sig.Number > 351)
                    {
                        // Display selection buttons (joins 352-361 → button number 1-10)
                        ushort displayButtonNumber = (ushort)(args.Sig.Number - 351);
                        _parent.videoSystemControl.SelectDisplay(this.Number, displayButtonNumber);
                    }
                }
            }
            else if (args.Sig.Number > 500 && args.Sig.Number < 510) {
                if (this.TSR310 != null) {
                    // Selects on a quick press + RELEASE, never on the press (see TSRSourceEdge).
                    if (TSRSourceEdge(args)) HandleTSRVideoSourceSelect(args);
                }
            }
            else if (args.Sig.Number == 510) {
                if (this.TSR310 != null && args.Sig.BoolValue) {
                    this.CurrentVSrcGroupNum++;
                    _parent.SetVSRCGroup(this.Number, this.CurrentVSrcGroupNum);
                }
            }
            else if (args.Sig.Number == 530)
            {
                if (this.TSR310 != null && args.Sig.BoolValue)
                {
                    CrestronConsole.PrintLine("TP-{0} More Audio Sources pressed, group {1}", this.Number, this.CurrentASrcGroupNum + 1);
                    this.CurrentASrcGroupNum++;
                    _parent.SetASRCGroup(this.Number, this.CurrentASrcGroupNum);
                }
            }
            else if (args.Sig.Number > 530 && args.Sig.Number < 540)
            {
                if (this.TSR310 != null)
                {
                    // Same press + release gate as the video source buttons above: a stuck press
                    // can hit the audio source list just as easily.
                    if (TSRSourceEdge(args)) HandleTSRAudioSourceSelect(args);
                }
            }
            else if (args.Sig.Number > 600 && args.Sig.Number < 701)
            {
                HandleSubsystemButtons(args);//600 to 700 subsystem buttons
            }
            else if (args.Sig.Number > 750 && args.Sig.Number < 800)
            {
                _parent.securityEISC.BooleanInput[(ushort)(args.Sig.Number - 750)].BoolValue = args.Sig.BoolValue;
            }
            else if (args.Sig.Number == 1007)
            {
                // Main volume up
                //CrestronConsole.PrintLine("TP-{0} audioID: {1}", this.Number, _parent.manager.RoomZ[this.CurrentRoomNum].AudioID);
                _parent.musicEISC1.BooleanInput[(ushort)(_parent.manager.RoomZ[this.CurrentRoomNum].AudioID)].BoolValue = args.Sig.BoolValue;
            }
            else if (args.Sig.Number == 1008)
            {
                // Main volume down
                //CrestronConsole.PrintLine("TP-{0} audioID: {1}", this.Number, _parent.manager.RoomZ[this.CurrentRoomNum].AudioID);
                _parent.musicEISC1.BooleanInput[(ushort)(_parent.manager.RoomZ[this.CurrentRoomNum].AudioID + 100)].BoolValue = args.Sig.BoolValue;
            }
            // TSR-310 fireplace (1604-1607): hold-for-confirm On, Off, Confirm, Cancel. Press AND
            // release are passed through -- the 2 s hold is timed in C# from the two edges.
            else if (args.Sig.Number >= LightingScenario2Control.TsrFireplaceHoldJoin
                && args.Sig.Number <= LightingScenario2Control.TsrFireplaceCancelJoin)
            {
                if (this.TSR310 != null && _parent.lightingScenario2Control != null)
                {
                    _parent.lightingScenario2Control.HandleTsrFireplaceButton(
                        this.Number, args.Sig.Number, args.Sig.BoolValue);
                }
            }
            // Theater warming / cooling Exit buttons (1631 / 1632). Dumb panels in practice --
            // the HTML overlays have no exit. Rising edge only, and the dismissal is sticky for
            // the rest of that transition: the progress analog republishes on every tick, so a
            // plain join clear would be undone within the second and the button would look dead.
            else if (args.Sig.Number == 1631 || args.Sig.Number == 1632)
            {
                if (args.Sig.BoolValue && _parent.alchemyRelay != null)
                {
                    _parent.alchemyRelay.DismissTransition(this.Number, args.Sig.Number == 1631);
                }
            }
            // TSR-310 Lighting: Scene select (1101-1110)
            else if (args.Sig.Number >= 1101 && args.Sig.Number <= 1110)
            {
                CrestronConsole.PrintLine("TP-{0} Lighting scene join {1}, BoolValue={2}, TSR310={3}, lightingCtrl={4}",
                    this.Number, args.Sig.Number, args.Sig.BoolValue,
                    this.TSR310 != null ? "yes" : "no",
                    _parent.lightingScenario2Control != null ? "yes" : "no");
                if (this.TSR310 != null && args.Sig.BoolValue && _parent.lightingScenario2Control != null)
                {
                    int sceneIndex = (int)(args.Sig.Number - 1101);
                    _parent.lightingScenario2Control.TSRSceneSelect(this.Number, sceneIndex);
                }
            }
            // TSR-310 Lighting: House scene recall (1111-1120)
            else if (args.Sig.Number >= 1111 && args.Sig.Number <= 1120)
            {
                CrestronConsole.PrintLine("TP-{0} Lighting house scene join {1}, BoolValue={2}, TSR310={3}, lightingCtrl={4}",
                    this.Number, args.Sig.Number, args.Sig.BoolValue,
                    this.TSR310 != null ? "yes" : "no",
                    _parent.lightingScenario2Control != null ? "yes" : "no");
                if (this.TSR310 != null && args.Sig.BoolValue && _parent.lightingScenario2Control != null)
                {
                    int houseSceneIndex = (int)(args.Sig.Number - 1111);
                    _parent.lightingScenario2Control.TSRHouseSceneRecall(this.Number, houseSceneIndex);
                }
            }
            else if (args.Sig.BoolValue == true)
            {
                HandleBooleanPressEvents(currentDevice, args);
            }
        }

        private void HandleSubsystemButtons(SigEventArgs args)
        {
            if (this.CurrentSubsystemIsClimate)
            {
                ushort climateID = _parent.manager.RoomZ[this.CurrentRoomNum].ClimateID;
                ushort buttonNumber = (ushort)(climateID * 30 + args.Sig.Number - 130);
                _parent.HVACEISC.BooleanInput[buttonNumber].BoolValue = args.Sig.BoolValue;
            }
            else
            {
                ushort buttonNumber = (ushort)(args.Sig.Number - 600);
                ushort eiscPos = (ushort)(((this.Number - 1) * 200) + buttonNumber);
                SendToSubsystemEISC(eiscPos, args.Sig.BoolValue);//from HandleSubsystemButtons
            }
        }

        /// <summary>
        /// Routes a boolean signal to the appropriate subsystem control EISC.
        /// TP 1-20 use subsystemControlEISC (0x9D), TP 21+ use subsystemControlEISC2 (0x9E) with offset reset.
        /// </summary>
        private void SendToSubsystemEISC(ushort eiscPosition, bool value)
        {
            if (this.Number <= 20)
            {
                _parent.subsystemControlEISC.BooleanInput[eiscPosition].BoolValue = value;
            }
            else
            {
                // TP 21+ goes to EISC2 with offset recalculated from TP 21 as "TP 1"
                ushort adjustedPos = (ushort)(eiscPosition - (20 * 200));
                _parent.subsystemControlEISC2.BooleanInput[adjustedPos].BoolValue = value;
            }
        }



        private void ShowVolumePopup(bool buttonPressed)
        {
            // Show the appropriate volume subpage. Must use the SAME resolver as RouteVolume,
            // otherwise the popup can show the audio bar while the buttons ramp video.
            bool toAudio = _parent.ResolveVolumeTargetIsAudio(this.Number);
            ushort volumeJoin = (ushort)(toAudio ? 45 : 44);

            // For video volume (join 44), only show if the config scenario has volume feedback.
            // The rule lives in VideoSystemControl.VideoVolumeHasFeedback, which also drives the
            // gauge join 153 — the popup and the gauge must never disagree about whether there
            // is a level to draw. The buttons still ramp; there is just nothing to show.
            if (volumeJoin == 44)
            {
                ushort vidConfigScenario = 0;
                if (this.CurrentDisplayNumber > 0 &&
                    _parent.manager.VideoDisplayZ.ContainsKey(this.CurrentDisplayNumber))
                {
                    vidConfigScenario = _parent.manager.VideoDisplayZ[this.CurrentDisplayNumber].VidConfigurationScenario;
                }

                if (!_parent.videoSystemControl.VideoVolumeHasFeedback(vidConfigScenario)) return;
            }

            this.UserInterface.BooleanInput[volumeJoin].BoolValue = true;

            // Reset the hide timer
            if (_volumePopupTimer != null)
            {
                _volumePopupTimer.Stop();
                _volumePopupTimer.Dispose();
                _volumePopupTimer = null;
            }

            // If button released, start 1-second hide timer
            if (!buttonPressed)
            {
                ushort capturedJoin = volumeJoin;
                _volumePopupTimer = new CTimer(o =>
                {
                    this.UserInterface.BooleanInput[capturedJoin].BoolValue = false;
                    _volumePopupTimer = null;
                }, 1000);
            }
        }

        private void HandleBooleanPressEvents(BasicTriList currentDevice, SigEventArgs args)
        {
            _parent.manager.ipidToNumberMap.TryGetValue(currentDevice.ID, out ushort tpNumber);
            CrestronConsole.PrintLine("Boolean Press Event: {0}, TP Number: {1}", args.Sig.Number, tpNumber);
            switch (args.Sig.Number)
            {
                case 1://TSR-310 Power hard key: VTPro flips to the power page locally; settle 146/147 from the room as it is now
                    if (this.TSR310 != null)
                    {
                        UpdatePowerOffChoice(this.CurrentRoomNum);
                    }
                    break;
                case 2:
                    if (this.TSR310 != null) {
                        this.TSR310.HomeButtonPress();
                    }
                    break;
                case 14:
                    HandleHomeButton(tpNumber);
                    break;
                case 15:
                    HandleRoomButton(tpNumber);
                    break;
                case 16:
                    HandleRoomListButton(tpNumber);
                    break;
                case 21:
                    this.UserInterface.BooleanInput[21].BoolValue = !this.UserInterface.BooleanInput[21].BoolValue;
                    SendMenuCommand(MenuHomeMusicControl, this.UserInterface.BooleanInput[21].BoolValue);
                    if (this.UserInterface.BooleanInput[21].BoolValue == false)
                    {
                        ClearMusicSourcePage();//close the media player menu on the home screen
                    }
                    break;
                case 22://this is the close button on the media player / audio source menu
                    ClearMusicSourcePage();//close the media player menu on the home screen
                    break;
                case 50:
                    HandleChangeRoomButton(tpNumber);//go back to the list of rooms.
                    break;
                case 53:
                    this.UserInterface.BooleanInput[53].BoolValue = !this.UserInterface.BooleanInput[53].BoolValue;
                    break;
                case 55:
                    this.UserInterface.BooleanInput[55].BoolValue = !this.UserInterface.BooleanInput[55].BoolValue;
                    break;
                case 60:
                    SleepFormatLiftMenu("LIFT", 30);
                    break;
                case 70:
                    _parent.manager.RoomZ[this.CurrentRoomNum].LiftGoWithOff = !_parent.manager.RoomZ[this.CurrentRoomNum].LiftGoWithOff;
                    this.UserInterface.BooleanInput[70].BoolValue = _parent.manager.RoomZ[this.CurrentRoomNum].LiftGoWithOff;
                    break;
                case 99:
                    HandleBackArrow(tpNumber);
                    break;
                case 100:
                    _parent.PressCloseXButton(tpNumber);
                    break;
                // Source main/keypad sub-page selection — DUMB PANELS ONLY.
                // On HTML panels this is a local VIEW owned by pageRouter.js and never reaches
                // the program (the ch5-tab-button contract bindings were removed from the source
                // snippets, which is what actually severs the path; this guard is belt-and-braces
                // against any other panel type driving these joins). See
                // PAGE-FLIP-DESCRIPTOR-PLAN.md, Phase 3.
                case 141:
                    if (this.HTML_UI) break;
                    _parent.manager.VideoSourceZ[this.CurrentVSrcNum].CurrentSubpageScenario = 1;
                    this.UserInterface.BooleanInput[141].BoolValue = true;
                    this.UserInterface.BooleanInput[142].BoolValue = false;
                    break;
                case 142:
                    if (this.HTML_UI) break;
                    _parent.manager.VideoSourceZ[this.CurrentVSrcNum].CurrentSubpageScenario = 2;
                    this.UserInterface.BooleanInput[141].BoolValue = false;
                    this.UserInterface.BooleanInput[142].BoolValue = true;
                    break;
                // TSR-310 power page (see UpdatePowerOffChoice): 148 audio off / 149 video off are
                // only offered when the two run on separate paths; 150 turns the room off.
                case 148://audio off, video stays on
                    HandleMusicOff();
                    ClearTSRAudioSourceFB();
                    ClearTSRSubsystemPageAfterOff();
                    break;
                case 149://video off, audio stays on
                    this.videoPageFlips(0);
                    this.videoButtonFB(0);
                    _parent.videoSystemControl.SelectVideoSourceFromTP(tpNumber, 0, "power page Video Off (149)");
                    ClearTSRSubsystemPageAfterOff();
                    break;
                case 150:
                    this.videoPageFlips(0);
                    this.videoButtonFB(0);
                    _parent.videoSystemControl.SelectVideoSourceFromTP(tpNumber, 0, "power page Room Off (150)");
                    _parent.musicSystemControl.PanelSelectMusicSource(tpNumber, 0, "TSR power page: Room Off (150)");
                    ushort audioID = _parent.manager.RoomZ[this.CurrentRoomNum].AudioID;
                    _parent.musicSystemControl.SwitcherAudioZoneOff(audioID);
                    ClearTSRAudioSourceFB();
                    ClearTSRSubsystemPageAfterOff();
                    break;
                case 160:
                    SleepFormatLiftMenu("SLEEP", 30);
                    break;
                case 180:
                    SleepFormatLiftMenu("FORMAT", 30);
                    break;
                case 1002:
                    HandleSharingButton();
                    break;
                case 1003:
                    HandleMusicOff();
                    break;
                case 1004:
                    HandleMusicShareToAll();
                    break;
                case 1005:
                    HandleMusicUnshareAll();
                    break;
                case 1006:
                    HandleMusicAllOff();
                    break;
                case 1009:
                    _parent.musicEISC1.BooleanInput[(ushort)(_parent.manager.RoomZ[this.CurrentRoomNum].AudioID + 200)].BoolValue = true;//mute
                    _parent.musicEISC1.BooleanInput[(ushort)(_parent.manager.RoomZ[this.CurrentRoomNum].AudioID + 200)].BoolValue = false;
                    break;
                case 1501:
                    // Open "Add room to this group" menu for the slot index staged on analog 1500.
                    _parent.OpenAddToGroupMenu(tpNumber, this.UserInterface.UShortOutput[1500].UShortValue);
                    break;
                case 1502:
                    _parent.CloseAddToGroupMenu(tpNumber);
                    break;
                case 1504:
                    // Open "Change music source for this group" menu; slot index on analog 1501.
                    _parent.OpenChangeGroupSourceMenu(tpNumber, this.UserInterface.UShortOutput[1501].UShortValue);
                    break;
                case 1505:
                    _parent.CloseChangeGroupSourceMenu(tpNumber);
                    break;
                case ProjectorMusicBlockedOkJoin:
                    SetProjectorMusicBlocked(false);
                    break;
                default:
                    HandleOtherButtons(tpNumber, args);
                    break;
            }
        }

        /// <summary>
        /// Physical hard-key presses on TSW-x60 hardware panels arrive here (subscribed in
        /// Register()), separate from the UI joins. The Home hard key drives the exact same
        /// navigation as the on-screen bottom-bar Home button — HandleHomeButton — so the two
        /// behave identically. Only the Pressed edge is acted on (ignore Released/Held/etc.) so
        /// Home fires once per press. Other hard keys are left alone here.
        /// </summary>
        private void HardKey_StateChange(GenericBase device, ButtonEventArgs args)
        {
            int diagToken = Diagnostics.DispatchMonitor.Enter(DiagSrc, "hard key " + (args.Button != null ? args.Button.Number.ToString() : "?") + " " + args.NewButtonState);
            try { HardKey_StateChangeCore(device, args); }
            finally { Diagnostics.DispatchMonitor.Exit(diagToken); }
        }

        private void HardKey_StateChangeCore(GenericBase device, ButtonEventArgs args)
        {
            ResetIdleTimer(); // a hard-key press counts as user activity
            if (args == null || args.Button == null) return;

            bool pressed = args.NewButtonState == eButtonState.Pressed;
            bool released = args.NewButtonState == eButtonState.Released;

            switch (args.Button.Name)
            {
                case eButtonName.Home:
                    // Same navigation as the on-screen bottom-bar Home button. Press edge only.
                    if (pressed)
                    {
                        CrestronConsole.PrintLine("TP-{0} HARD Home key -> HandleHomeButton", this.Number);
                        HandleHomeButton(this.Number);
                    }
                    break;

                case eButtonName.VolumeUp:
                    // Ramp needs both edges: press starts, release stops.
                    if (pressed || released) { RouteVolume(eVolumeCommand.Up, pressed, "hardkey"); }
                    break;

                case eButtonName.VolumeDown:
                    if (pressed || released) { RouteVolume(eVolumeCommand.Down, pressed, "hardkey"); }
                    break;

                case eButtonName.Power:
                    // Show the power-off menu for the current/on subsystem (video priority).
                    if (pressed) { _parent.HardKeyPower(this.Number); }
                    break;

                case eButtonName.Lights:
                    // Flip to the current room's lighting page.
                    if (pressed) { _parent.HardKeyLights(this.Number); }
                    break;
            }
        }

        private enum eVolumeCommand { Up, Down, Mute }

        // De-duplication state for RouteVolume. See the note there: one physical TSR-310 press is
        // delivered on two paths, and both used to reach the IR port.
        private const double DuplicateVolumeEdgeMs = 150;
        private eVolumeCommand _lastVolumeCmd = eVolumeCommand.Mute;
        private bool _lastVolumeActive = false;
        private DateTime _lastVolumeAt = DateTime.MinValue;
        private string _lastVolumeSource = "none";

        /// <summary>
        /// Route one volume command to audio or video for this panel's current room.
        ///
        /// Single entry point for BOTH volume input paths — the TSR-310 raw joins 6/7/8 and the
        /// hard-key ButtonStateChange path — so they can no longer disagree about the target.
        /// The audio/video decision belongs entirely to ControlSystem.ResolveVolumeTargetIsAudio
        /// (room capability -> only-one-on -> room's sticky last selection).
        ///
        /// `active` carries the press/release edge for the ramps (Up/Down); Mute ignores it and
        /// pulses. Where each side goes (see ControlSystem.Video.cs for the join map):
        ///   music  -> musicEISC1 zone AudioID / +100 / +200, or the display's AVR joins when the
        ///             room's music plays through its receiver (MusicReceiverDisplay)
        ///   video  -> whatever ResolveVideoVolumeTarget picks for the panel's display: the zone,
        ///             the AVR joins, or the TV joins + NVX IR
        /// </summary>
        private void RouteVolume(eVolumeCommand cmd, bool active, string source)
        {
            // A TSR-310 delivers its volume buttons on BOTH paths above: raw joins 6/7/8 AND a
            // hard-key ButtonStateChange. Unifying the target was not enough - both still called
            // through, so every press produced two Press/Release cycles on the IR port and the TV
            // moved twice as far as it should. Collapse identical edges that arrive together.
            // The window only needs to cover the gap between the two deliveries of one physical
            // press (milliseconds); a human double-tap is far slower and still gets through.
            if (cmd != eVolumeCommand.Mute || active)
            {
                var now = DateTime.Now;
                if (cmd == _lastVolumeCmd && active == _lastVolumeActive
                    && (now - _lastVolumeAt).TotalMilliseconds < DuplicateVolumeEdgeMs)
                {
                    CrestronConsole.PrintLine("[VolIR] TP-{0} duplicate {1} {2} from {3} ignored ({4:F0}ms after {5})",
                        this.Number, cmd, active ? "press" : "release", source,
                        (now - _lastVolumeAt).TotalMilliseconds, _lastVolumeSource);
                    return;
                }
                _lastVolumeCmd = cmd;
                _lastVolumeActive = active;
                _lastVolumeAt = now;
                _lastVolumeSource = source;
            }

            bool toAudio = _parent.ResolveVolumeTargetIsAudio(this.Number);

            // The audio branch needs the room; if it is not there, fall back to video rather than
            // dropping the press. A volume button must never be a no-op.
            if (toAudio && !_parent.manager.RoomZ.ContainsKey(this.CurrentRoomNum)) { toAudio = false; }

            // Pick the device. upJoin/downJoin/muteJoin all live on `eisc`; irDisplay > 0 means the
            // NVX IR to that display gets the command too (TV target only).
            BasicTriList eisc = null;
            ushort upJoin = 0, downJoin = 0, muteJoin = 0, irDisplay = 0;
            string target;
            if (toAudio)
            {
                ushort receiverDisplay = _parent.MusicReceiverDisplay(this.CurrentRoomNum);
                ushort audioID = _parent.manager.RoomZ[this.CurrentRoomNum].AudioID;
                if (receiverDisplay > 0)
                {
                    eisc = _parent.videoEISC1;
                    upJoin = (ushort)(ControlSystem.AvrVolumeUpJoinBase + receiverDisplay);
                    downJoin = (ushort)(ControlSystem.AvrVolumeDownJoinBase + receiverDisplay);
                    muteJoin = (ushort)(ControlSystem.AvrMuteJoinBase + receiverDisplay);
                    target = "AVR display " + receiverDisplay + " (music through receiver)";
                }
                else if (audioID > 0)
                {
                    eisc = _parent.musicEISC1;
                    upJoin = audioID;
                    downJoin = (ushort)(audioID + 100);
                    muteJoin = (ushort)(audioID + 200);
                    target = "music zone " + audioID;
                }
                else { target = "nothing (room has no audio zone)"; }
            }
            else
            {
                ushort display = this.CurrentDisplayNumber;
                ushort zone;
                switch (_parent.ResolveVideoVolumeTarget(display, this.CurrentRoomNum, out zone))
                {
                    case ControlSystem.eVideoVolumeTarget.DistAudio:
                        eisc = _parent.musicEISC1;
                        upJoin = zone;
                        downJoin = (ushort)(zone + 100);
                        muteJoin = (ushort)(zone + 200);
                        target = "video zone " + zone + " (display " + display + ")";
                        break;
                    case ControlSystem.eVideoVolumeTarget.Avr:
                        eisc = _parent.videoEISC1;
                        upJoin = (ushort)(ControlSystem.AvrVolumeUpJoinBase + display);
                        downJoin = (ushort)(ControlSystem.AvrVolumeDownJoinBase + display);
                        muteJoin = (ushort)(ControlSystem.AvrMuteJoinBase + display);
                        target = "AVR display " + display;
                        break;
                    case ControlSystem.eVideoVolumeTarget.Tv:
                        eisc = _parent.videoEISC1;
                        upJoin = (ushort)(ControlSystem.TvVolumeUpJoinBase + display);
                        downJoin = (ushort)(ControlSystem.TvVolumeDownJoinBase + display);
                        muteJoin = (ushort)(ControlSystem.TvMuteJoinBase + display);
                        irDisplay = display;
                        target = "TV display " + display;
                        break;
                    default:
                        target = "nothing (display " + display + " unknown or its video zone is 0)";
                        break;
                }
            }

            if (cmd == eVolumeCommand.Mute)
                CrestronConsole.PrintLine("[VolIR] TP-{0} MUTE routed to {1} (room={2} display={3})",
                    this.Number, target, this.CurrentRoomNum, this.CurrentDisplayNumber);

            if (cmd == eVolumeCommand.Mute)
            {
                if (eisc == null) return;
                eisc.BooleanInput[muteJoin].BoolValue = true;
                eisc.BooleanInput[muteJoin].BoolValue = false;
                if (irDisplay > 0) _parent.videoSystemControl.RouteVideoVolumeCommand(irDisplay, "mute", true);
                return;
            }

            // A ramp is released on the join it was PRESSED on, not on whatever the target is by
            // the time the button comes up: a source change or a display change mid-hold would
            // otherwise leave the old device ramping forever. A new press also releases anything
            // still held, which covers a lost release edge.
            ReleaseHeldVolume();
            if (!active) return;
            if (eisc == null)
            {
                CrestronConsole.PrintLine("[VolIR] TP-{0} {1} dropped: routed to {2}", this.Number, cmd, target);
                return;
            }

            bool up = cmd == eVolumeCommand.Up;
            _heldVolumeEisc = eisc;
            _heldVolumeJoin = up ? upJoin : downJoin;
            _heldVolumeIrDisplay = irDisplay;
            eisc.BooleanInput[_heldVolumeJoin].BoolValue = true;
            if (irDisplay > 0) _parent.videoSystemControl.RouteVideoVolumeCommand(irDisplay, up ? "volumeUp" : "volumeDown", true);
        }

        // The ramp currently held by this panel (see RouteVolume). Join 0 = nothing held.
        private BasicTriList _heldVolumeEisc;
        private ushort _heldVolumeJoin;
        private ushort _heldVolumeIrDisplay;

        private void ReleaseHeldVolume()
        {
            if (_heldVolumeEisc != null && _heldVolumeJoin > 0)
            {
                _heldVolumeEisc.BooleanInput[_heldVolumeJoin].BoolValue = false;
            }
            if (_heldVolumeIrDisplay > 0)
            {
                // StopVolumeCommand ignores the key; any ramp key releases the hold.
                _parent.videoSystemControl.RouteVideoVolumeCommand(_heldVolumeIrDisplay, "volumeUp", false);
            }
            _heldVolumeEisc = null;
            _heldVolumeJoin = 0;
            _heldVolumeIrDisplay = 0;
        }

        private void HandleHomeButton(ushort tpNumber)
        {
            this.CurrentPageNumber = 0;
            // Prevent stale whole-house zone callback from reopening last subsystem page.
            // Time-boxed: only swallows an echo arriving within SuppressWholeHouseZoneWindowMs of
            // this Home press, so the user's first real room tap (seconds later) is not eaten.
            this.SuppressNextWholeHouseZoneFlip = true;
            this.SuppressWholeHouseZoneArmedAt = DateTime.Now;
            this.CurrentSubsystemNumber = 0;
            this.CurrentSubsystemIsLights = false;
            this.CurrentSubsystemIsShades = false;
            this.CurrentSubsystemIsClimate = false;
            this.CurrentSubsystemIsAudio = false;
            this.CurrentSubsystemIsVideo = false;

            _parent.HomeButtonPress(tpNumber);
            this.UserInterface.BooleanInput[11].BoolValue = true;
            this.UserInterface.BooleanInput[12].BoolValue = false;
            this.UserInterface.BooleanInput[998].BoolValue = false;
            this.UserInterface.BooleanInput[999].BoolValue = false;
            this.UserInterface.BooleanInput[1002].BoolValue = false;
            this.UserInterface.BooleanInput[21].BoolValue = false;
            CloseAllMusicMenus();   // HTML equivalent of the four joins above
        }

        private void HandleRoomButton(ushort tpNumber)
        {
            this.CurrentPageNumber = 2;
            this.musicPageFlips(0);
            CrestronConsole.PrintLine("RoomButtonPress: CurrentPageNumber {0}", this.CurrentPageNumber);
            this.UserInterface.BooleanInput[11].BoolValue = false;
            this.UserInterface.BooleanInput[12].BoolValue = true;
            this.UserInterface.BooleanInput[998].BoolValue = false;
            this.UserInterface.BooleanInput[999].BoolValue = false;
            this.UserInterface.BooleanInput[1002].BoolValue = false;
            this.UserInterface.BooleanInput[21].BoolValue = false;
            CloseAllMusicMenus();   // HTML equivalent of the four joins above
            _parent.RoomButtonPress(tpNumber, false);
            this.UserInterface.BooleanInput[100].BoolValue = true;
            CrestronConsole.PrintLine("RoomButtonPress: CurrentPageNumber {0}", this.CurrentPageNumber);
        }

        private void HandleRoomListButton(ushort tpNumber)
        {
            _parent.RoomListButtonPress(tpNumber);
            this.CurrentPageNumber = 1;
            this.musicPageFlips(0);
            CrestronConsole.PrintLine("RoomListButtonPress: CurrentPageNumber {0}", this.CurrentPageNumber);
            this.UserInterface.BooleanInput[11].BoolValue = false;
            this.UserInterface.BooleanInput[12].BoolValue = true;
            this.UserInterface.BooleanInput[998].BoolValue = false;
            this.UserInterface.BooleanInput[999].BoolValue = false;
            this.UserInterface.BooleanInput[1002].BoolValue = false;
            this.UserInterface.BooleanInput[21].BoolValue = false;
            CloseAllMusicMenus();   // HTML equivalent of the four joins above
        }

        private void HandleChangeRoomButton(ushort tpNumber)
        {
            if (!_parent.manager.touchpanelZ[tpNumber].Name.ToUpper().Contains("IPHONE"))
            {
                //VOLUME BINDING - only a Video/Audio selection may change these joins: _parent.videoEISC1.BooleanInput[(ushort)(ControlSystem.CurrentSubsystemIsVideoJoinBase + tpNumber)].BoolValue = false;
                this.CurrentSubsystemIsVideo = false;
                subsystemPageFlips(1000);
            }
            _parent.SelectOnlyFloor(tpNumber);
            _parent.manager.touchpanelZ[tpNumber].CurrentPageNumber = 1;
            _parent.UpdateRoomListNameAndImage(tpNumber);//from 'HandleChangeRoomButton'
            // Page state cleared the video flag above; the volume binding is not page state.
            _parent.UpdateVolumeSubsystemFlags(tpNumber);
        }

        private void HandleBackArrow(ushort tpNumber)
        {
            if (this.CurrentPageNumber == (ushort)CurrentPageType.Home)
            {
                this.UserInterface.BooleanInput[91].BoolValue = false;
                this.UserInterface.BooleanInput[94].BoolValue = false;
            }
            subsystemPageFlips(0);
            this.CurrentSubsystemIsLights = false;
            _parent.subsystemEISC.UShortInput[(ushort)(tpNumber + 200)].UShortValue = (ushort)(tpNumber + 300);
        }

        private void HandleOtherButtons(ushort tpNumber, SigEventArgs args)
        {
            if (args.Sig.Number > 160 && args.Sig.Number < 167)
            {
                HandleSleepButtons(args);
            }
        }
        private void ClearTSRAudioSourceFB()
        {
            if (this.TSR310 == null) return;
            for (ushort i = 0; i < 6; i++)
            {
                this.UserInterface.BooleanInput[(ushort)(531 + i)].BoolValue = false;
            }
        }

        /// <summary>
        /// TSR-310 power page. 146 shows the Audio Off / Video Off / Both subpage — only when video
        /// and music are both on AND on separate paths. 147 shows plain Room Off in every other case,
        /// including both already off so the off command can be resent. Exactly one is always true.
        /// Re-run on every room video/music source change and room change (SubscribeToPowerOffChoice).
        /// </summary>
        internal void UpdatePowerOffChoice(ushort roomNumber)
        {
            if (this.TSR310 == null) return;
            bool offerChoice = false;
            if (_parent.manager.RoomZ.ContainsKey(roomNumber))
            {
                Room.RoomConfig room = _parent.manager.RoomZ[roomNumber];
                // Same config scenario SelectVideoSourceFromTP uses: a remote's default display wins.
                ushort vidConfigScenario = (this.DefaultDisplay > 0 && _parent.manager.VideoDisplayZ.ContainsKey(this.DefaultDisplay))
                    ? _parent.manager.VideoDisplayZ[this.DefaultDisplay].VidConfigurationScenario
                    : room.ConfigurationScenario;
                bool separate = _parent.HasSeparateVideoAndMusicPaths(roomNumber, vidConfigScenario);
                offerChoice = room.CurrentVideoSrc > 0 && room.CurrentMusicSrc > 0 && separate;
                CrestronConsole.PrintLine("TP-{0} power page: room {1} {2} video {3} music {4} tvZone {5} config {6} separate {7} -> {8}",
                    this.Number, roomNumber, room.Name, room.CurrentVideoSrc, room.CurrentMusicSrc,
                    room.VideoAudioID, vidConfigScenario, separate, offerChoice ? "146" : "147");
            }
            else
            {
                CrestronConsole.PrintLine("TP-{0} power page: room {1} not in RoomZ -> 147", this.Number, roomNumber);
            }
            this.UserInterface.BooleanInput[146].BoolValue = offerChoice;
            this.UserInterface.BooleanInput[147].BoolValue = !offerChoice;
        }

        /// <summary>
        /// The power page's own subscription to the room's music and video changes, in its own
        /// "powerChoice" scope. Deliberately NOT riding on the music/video menu subscriptions:
        /// ReleaseTransientSubscriptions drops those every time the panel goes home or idles out —
        /// constantly, on a handheld — and 146/147 then stopped following the room. Nothing
        /// releases this scope; it is only replaced when the room is set again.
        /// </summary>
        internal void SubscribeToPowerOffChoice(ushort roomNumber)
        {
            ClearScope("powerChoice");
            if (this.TSR310 == null) return;
            if (_parent.manager.RoomZ.ContainsKey(roomNumber))
            {
                Room.RoomConfig room = _parent.manager.RoomZ[roomNumber];
                Action<ushort, ushort, ushort, string, ushort> onMusic = (src, page, equip, name, button) => UpdatePowerOffChoice(roomNumber);
                Action<ushort, ushort, string, ushort> onVideo = (page, equip, name, button) => UpdatePowerOffChoice(roomNumber);
                room.MusicSrcStatusChanged += onMusic;
                TrackSubscription("powerChoice", () => room.MusicSrcStatusChanged -= onMusic);
                room.VideoSrcStatusChanged += onVideo;
                TrackSubscription("powerChoice", () => room.VideoSrcStatusChanged -= onVideo);
            }
            UpdatePowerOffChoice(roomNumber);
        }

        // TSR-310 source buttons (501-509 video, 531-539 audio): press + release gate, 2026-11-24.
        public const int TsrSourceMaxHoldMs = 1000;      // a finger; 389 of 392 real presses in 30 days
        public const int TsrWakeWindowMs = 2000;         // a press this soon after ONLINE came with the wake
        public const int TsrStuckHoldMs = 10000;         // held this long = stuck, not a finger
        public const int TsrStuckAlertEveryMinutes = 60; // per remote, for the error-log alert

        private readonly object _tsrSourceLock = new object();
        // Press time per source join, while it's held.
        private readonly System.Collections.Generic.Dictionary<uint, DateTime> _tsrSourcePressedAt = new System.Collections.Generic.Dictionary<uint, DateTime>();
        // Joins whose last press was never properly released (offline, held too long, re-pressed).
        private readonly System.Collections.Generic.HashSet<uint> _tsrSourceSuspect = new System.Collections.Generic.HashSet<uint>();
        // Joins whose CURRENT press arrived with a wake on a suspect join: a replay, not a finger.
        private readonly System.Collections.Generic.HashSet<uint> _tsrSourceWakeReplay = new System.Collections.Generic.HashSet<uint>();
        private DateTime _tsrStuckAlertAt = DateTime.MinValue;

        /// <summary>
        /// Both edges of a TSR-310 source button. Writes each edge to the usage log, as before, and
        /// returns true only for the edge that should SELECT the source: a release, while online,
        /// within TsrSourceMaxHoldMs of its press, and not a press that arrived with a wake on a
        /// button whose previous press was never released. The press itself never selects.
        ///
        /// WHY (2026-11-24): a TSR-310 can lose the release of a quickly repeated press and then
        /// replay that press every time it wakes (Suite 2 TP-33, 11-20 to 11-22, 33 replays; very
        /// likely Primary Sitting TP-31 in October). Each replay turned the TV back on after a Room
        /// Off. On every wake the stuck remote sent: press (same second as ONLINE), release + press
        /// again 1.25-2.75 s later, then held until it went offline. In 30 days of logs, 389 of 392
        /// real source presses were released within 1 s (the rest: 1.3, 1.4, 1.8 s), so a tap now
        /// selects ~0.2 s later than before and 3 in 392 need a second press.
        ///
        /// Earlier (2026-10-19) this only logged: a finger is a ~100-300 ms press; a remote face
        /// down in a cushion holds for seconds; a replay shows a press with no release, or one
        /// arriving right after ONLINE.
        /// </summary>
        private bool TSRSourceEdge(SigEventArgs args)
        {
            bool act = false;
            string line = null, alert = null, stuckReason = null;
            uint replayJoin = 0;
            try
            {
                uint join = args.Sig.Number;
                bool isOnline = this.UserInterface != null && this.UserInterface.IsOnline;
                string state = (isOnline ? "online" : "OFFLINE") + DockStateText();
                string label = _parent.PanelLabel(this.Number);
                DateTime now = DateTime.Now;

                lock (_tsrSourceLock)
                {
                    if (args.Sig.BoolValue)
                    {
                        string notes = "";
                        DateTime earlier;
                        if (_tsrSourcePressedAt.TryGetValue(join, out earlier))
                        {
                            notes += string.Format(", previous press at {0:HH:mm:ss} was never released", earlier);
                            _tsrSourceSuspect.Add(join);
                        }
                        // With the wake: within TsrWakeWindowMs of ONLINE, or before ONLINE was handled.
                        bool wake = !isOnline || OnlineSince == DateTime.MinValue
                                    || (now - OnlineSince).TotalMilliseconds <= TsrWakeWindowMs;
                        if (wake && _tsrSourceSuspect.Contains(join))
                        {
                            _tsrSourceWakeReplay.Add(join);
                            replayJoin = join;
                            notes += ", arrived with the wake on a button whose last press was never released (replay - will not select)";
                        }
                        else
                        {
                            _tsrSourceWakeReplay.Remove(join);
                        }
                        _tsrSourcePressedAt[join] = now;
                        line = string.Format("TSR PRESS  {0} join {1} ({2}){3}", label, join, state, notes);
                    }
                    else
                    {
                        DateTime pressed;
                        bool havePress = _tsrSourcePressedAt.TryGetValue(join, out pressed);
                        _tsrSourcePressedAt.Remove(join);
                        double heldMs = havePress ? (now - pressed).TotalMilliseconds : -1;
                        bool replay = _tsrSourceWakeReplay.Remove(join);

                        string verdict;
                        if (!havePress) verdict = "ignored: no press seen";
                        else if (!isOnline) verdict = "ignored: released by the remote going offline";
                        else if (heldMs > TsrSourceMaxHoldMs) verdict = string.Format("ignored: held longer than {0} ms", TsrSourceMaxHoldMs);
                        else if (replay) verdict = "ignored: replay at wake";
                        else { verdict = "SELECT"; act = true; }

                        if (act) _tsrSourceSuspect.Remove(join);
                        else if (havePress) _tsrSourceSuspect.Add(join);

                        line = string.Format("TSR RELEASE {0} join {1} held {2} ({3}) - {4}", label, join,
                            havePress ? heldMs.ToString("F0") + " ms" : "unknown (no press seen)", state, verdict);

                        bool stuckSign = havePress && (!isOnline || replay || heldMs > TsrStuckHoldMs);
                        // A replay was already counted for TsrRecovery when its press arrived.
                        if (stuckSign && !replay) stuckReason = verdict;
                        if (stuckSign && (now - _tsrStuckAlertAt).TotalMinutes >= TsrStuckAlertEveryMinutes)
                        {
                            _tsrStuckAlertAt = now;
                            alert = string.Format("TSR STUCK? {0} join {1} ({2}). The press was not acted on. If this repeats, restart the remote (hold Power + Menu 8 s) and charge it.",
                                label, join, verdict);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.Error("[USAGE] TSR source edge: {0}", ex.Message);
            }

            if (line != null) _parent.UsageNote(line);
            if (alert != null)
            {
                _parent.UsageNote(alert);
                ErrorLog.Warn("[TSR] {0}", alert);
            }
            // Opt-in automatic reboot of the remote (UI/TsrRecovery.cs); inert without its config.
            // It only ever reboots on an idle wake that replays the stuck button.
            if (_parent.tsrRecovery != null && (stuckReason != null || replayJoin != 0))
            {
                try
                {
                    if (stuckReason != null) _parent.tsrRecovery.OnStuckSign(this, stuckReason);
                    if (replayJoin != 0) _parent.tsrRecovery.OnWakeReplay(this, replayJoin);
                }
                catch (Exception ex) { ErrorLog.Error("[TSR] recovery: {0}", ex.Message); }
            }
            return act;
        }

        /// <summary>From TsrRecovery after it rebooted this remote: forget the stuck-button state,
        /// so the remote's first real press of that button is not taken for a replay.</summary>
        internal void ClearTsrStuckState()
        {
            lock (_tsrSourceLock)
            {
                _tsrSourcePressedAt.Clear();
                _tsrSourceSuspect.Clear();
                _tsrSourceWakeReplay.Clear();
            }
        }

        /// <summary>Something a person did on this TSR-310 (button, list, dock): TsrRecovery never
        /// reboots a remote during a wake with any of it. join = UI digital join, 0 otherwise.</summary>
        internal void NoteTsrActivity(uint join, string what)
        {
            if (this.TSR310 == null || _parent == null || _parent.tsrRecovery == null) return;
            try { _parent.tsrRecovery.OnActivity(this, join, what); }
            catch { }
        }

        private void HandleTSRVideoSourceSelect(SigEventArgs args)
        {
            ushort videoSourceButtonNum = (ushort)(args.Sig.Number - 500);
            _parent.videoSystemControl.SelectVideoSourceFromTP(this.Number, videoSourceButtonNum, "TSR-310 source button (join " + args.Sig.Number + ")");//from TSR-310
        }
        // Music lockout popup — html/DIRECT-JOINS.md 1640-1641. Raised when a music source select is
        // refused because the room's projector is on; auto-clears after 5 s or on OK.
        public const ushort ProjectorMusicBlockedJoin = 1640;   // b  C#→panel  popup visible
        public const ushort ProjectorMusicBlockedOkJoin = 1641; // b  panel→C#  OK / dismiss
        private const int ProjectorMusicBlockedMs = 5000;
        private readonly object _projectorBlockLock = new object();
        private CTimer _projectorBlockTimer;

        /// <summary>
        /// Call at every music source-list press, before anything changes. True = refuse the
        /// select: the room's projector is on or warming (ControlSystem.IsProjectorInUse), so the
        /// popup is raised and the caller must return. Off (asrc 0) is never refused.
        /// </summary>
        internal bool RefuseMusicForProjector(ushort asrc)
        {
            if (asrc == 0 || !_parent.IsProjectorInUse(this.CurrentRoomNum)) return false;
            CrestronConsole.PrintLine("TP-{0} music source {1} refused: projector in room {2} is on", this.Number, asrc, this.CurrentRoomNum);
            SetProjectorMusicBlocked(true);
            return true;
        }

        private void SetProjectorMusicBlocked(bool visible)
        {
            lock (_projectorBlockLock)
            {
                if (_projectorBlockTimer != null)
                {
                    _projectorBlockTimer.Stop();
                    _projectorBlockTimer.Dispose();
                    _projectorBlockTimer = null;
                }
                if (visible)
                {
                    _projectorBlockTimer = new CTimer(o => SetProjectorMusicBlocked(false), ProjectorMusicBlockedMs);
                }
            }
            this.UserInterface.BooleanInput[ProjectorMusicBlockedJoin].BoolValue = visible;
        }

        /// <summary>
        /// After Audio Off (148) / Video Off (149) / Room Off (150) on a TSR-310, drop the subsystem
        /// subpages (101-120: the video source list 102 and the audio source list alike) and show
        /// the room subsystem list. Only on an actual off press - opening the power page (hard key,
        /// join 1) and its Exit button (a local VTPro flip) never reach here.
        ///
        /// WHY (2026-10-26): the power page flips the remote to its home page locally in VTPro,
        /// but videoPageFlips(0) above only clears the source CONTROL pages (121-143) - the
        /// processor kept 102 = true. The remote gets 102 back on every wake/reconnect, so after
        /// a Room Off it could come back with the source list one touch away from turning the TV
        /// on again (Family Room TV, 10-25 03:05, one press of button 5 after a 00:17 Room Off).
        /// Same clear the TSR Home hard key does (TSR_310.HomeButtonPress).
        /// </summary>
        private void ClearTSRSubsystemPageAfterOff()
        {
            if (this.TSR310 == null) return;
            this.subsystemPageFlips(0);
        }

        private void HandleTSRAudioSourceSelect(SigEventArgs args)
        {
            ushort audioSourceButtonNum = (ushort)(args.Sig.Number - 530);
            ushort asrc = _parent.TranslateButtonNumberToASrc(Number, audioSourceButtonNum);
            if (RefuseMusicForProjector(asrc)) return;
            ushort audioID = _parent.manager.RoomZ[this.CurrentRoomNum].AudioID;
            _parent.musicSystemControl.PanelSelectMusicSource(Number, asrc, "TSR-310 audio source button (join " + args.Sig.Number + ")");//from the music sources smart object
            _parent.musicSystemControl.SwitcherSelectMusicSource(audioID,asrc, _parent.PanelLabel(this.Number) + " - TSR-310 audio source button (join " + args.Sig.Number + ")");//from the music sources smart object
            _parent.SetASRCGroup(this.Number, this.CurrentASrcGroupNum);

            // TSR-310: set audio subpage directly since CurrentSubsystemIsAudio may be false
            if (this.TSR310 != null && asrc > 0)
            {
                ushort flipsToPage = _parent.manager.MusicSourceZ[asrc].FlipsToPageNumber;
                for (ushort i = 0; i < 20; i++)
                {
                    this.UserInterface.BooleanInput[(ushort)(i + 1011)].BoolValue = false;
                }
                if (flipsToPage > 0)
                {
                    this.UserInterface.BooleanInput[(ushort)(flipsToPage + 1010)].BoolValue = true;
                }
            }
        }
        private void HandleSleepButtons(SigEventArgs args)
        {
            for (ushort i = 0; i < 5; i++)
            {
                this.UserInterface.BooleanInput[(ushort)(161 + i)].BoolValue = false;
            }
            if (args.Sig.Number == 166)
            {
                _parent.manager.RoomZ[this.CurrentRoomNum].StartSleepTimer(0, _parent, Number);
            }
            else
            {
                ushort button = (ushort)(args.Sig.Number - 160);
                ushort sleepCmd = _parent.manager.SleepScenarioZ[_parent.manager.RoomZ[this.CurrentRoomNum].SleepScenario].SleepCmds[button - 1];
                ushort time = _parent.manager.SleepCmdZ[sleepCmd].Length;
                CrestronConsole.PrintLine("Sleep button {0} cmd {1} time {2}", button, sleepCmd, time);
                this.UserInterface.BooleanInput[(ushort)(160 + button)].BoolValue = true;
                _parent.manager.RoomZ[this.CurrentRoomNum].StartSleepTimer(time, _parent, Number);
            }
        }

        private void HandleSharingButton()
        {
            if (_sharingMenuTimer != null)
            {
                _sharingMenuTimer.Stop();
                _sharingMenuTimer.Dispose();
            }

            this.SrcSharingButtonFB = !this.SrcSharingButtonFB;
            this.UserInterface.BooleanInput[1002].BoolValue = this.SrcSharingButtonFB;
            ushort rm = this.CurrentRoomNum;
            ushort asrcSharingScenario = _parent.manager.RoomZ[rm].AudioSrcSharingScenario;
            if (!this.SrcSharingButtonFB)
            {
                this.UserInterface.BooleanInput[998].BoolValue = false;
                this.UserInterface.BooleanInput[999].BoolValue = false;
                SendMenuCommand(MenuShareSource, false);
                UnsubscribeFromMusicSharingChanges();
            }
            else
            {
                _sharingMenuTimer = new CTimer(HideSharingMenu, null, 60000, -1);
                // Which LAYOUT the sharing list uses. The scenario > 50 test is the program's
                // to make (it comes from the room's AudioSrcSharingScenario), so it travels as
                // the descriptor's `variant`; whether the list is showing is not.
                bool withFloors = this.CurrentSubsystemIsAudio && asrcSharingScenario > 50;
                this.UserInterface.BooleanInput[998].BoolValue = !withFloors;
                this.UserInterface.BooleanInput[999].BoolValue = withFloors;
                SendMenuCommand(MenuShareSource, true, withFloors ? "floors" : "nofloors");
                SubscribeToMusicSharingChanges();
            }
        }

        private void HandleMusicOff()
        {
            this.musicButtonFB(0);
            this.musicPageFlips(0);
            _parent.MusicRequestNote(_parent.manager.RoomZ[this.CurrentRoomNum].AudioID, 0, _parent.PanelLabel(this.Number) + " - Audio Off",
                "HandleMusicOff", "TouchpanelUI.SigChange.cs", 0);
            _parent.manager.RoomZ[this.CurrentRoomNum].CurrentMusicSrc = 0;
            this.UserInterface.StringInput[3].StringValue = "Off";
            _parent.manager.RoomZ[this.CurrentRoomNum].MusicStatusText = "";

            //actually route the current room's zone off: SwitcherAudioZoneOff sends the analog 0
            //to musicEISC1 (+500) and clears the multicast (+300). Without this the UI shows "Off"
            //but the zone never turns off. Mirrors the subsystem-off path (case 149/150).
            ushort audioID = _parent.manager.RoomZ[this.CurrentRoomNum].AudioID;
            _parent.musicSystemControl.SwitcherAudioZoneOff(audioID);
            //receiver off too (analog 700+out = 0, off pulse digital 800+out), as every other music-off
            //path does. Skipped when the room has no receiver or is watching video.
            _parent.musicSystemControl.ReceiverOnOffFromDistAudio(this.CurrentRoomNum, 0);//from audio off

            if (this.UserInterface.BooleanInput[1002].BoolValue == true)
            {
                _parent.musicSystemControl.BeginSuppressRebuild();
                try
                {
                    for (int i = 0; i < this.MusicRoomsToShareSourceTo.Count; i++)
                    {
                        if (this.MusicRoomsToShareCheckbox[i] == true)
                        {
                            _parent.musicSystemControl.SwitcherSelectMusicSource(_parent.manager.RoomZ[this.MusicRoomsToShareSourceTo[i]].AudioID, 0, _parent.PanelLabel(this.Number) + " - Audio Off: shared rooms");
                            if (this.HTML_UI)
                            {
                                this._HTMLContract.MusicRoomControl[i].musicZoneSelected((sig, wh) => sig.BoolValue = false);
                                this._HTMLContract.MusicRoomControl[i].musicVolEnable((sig, wh) => sig.BoolValue = false);
                                this._HTMLContract.MusicRoomControl[i].musicZoneSource((sig, wh) => sig.StringValue = "Off");
                            }
                            else
                            {
                                this.UserInterface.SmartObjects[7].BooleanInput[(ushort)(i * 7 + 4011)].BoolValue = false;
                                this.UserInterface.SmartObjects[7].BooleanInput[(ushort)(i * 7 + 4016)].BoolValue = false;
                                this.UserInterface.SmartObjects[7].StringInput[(ushort)(i * 2 + 12)].StringValue = _parent.BuildHTMLString(this.Number, "Off", "24");
                            }
                        }
                        this.MusicRoomsToShareCheckbox[i] = false;
                    }
                }
                finally
                {
                    _parent.musicSystemControl.EndSuppressRebuild();
                }
            }
            this.SrcSharingButtonFB = false;
            this.UserInterface.BooleanInput[1001].BoolValue = false;
            this.UserInterface.BooleanInput[1002].BoolValue = false;
            this.UserInterface.BooleanInput[998].BoolValue = false;
            this.UserInterface.BooleanInput[999].BoolValue = false;
            SendMenuCommand(MenuShareSource, false);
        }

        /// <summary>
        /// "Share to all" — push the current room's music source into every room in the
        /// sharing list.
        ///
        /// ⚠ THE SOURCE IS CAPTURED ONCE, BEFORE THE LOOP, AND MUST STAY THAT WAY.
        ///
        /// It used to be re-read from RoomZ[CurrentRoomNum].CurrentMusicSrc on every
        /// iteration, which is a read of live state that SHARING ITSELF CAN CHANGE. When the
        /// source lives on the same NAX box as the origin room, that room plays it on a plain
        /// switcher input; sharing it to a room on a different box forces the box to start
        /// transmitting it as an AES67 stream, and the switcher then reports the origin room's
        /// input as changed. That feedback lands in updateMusicSourceInUse, which writes
        /// CurrentMusicSrc for the origin room — mid-loop. The next iteration read 0, indexed
        /// MusicSourceZ[0], threw KeyNotFoundException, and the loop died after ONE room.
        ///
        /// Silently: there is no try/catch in this file, so the exception unwound into the CIP
        /// sig-change callback and reached the error log, never the console. The observed
        /// symptom was "Share To All shares to Master Bed and then stops" for a music-server
        /// source, while AirPlay worked — because AirPlay was already streaming everywhere, so
        /// nothing re-routed and no feedback fired.
        ///
        /// Which source is being shared is decided when the button is pressed. It is not a
        /// live value, and re-reading it was the bug.
        /// </summary>
        private void HandleMusicShareToAll()
        {
            ushort audioSrcNum = _parent.manager.RoomZ[this.CurrentRoomNum].CurrentMusicSrc;
            if (audioSrcNum == 0 || !_parent.manager.MusicSourceZ.ContainsKey(audioSrcNum))
            {
                CrestronConsole.PrintLine("TP-{0} ShareToAll: room {1} has no valid music source ({2}) - nothing to share",
                    this.Number, this.CurrentRoomNum, audioSrcNum);
                return;
            }
            string audioSrcName = _parent.manager.MusicSourceZ[audioSrcNum].Name;
            if (ShareSweepBusy)
            {
                CrestronConsole.PrintLine("TP-{0} ShareToAll: a share/unshare is still running - ignored", this.Number);
                return;
            }

            var steps = new System.Collections.Generic.List<ShareSweepStep>();
            for (ushort i = 0; i < this.MusicRoomsToShareSourceTo.Count; i++)
            {
                ushort roomNumber = this.MusicRoomsToShareSourceTo[i];
                if (!_parent.manager.RoomZ.ContainsKey(roomNumber))
                {
                    // A room in the sharing scenario that no longer exists in the config must
                    // cost that room only, not every room after it in the list.
                    CrestronConsole.PrintLine("TP-{0} ShareToAll: unknown room {1} in sharing list - skipping",
                        this.Number, roomNumber);
                    continue;
                }
                // Already checked AND already on this source: nothing to switch, and no reason
                // to spend a paced step on it.
                if (i < this.MusicRoomsToShareCheckbox.Count && this.MusicRoomsToShareCheckbox[i]
                    && _parent.manager.RoomZ[roomNumber].CurrentMusicSrc == audioSrcNum)
                    continue;
                steps.Add(new ShareSweepStep { Index = i, RoomNumber = roomNumber });
            }
            RunShareSweep(steps, audioSrcNum, audioSrcName, "Share To All");
        }

        private void HandleMusicUnshareAll()
        {
            if (ShareSweepBusy)
            {
                CrestronConsole.PrintLine("TP-{0} UnshareAll: a share/unshare is still running - ignored", this.Number);
                return;
            }
            var steps = new System.Collections.Generic.List<ShareSweepStep>();
            for (ushort i = 0; i < this.MusicRoomsToShareSourceTo.Count; i++)
            {
                ushort roomNumber = this.MusicRoomsToShareSourceTo[i];
                if (i < this.MusicRoomsToShareCheckbox.Count && this.MusicRoomsToShareCheckbox[i]
                    && _parent.manager.RoomZ.ContainsKey(roomNumber))
                    steps.Add(new ShareSweepStep { Index = i, RoomNumber = roomNumber });
            }
            RunShareSweep(steps, 0, "Off", "Unshare All");
        }

        // ─── Paced Share To All / Unshare All ──────────────────────────────────
        //
        // Both used to switch every room in one synchronous loop. Each switch can start an AES67
        // stream on a NAX box, and firing them back-to-back is what left zones silent on the
        // quick-action recall, which settled on 250 ms per zone (QuickActionManager
        // MusicZoneSwitchGapMs). Same gap and same pattern here: a SELF-CHAINED ONE-SHOT timer,
        // so steps can never overlap, and a try/catch per room so one room can't end the sweep.
        //
        // While a sweep runs, ShareSweepBusy makes this panel ignore Share To All, Unshare All
        // and the individual sharing checkboxes, so zones can't be flipped on and off rapidly
        // underneath it.

        private const long ShareSweepStepMs = 250;
        private CTimer _shareSweepTimer;
        public bool ShareSweepBusy { get; private set; }

        private class ShareSweepStep
        {
            public ushort Index;       // position in MusicRoomsToShareSourceTo / the checkbox list
            public ushort RoomNumber;
        }

        /// <param name="src">source to route each room to; 0 = turn the room off</param>
        private void RunShareSweep(System.Collections.Generic.List<ShareSweepStep> steps, ushort src, string srcName, string what)
        {
            if (steps.Count == 0) return;
            ShareSweepBusy = true;
            // One home-page music rebuild at the end instead of one per room.
            _parent.musicSystemControl.BeginSuppressRebuild();
            CrestronConsole.PrintLine("TP-{0} {1}: {2} room(s), {3} ms apart", this.Number, what, steps.Count, ShareSweepStepMs);

            int idx = 0;
            CTimerCallbackFunction applyNext = null;
            applyNext = o =>
            {
                if (idx >= steps.Count)
                {
                    _parent.musicSystemControl.EndSuppressRebuild();
                    ShareSweepBusy = false;
                    return;
                }
                var s = steps[idx++];
                try
                {
                    ApplyShareStep(s, src, srcName, what);
                }
                catch (Exception ex)
                {
                    // ONE room must never cost the rest of the list (a receiver-input config
                    // mismatch once threw out of here and abandoned every room after the first).
                    CrestronConsole.PrintLine("TP-{0} {1}: room {2} FAILED - {3}", this.Number, what, s.RoomNumber, ex.Message);
                    ErrorLog.Error("TP-{0} {1} room {2} failed: {3}", this.Number, what, s.RoomNumber, ex);
                }
                // The last room still waits one gap before the busy flag clears, so its
                // feedback lands before the panel accepts another press.
                _shareSweepTimer = new CTimer(applyNext, ShareSweepStepMs);
            };
            applyNext(null); // first room now, on the press thread
        }

        private void ApplyShareStep(ShareSweepStep s, ushort src, string srcName, string what)
        {
            bool on = src > 0;
            ushort i = s.Index;
            // The list can be rebuilt mid-sweep (room or floor changed on this panel). Still
            // switch the room — that is what was asked for — but only touch the checkbox row if
            // it still shows the same room.
            bool rowStillValid = i < this.MusicRoomsToShareSourceTo.Count
                                 && this.MusicRoomsToShareSourceTo[i] == s.RoomNumber;
            if (rowStillValid)
            {
                if (i < this.MusicRoomsToShareCheckbox.Count) this.MusicRoomsToShareCheckbox[i] = on;
                if (this.HTML_UI)
                {
                    this._HTMLContract.MusicRoomControl[i].musicZoneSelected((sig, wh) => sig.BoolValue = on);
                    this._HTMLContract.MusicRoomControl[i].musicVolEnable((sig, wh) => sig.BoolValue = on);
                    this._HTMLContract.MusicRoomControl[i].musicZoneSource((sig, wh) => sig.StringValue = srcName);
                }
                else
                {
                    this.UserInterface.SmartObjects[7].BooleanInput[(ushort)(i * 7 + 4011)].BoolValue = on;
                    this.UserInterface.SmartObjects[7].BooleanInput[(ushort)(i * 7 + 4016)].BoolValue = on;
                    this.UserInterface.SmartObjects[7].StringInput[(ushort)(i * 2 + 12)].StringValue = _parent.BuildHTMLString(this.Number, srcName, "24");
                }
            }
            _parent.musicSystemControl.SwitcherSelectMusicSource(_parent.manager.RoomZ[s.RoomNumber].AudioID, src,
                _parent.PanelLabel(this.Number) + " - music sharing: " + what);
        }

        private void HandleMusicAllOff()
        {
            this.musicButtonFB(0);
            this.musicPageFlips(0);
            this.UserInterface.StringInput[3].StringValue = "Off";
            _parent.musicSystemControl.BeginSuppressRebuild();
            try
            {
                foreach (var room in _parent.manager.RoomZ)
                {
                    if (room.Value.AudioID > 0)
                    {
                        _parent.musicSystemControl.SwitcherSelectMusicSource(room.Value.AudioID, 0, _parent.PanelLabel(this.Number) + " - music: All Off");
                    }
                }
            }
            finally
            {
                _parent.musicSystemControl.EndSuppressRebuild();
            }
        }
    }
}
