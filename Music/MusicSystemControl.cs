using ACS_4Series_Template_V3.QuickActions;
using ACS_4Series_Template_V3.UI;
using Crestron.SimplSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;

namespace ACS_4Series_Template_V3.Music
{

    public class MusicSystemControl
    {
        // Analog-mode panels (TSR-310) page their music source buttons six at a time, the same
        // way the video side does. Named to match VideoSourceInUseJoinBase in
        // TouchpanelUI.ButtonFeedback.cs, where 521-526 are the video equivalents.
        private const ushort MusicSourceButtonsPerGroup = 6;
        private const ushort MusicSourceInUseJoinBase = 551;

        private ControlSystem _parent;

        public MusicSystemControl(ControlSystem parent)
        {
            _parent = parent;
        }
        public string[] multis = new string[100];
        public bool RecallMusicPresetTimerBusy = false;
        public CTimer SendVolumeAfterMusicPresetTimer;
        // `via` says who asked (panel label, quick action name, SIMPL join); the Caller* values are
        // filled in by the compiler so every call site is identified in the usage log without
        // each one having to pass anything. See ControlSystem.MusicRequestNote.
        public void SwitcherSelectMusicSource(ushort switcherOutputNum, ushort ASRCtoSend, string via = null,
            [CallerMemberName] string caller = "", [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
        {
            _parent.MusicRequestNote(switcherOutputNum, ASRCtoSend, via, caller, callerFile, callerLine);
            ushort videoConfigurationScenario = 0;
            ushort currentRoomNum = 0;
            //set the current music source for the room
            foreach (var rm in _parent.manager.RoomZ)
            {
                if (rm.Value.AudioID == switcherOutputNum)
                {
                    rm.Value.CurrentMusicSrc = ASRCtoSend;
                    currentRoomNum = rm.Value.Number;
                    if (ASRCtoSend > 0)
                    {
                        rm.Value.MusicStatusText = _parent.manager.MusicSourceZ[ASRCtoSend].Name + " is playing. ";
                    }
                    else
                    {
                        rm.Value.MusicStatusText = "";
                    }
                }
            }
            if (ASRCtoSend > 0)
            {
                //calculate whether to select AES67 Stream input 17
                //first get the NAXBoxNumber this source is connected to
                ushort sourceBoxNumber = _parent.manager.MusicSourceZ[ASRCtoSend].NaxBoxNumber;
                //then get the current zones box number
                int zoneBoxNumber = ((switcherOutputNum - 1) / 8) + 1;
                //if the source is on a different box than the zone, use the stream
                //CrestronConsole.PrintLine("sourceBoxNumber{0} zoneBoxNumber{1}", sourceBoxNumber, zoneBoxNumber);
                if (sourceBoxNumber > 0 && sourceBoxNumber != zoneBoxNumber)//then this is a streaming source
                {
                    //AES67 stream input is box-type dependent: 8ZSA = 17, 4ZSP = 13.
                    //Must send this input # (not just the multicast) to actually turn the zone on.
                    ushort streamInput = _parent.is8ZoneBox(currentRoomNum) ? (ushort)17 : (ushort)13;
                    _parent.musicEISC1.UShortInput[(ushort)(switcherOutputNum + 500)].UShortValue = streamInput;
                    _parent.musicEISC1.StringInput[(ushort)(switcherOutputNum + ControlSystem.ZoneMulticastJoinBase)].StringValue = _parent.manager.MusicSourceZ[ASRCtoSend].MultiCastAddress;
                    multis[switcherOutputNum] = _parent.manager.MusicSourceZ[ASRCtoSend].MultiCastAddress;
                    CrestronConsole.PrintLine("audio in {3} to out {0} srcNum {1} MULTI {2}", switcherOutputNum, ASRCtoSend, _parent.manager.MusicSourceZ[ASRCtoSend].MultiCastAddress, streamInput);
                }
                //otherwise its on the same box so just use the switcher input number
                else
                {
                    _parent.musicEISC1.UShortInput[(ushort)(switcherOutputNum + 500)].UShortValue = _parent.manager.MusicSourceZ[ASRCtoSend].SwitcherInputNumber;//switcher input # to output
                    _parent.musicEISC1.StringInput[(ushort)(switcherOutputNum + ControlSystem.ZoneMulticastJoinBase)].StringValue = "0.0.0.0";//clear the multicast address, we're not using streaming
                    CrestronConsole.PrintLine("audio in {1} to out {0} srcNum {2}", switcherOutputNum, _parent.manager.MusicSourceZ[ASRCtoSend].SwitcherInputNumber, ASRCtoSend);
                }
                _parent.musicEISC1.StringInput[(ushort)(switcherOutputNum + ControlSystem.ZoneSourceNameJoinBase)].StringValue = _parent.manager.MusicSourceZ[ASRCtoSend].Name;//update the current source to the zone module which also updates the sharing page
                if (_parent.manager.MusicSourceZ[ASRCtoSend].StreamingProviderNumber > 0 && _parent.manager.MusicSourceZ[ASRCtoSend].SwitcherInputNumber > 8)//this is a streaming source
                {
                    //TODO- this doesn't take into account the NAX box number. its just switcher input number which is wrong
                    _parent.musicEISC1.UShortInput[(ushort)(600 + _parent.manager.MusicSourceZ[ASRCtoSend].SwitcherInputNumber - 8)].UShortValue = _parent.manager.MusicSourceZ[ASRCtoSend].StreamingProviderNumber;
                }
                ReceiverOnOffFromDistAudio(currentRoomNum, ASRCtoSend); //turn on receiver from switcherselectmusicsource
                //updateMusicSourceInUse(ASRCtoSend, manager.MusicSourceZ[ASRCtoSend].SwitcherInputNumber, switcherOutputNum);
            }
            else
            {

                videoConfigurationScenario = _parent.manager.RoomZ[currentRoomNum].ConfigurationScenario;
                CrestronConsole.PrintLine("SwitcherSelectMusicSource ASRCtoSend {0} out{1} config{2}", ASRCtoSend, switcherOutputNum, videoConfigurationScenario);
                if (currentRoomNum > 0 && videoConfigurationScenario > 0 && _parent.manager.VideoConfigScenarioZ[videoConfigurationScenario].HasReceiver)
                {
                    //TODO test for current receiver input so you can turn it off only if its listening to music
                    _parent.SetReceiverInput(_parent.manager.RoomZ[currentRoomNum].VideoOutputNum, 0);//receiver input + off pulse
                }
                SwitcherAudioZoneOff(switcherOutputNum);
                //updateMusicSourceInUse(0, 0, switcherOutputNum);
            }
        }
        /// <summary>
        /// 
        /// </summary>
        /// <param name="actionNumber"></param>
        public void AudioFloorOff(ushort actionNumber, string via = null,
            [CallerMemberName] string caller = "", [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
        {
            // Logged per room below (MusicRequestNote), so an all-off reads the same as single-zone offs.
            if (actionNumber == 1)
            {
                foreach (var room in _parent.manager.RoomZ)
                {
                    if (room.Value.AudioID > 0 && room.Value.CurrentMusicSrc > 0)
                        _parent.MusicRequestNote(room.Value.AudioID, 0, (via ?? "?") + " (ALL OFF)", caller, callerFile, callerLine);
                }
            }
            else if (_parent.manager.Floorz.ContainsKey((ushort)(actionNumber - 1)))
            {
                foreach (ushort rmNum in _parent.manager.Floorz[(ushort)(actionNumber - 1)].IncludedRooms)
                {
                    var rm = _parent.manager.RoomZ[rmNum];
                    if (rm.AudioID > 0 && rm.CurrentMusicSrc > 0)
                        _parent.MusicRequestNote(rm.AudioID, 0, (via ?? "?") + " (floor " + (actionNumber - 1) + " off)", caller, callerFile, callerLine);
                }
            }
            CrestronConsole.PrintLine("STARTING ALL Off {0}:{1}", DateTime.Now.Second, DateTime.Now.Millisecond);
            _parent.nax.NAXAllOffBusy = true;
            if (_parent.nax.NAXoffTimer != null)
            {
                _parent.nax.NAXoffTimer.Stop();
                _parent.nax.NAXoffTimer.Dispose();
            }
            _parent.nax.NAXoffTimer = new CTimer(_parent.nax.NAXAllOffCallback, 0, 10000);
            //ha all off
            if (actionNumber == 1)
            {
                CrestronConsole.PrintLine("HA ALL Off");
                for (ushort i = 0; i < 100; i++)
                {
                    //musicEISC1.UShortInput[(ushort)(401 + i)].UShortValue = 0; //clear the asrc button fb
                    _parent.musicEISC1.UShortInput[(ushort)(101 + i)].UShortValue = 0; //clear the current arsc number to the Media Player.
                    _parent.videoEISC1.BooleanInput[(ushort)(ControlSystem.CurrentSubsystemIsAudioJoinBase + 1 + i)].BoolValue = false; //current subsystem is not audio for any panel.
                    _parent.musicEISC1.UShortInput[(ushort)(i + 1)].UShortValue = 0; //set volume to 0
                    _parent.quickActionControl.updateQuickActionMusicSource((ushort)(i + 1), "Off");
                }

                foreach (var tp in _parent.manager.touchpanelZ)
                {
                    tp.Value.CurrentSubsystemIsAudio = false;
                    for (ushort i = 0; i < 20; i++)
                    {
                        if (tp.Value.HTML_UI)
                        {
                            tp.Value._HTMLContract.musicSourceSelect[i].musicSourceSelected(
                                (sig, wh) => sig.BoolValue = false);
                        }
                        else
                        {
                            tp.Value.UserInterface.SmartObjects[6].BooleanInput[(ushort)(i + 3)].BoolValue = false;//clear the music source button fb
                        }
                    }
                }
                foreach (var room in _parent.manager.RoomZ)
                {
                    room.Value.UpdateMusicSrcStatus(0);//from audioflooroff);
                    room.Value.CurrentMusicSrc = 0;
                    room.Value.MusicStatusText = "";
                    // AudioID 0 = no zone, and base+0 is the last join of the block below (its zone 100).
                    if (room.Value.AudioID > 0)
                    {
                        _parent.musicEISC1.StringInput[(ushort)(room.Value.AudioID + ControlSystem.ZoneSourceNameJoinBase)].StringValue = "Off";
                        _parent.musicEISC1.StringInput[(ushort)(room.Value.AudioID + ControlSystem.ZoneMulticastJoinBase)].StringValue = "0.0.0.0";
                    }
                    ushort config = room.Value.ConfigurationScenario;
                    // Keep the shared zone alive when the TV is using it. With an independent video zone
                    // (VideoAudioID > 0) AudioID is music-only, so turn it off normally - the TV zone is separate.
                    if (config > 0 && _parent.manager.VideoConfigScenarioZ[config].VideoVolThroughDistAudio && room.Value.CurrentVideoSrc > 0 && room.Value.VideoAudioID == 0)
                    {
                        CrestronConsole.PrintLine("skipping off command for {0}", room.Value.Name);
                    }
                    else
                    {
                        _parent.musicEISC1.UShortInput[(ushort)(room.Value.AudioID + 500)].UShortValue = 0; //current source to switcher
                    }

                    ReceiverOnOffFromDistAudio(room.Value.Number, 0);//from audioflooroff
                }
            }
            else //floor off
            {
                foreach (ushort rmNum in _parent.manager.Floorz[(ushort)(actionNumber - 1)].IncludedRooms)
                {
                    CrestronConsole.PrintLine("AudioFloorOff {0} {1}", rmNum, _parent.manager.RoomZ[rmNum].Name);
                    _parent.manager.RoomZ[rmNum].UpdateMusicSrcStatus(0);
                    _parent.manager.RoomZ[rmNum].CurrentMusicSrc = 0;
                    _parent.manager.RoomZ[rmNum].MusicStatusText = "";
                    _parent.musicEISC1.StringInput[(ushort)(_parent.manager.RoomZ[rmNum].AudioID + ControlSystem.ZoneSourceNameJoinBase)].StringValue = "Off";
                    _parent.quickActionControl.updateQuickActionMusicSource(_parent.manager.RoomZ[rmNum].AudioID, "Off");
                    _parent.musicEISC1.StringInput[(ushort)(_parent.manager.RoomZ[rmNum].AudioID + ControlSystem.ZoneMulticastJoinBase)].StringValue = "0.0.0.0";
                    SwitcherAudioZoneOff(_parent.manager.RoomZ[rmNum].AudioID);
                    ReceiverOnOffFromDistAudio(rmNum, 0);//from audioflooroff
                }
            }
            //Every room in scope just had CurrentMusicSrc zeroed, so nothing is in use any more —
            //but this path never recalculated, leaving every source lit after an all/floor off.
            RecalculateMusicSourceInUse();
            RefreshMusicSourceInUseFeedback();
            UpdateAllPanelsTextWhenAudioChanges();//called from AudioFloorOff
            CrestronConsole.PrintLine("FINISHED ALL Off {0}:{1}", DateTime.Now.Second, DateTime.Now.Millisecond);
        }
        public void ReceiverOnOffFromDistAudio(ushort roomNumber, ushort musicSourceNumber)
        {
            if (roomNumber > 0)
            {
                ushort configNum = _parent.manager.RoomZ[roomNumber].ConfigurationScenario;
                bool hasRec = false;
                if (configNum > 0)
                {
                    hasRec = _parent.manager.VideoConfigScenarioZ[configNum].HasReceiver;
                }
                ushort videoSwitcherOutputNum = _parent.manager.RoomZ[roomNumber].VideoOutputNum;//this is also the roomNumber in the simpl program. unfortunately. this should change so the dm output can change easily.
                ushort asrcScenario = _parent.manager.RoomZ[roomNumber].AudioSrcScenario;

                if (hasRec)
                {
                    if (musicSourceNumber == 0)
                    {
                        if (_parent.manager.RoomZ[roomNumber].CurrentVideoSrc == 0 && videoSwitcherOutputNum > 0) //make sure video isn't being watched. TODO - change this to check the current receiver input # and turn it off if its on a music input.
                        {
                            _parent.SetReceiverInput(videoSwitcherOutputNum, 0);//turn the receiver off (analog 0 + off pulse)
                        }
                    }
                    else if (asrcScenario > 0) // send the input to the receiver
                    {
                        // ⚠ TWO PARALLEL CONFIG LISTS, INDEXED BY THE SAME j.
                        //
                        // includedSources[j] is the source, receiverInputs[j] is the receiver
                        // input to select for it — but nothing makes the config author keep
                        // them the same length, and in practice they are not. This loop used
                        // to bound on includedSources.Count and index receiverInputs[j]
                        // unchecked, so any source sitting past the end of receiverInputs threw
                        // ArgumentOutOfRangeException.
                        //
                        // That is not a cosmetic failure. This runs inside the share-to-all
                        // loop, which has no exception handling above it, so the throw unwound
                        // all the way to the CIP sig-change callback and killed the share after
                        // the FIRST room — the observed "Share To All turns on Master Bed and
                        // then stops". It reached the error log and never the console, which is
                        // why it looked like the share had simply done nothing.
                        //
                        // Bound by BOTH lists and say so loudly when they disagree: a receiver
                        // that does not switch is a small, visible fault the integrator can fix
                        // in the config; a thrown exception silently breaks every room after it.
                        var scenario = _parent.manager.AudioSrcScenarioZ[asrcScenario];
                        int sourceCount = scenario.IncludedSources.Count;
                        int receiverCount = scenario.ReceiverInputs.Count;

                        for (ushort j = 0; j < sourceCount; j++)
                        {
                            if (musicSourceNumber != scenario.IncludedSources[j] || videoSwitcherOutputNum == 0)
                            {
                                continue;
                            }

                            if (j >= receiverCount)
                            {
                                CrestronConsole.PrintLine(
                                    "CONFIG audioSrcScenario {0}: source {1} is at position {2} of includedSources but receiverInputs has only {3} entries - receiver input NOT set for room {4}. Pad receiverInputs to {5} entries.",
                                    asrcScenario, musicSourceNumber, j, receiverCount, roomNumber, sourceCount);
                                continue;
                            }

                            _parent.SetReceiverInput(videoSwitcherOutputNum, scenario.ReceiverInputs[j]);//receiver input + on pulse
                            //turn off video for the room
                            _parent.videoEISC1.UShortInput[(ushort)(videoSwitcherOutputNum + 600)].UShortValue = 0;//TV off - TV input = 0
                            _parent.PulseDisplayPower(videoSwitcherOutputNum, false);//digital 600+out
                            _parent.videoEISC1.UShortInput[(ushort)(videoSwitcherOutputNum + 500)].UShortValue = 0; //DM off
                            // Stream location deliberately left alone here too — clearing it drops this
                            // decoder out of the group and can black-screen others on the same source.
                            //_parent.videoEISC1.StringInput[(ushort)(videoSwitcherOutputNum + ControlSystem.NvxStreamAddressJoinBase)].StringValue = "0.0.0.0";//DM NVX multicast address off
                            CrestronConsole.PrintLine("Video off from DISTRIBUTED AUDIO");
                        }
                    }
                }
            }
        }
        /// <summary>
        /// this handles UI stuff only it doesn't actually route anything
        /// </summary>
        /// <param name="TPNumber"></param>
        /// <param name="ASRCtoSend"></param>
        public void PanelSelectMusicSource(ushort TPNumber, ushort ASRCtoSend, string route = null,
            [CallerMemberName] string caller = "", [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
        {
            //set the current music source for the room
            ushort currentRoom = _parent.manager.touchpanelZ[TPNumber].CurrentRoomNum;
            ushort musicSrcScenario = _parent.manager.RoomZ[currentRoom].AudioSrcScenario;
            // This sets CurrentMusicSrc (-> MUSIC ON/OFF) before the caller's SwitcherSelectMusicSource
            // runs, so log the request here first; MusicRequestNote drops the duplicate that follows.
            _parent.MusicRequestNote(_parent.manager.RoomZ[currentRoom].AudioID, ASRCtoSend,
                _parent.PanelLabel(TPNumber) + (string.IsNullOrEmpty(route) ? "" : " - " + route),
                caller, callerFile, callerLine);
            _parent.manager.RoomZ[currentRoom].CurrentMusicSrc = ASRCtoSend;
            CrestronConsole.PrintLine("PanelSelectMusicSource TP-{0} ASRCtoSend {1} room {2} scenario {3}", TPNumber, ASRCtoSend, currentRoom, musicSrcScenario);
            if (ASRCtoSend > 0)
            {
                _parent.manager.RoomZ[currentRoom].MusicStatusText = _parent.manager.MusicSourceZ[ASRCtoSend].Name + " is playing.";
                _parent.manager.touchpanelZ[TPNumber].UserInterface.StringInput[3].StringValue = _parent.manager.MusicSourceZ[ASRCtoSend].Name;
                _parent.musicEISC1.UShortInput[(ushort)(TPNumber + 100)].UShortValue = _parent.manager.MusicSourceZ[ASRCtoSend].Number; //send source number for media server object router
                // userPress: a source pick always (re)shows the player - see musicPageFlips.
                _parent.manager.touchpanelZ[TPNumber].musicPageFlips(_parent.manager.MusicSourceZ[ASRCtoSend].FlipsToPageNumber, ASRCtoSend, true);

                //highlight the button feedback for the music source
                for (ushort i = 0; i < _parent.manager.AudioSrcScenarioZ[musicSrcScenario].IncludedSources.Count; i++)
                {
                    if (_parent.manager.AudioSrcScenarioZ[musicSrcScenario].IncludedSources[i] == ASRCtoSend)
                    {
                        _parent.manager.touchpanelZ[TPNumber].musicButtonFB((ushort)(i + 1));
                    }
                }
                _parent.musicEISC1.UShortInput[(ushort)(TPNumber + 300)].UShortValue = _parent.manager.MusicSourceZ[ASRCtoSend].EquipID;//asrc equipid
            }
            else
            {

                _parent.manager.touchpanelZ[TPNumber].UserInterface.StringInput[3].StringValue = "Off";
                _parent.musicEISC1.UShortInput[(ushort)(TPNumber + 100)].UShortValue = 0;//current asrc number
                _parent.manager.touchpanelZ[TPNumber].musicPageFlips(0);//from select music source - off
                _parent.musicEISC1.UShortInput[(ushort)(TPNumber + 300)].UShortValue = 0;//equip ID
                _parent.manager.touchpanelZ[TPNumber].musicButtonFB(0);
            }
        }
        public void SwitcherAudioZoneOff(ushort audioSwitcherOutputNum)
        {
            CrestronConsole.PrintLine("switcheraudiozoneoff {0} ", audioSwitcherOutputNum);
            ushort roomNum = 0;
            if (audioSwitcherOutputNum > 0)
            {
                //get the room number associated with this audio output (music zone or, for rooms with a
                //separate TV output, the dedicated video zone)
                foreach (var room in _parent.manager.RoomZ)
                {
                    if (room.Value.AudioID == audioSwitcherOutputNum || room.Value.VideoAudioID == audioSwitcherOutputNum)
                    {
                        roomNum = room.Value.Number;
                    }
                }
                ushort vidConfigScenario = _parent.manager.RoomZ[roomNum].ConfigurationScenario;
                bool vidVolThroughDistAudio = false;
                if (vidConfigScenario > 0)
                {
                    vidVolThroughDistAudio = _parent.manager.VideoConfigScenarioZ[vidConfigScenario].VideoVolThroughDistAudio;
                }
                //if vidVolThroughDistAudio then change the current audio source to the current video source
                //this is if TV was on and then they switched to listen to music then turned the music off it should go back to listening to video
                //Only applies when video and music share one zone. With an independent video zone the two
                //paths never revert into each other - just turn the requested zone off cleanly.
                bool independentAudio = _parent.manager.RoomZ[roomNum].VideoAudioID > 0;
                ushort vsrc = _parent.manager.RoomZ[roomNum].CurrentVideoSrc;
                if (vidVolThroughDistAudio && vsrc > 0 && !independentAudio)
                {
                    ushort streamInput = _parent.is8ZoneBox(roomNum) ? (ushort)17 : (ushort)13; //8ZSA=17, 4ZSP=13
                    _parent.musicEISC1.UShortInput[(ushort)(audioSwitcherOutputNum + 500)].UShortValue = streamInput;
                    _parent.musicEISC1.StringInput[(ushort)(audioSwitcherOutputNum + ControlSystem.ZoneMulticastJoinBase)].StringValue = _parent.manager.VideoSourceZ[vsrc].MultiCastAddress;
                    multis[audioSwitcherOutputNum] = _parent.manager.VideoSourceZ[vsrc].MultiCastAddress; //this is to prevent feedback from going to previous audio source.
                }
                else
                {
                    _parent.musicEISC1.UShortInput[(ushort)(audioSwitcherOutputNum + 500)].UShortValue = 0;//to switcher
                    _parent.musicEISC1.StringInput[(ushort)(audioSwitcherOutputNum + ControlSystem.ZoneMulticastJoinBase)].StringValue = "0.0.0.0"; //multicast off
                    _parent.musicEISC1.StringInput[(ushort)(audioSwitcherOutputNum + ControlSystem.ZoneSourceNameJoinBase)].StringValue = "Off";
                    _parent.quickActionControl.updateQuickActionMusicSource(audioSwitcherOutputNum, "Off");
                    CrestronConsole.PrintLine("{0} {1} audio off", roomNum, _parent.manager.RoomZ[roomNum].Name);
                }

            }
        }
        public void RecallMusicPreset(ushort presetNumber)
        {
            //TO DO - add timer to block switcher from updating panels. i think this is done. not sure.
            //TO DO - this is causing an infinite loop. this may not be true. maybe dont need it???
            //TO DO !!!! add a lambda to send the preset number to recall and attach it to the callback


            //in the case that multiple zones are changing sources this delay will let the switching go through and then update the panel status later to prevent bogging down the system by calling the update function every time
            if (presetNumber > 0)
            {
                if (!RecallMusicPresetTimerBusy)
                {
                    if (_parent.nax.NAXoutputChangedTimer != null)
                    {
                        _parent.nax.NAXoutputChangedTimer.Stop();
                        _parent.nax.NAXoutputChangedTimer.Dispose();
                    }
                    _parent.nax.NAXoutputChangedTimer = new CTimer(MusicPresetQuickActionCallback, 0, 5000);
                    RecallMusicPresetTimerBusy = true;
                    CrestronConsole.PrintLine("STARTED RECALL MUSIC PRESET {0}:{1}", DateTime.Now.Second, DateTime.Now.Millisecond);
                }
                foreach (var rm in _parent.manager.RoomZ)
                {
                    ushort switcherOutputNum = rm.Value.AudioID;
                    if (switcherOutputNum > 0)
                    {
                        ushort zoneChecked = _parent.quickActionXML.MusicZoneChecked[presetNumber - 1, switcherOutputNum - 1];
                        if (zoneChecked > 0)
                        {
                            ushort musicSrcToSend = _parent.quickActionXML.Sources[presetNumber - 1, switcherOutputNum - 1];
                            SwitcherSelectMusicSource(switcherOutputNum, musicSrcToSend, "music preset " + presetNumber);//from music preset
                            ReceiverOnOffFromDistAudio(rm.Value.Number, musicSrcToSend);//on from music preset
                            CrestronConsole.PrintLine("presetNumber {0} switcherOutput {1} source{2}", presetNumber, switcherOutputNum, musicSrcToSend);
                        }
                    }
                }
                if (SendVolumeAfterMusicPresetTimer != null)
                {
                    SendVolumeAfterMusicPresetTimer.Stop();
                    SendVolumeAfterMusicPresetTimer.Dispose();
                }
                SendVolumeAfterMusicPresetTimer = new CTimer(SendVolumesMusicPresetCallback, 0, 3000);

            }
        }
        private void MusicPresetQuickActionCallback(object obj)
        {
            _parent.nax.NAXoutputChangedTimer.Stop();
            _parent.nax.NAXoutputChangedTimer.Dispose();
            UpdateAllPanelsTextWhenAudioChanges();//called from MusicPresetQuickActionCallback
            CrestronConsole.PrintLine("##############     NAXoutputChangedCallback {0}:{1}", DateTime.Now.Second, DateTime.Now.Millisecond);

            RecallMusicPresetTimerBusy = false;
        }
        private void SendVolumesMusicPresetCallback(object obj)
        {
            foreach (var rm in _parent.manager.RoomZ)
            {
                ushort switcherOutputNum = rm.Value.AudioID;
                ushort zoneChecked = _parent.quickActionXML.MusicZoneChecked[_parent.quickActionXML.quickActionToRecallOrSave - 1, switcherOutputNum - 1];
                ushort src = _parent.quickActionXML.Sources[_parent.quickActionXML.quickActionToRecallOrSave - 1, switcherOutputNum - 1];
                if (switcherOutputNum > 0 && zoneChecked > 0 && src > 0)
                {
                    ushort volumeToSend = _parent.quickActionXML.Volumes[_parent.quickActionXML.quickActionToRecallOrSave - 1, switcherOutputNum - 1];//need to change musicPresetToRecall to lambda
                    _parent.musicEISC1.UShortInput[switcherOutputNum].UShortValue = volumeToSend;//send the volume
                }
            }
        }
        public void SendShareSource(ushort sharingRoomNumber, ushort ASRCtoSend, string via = null,
            [CallerMemberName] string caller = "", [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
        {
            ushort inputNum = 0;
            string multicastAddress = "0.0.0.0";
            ushort switcherOutputNum = _parent.manager.RoomZ[sharingRoomNumber].AudioID;//switcher outputnumber for the room to be shared to.
            _parent.MusicRequestNote(switcherOutputNum, ASRCtoSend, via, caller, callerFile, callerLine);
            if (ASRCtoSend > 0)
            {
                inputNum = _parent.manager.MusicSourceZ[ASRCtoSend].SwitcherInputNumber;
                //send the name of the source
                _parent.musicEISC1.StringInput[(ushort)(switcherOutputNum + ControlSystem.ZoneSourceNameJoinBase)].StringValue = _parent.manager.MusicSourceZ[ASRCtoSend].Name;
                //update the SAVE_MUSIC_QUICK_ACTION source name
                foreach (var tp in _parent.manager.touchpanelZ)
                {
                    if (tp.Value.HTML_UI)
                    {
                        //TODO - build HTML contract for quick action
                    }
                    else
                    {
                        tp.Value.UserInterface.SmartObjects[30].StringInput[(ushort)(2 * switcherOutputNum)].StringValue = _parent.manager.MusicSourceZ[ASRCtoSend].Name;
                    }
                }
            }
            if (ControlSystem.NAXsystem && ASRCtoSend > 0)
            {
                int zoneBoxNumber = ((switcherOutputNum - 1) / 8) + 1;
                int srcBoxNumber = _parent.manager.MusicSourceZ[ASRCtoSend].NaxBoxNumber;
                if (srcBoxNumber != zoneBoxNumber) //this source will be streamed via multicast
                {
                    inputNum = _parent.is8ZoneBox(sharingRoomNumber) ? (ushort)17 : (ushort)13; //8ZSA=17, 4ZSP=13
                    multicastAddress = _parent.manager.MusicSourceZ[ASRCtoSend].MultiCastAddress;
                }
            }
            _parent.musicEISC1.UShortInput[(ushort)(switcherOutputNum + 500)].UShortValue = inputNum;//send the source to switcher
            if (ASRCtoSend > 0)
            {
                //send the multicast address
                if (inputNum == 17)
                {
                    _parent.musicEISC1.StringInput[(ushort)(switcherOutputNum + ControlSystem.ZoneMulticastJoinBase)].StringValue = multicastAddress;
                }
                //update the room status
                _parent.manager.RoomZ[sharingRoomNumber].UpdateMusicSrcStatus(ASRCtoSend);
                CrestronConsole.PrintLine("sharing switcherOutputNum{0} - {1} {2}", switcherOutputNum, _parent.manager.MusicSourceZ[ASRCtoSend].Name, _parent.manager.RoomZ[sharingRoomNumber].Name);
                ReceiverOnOffFromDistAudio(sharingRoomNumber, ASRCtoSend);//from selectShareSource
            }
        }
        public void SelectShareSource(ushort TPNumber, ushort zoneButtonNumber)
        {
            //zone button number is 0 based
            try
            {
                //get current room number and current source
                ushort currentRoom = _parent.manager.touchpanelZ[TPNumber].CurrentRoomNum;
                if (currentRoom > 0)
                {
                    ushort currentASRC = _parent.manager.RoomZ[currentRoom].CurrentMusicSrc;//this is the number in the list of music sources
                    ushort sharingRoomNumber = 0;
                    ushort numRooms = 0;
                    List<ushort> roomList = new List<ushort>();

                    if (_parent.manager.RoomZ[currentRoom].AudioSrcSharingScenario > 50)//this means we're using the floor room list
                    {
                        ushort currentFloor = _parent.manager.touchpanelZ[TPNumber].CurrentMusicFloorNum;
                        numRooms = (ushort)_parent.manager.Floorz[currentFloor].IncludedRooms.Count();
                        //build the list of rooms that are not the current room and are part of the music system
                        for (ushort i = 0; i < numRooms; i++)
                        {
                            ushort room = _parent.manager.Floorz[currentFloor].IncludedRooms[i];
                            if (room != currentRoom && _parent.manager.RoomZ[room].AudioID > 0)
                            {
                                roomList.Add(room);
                            }
                        }

                        sharingRoomNumber = roomList[zoneButtonNumber];
                        SendShareSource(sharingRoomNumber, currentASRC, _parent.PanelLabel(TPNumber) + " - music sharing list");
                        //also ALL MUSIC OFF - the current zone volume feedback should go to 0 but it doesn't

                    }
                    else //we're using the audioSrcSharingScenario not the floor room list
                    {
                        ushort sharingScenario = _parent.manager.RoomZ[currentRoom].AudioSrcSharingScenario;
                        // See the matching guard in ControlSystem.HomePageMusic.cs: an
                        // audioSrcSharingScenario not defined in the config throws
                        // KeyNotFoundException here and takes the caller down with it.
                        if (!_parent.manager.AudioSrcSharingScenarioZ.ContainsKey(sharingScenario))
                        {
                            string cfgMsg = string.Format(
                                "CONFIG ERROR: room {0} ({1}) has audioSrcSharingScenario {2}, which is not defined in audioSrcSharingScenarios. Music sharing disabled for this room.",
                                currentRoom, _parent.manager.RoomZ[currentRoom].Name, sharingScenario);
                            CrestronConsole.PrintLine(cfgMsg);
                            ErrorLog.Error(cfgMsg);
                            return;
                        }
                        numRooms = (ushort)_parent.manager.AudioSrcSharingScenarioZ[sharingScenario].IncludedZones.Count;
                        //if the current room is in the sharing list skip over it
                        for (ushort i = 0; i < numRooms; i++)
                        {
                            if (_parent.manager.AudioSrcSharingScenarioZ[sharingScenario].IncludedZones[i] != currentRoom)
                            {
                                roomList.Add(_parent.manager.AudioSrcSharingScenarioZ[sharingScenario].IncludedZones[i]);
                            }
                        }
                        sharingRoomNumber = roomList[zoneButtonNumber];
                        SendShareSource(sharingRoomNumber, currentASRC, _parent.PanelLabel(TPNumber) + " - music sharing list");
                    }

                }
            }
            catch (Exception e)
            {
                ErrorLog.Warn("select share source tpnumber {0} zonebuttonnumber {1} {2} ", TPNumber, zoneButtonNumber, e.Message);
            }
        }


        // Track the current list of active rooms for button handling
        // Position in list -> room number.
        // REPLACED by every rebuild, never changed in place. Rebuilds and readers run on several
        // threads (a Quick Action sweep's timer, SIMPL music feedback, panel presses). On
        // 2026-11-30 a rebuild's Clear() on one thread ran under another rebuild's loop and threw
        // ArgumentOutOfRange in the middle of a Quick Action. A reader that indexes into it should
        // take the reference once (var active = ActiveMusicRoomsList;) and use only that.
        public List<ushort> ActiveMusicRoomsList { get; private set; } = new List<ushort>();

        // Per-room position tracking: maps roomNumber -> last known position in the
        // flattened ActiveMusicRoomsList. When rebuilding groups, each group's order
        // is determined by the earliest prior position of any of its member rooms.
        // This keeps groups stable even when their source changes (e.g. via
        // "change music source for this group"), because the rooms carry their
        // positional identity with them.
        private Dictionary<ushort, int> _lastRoomGroupPosition = new Dictionary<ushort, int>();

        // Suppress counter: when > 0, HomePageMusicStatusText() skips the
        // rebuild and sets _rebuildPending.  The code that called
        // BeginSuppressRebuild is responsible for calling EndSuppressRebuild,
        // which does one final rebuild if anything was suppressed.
        private readonly object _suppressLock = new object();
        private int _suppressRebuildCount = 0;
        private bool _rebuildPending = false;

        public void BeginSuppressRebuild() { lock (_suppressLock) { _suppressRebuildCount++; } }

        public void EndSuppressRebuild()
        {
            bool run;
            lock (_suppressLock)
            {
                if (_suppressRebuildCount > 0) _suppressRebuildCount--;
                run = _suppressRebuildCount == 0 && _rebuildPending;
                if (run) _rebuildPending = false;
            }
            if (run) RunRebuild();
        }

        /// <summary>
        /// Public entry point — if rebuilds are suppressed (batch operation
        /// in progress), just flags a pending rebuild.  Otherwise runs
        /// the full rebuild before returning, with no timer dependency.
        /// </summary>
        public void HomePageMusicStatusText()
        {
            lock (_suppressLock)
            {
                if (_suppressRebuildCount > 0)
                {
                    _rebuildPending = true;
                    return;
                }
            }
            RunRebuild();
        }

        // One rebuild at a time. A request that arrives while one is running waits, then skips
        // its own pass if a pass that STARTED after the request has already finished, because
        // that pass read the room state after the caller's change. So a burst (a 12-zone Quick
        // Action plus SIMPL's feedback for each zone) waits about two rebuilds at most instead
        // of running one per event. The caller still returns with the list up to date
        // (CloseAddToGroupMenu reads ActiveMusicRoomsList right after asking).
        private readonly object _rebuildRunLock = new object();
        private long _rebuildRequested;   // request counter (Interlocked)
        private long _rebuildCovered;     // every request <= this is in a finished pass (under _rebuildRunLock)

        private void RunRebuild()
        {
            long ticket = System.Threading.Interlocked.Increment(ref _rebuildRequested);
            lock (_rebuildRunLock)
            {
                if (_rebuildCovered >= ticket) return;
                long covers = System.Threading.Interlocked.Read(ref _rebuildRequested);
                HomePageMusicStatusTextCore();
                if (covers > _rebuildCovered) _rebuildCovered = covers;
            }
        }

        /// <summary>
        /// Actual implementation — rebuilds ActiveMusicRoomsList and pushes
        /// zone data to all panels.
        /// </summary>
        private void HomePageMusicStatusTextCore()
        {
            //CrestronConsole.PrintLine("=== HomePageMusicStatusText called ===");
            //CrestronConsole.PrintLine("HomePageMusicRooms count: {0}", _parent.HomePageMusicRooms.Count);
            
            // Build list of active rooms grouped by music source.
            // Rules: existing groups keep their previous order (so moving a single
            //        room between groups doesn't reshuffle the whole list); groups
            //        whose rooms all turn off are dropped; new source-groups are
            //        appended at the end; rooms within a group are ordered by their
            //        position in HomePageMusicRooms.
            // Built into a new list and published in one step below (see ActiveMusicRoomsList).
            var active = new List<ushort>();
            string firstActiveRoomName = "";
            string firstActiveSourceName = "";

            // Bucket active rooms by source, preserving HomePageMusicRooms order.
            var roomsBySource = new Dictionary<ushort, List<ushort>>();
            var newSourceFirstSeen = new List<ushort>();
            for (int i = 0; i < _parent.HomePageMusicRooms.Count; i++)
            {
                ushort roomNumber = _parent.HomePageMusicRooms[i];
                if (!_parent.manager.RoomZ.ContainsKey(roomNumber)) continue;

                var room = _parent.manager.RoomZ[roomNumber];
                if (room.CurrentMusicSrc == 0) continue;

                ushort srcNum = room.CurrentMusicSrc;
                if (!roomsBySource.ContainsKey(srcNum))
                {
                    roomsBySource[srcNum] = new List<ushort>();
                    newSourceFirstSeen.Add(srcNum);
                }
                roomsBySource[srcNum].Add(roomNumber);
            }

            // Determine group order by the earliest prior list position of any member room.
            // This keeps groups stable even when their source changes — the rooms carry
            // their positional identity, so a "change group source" won't move the group.
            var groupPositionScore = new Dictionary<ushort, int>();
            int nextNewPosition = _lastRoomGroupPosition.Count > 0
                ? _lastRoomGroupPosition.Values.Max() + 1
                : 0;

            foreach (var kvp in roomsBySource)
            {
                ushort srcNum = kvp.Key;
                int minPos = int.MaxValue;
                foreach (ushort roomNum in kvp.Value)
                {
                    int pos;
                    if (_lastRoomGroupPosition.TryGetValue(roomNum, out pos) && pos < minPos)
                        minPos = pos;
                }
                if (minPos == int.MaxValue)
                {
                    // All rooms in this group are new — append after existing groups
                    minPos = nextNewPosition++;
                }
                groupPositionScore[srcNum] = minPos;
            }

            var groupOrder = new List<ushort>(roomsBySource.Keys);
            groupOrder.Sort((a, b) => groupPositionScore[a].CompareTo(groupPositionScore[b]));

            for (int i = 0; i < groupOrder.Count; i++)
            {
                ushort srcNum = groupOrder[i];
                var rooms = roomsBySource[srcNum];
                for (int j = 0; j < rooms.Count; j++)
                {
                    ushort roomNumber = rooms[j];
                    active.Add(roomNumber);
                    if (active.Count == 1)
                    {
                        firstActiveRoomName = _parent.manager.RoomZ[roomNumber].Name;
                        if (_parent.manager.MusicSourceZ.ContainsKey(srcNum))
                        {
                            firstActiveSourceName = _parent.manager.MusicSourceZ[srcNum].Name;
                        }
                    }
                }
            }

            // Update per-room position tracking for next rebuild
            _lastRoomGroupPosition.Clear();
            for (int i = 0; i < active.Count; i++)
            {
                _lastRoomGroupPosition[active[i]] = i;
            }

            // Publish before the panels get the new slots, so a slot press maps to this list.
            ActiveMusicRoomsList = active;

            ushort numberActiveRooms = (ushort)active.Count;
            //CrestronConsole.PrintLine("  Active rooms: {0}", numberActiveRooms);
            for (int i = 0; i < active.Count; i++)
            {
                var room = _parent.manager.RoomZ[active[i]];
                //CrestronConsole.PrintLine("    Position[{0}] = Room {1} ({2}), AudioID={3}", 
                //    i, ActiveMusicRoomsList[i], room.Name, room.AudioID);
            }

            // Update each touchpanel
            foreach (var tp in _parent.manager.touchpanelZ)
            {
                ushort tpNumber = tp.Key;

                bool musicIsPlaying = numberActiveRooms > 0;
                string barStatusText = numberActiveRooms == 1
                    ? $"{firstActiveSourceName} is playing in {firstActiveRoomName}"
                    : numberActiveRooms > 1
                        ? $"Media playing in {numberActiveRooms} rooms"
                        : "";
                string tileStatusText = numberActiveRooms > 0
                    ? $"Playing in {numberActiveRooms} room{(numberActiveRooms == 1 ? "" : "s")}"
                    : "";

                if (tp.Value.CurrentPageNumber == (ushort)TouchpanelUI.CurrentPageType.Home) {
                    // HTML panels use scenario2 with the audio subsystem tile — no homeMusicIsPlaying bar
                    // Non-HTML (smart graphic) panels still need the bar for music status
                    tp.Value.UserInterface.BooleanInput[20].BoolValue = !tp.Value.HTML_UI && musicIsPlaying;
                }
                if (numberActiveRooms == 0)
                {
                    // Nothing is playing, so there is no group to control — close the dialog.
                    tp.Value.UserInterface.BooleanInput[21].BoolValue = false;
                    tp.Value.UserInterface.BooleanInput[2021].BoolValue = false;
                    tp.Value.SendMenuCommand(TouchpanelUI.MenuHomeMusicControl, false);
                }
                tp.Value.UserInterface.StringInput[20].StringValue = barStatusText;

                // Push status to the WholeHouseSubsystem audio tile for HTML panels
                if (tp.Value.HTML_UI)
                {
                    ushort homePageScenario = tp.Value.HomePageScenario;
                    if (homePageScenario > 0 && _parent.manager.WholeHouseSubsystemScenarioZ.ContainsKey(homePageScenario))
                    {
                        var whSubs = _parent.manager.WholeHouseSubsystemScenarioZ[homePageScenario].WholeHouseSubsystems;
                        for (int whIdx = 0; whIdx < whSubs.Count; whIdx++)
                        {
                            ushort subNum = whSubs[whIdx].SubsystemNumber;
                            if (_parent.manager.SubsystemZ.ContainsKey(subNum))
                            {
                                string subName = _parent.manager.SubsystemZ[subNum].Name.ToUpper();
                                if (subName == "AUDIO" || subName == "MUSIC")
                                {
                                    int capturedWhIdx = whIdx;
                                    tp.Value._HTMLContract.WholeHouseSubsystem[capturedWhIdx].SubsystemStatus(
                                        (sig, wh) => sig.StringValue = tileStatusText);
                                    break;
                                }
                            }
                        }
                    }
                }


                // The zone list itself (count + rows) only goes to a panel showing the music menu.
                if (PanelWantsHomeList(tp.Value)) PushHomeList(tp.Value, active);
            }
        }

        /// <summary>
        /// Whether a panel gets the music menu's zone list (HomeNumberOfMusicZones + the
        /// HomeMusicZone rows) on every rebuild and volume/mute change.
        ///
        /// HTML panels: only while the music menu is on screen (or the add-to-group /
        /// change-source pickers that sit on top of it). The list is shown nowhere else, but
        /// the panel's binding redraws it on every count change even while hidden: on
        /// 2026-12-02 a 1st Floor Airplay / House Music Off from the XPanel restarted the page
        /// on TP-1 (gym TSW-1070, sitting on its room page) 67 s later, and TP-2 did the same
        /// on 11-25. The "Playing in N rooms" tile text still goes to every panel on each
        /// rebuild. A panel that opens the menu is sent the current list first
        /// (SendHomeMusicListTo), so it never shows stale rows.
        ///
        /// Non-HTML panels keep the old always-send behaviour.
        /// </summary>
        public bool PanelWantsHomeList(TouchpanelUI tp)
        {
            if (!tp.HTML_UI) return true;
            return tp.IsMenuOpen(TouchpanelUI.MenuHomeMusicControl)
                || tp.IsMenuOpen(TouchpanelUI.MenuAddToGroup)
                || tp.IsMenuOpen(TouchpanelUI.MenuChangeGroupSource);
        }

        /// <summary>
        /// Sends the current zone list to one panel - for a panel about to show the music menu
        /// (see PanelWantsHomeList). Holds the rebuild lock so it can't interleave with a
        /// rebuild that is changing the list.
        /// </summary>
        public void SendHomeMusicListTo(ushort tpNumber)
        {
            TouchpanelUI tp;
            if (!_parent.manager.touchpanelZ.TryGetValue(tpNumber, out tp) || tp == null) return;
            try
            {
                lock (_rebuildRunLock)
                {
                    PushHomeList(tp, ActiveMusicRoomsList);
                }
            }
            catch (Exception ex)
            {
                ErrorLog.Error("HomeMusic: list push to TP-{0} failed: {1}", tpNumber, ex.Message);
            }
        }

        // The zone list part of a rebuild for one panel: the count, then one row per active room.
        private void PushHomeList(TouchpanelUI tp, List<ushort> active)
        {
            ushort numberActiveRooms = (ushort)active.Count;

            // KEY: Set the list size to the number of ACTIVE zones
            // This tells ch5-list how many items to render
            if (tp.HTML_UI)
            {
                tp._HTMLContract.HomeNumberOfMusicZones.NumberOfZones(
                    (sig, wh) => sig.UShortValue = numberActiveRooms);
            }
            else
            {
                tp.UserInterface.SmartObjects[35].UShortInput[3].UShortValue = numberActiveRooms;
            }
            // Populate positions 0 through (numberActiveRooms-1) with active room data
            for (int i = 0; i < active.Count; i++)
            {
                if (tp.HTML_UI && i >= tp._HTMLContract.HomeMusicZone.Length)
                    break;

                ushort roomNumber = active[i];
                var room = _parent.manager.RoomZ[roomNumber];
                ushort currentMusicSrc = room.CurrentMusicSrc;

                int capturedIndex = i;
                string roomName = room.Name;
                ushort volume = room.MusicVolume;
                bool muted = room.MusicMuted;

                string sourceName = _parent.manager.MusicSourceZ.ContainsKey(currentMusicSrc)
                    ? _parent.manager.MusicSourceZ[currentMusicSrc].Name
                    : "Unknown";

                string sourceIcon = _parent.manager.MusicSourceZ.ContainsKey(currentMusicSrc)
                    ? _parent.manager.MusicSourceZ[currentMusicSrc].IconHTML
                    : "";

                //CrestronConsole.PrintLine("    Slot[{0}] = {1}: src={2}, vol={3}", capturedIndex, roomName, sourceName, volume);
                if (tp.HTML_UI)
                {
                    tp._HTMLContract.HomeMusicZone[capturedIndex].ZoneName(
                        (sig, wh) => sig.StringValue = roomName);
                    tp._HTMLContract.HomeMusicZone[capturedIndex].isVisible(
                        (sig, wh) => sig.BoolValue = true);  // Always true for items in the active list
                    tp._HTMLContract.HomeMusicZone[capturedIndex].CurrentSource(
                        (sig, wh) => sig.StringValue = sourceName);
                    tp._HTMLContract.HomeMusicZone[capturedIndex].CurrentSourceIcon(
                        (sig, wh) => sig.StringValue = sourceIcon);
                    tp._HTMLContract.HomeMusicZone[capturedIndex].Volume(
                        (sig, wh) => sig.UShortValue = volume);
                    tp._HTMLContract.HomeMusicZone[capturedIndex].isMuted(
                        (sig, wh) => sig.BoolValue = muted);
                }
                else {
                    tp.UserInterface.SmartObjects[35].StringInput[(ushort)(2 * capturedIndex + 11)].StringValue = _parent.BuildHTMLString(tp.Number, roomName, "24");
                    tp.UserInterface.SmartObjects[35].StringInput[(ushort)(2 * capturedIndex + 12)].StringValue = _parent.BuildHTMLString(tp.Number, sourceName, "24");
                    tp.UserInterface.SmartObjects[35].UShortInput[(ushort)(1 * capturedIndex + 11)].UShortValue = volume;
                    tp.UserInterface.SmartObjects[35].BooleanInput[(ushort)(5 * capturedIndex + 4014)].BoolValue = muted;
                }
            }
        }

        public void UpdateTPMusicMenu(ushort TPNumber)
        {//updates the source text on the sharing menu
            ushort currentRoomNumber = _parent.manager.touchpanelZ[TPNumber].CurrentRoomNum;
            ushort currentAudioZone = _parent.manager.RoomZ[currentRoomNumber].AudioID;
            if (currentAudioZone > 0)
            {
                ushort asrcScenarioNum = _parent.manager.RoomZ[currentRoomNumber].AudioSrcScenario;
                ushort numSrcs = (ushort)_parent.manager.AudioSrcScenarioZ[asrcScenarioNum].IncludedSources.Count;
                //for tsr-310s  enable more sources button
                if (numSrcs > 6)
                {
                    //musicEISC1.BooleanInput[(ushort)(TPNumber)].BoolValue = true;
                    _parent.manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[529].BoolValue = true;//enable more music sources button
                }
                else
                {
                    //musicEISC1.BooleanInput[(ushort)(TPNumber)].BoolValue = false; }
                    _parent.manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[529].BoolValue = false; //remove more music sources button
                }

                if (_parent.manager.RoomZ[currentRoomNumber].CurrentMusicSrc > 0)
                {
                    _parent.musicEISC1.UShortInput[(ushort)(TPNumber + 100)].UShortValue = _parent.manager.RoomZ[currentRoomNumber].CurrentMusicSrc;//this doesnt route to the panel
                    _parent.manager.touchpanelZ[TPNumber].musicPageFlips(_parent.manager.MusicSourceZ[_parent.manager.RoomZ[currentRoomNumber].CurrentMusicSrc].FlipsToPageNumber, _parent.manager.RoomZ[currentRoomNumber].CurrentMusicSrc);
                    _parent.musicEISC1.UShortInput[(ushort)(TPNumber + 300)].UShortValue = _parent.manager.MusicSourceZ[_parent.manager.RoomZ[currentRoomNumber].CurrentMusicSrc].EquipID;
                    _parent.manager.touchpanelZ[TPNumber].UserInterface.StringInput[3].StringValue = _parent.manager.MusicSourceZ[_parent.manager.RoomZ[currentRoomNumber].CurrentMusicSrc].Name;
                }
                if (_parent.manager.RoomZ[currentRoomNumber].CurrentMusicSrc == 0)
                {
                    for (ushort i = 0; i < 20; i++)
                    {
                        if (_parent.manager.touchpanelZ[TPNumber].HTML_UI)
                        {
                            _parent.manager.touchpanelZ[TPNumber]._HTMLContract.musicSourceSelect[i].musicSourceSelected(
                                (sig, wh) => sig.BoolValue = false);//clear all button feedback
                        }
                        else
                        {
                            _parent.manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[6].BooleanInput[(ushort)(i + 3)].BoolValue = false;//clear all button feedback
                        }
                    }
                }
                //highlight button fb for the source
                for (ushort i = 0; i < numSrcs; i++)//loop through all music sources in this scenario. 'i+1' will be the button number in the list
                {
                    _parent.manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[(ushort)(530 + ((i + 1) % 6))].BoolValue = false;//first clear the button
                    ushort srcNum = _parent.manager.AudioSrcScenarioZ[asrcScenarioNum].IncludedSources[i];
                    //Update the current audio source of this room to the panel and highlight the appropriate button
                    if (srcNum == _parent.manager.RoomZ[currentRoomNumber].CurrentMusicSrc)
                    {
                        //handle the hand helds
                        if (_parent.manager.touchpanelZ[TPNumber].UseAnalogModes)
                        {
                            if (i == 5)
                            {
                                _parent.manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[536].BoolValue = true;
                            }//fb for button 6
                            else
                            {
                                _parent.manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[(ushort)(530 + ((i + 1) % 6))].BoolValue = true;
                            }
                        }
                        else //this is not a handheld
                        {
                            for (ushort j = 0; j < 20; j++)
                            {
                                if (_parent.manager.touchpanelZ[TPNumber].HTML_UI)
                                {
                                    _parent.manager.touchpanelZ[TPNumber]._HTMLContract.musicSourceSelect[j].musicSourceSelected(
                                        (sig, wh) => sig.BoolValue = false);//clear all button feedback
                                }
                                else
                                {
                                    _parent.manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[6].BooleanInput[(ushort)(j + 3)].BoolValue = false;//clear all button feedback
                                }
                            }
                            if (_parent.manager.touchpanelZ[TPNumber].HTML_UI)
                            {
                                _parent.manager.touchpanelZ[TPNumber]._HTMLContract.musicSourceSelect[i].musicSourceSelected(
                                    (sig, wh) => sig.BoolValue = true);//music source list button number to highlight
                            }
                            else
                            {
                                _parent.manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[6].BooleanInput[(ushort)(i + 3)].BoolValue = true;
                            }
                        }//music source list button number to highlight
                    }
                }
                if (_parent.manager.touchpanelZ[TPNumber].UseAnalogModes)
                {
                    _parent.SetASRCGroup(TPNumber, _parent.manager.touchpanelZ[TPNumber].CurrentASrcGroupNum);
                    //Drive all six lamps every time. This used to `break` out of the loop at the
                    //end of the source list, which left the lamps for the empty slots holding
                    //whatever the previous page or previous room put there — stale "in use" lamps
                    //on any page that does not fill all six. Folding the range check into the
                    //value instead is what videoSourceInUseFB does for joins 521-526.
                    for (ushort i = 0; i < MusicSourceButtonsPerGroup; i++)
                    {
                        ushort listIndex = (ushort)((_parent.manager.touchpanelZ[TPNumber].CurrentASrcGroupNum - 1) * MusicSourceButtonsPerGroup + i);
                        bool inUse = false;
                        if (listIndex < numSrcs)
                        {
                            ushort srcNum = _parent.manager.AudioSrcScenarioZ[asrcScenarioNum].IncludedSources[listIndex];
                            inUse = _parent.manager.MusicSourceZ.ContainsKey(srcNum)
                                    && _parent.manager.MusicSourceZ[srcNum].InUse;
                        }
                        _parent.manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[(ushort)(MusicSourceInUseJoinBase + i)].BoolValue = inUse;
                    }
                    //in use analog
                }
            }
        }
        public void updateMusicSourceInUse(ushort sourceNumber, ushort switcherInputNumber, ushort switcherOutputNum)
        {
            ushort currentRoomNumber = 0;
            if (sourceNumber > 0)
            {
                _parent.manager.MusicSourceZ[sourceNumber].InUse = true;
            }
            CrestronConsole.PrintLine("sourceNumber{0} switcherInputNumber{1} output{2}", sourceNumber, switcherInputNumber, switcherOutputNum);
            //update room status to indicate the current source playing
            foreach (var room in _parent.manager.RoomZ)
            {
                if (room.Value.AudioID == switcherOutputNum)//audio ID is the equipID as well as the zone output number
                {
                    currentRoomNumber = room.Value.Number;
                    room.Value.CurrentMusicSrc = sourceNumber;//update the room with the current audio source number
                    //update the music status text
                    if (switcherInputNumber > 0 && sourceNumber > 0)
                    {
                        //check if this source is defined in the config file. it could have switched to an input that isn't defined and will cause an out of bounds error
                        if (_parent.manager.MusicSourceZ.Count >= sourceNumber) //source number is not the same as switcher input number. it is the position in the list of sources
                        {
                            room.Value.MusicStatusText = _parent.manager.MusicSourceZ[sourceNumber].Name + " is playing. ";
                        }
                    }
                    else
                    {
                        room.Value.MusicStatusText = "";
                    }
                }
            }
            RecalculateMusicSourceInUse();
            RefreshMusicSourceInUseFeedback();
        }

        /// <summary>
        /// Clear the InUse flag on any music source no longer selected by ANY room, and shut off
        /// the streaming provider for it. InUse is global state — one room selecting a source
        /// lights the lamp on every other panel — so it has to be recalculated from all rooms.
        ///
        /// Extracted from updateMusicSourceInUse so the OFF paths can reach it. They could not
        /// before, and that is why a source stayed lit after the last room using it turned off:
        ///   - SwitcherSelectMusicSource's off branch has its updateMusicSourceInUse call
        ///     commented out
        ///   - NAXZoneMulticastChanged returns early on "0.0.0.0" (the zone-off multicast)
        ///   - NAXOutputSrcChanged never called it at all
        ///   - AudioFloorOff zeroes every room's CurrentMusicSrc but never recalculated
        /// Nothing recalculated on the way down, so InUse only cleared as a side effect of some
        /// OTHER zone later turning ON. (SWAMP systems were unaffected: SwampOutputSrcChanged
        /// calls updateMusicSourceInUse unconditionally, including with sourceNumber 0.)
        ///
        /// Reads CurrentMusicSrc, which the callers have already updated — UpdateMusicSrcStatus
        /// sets it, so by the time a zone-off handler gets here the room is already at 0.
        /// </summary>
        public void RecalculateMusicSourceInUse()
        {
            for (ushort i = 1; i <= _parent.manager.MusicSourceZ.Count; i++)
            {
                ushort k = 0;
                //find out if music source i is in use
                foreach (var room in _parent.manager.RoomZ)
                {
                    if (room.Value.CurrentMusicSrc == i) { k++; }
                }
                if (k == 0)//this means its not in use
                {
                    _parent.manager.MusicSourceZ[i].InUse = false;
                    if (_parent.manager.MusicSourceZ[i].SwitcherInputNumber > 8)//this is a streaming player
                    {
                        _parent.musicEISC1.UShortInput[(ushort)(600 + _parent.manager.MusicSourceZ[i].SwitcherInputNumber - 8)].UShortValue = 0;//streaming provider off
                    }
                }
            }
        }

        /// <summary>Push the recalculated in-use lamps to every panel (joins 551-556 on
        /// analog-mode panels). Counterpart of RefreshVideoSourceInUseFeedback.</summary>
        public void RefreshMusicSourceInUseFeedback()
        {
            foreach (var tp in _parent.manager.touchpanelZ)
            {
                UpdateTPMusicMenu(tp.Key);
            }
        }
        // suppressPageFlip: update the now-playing source text/feedback on every
        // panel WITHOUT flipping any panel to its media-player page. Used by the
        // home-page quick-action recall, which is whole-house and must not yank a
        // panel off the home screen. Defaults false so all existing callers keep
        // their current flip-to-source behavior.
        public void UpdateAllPanelsTextWhenAudioChanges(bool suppressPageFlip = false)
        {
            foreach (var tp in _parent.manager.touchpanelZ)
            {
                ushort TPNumber = tp.Value.Number;
                ushort currentRoomNumber = tp.Value.CurrentRoomNum;
                ushort currentMusicSource = _parent.manager.RoomZ[currentRoomNumber].CurrentMusicSrc;
                //only update if the panel is currently on the rooms page

                //find which panels are connected to the current room and update the current source text

                CrestronConsole.PrintLine("TP-{0} Room#{1}", TPNumber, _parent.manager.RoomZ[currentRoomNumber].AudioID);
                if (_parent.manager.RoomZ[currentRoomNumber].CurrentMusicSrc == 0)
                {
                    UpdatePanelToMusicZoneOff(TPNumber);
                }
                else
                {
                    //musicEISC2.StringInput[TPNumber].StringValue = manager.MusicSourceZ[currentMusicSource].Name;//current source to TP
                    _parent.manager.touchpanelZ[TPNumber].UserInterface.StringInput[3].StringValue = _parent.manager.MusicSourceZ[currentMusicSource].Name;//current source to TP
                    CrestronConsole.PrintLine("TP-{0} current music src == {1}", TPNumber, _parent.manager.MusicSourceZ[currentMusicSource].Name);
                    _parent.musicEISC1.UShortInput[(ushort)(TPNumber + 100)].UShortValue = _parent.manager.MusicSourceZ[currentMusicSource].Number;//current asrc number to panel media server and sharing objects
                    if (!suppressPageFlip)
                    {
                        _parent.manager.touchpanelZ[TPNumber].musicPageFlips(_parent.manager.MusicSourceZ[currentMusicSource].FlipsToPageNumber, currentMusicSource);
                    }
                    //musicEISC1.UShortInput[(ushort)(TPNumber + 200)].UShortValue = manager.MusicSourceZ[currentMusicSource].FlipsToPageNumber;//current asrc page number to panel
                }
            }
        }

        public void UpdatePanelToMusicZoneOff(ushort TPNumber)
        {
            _parent.manager.touchpanelZ[TPNumber].UserInterface.StringInput[3].StringValue = "Off";//current source to TP
            _parent.musicEISC1.UShortInput[(ushort)(TPNumber + 100)].UShortValue = 0;//current asrc number to panel media server and sharing objects
            _parent.manager.touchpanelZ[TPNumber].musicPageFlips(0);//from UpdatePanelToMusicZoneOff clear the music page
            _parent.manager.touchpanelZ[TPNumber].musicButtonFB(0);//clear the button feedback
        }
        public void RequestMusicSources()
        {
            try
            {
                //first clear out any garbage that may be in there
                for (ushort i = 1; i < 50; i++)
                {
                    _parent.musicEISC1.StringInput[(ushort)(ControlSystem.NaxSourceNameJoinBase + i)].StringValue = i.ToString();
                }
                for (ushort i = 1; i <= _parent.manager.MusicSourceZ.Count; i++)
                {
                    ushort eiscposition = 0;
                    if (_parent.manager.MusicSourceZ[i].NaxBoxNumber > 0)
                    {
                        eiscposition = (ushort)((_parent.manager.MusicSourceZ[i].NaxBoxNumber - 1) * 16 + _parent.manager.MusicSourceZ[i].SwitcherInputNumber);
                    }
                    else
                    {
                        eiscposition = _parent.manager.MusicSourceZ[i].SwitcherInputNumber;
                    }
                    if (eiscposition > 0)
                    {
                        _parent.musicEISC1.StringInput[(ushort)(ControlSystem.NaxSourceNameJoinBase + eiscposition)].StringValue = _parent.manager.MusicSourceZ[i].Name;
                    }

                }
            }
            catch (Exception e)
            {
                ErrorLog.Error("request musicSourceZ err {0}", e.Message);
            }
            try
            {
                for (ushort i = 1; i <= _parent.manager.RoomZ.Count; i++)
                {
                    ushort outputNum = _parent.manager.RoomZ[i].AudioID; //audio ID is the swamp output number
                    if (outputNum == 0) continue; // no zone - base+0 would land on media message TP-100
                    _parent.musicEISC1.StringInput[(ushort)(outputNum + ControlSystem.ZoneNameJoinBase)].StringValue = _parent.manager.RoomZ[i].Name;
                }
            }
            catch (Exception e)
            {
                ErrorLog.Error("roomZ err {0}", e.Message);
            }
        }
    }
}
