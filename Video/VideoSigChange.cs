using Crestron.SimplSharp;
using Crestron.SimplSharpPro;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ACS_4Series_Template_V3.Video
{
    public class VideoSigChange
    {
        private ControlSystem _parent;
        public VideoSigChange(ControlSystem parent)
        {
            _parent = parent;
        }
        public void Video1SigChangeHandler(GenericBase currentDevice, SigEventArgs args)
        {
            if (args.Event == eSigEvent.BoolChange)
            {
                if (args.Sig.Number <= 100)
                {
                    if (args.Sig.BoolValue == true)
                    {
                        ushort TPNumber = (ushort)(args.Sig.Number);
                        _parent.manager.touchpanelZ[TPNumber].CurrentVSrcGroupNum++;//more vsrcs button pressed so increment the group number
                        //group = (ushort)(tpConfigs[TPNumber].currentVSrcGroupNum + 1);
                        _parent.SetVSRCGroup(TPNumber, _parent.manager.touchpanelZ[TPNumber].CurrentVSrcGroupNum);
                    }
                }
                else if (args.Sig.Number <= 200 && args.Sig.BoolValue == true)
                {
                    ushort TPNumber = (ushort)(args.Sig.Number - 100);
                    _parent.UsageNote(string.Format("VIDEO REQ  SIMPL videoEISC1 d{0} = all displays off for {1}", args.Sig.Number, _parent.PanelLabel(TPNumber)));
                    _parent.videoSystemControl.TurnOffAllDisplays(TPNumber);
                }
                // TV / AVR MUTE STATE back from SIMPL, per display, on the same join the mute
                // command goes out on (EISC input and output are independent signals). Fans out
                // to panel digital 156 — the join both the TSR-310 popup and the HTML page bind
                // their mute feedback to — on every panel looking at that display.
                else if (args.Sig.Number > ControlSystem.TvMuteJoinBase
                         && args.Sig.Number <= ControlSystem.TvMuteJoinBase + 100)
                {
                    ushort displayNumber = (ushort)(args.Sig.Number - ControlSystem.TvMuteJoinBase);
                    _parent.videoSystemControl.PushDisplayMute(displayNumber, args.Sig.BoolValue, false);
                }
                else if (args.Sig.Number > ControlSystem.AvrMuteJoinBase
                         && args.Sig.Number <= ControlSystem.AvrMuteJoinBase + 100)
                {
                    ushort displayNumber = (ushort)(args.Sig.Number - ControlSystem.AvrMuteJoinBase);
                    _parent.videoSystemControl.PushDisplayMute(displayNumber, args.Sig.BoolValue, true);
                }
            }
            if (args.Event == eSigEvent.UShortChange)
            {
                if (args.Sig.Number <= 100)//select a video source
                {
                    CrestronConsole.PrintLine("TP-{0} select vsrc{1}", args.Sig.Number, args.Sig.UShortValue);
                    // From SIMPL, not a panel. An EISC re-sends every non-zero value when the link
                    // reconnects, so a select arriving with no button press behind it is the thing to look for.
                    _parent.videoSystemControl.SelectVideoSourceFromTP((ushort)args.Sig.Number, args.Sig.UShortValue, "SIMPL videoEISC1 a" + args.Sig.Number);//from video 1 eisc
                }
                // TV or AVR volume LEVEL back from SIMPL, per display -> panel analog 1 (the video
                // gauge on both TSR-310 and HTML) on every panel looking at that display.
                // Dedicated join, so unlike the old subsystem-EISC analog it is never repurposed
                // for light-button or shade-column counts.
                else if (args.Sig.Number > ControlSystem.VideoVolumeLevelJoinBase
                         && args.Sig.Number <= ControlSystem.VideoVolumeLevelJoinBase + 100)
                {
                    ushort displayNumber = (ushort)(args.Sig.Number - ControlSystem.VideoVolumeLevelJoinBase);
                    // SIMPL ramps this while a volume button is held; follow the ramp so the
                    // gauge moves during the press, not just on release.
                    _parent.videoSystemControl.FollowAnalogRamp(args.Sig,
                        level => _parent.videoSystemControl.PushDisplayVolumeLevel(displayNumber, level));
                }
                // Select a video source on a display. Moved here from videoEISC2 (0x8F) 2026-11-03.
                else if (args.Sig.Number > ControlSystem.DisplaySourceJoinBase
                         && args.Sig.Number <= ControlSystem.DisplaySourceJoinBase + 100)
                {
                    ushort displayNumber = (ushort)(args.Sig.Number - ControlSystem.DisplaySourceJoinBase);
                    // From SIMPL directly to a display, no panel involved (see the note above).
                    _parent.UsageNote(string.Format("VIDEO REQ  SIMPL videoEISC1 a{0} -> {1} | button {2}{3}",
                        args.Sig.Number, _parent.DisplayLabel(displayNumber), args.Sig.UShortValue, args.Sig.UShortValue == 0 ? " (OFF)" : ""));
                    _parent.videoSystemControl.SelectDisplayVideoSource(displayNumber, args.Sig.UShortValue);//display number / button number / this is used if the program needs to turn off a tv or send a source outside of a remote.
                }
                else if (args.Sig.Number > 500 && ControlSystem.initComplete)
                {
                    CrestronConsole.PrintLine("dm output changed------------ {0} {1} {2}", args.Sig.Number, args.Sig.UShortValue, ControlSystem.initComplete);
                    _parent.DmOutputChanged((ushort)args.Sig.Number, args.Sig.UShortValue);

                }
            }
        }
        /// <summary>
        /// /we are currently only sending status to this EISC. we're not reading anything from it.
        /// </summary>
        /// <param name="currentDevice"></param>
        /// <param name="args"></param>
        public void Video3SigChangeHandler(GenericBase currentDevice, SigEventArgs args)
        {

        }
    }
}
