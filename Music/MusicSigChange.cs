﻿using ACS_4Series_Template_V3.QuickActions;
using Crestron.SimplSharp;
using Crestron.SimplSharpPro;
using Crestron.SimplSharpPro.AudioDistribution;
using Crestron.SimplSharpPro.DeviceSupport;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ACS_4Series_Template_V3.Music
{
    public class MusicSigChange
    {
        private ControlSystem _parent;
        public MusicSigChange(ControlSystem parent)
        {
            _parent = parent;
        }
        public void Music1SigChangeHandler(GenericBase currentDevice, SigEventArgs args)
        {
            if (args.Event == eSigEvent.BoolChange)
            {
                if (args.Sig.Number <= 300 && args.Sig.Number > 200)//mute
                {
                    ushort zoneNumber = (ushort)(args.Sig.Number - 200);
                    CrestronConsole.PrintLine("music mute zone {0} to {1}", zoneNumber, args.Sig.BoolValue);
                    
                    ushort roomNumber = 0;
                    foreach (var room in _parent.manager.RoomZ)
                    {
                        if (room.Value.AudioID == zoneNumber)
                        {
                            roomNumber = room.Value.Number;
                            room.Value.MusicMuted = args.Sig.BoolValue;//update the room with the status of the mute
                        }
                    }
                    
                    // Update HomePageMusic UI directly for responsiveness
                    if (roomNumber > 0)
                    {
                        var active = _parent.musicSystemControl.ActiveMusicRoomsList; // one reference - a rebuild replaces it
                        for (int slotIndex = 0; slotIndex < active.Count; slotIndex++)
                        {
                            if (active[slotIndex] == roomNumber)
                            {
                                foreach (var panel in _parent.manager.touchpanelZ)
                                {
                                    if (panel.Value.HTML_UI && slotIndex < panel.Value._HTMLContract.HomeMusicZone.Length
                                        && _parent.musicSystemControl.PanelWantsHomeList(panel.Value)) // music menu open
                                    {
                                        int capturedSlot = slotIndex;
                                        panel.Value._HTMLContract.HomeMusicZone[capturedSlot].isMuted(
                                            (sig, wh) => sig.BoolValue = args.Sig.BoolValue);
                                    }
                                }
                                break;
                            }
                        }
                    }
                    
                    foreach (var TP in _parent.manager.touchpanelZ)
                    {
                        if (!_parent.manager.RoomZ.ContainsKey(TP.Value.CurrentRoomNum))
                            continue;

                        if (_parent.manager.RoomZ[TP.Value.CurrentRoomNum].AudioID == zoneNumber)
                        {
                            TP.Value.UserInterface.BooleanInput[1009].BoolValue = args.Sig.BoolValue;
                            // Drive AUDIO_SUB1 footer slider: mute → 0, unmute → restore.
                            // The music processor doesn't report a volume change on
                            // mute for these rooms, so push it from here.
                            TP.Value.UserInterface.UShortInput[2].UShortValue = args.Sig.BoolValue
                                ? (ushort)0
                                : _parent.manager.RoomZ[TP.Value.CurrentRoomNum].MusicVolume;
                        }
                    }

                    //Rooms whose VIDEO audio runs through the distributed audio system take their
                    //video mute state from this same zone mute. Drive digital 156 (the video mute
                    //feedback the TSR-310 popup and the HTML page bind to) — the loop above only
                    //drives 1009 (audio mute) and only matches room.AudioID, so a dedicated TV
                    //zone (VideoAudioID > 0) never matched at all.
                    _parent.videoSystemControl.PushDistAudioVideoMute(zoneNumber, args.Sig.BoolValue);
                }
                else if (args.Sig.Number > ControlSystem.MediaRefreshJoinBase
                         && args.Sig.Number <= ControlSystem.MediaUseMessageJoinBase + 100)
                {
                    MediaPlayerSigChange(args);
                }
                else if (args.Sig.BoolValue == true)
                {
                    if (args.Sig.Number <= 100)
                    {
                        ushort TPNumber = (ushort)(args.Sig.Number);
                        _parent.manager.touchpanelZ[TPNumber].CurrentASrcGroupNum++;
                        _parent.SetASRCGroup(TPNumber, _parent.manager.touchpanelZ[TPNumber].CurrentASrcGroupNum);
                    }
                    else if (args.Sig.Number <= 200)
                    {
                        ushort actionNumber = (ushort)(args.Sig.Number - 100);
                        _parent.musicSystemControl.AudioFloorOff(actionNumber, "SIMPL musicEISC1 d" + args.Sig.Number); // HA ALL OFF or floor off
                    }

                }
            }
            if (args.Event == eSigEvent.UShortChange)
            {
                // Zone volume feedback, indexed by audioID. Moved here from VOLUMEEISC (0x9C)
                // 2026-11-03. This join used to be "SIMPL selected a music source for TP n" -
                // a SIMPL-panel leftover, removed now that every panel is defined in the template.
                if (args.Sig.Number <= 100)
                {
                    ZoneVolumeChanged(args);
                }
                else if (args.Sig.Number <= 200)
                {
                    /*                    ushort TPNumber = (ushort)(args.Sig.Number - 100);
                                        SelectMusicFloor(TPNumber, args.Sig.UShortValue);*/
                }

                else if (args.Sig.Number > 500 && args.Sig.Number <= 600)
                {
                    if (ControlSystem.NAXsystem)
                    {
                        if (!_parent.nax.NAXAllOffBusy && !_parent.musicSystemControl.RecallMusicPresetTimerBusy)
                        {
                            ushort switcherOutputNumber = (ushort)(args.Sig.Number - 500);
                            CrestronConsole.PrintLine("nax output changed outputnum{0} value{1}", switcherOutputNumber, args.Sig.UShortValue);
                            _parent.nax.NAXOutputSrcChanged(switcherOutputNumber, args.Sig.UShortValue);
                        }
                    }
                    else
                    {
                        _parent.swamp.SwampOutputSrcChanged((ushort)args.Sig.Number, args.Sig.UShortValue);
                    }
                }
                else if (args.Sig.Number <= 700)
                {
                    ushort playerNumber = (ushort)(args.Sig.Number - 600);
                    _parent.nax.StreamingPlayerProviderChanged(playerNumber, args.Sig.UShortValue);
                }

            }
            if (args.Event == eSigEvent.StringChange)
            {
                if (args.Sig.Number <= ControlSystem.MediaMessageJoinBase + 100)
                {
                    MediaPlayerSigChange(args);
                }
                // Zone multicast address feedback. Moved here from musicEISC3 (0x8D) 2026-11-03.
                else if (args.Sig.Number > ControlSystem.ZoneMulticastJoinBase
                         && args.Sig.Number <= ControlSystem.ZoneMulticastJoinBase + 100)
                {
                    ushort switcherOutNum = (ushort)(args.Sig.Number - ControlSystem.ZoneMulticastJoinBase);
                    _parent.musicSystemControl.multis[switcherOutNum] = args.Sig.StringValue;
                    _parent.nax.NAXZoneMulticastChanged(switcherOutNum, args.Sig.StringValue);
                }
            }
        }
        public void Music2SigChangeHandler(GenericBase currentDevice, SigEventArgs args)
        {
            if (args.Event == eSigEvent.UShortChange)
            {
                if (args.Sig.Number <= 100)//select a music source
                {
                    CrestronConsole.PrintLine("share-num{0} , value{1}", args.Sig.Number, args.Sig.UShortValue);
                    _parent.musicSystemControl.SelectShareSource((ushort)args.Sig.Number, args.Sig.UShortValue);

                }
            }
            if (args.Event == eSigEvent.BoolChange)
            {
                if (args.Sig.Number <= 100)
                {
                    //updateSharingSrc((ushort)args.Sig.Number);
                }
            }
        }
        /// <summary>
        /// Media player signals from SIMPL for NATIVE panels; HTML panels subscribe to the same
        /// joins in TouchpanelUI.SubscribeToMediaPlayer. musicEISC1 (0x8B), moved here from
        /// VOLUMEEISC (0x9C) 2026-11-03:
        ///   digital 300+TP refresh, 400+TP offline, 500+TP use message
        ///   serial  0+TP CRPC, 100+TP message
        /// </summary>
        private void MediaPlayerSigChange(SigEventArgs args)
        {
            // 1-based within each 100-join block, so TP-100 is join 400 rather than "TP-0" of the next block.
            ushort TPNumber = (ushort)((args.Sig.Number - 1) % 100 + 1);
            if (!_parent.manager.touchpanelZ.ContainsKey(TPNumber) || _parent.manager.touchpanelZ[TPNumber].HTML_UI)
                return;
            var mediaPlayer = _parent.manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[1];
            if (args.Sig.Type == eSigType.Bool)
            {
                if (args.Sig.Number <= ControlSystem.MediaOfflineJoinBase)
                    mediaPlayer.BooleanInput[1].BoolValue = args.Sig.BoolValue; // MEDIA REFRESH
                else if (args.Sig.Number <= ControlSystem.MediaUseMessageJoinBase)
                    mediaPlayer.BooleanInput[2].BoolValue = args.Sig.BoolValue; // OFFLINE
                else
                    mediaPlayer.BooleanInput[3].BoolValue = args.Sig.BoolValue; // USE MESSAGE
            }
            else if (args.Sig.Type == eSigType.String)
            {
                if (args.Sig.Number <= ControlSystem.MediaMessageJoinBase)
                    mediaPlayer.StringInput[1].StringValue = args.Sig.StringValue; // CRPC
                else
                    mediaPlayer.StringInput[3].StringValue = args.Sig.StringValue; // MESSAGE
            }
        }

        /// <summary>Zone volume feedback from SIMPL: musicEISC1 (0x8B) analog 0+audioID.</summary>
        private void ZoneVolumeChanged(SigEventArgs args)
        {
            ushort audioID = (ushort)args.Sig.Number;
            ushort roomNumber = 0;

            //In a music-through-receiver room the zone only feeds an AVR input, so the zone level
            //is not what the room hears: the music gauge follows the AVR instead
            //(VideoSystemControl.PushDisplayVolumeLevel). Letting this through would make the
            //gauge jump between the two levels.
            foreach (var room in _parent.manager.RoomZ)
            {
                if (room.Value.AudioID == audioID && _parent.MusicReceiverDisplay(room.Value.Number) > 0)
                {
                    _parent.videoSystemControl.FollowAnalogRamp(args.Sig,
                        level => _parent.videoSystemControl.PushDistAudioVideoVolume(audioID, level));
                    return;
                }
            }

            //find the room that corresponds to the audioID
            foreach (var room in _parent.manager.RoomZ)
            {
                if (room.Value.AudioID == audioID)
                {
                    roomNumber = room.Value.Number;
                    room.Value.MusicVolume = args.Sig.UShortValue;
                }
            }
            if (roomNumber > 0)
            {
                var room = _parent.manager.RoomZ[roomNumber];

                // Update HomePageMusic UI directly for responsiveness
                var active = _parent.musicSystemControl.ActiveMusicRoomsList; // one reference - a rebuild replaces it
                for (int slotIndex = 0; slotIndex < active.Count; slotIndex++)
                {
                    if (active[slotIndex] == roomNumber)
                    {
                        foreach (var panel in _parent.manager.touchpanelZ)
                        {
                            if (panel.Value.HTML_UI && slotIndex < panel.Value._HTMLContract.HomeMusicZone.Length
                                && _parent.musicSystemControl.PanelWantsHomeList(panel.Value)) // music menu open
                            {
                                int capturedSlot = slotIndex;
                                panel.Value._HTMLContract.HomeMusicZone[capturedSlot].Volume(
                                    (sig, wh) => sig.UShortValue = args.Sig.UShortValue);
                            }
                        }
                        break;
                    }
                }

                if (args.Sig.IsRamping)
                {
                    room.MusicVolRamping = true;
                    ushort targetVolume = args.Sig.UShortValue;

                    // Stop and dispose previous timer if it exists
                    room.RampTimer?.Stop();
                    room.RampTimer?.Dispose();

                    // Start a new ramping timer
                    room.RampTimer = new CTimer(o =>
                    {
                        if (!room.MusicVolRamping)
                        {
                            room.RampTimer?.Stop();
                            room.RampTimer = null;
                            return;
                        }

                        ushort latestVolume = args.Sig.UShortValue;
                        room.MusicVolume = latestVolume;

                        foreach (var tp in _parent.manager.touchpanelZ)
                        {
                            if (!_parent.manager.RoomZ.ContainsKey(tp.Value.CurrentRoomNum)) continue;
                            if (_parent.manager.RoomZ[tp.Value.CurrentRoomNum].AudioID == audioID)
                            {
                                tp.Value.UserInterface.UShortInput[2].UShortValue = latestVolume;
                            }
                        }

                        //keep the video gauge stepping with the music gauge while ramping
                        _parent.videoSystemControl.PushDistAudioVideoVolume(audioID, latestVolume);
                    }, null, 0, 50); // Adjust step interval for smoothness
                }

                else
                {
                    room.MusicVolRamping = false;
                    //Stop the ramp on every panel showing this zone, not just TP-1. This used
                    //to be a hard-coded touchpanelZ[1]: panels 2+ never got StopRamp, so their
                    //analog kept coasting toward the last target after SIMPL had stopped, and
                    //it threw outright on any system without a TP-1.
                    foreach (var TP in _parent.manager.touchpanelZ)
                    {
                        if (TP.Value == null || TP.Value.UserInterface == null) continue;
                        if (!_parent.manager.RoomZ.ContainsKey(TP.Value.CurrentRoomNum)) continue;
                        if (_parent.manager.RoomZ[TP.Value.CurrentRoomNum].AudioID != audioID) continue;
                        TP.Value.UserInterface.UShortInput[2].StopRamp();
                    }
                    room.RampTimer?.Stop();
                    room.RampTimer = null;
                    room.MusicVolume = args.Sig.UShortValue;
                }
            }
            //update the volume on the touchpanel
            foreach (var TP in _parent.manager.touchpanelZ)
            {
                if (!_parent.manager.RoomZ.ContainsKey(TP.Value.CurrentRoomNum))
                    continue;

                if (_parent.manager.RoomZ[TP.Value.CurrentRoomNum].AudioID == audioID)
                {
                    TP.Value.UserInterface.UShortInput[2].UShortValue = args.Sig.UShortValue;
                }
            }

            //Rooms whose VIDEO audio runs through the distributed audio system get their video
            //volume level from this same EISC. Feed the video gauge (analog 1) as well — the
            //loop above only drives analog 2 (music) and only matches room.AudioID, so a
            //dedicated TV zone (VideoAudioID > 0) never matched at all.
            //A zone no room owns as its AudioID (a dedicated TV zone) gets no music ramp timer
            //above, so follow the ramp here or its video gauge only moves on release.
            if (roomNumber > 0)
                _parent.videoSystemControl.PushDistAudioVideoVolume(audioID, args.Sig.UShortValue);
            else
                _parent.videoSystemControl.FollowAnalogRamp(args.Sig,
                    level => _parent.videoSystemControl.PushDistAudioVideoVolume(audioID, level));
        }
    }
}
