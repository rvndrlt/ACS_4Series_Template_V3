using System;
using System.Linq;
using Crestron.SimplSharp;

namespace ACS_4Series_Template_V3
{
    public partial class ControlSystem
    {
        #region Video/DM Methods

        public void SetVSRCGroup(ushort TPNumber, ushort group)
        {
            ushort currentRoomNumber = manager.touchpanelZ[TPNumber].CurrentRoomNum;
            ushort numVSrcs = (ushort)manager.VideoSrcScenarioZ[manager.RoomZ[currentRoomNumber].VideoSrcScenario].IncludedSources.Count;
            ushort numVidGroups = (ushort)(numVSrcs / 6);
            ushort modVid = (ushort)(numVSrcs % 6);

            if (modVid > 0) { numVidGroups++; }
            else if (numVidGroups == 0) { numVidGroups++; }
            if (group <= numVidGroups) { manager.touchpanelZ[TPNumber].CurrentVSrcGroupNum = group; }
            else { manager.touchpanelZ[TPNumber].CurrentVSrcGroupNum = 1; }
            if (manager.touchpanelZ[TPNumber].UseAnalogModes)
            {
                if (numVSrcs < 6)
                {
                    for (ushort i = 0; i < 6; i++)
                    {
                        manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[(ushort)(511 + i)].BoolValue = false;
                        if (i < modVid)
                        {
                            manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[(ushort)(511 + i)].BoolValue = true;
                        }
                    }
                }
                else if (manager.touchpanelZ[TPNumber].CurrentVSrcGroupNum == numVidGroups && modVid > 0)
                {
                    for (ushort i = 0; i < 6; i++)
                    {
                        manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[(ushort)(511 + i)].BoolValue = false;
                        if (i < modVid)
                        {
                            manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[(ushort)(511 + i)].BoolValue = true;
                        }
                    }
                }
                else
                {
                    for (ushort i = 0; i < 6; i++)
                    {
                        manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[(ushort)(511 + i)].BoolValue = true;
                    }
                }
            }
            for (ushort i = 0; i < 6; i++)
            {
                manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[(ushort)(501 + i)].BoolValue = false;
            }
            // In-use lamps (521-526) for the new page. videoSourceInUseFB is their only writer.
            manager.touchpanelZ[TPNumber].videoSourceInUseFB();
            for (ushort i = 0; i < 6; i++)
            {
                if ((ushort)((manager.touchpanelZ[TPNumber].CurrentVSrcGroupNum - 1) * 6 + i) >= numVSrcs) { break; }
                ushort srcNum = manager.VideoSrcScenarioZ[manager.RoomZ[currentRoomNumber].VideoSrcScenario].IncludedSources[(ushort)((manager.touchpanelZ[TPNumber].CurrentVSrcGroupNum - 1) * 6 + i)];

                if (srcNum == manager.RoomZ[currentRoomNumber].CurrentVideoSrc)
                {
                    if (i == 5)
                    {
                        manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[(ushort)(506)].BoolValue = true;
                    }
                    else
                    {
                        manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[(ushort)(500 + ((i + 1) % 6))].BoolValue = true;
                    }
                }
                manager.touchpanelZ[TPNumber].UserInterface.StringInput[(ushort)(201 + i)].StringValue = manager.VideoSourceZ[srcNum].DisplayName;
                manager.touchpanelZ[TPNumber].UserInterface.UShortInput[(ushort)(201 + i)].UShortValue = manager.VideoSourceZ[srcNum].AnalogModeNumber;
            }
        }

        public void SendReceiverInputTurnOffVideo(ushort videoSwitcherOutputNum, ushort asrcScenario, ushort musicSourceNumber)
        {
            // Not implemented - placeholder for future functionality
        }

        public bool is8ZoneBox(ushort roomNumber)
        {
            if (!manager.RoomZ.ContainsKey(roomNumber)) return false;
            ushort box = manager.RoomZ[roomNumber].NAXBoxNumber;
            if (box == 0) return false;
            if (!manager.NAXBoxZ.ContainsKey(box))
            {
                // The room names a NAX box that the config's "NAXBoxInfo" list doesn't define.
                // This used to throw KeyNotFoundException out of SwitcherSelectMusicSource BEFORE
                // the switcher input was written, so every cross-box (AES67 stream) music
                // selection failed — and a quick-action recall died after its first zone.
                // Fall back to 8-zone: the zone→box math everywhere else ((output-1)/8+1)
                // already assumes 8 outputs per box. Fix the config so this never runs.
                CrestronConsole.PrintLine("WARNING is8ZoneBox: room {0} uses NAX box {1}, which is not in the config's NAXBoxInfo - assuming 8ZSA (stream input 17). Add it to NAXBoxInfo.", roomNumber, box);
                ErrorLog.Warn("is8ZoneBox: room {0} uses NAX box {1}, not defined in NAXBoxInfo - assuming 8ZSA", roomNumber, box);
                return true;
            }
            return manager.NAXBoxZ[box].Type.ToUpper().Contains("8");
        }

        // Same test as is8ZoneBox but keyed on a NAX box number directly, so a room's video-only
        // audio zone (which may live on a different box than its music zone) resolves correctly.
        public bool is8ZoneBoxByBox(ushort naxBoxNumber)
        {
            if (naxBoxNumber > 0 && manager.NAXBoxZ.ContainsKey(naxBoxNumber))
            {
                return manager.NAXBoxZ[naxBoxNumber].Type.ToUpper().Contains("8");
            }
            return false;
        }

        // These three are called with a display's AssignedToRoomNum, and AVR displays are
        // deliberately assigned to placeholder room numbers that do NOT exist in RoomZ (88 =
        // "Family Room AVR", 89 = "Master Bedroom AVR" in the current config). Indexing RoomZ
        // directly therefore threw KeyNotFoundException and aborted UpdateRoomAVConfig partway
        // through its display loop — which took the whole of InitializeSystem down with it on every
        // single boot ("Error in InitializeSystem: The given key '88' was not present"). Everything
        // after that call never ran: the remaining displays' EISC config, UpdateRoomOptions, the
        // quick-action preset names, PushMusicSourceCatalog, and InitCompleteTimer — so
        // ControlSystem.initComplete stayed false and the panel-reconnect re-init path was dead.
        // StartupRooms already guards this exact case; these did not. Returning the zero/false
        // default for an unknown room is correct: a placeholder room has no audio zone.

        // ─── Video volume channel (videoEISC1, IPID 0x8E) ──────────────────────────────────
        //
        // Volume on a TSR-310 is an ALWAYS-AVAILABLE control, so it cannot ride a MODE-SCOPED
        // channel. It used to go out on subsystemControlEISC joins (TP-1)*200+154/155/156, which
        // SIMPL routes via the subsystem EquipID analog — one slot per panel. Selecting Climate
        // rebinds that slot, so the volume stopped reaching video for as long as you were on
        // another subsystem. Same story for the level coming back: it shared the multiplexed
        // analog that also carries light-button and shade-column counts.
        //
        // These joins are dedicated, so nothing a user selects can unbind them. Each carries BOTH
        // directions on the same join number (EISC input and output are separate signals), so
        // mute out and mute state back share one join.
        //
        // DISPLAY-indexed, one set per device (2026-11-05; they were panel-indexed and SIMPL
        // decided TV vs receiver vs distributed audio from the 0x90 config flags). The template
        // now makes that decision in ResolveVideoVolumeTarget and only sends to the device that
        // is making the sound, so SIMPL just wires each join to a driver:
        //
        //   digital  200+display  ->  TV volume up             (template -> SIMPL)
        //   digital  300+display  ->  TV volume down           (template -> SIMPL)
        //   digital  400+display  <-> TV mute out / mute state
        //   digital 1200+display  ->  AVR volume up            (template -> SIMPL)
        //   digital 1300+display  ->  AVR volume down          (template -> SIMPL)
        //   digital 1400+display  <-> AVR mute out / mute state
        //   analog   100+display  <-  volume level, from the TV or the AVR - a display never has
        //                             both, so SIMPL feeds whichever one this display uses
        //
        // Distributed audio has no joins here: it goes straight to the zone on musicEISC1 (0x8B).
        public const ushort TvVolumeUpJoinBase = 200;
        public const ushort TvVolumeDownJoinBase = 300;
        public const ushort TvMuteJoinBase = 400;
        public const ushort AvrVolumeUpJoinBase = 1200;
        public const ushort AvrVolumeDownJoinBase = 1300;
        public const ushort AvrMuteJoinBase = 1400;
        public const ushort VideoVolumeLevelJoinBase = 100;

        public enum eVideoVolumeTarget { None, Tv, Avr, DistAudio }

        /// <summary>
        /// Which device makes the sound for a display, and so where its volume commands go.
        /// The ONE place that decides it; the routing (RouteVolume) and both feedback paths
        /// (VideoSigChange, SyncPanelToVideoVolume/Mute) all ask this.
        ///
        ///   VideoVolThroughDistAudio -> DistAudio, zone = GetVideoAudioID(roomNumber)
        ///   HasReceiver              -> Avr
        ///   anything else            -> Tv (no config scenario = TV speakers)
        ///
        /// Distributed audio is checked first, same order as RouteVideoVolumeCommand's IR gate.
        /// roomNumber is the panel's room, not the display's AssignedToRoomNum: receiver displays
        /// are assigned to placeholder rooms (88/89) that have no audio zone.
        /// </summary>
        public eVideoVolumeTarget ResolveVideoVolumeTarget(ushort displayNumber, ushort roomNumber, out ushort zone)
        {
            zone = 0;
            if (displayNumber == 0 || !manager.VideoDisplayZ.ContainsKey(displayNumber)) return eVideoVolumeTarget.None;

            ushort scenarioNum = manager.VideoDisplayZ[displayNumber].VidConfigurationScenario;
            if (scenarioNum == 0 || !manager.VideoConfigScenarioZ.ContainsKey(scenarioNum)) return eVideoVolumeTarget.Tv;
            var scenario = manager.VideoConfigScenarioZ[scenarioNum];

            if (scenario.VideoVolThroughDistAudio)
            {
                zone = GetVideoAudioID(roomNumber);
                return zone > 0 ? eVideoVolumeTarget.DistAudio : eVideoVolumeTarget.None;
            }
            if (scenario.HasReceiver) return eVideoVolumeTarget.Avr;
            return eVideoVolumeTarget.Tv;
        }

        /// <summary>
        /// The display whose receiver plays this room's MUSIC, or 0 when the music plays on its
        /// zone as normal. In a music-through-receiver room the zone output feeds an AVR input, so
        /// turning the zone up does nothing audible - the AVR is the volume control.
        /// (SIMPL's ROOM_CONTROL used to make this detour itself, via the SWAMP crosspoint.)
        /// </summary>
        public ushort MusicReceiverDisplay(ushort roomNumber)
        {
            if (!manager.RoomZ.ContainsKey(roomNumber)) return 0;
            ushort displayNumber = manager.RoomZ[roomNumber].CurrentDisplayNumber;
            if (displayNumber == 0 || !manager.VideoDisplayZ.ContainsKey(displayNumber)) return 0;

            ushort scenarioNum = manager.VideoDisplayZ[displayNumber].VidConfigurationScenario;
            if (scenarioNum == 0 || !manager.VideoConfigScenarioZ.ContainsKey(scenarioNum)) return 0;
            var scenario = manager.VideoConfigScenarioZ[scenarioNum];
            return (scenario.HasReceiver && scenario.MusicThroughReceiver > 0) ? displayNumber : (ushort)0;
        }

        // ─── Per-display source and per-panel subsystem (videoEISC1, IPID 0x8E) ────────────
        //
        // Moved here from videoEISC2 (0x8F) and imageEISC (0x91), both deleted 2026-11-03.
        //
        //   analog  400+display  ->  source number the display is viewing (template -> SIMPL)
        //   analog  400+display  <-  select a video source on a display  (SIMPL -> template)
        //   serial  0+display    ->  display name
        //   serial  200+out      ->  NVX stream address for video switcher output
        //   digital 1000+TP      ->  current subsystem is video
        //   digital 1100+TP      ->  current subsystem is audio
        //                            (still sent, but SIMPL must NOT gate volume on these any
        //                            more: the template only sends volume to the device that
        //                            should get it, so re-deciding in SIMPL can only disagree)
        public const ushort DisplaySourceJoinBase = 400;
        public const ushort DisplayNameJoinBase = 0;
        public const ushort NvxStreamAddressJoinBase = 200;
        public const ushort CurrentSubsystemIsVideoJoinBase = 1000;
        public const ushort CurrentSubsystemIsAudioJoinBase = 1100;

        // ─── Volume, media player and zone strings (musicEISC1, IPID 0x8B) ─────────────────
        //
        // Moved here from VOLUMEEISC (0x9C) and musicEISC3 (0x8D), both deleted 2026-11-03.
        //
        //   analog  0+audioID     <-> zone volume / volume feedback
        //   digital 300+TP        <-  media player refresh
        //   digital 400+TP        <-  media player offline
        //   digital 500+TP        <-  media player use message
        //   serial  0+TP          <-> media player CRPC / CRPC feedback
        //   serial  100+TP        <-> media player message / message feedback
        //   serial  1000+TP       <-  media player name
        //   serial  200+audioID   ->  zone name
        //   serial  300+audioID   <-> zone multicast address / feedback
        //   serial  400+audioID   ->  zone current source name
        //   serial  500+n         ->  NAX source name, n = (NAX box - 1) * 16 + NAX input
        //
        // Digital 300+audioID also goes OUT (template -> SIMPL) from UserInterfaceControl; inputs
        // and outputs are separate signals, so it does not collide with media refresh 300+TP.
        public const ushort MediaRefreshJoinBase = 300;
        public const ushort MediaOfflineJoinBase = 400;
        public const ushort MediaUseMessageJoinBase = 500;
        public const ushort MediaCrpcJoinBase = 0;
        public const ushort MediaMessageJoinBase = 100;
        public const ushort MediaPlayerNameJoinBase = 1000;
        public const ushort ZoneNameJoinBase = 200;
        public const ushort ZoneMulticastJoinBase = 300;
        public const ushort ZoneSourceNameJoinBase = 400;
        public const ushort NaxSourceNameJoinBase = 500;

        // ─── Display power pulses (videoEISC1, IPID 0x8E) ──────────────────────────────────
        //
        //   digital 600+out  ->  display power OFF pulse   (template -> SIMPL)
        //   digital 700+out  ->  display power ON pulse    (template -> SIMPL)
        //
        // "out" is the display's VideoOutputNum, the same index as analog 600+out (display input).
        // The analog still goes out unchanged (0 = off) so existing SIMPL programs keep working.
        // These exist because the analog can't do two things: re-sending 0 is not a change, so
        // an analog buffer won't re-fire off; and 0 is also the startup/reconnect value, so it
        // reads as "off" when the program loads. A rising edge has neither problem — every press
        // is a new edge, and digitals start (and resync) low, so a restart sends nothing.
        public const ushort DisplayPowerOffJoinBase = 600;
        public const ushort DisplayPowerOnJoinBase = 700;
        private const ushort DisplayPowerPulseMs = 120;

        // ─── Receiver power pulses (videoEISC1, IPID 0x8E) ─────────────────────────────────
        //
        //   digital 800+out  ->  receiver power OFF pulse  (template -> SIMPL)
        //   digital 900+out  ->  receiver power ON pulse   (template -> SIMPL)
        //
        // Same reasoning as the display pulses: the receiver was switched on/off by the room
        // module from analog 700+out (receiver input, 0 = off), and 0 is what a restarted program
        // reconnects with. Sent wherever the receiver input is set (SetReceiverInput), so the two
        // can never disagree; the analog still goes out for the input selection itself.
        public const ushort ReceiverPowerOffJoinBase = 800;
        public const ushort ReceiverPowerOnJoinBase = 900;

        /// <summary>Set the receiver input (analog 700+out) and pulse receiver power to match:
        /// on for a non-zero input, off for 0. Fires on every call, like the display pulses.</summary>
        public void SetReceiverInput(ushort videoSwitcherOutputNum, ushort input)
        {
            if (videoSwitcherOutputNum == 0) return;
            videoEISC1.UShortInput[(ushort)(videoSwitcherOutputNum + 700)].UShortValue = input;
            PulseVideoJoin((ushort)((input > 0 ? ReceiverPowerOnJoinBase : ReceiverPowerOffJoinBase) + videoSwitcherOutputNum));
        }

        // Keyed by join; one release timer per join so a quick re-press can't leave it stuck high.
        private readonly System.Collections.Generic.Dictionary<ushort, CTimer> _displayPowerPulseTimers =
            new System.Collections.Generic.Dictionary<ushort, CTimer>();

        public void PulseDisplayPower(ushort videoSwitcherOutputNum, bool on)
        {
            if (videoSwitcherOutputNum == 0) return;
            PulseVideoJoin((ushort)((on ? DisplayPowerOnJoinBase : DisplayPowerOffJoinBase) + videoSwitcherOutputNum));
        }

        private void PulseVideoJoin(ushort join)
        {
            var sig = videoEISC1.BooleanInput[join];

            CTimer existing;
            if (_displayPowerPulseTimers.TryGetValue(join, out existing))
            {
                existing.Stop();
                existing.Dispose();
                _displayPowerPulseTimers.Remove(join);
            }
            // Still high from a press inside the pulse window: drop it first so this press is a new edge.
            if (sig.BoolValue) sig.BoolValue = false;
            sig.BoolValue = true;

            _displayPowerPulseTimers[join] = new CTimer(o =>
            {
                sig.BoolValue = false;
                _displayPowerPulseTimers.Remove(join);
            }, DisplayPowerPulseMs);
        }

        // ─── TV power audit trail (usage log) ──────────────────────────────────────────────
        //
        // WHY (2026-10-19): the Primary Sitting TV (display 10, DM-NVX-D30 0x3C, IR) was reported
        // turning on with nobody touching it. The usage log already had TV ON / OFF, but those are
        // the program's idea of the source, not what was sent, and not who asked. These lines add
        // both: every IR power / input command actually transmitted, every video source request
        // with the panel (or SIMPL join, or timer) that made it, and every panel room change and
        // connect/disconnect. Read with `usagelog` or pull User/usage/usage-yyyyMMdd.log.

        /// <summary>Write a line to the usage log (and the console). Never throws.</summary>
        public void UsageNote(string line)
        {
            try
            {
                CrestronConsole.PrintLine("[USAGE] {0}", line);
                if (avState != null) avState.Note(line);
            }
            catch (Exception ex)
            {
                ErrorLog.Error("[USAGE] note failed: {0}", ex.Message);
            }
        }

        /// <summary>"TP-31 Tsr310 'Primary Sitting'" — enough to tell panels apart in the log.</summary>
        public string PanelLabel(ushort tpNumber)
        {
            if (manager == null || !manager.touchpanelZ.ContainsKey(tpNumber)) return "TP-" + tpNumber;
            var tp = manager.touchpanelZ[tpNumber];
            return string.Format("TP-{0} {1} '{2}' (IPID {3:X2})", tpNumber, tp.Type, tp.Name, tp.Ipid);
        }

        public string RoomLabel(ushort roomNumber)
        {
            if (manager == null || !manager.RoomZ.ContainsKey(roomNumber)) return "room " + roomNumber;
            return string.Format("{0} (room {1})", manager.RoomZ[roomNumber].Name, roomNumber);
        }

        public string DisplayLabel(ushort displayNumber)
        {
            if (manager == null || !manager.VideoDisplayZ.ContainsKey(displayNumber)) return "display " + displayNumber;
            return string.Format("{0} (display {1})", manager.VideoDisplayZ[displayNumber].DisplayName, displayNumber);
        }

        // ─── Music request audit trail (usage log) ─────────────────────────────────────────
        //
        // WHY (2026-10-25): an issue was reported around midnight, and the usage log showed 12 rooms
        // coming on Pandora at 00:06 with nothing to say who did it. MUSIC ON / OFF / SRC (from the
        // CurrentMusicSrc setter) say WHAT changed; these lines say WHO asked:
        //   MUSIC REQ  - this program was asked to change a zone (panel, quick action, SIMPL join,
        //                scheduler), with the caller's file:line so every entry point is told apart
        //                without hand-labelling each one.
        //   MUSIC FB   - the NAX/SWAMP reported a zone source that differs from what this program
        //                last set. A request from here updates CurrentMusicSrc first, so its own
        //                feedback matches and logs nothing: a MUSIC FB means the change came from
        //                OUTSIDE this program (SIMPL, a keypad, the amp itself).
        // A MUSIC ON with neither a REQ nor an FB beside it would be a new path to find.

        private readonly object _musicReqLock = new object();
        private string _lastMusicReqKey;
        private DateTime _lastMusicReqAt;

        /// <summary>"Bar (room 2, out 5)" for a distributed-audio output.</summary>
        public string AudioZoneLabel(ushort switcherOutputNum)
        {
            if (manager != null)
            {
                foreach (var rm in manager.RoomZ)
                {
                    if (rm.Value.AudioID == switcherOutputNum)
                        return string.Format("{0} (room {1}, out {2})", rm.Value.Name, rm.Key, switcherOutputNum);
                }
            }
            return "out " + switcherOutputNum;
        }

        public string MusicSourceLabel(ushort src)
        {
            if (src == 0) return "OFF";
            if (manager == null || !manager.MusicSourceZ.ContainsKey(src)) return "src " + src;
            return string.Format("{0} (src {1})", manager.MusicSourceZ[src].Name, src);
        }

        /// <summary>Write a MUSIC REQ line. Never throws.</summary>
        public void MusicRequestNote(ushort switcherOutputNum, ushort src, string via, string caller, string callerFile, int callerLine)
        {
            try
            {
                // One panel press runs PanelSelectMusicSource and SwitcherSelectMusicSource
                // back-to-back for the same zone - log that pair once.
                string key = switcherOutputNum + ":" + src;
                DateTime now = DateTime.Now;
                lock (_musicReqLock)
                {
                    if (key == _lastMusicReqKey && (now - _lastMusicReqAt).TotalMilliseconds < 1500) return;
                    _lastMusicReqKey = key;
                    _lastMusicReqAt = now;
                }
                // CallerFilePath is the BUILD machine's Windows path; Path.GetFileName on the
                // processor only splits on '/', so trim on either separator by hand.
                string file = callerFile ?? "";
                int cut = file.LastIndexOfAny(new[] { '\\', '/' });
                if (cut >= 0) file = file.Substring(cut + 1);
                UsageNote(string.Format("MUSIC REQ  {0} -> {1} | via {2} [{3}:{4} {5}]",
                    AudioZoneLabel(switcherOutputNum), MusicSourceLabel(src),
                    string.IsNullOrEmpty(via) ? "?" : via, file, callerLine, caller));
            }
            catch (Exception ex)
            {
                ErrorLog.Error("[USAGE] music request note failed: {0}", ex.Message);
            }
        }

        /// <summary>Write a MUSIC FB line when amp feedback disagrees with this program's state. Never throws.</summary>
        public void MusicFeedbackNote(ushort switcherOutputNum, ushort programSrc, ushort reportedSrc, string device)
        {
            if (programSrc == reportedSrc) return;
            try
            {
                UsageNote(string.Format("MUSIC FB   {0} -> {1} | {2} reported it; program had {3} - not requested by this program",
                    AudioZoneLabel(switcherOutputNum), MusicSourceLabel(reportedSrc), device, MusicSourceLabel(programSrc)));
            }
            catch (Exception ex)
            {
                ErrorLog.Error("[USAGE] music feedback note failed: {0}", ex.Message);
            }
        }

        // True when a room has a dedicated TV audio zone separate from its music zone. When true,
        // video and music play on independent NAX outputs and neither turns the other off.
        public bool HasIndependentVideoAudio(ushort roomNumber)
        {
            if (!manager.RoomZ.ContainsKey(roomNumber)) return false;
            return manager.RoomZ[roomNumber].VideoAudioID > 0;
        }

        // True when a room's video audio and its music can play at the same time, so turning one
        // off must leave the other alone. False when they share one path — the TV rides the music
        // zone (VideoVolThroughDistAudio) or the music rides the receiver — where selecting either
        // already displaces the other. No config scenario = TV speakers, which is its own path.
        // True when a room's projector has a video source selected — on, or warming, since warming
        // only starts from a source select. Music is refused there (TouchpanelUI.RefuseMusicForProjector):
        // on an AVR room the music select would switch the receiver and power the projector down
        // mid-show. Room Off clears the source, so music is allowed again once it starts cooling.
        // Rooms without a projector (a TV on an AVR, say) are never blocked.
        public bool IsProjectorInUse(ushort roomNumber)
        {
            if (alchemyRelay == null || roomNumber == 0) return false;
            foreach (var display in manager.VideoDisplayZ.Values)
            {
                if (display != null && display.AssignedToRoomNum == roomNumber
                    && display.CurrentVideoSrc > 0 && alchemyRelay.IsProjector(display.Number))
                {
                    return true;
                }
            }
            return false;
        }

        public bool HasSeparateVideoAndMusicPaths(ushort roomNumber, ushort vidConfigScenario)
        {
            if (HasIndependentVideoAudio(roomNumber)) return true;
            if (vidConfigScenario == 0 || !manager.VideoConfigScenarioZ.ContainsKey(vidConfigScenario)) return true;
            var config = manager.VideoConfigScenarioZ[vidConfigScenario];
            if (config.VideoVolThroughDistAudio) return false;
            if (config.HasReceiver && config.MusicThroughReceiver > 0) return false;
            return true;
        }

        // NAX output the room's video audio routes to: the dedicated video zone when configured,
        // otherwise the room's single (shared) audio zone. Byte-identical to today when VideoAudioID == 0.
        public ushort GetVideoAudioID(ushort roomNumber)
        {
            if (!manager.RoomZ.ContainsKey(roomNumber)) return 0;
            ushort videoAudioID = manager.RoomZ[roomNumber].VideoAudioID;
            return videoAudioID > 0 ? videoAudioID : manager.RoomZ[roomNumber].AudioID;
        }

        // NAX box that owns the room's video audio zone (falls back to the room's music box).
        public ushort GetVideoNAXBox(ushort roomNumber)
        {
            if (!manager.RoomZ.ContainsKey(roomNumber)) return 0;
            ushort videoBox = manager.RoomZ[roomNumber].VideoNAXBoxNumber;
            return videoBox > 0 ? videoBox : manager.RoomZ[roomNumber].NAXBoxNumber;
        }

        public void DmOutputChanged(ushort dmOutNumber, ushort switcherInputNumber)
        {
            dmOutNumber = (ushort)(dmOutNumber - 500);
            ushort sourceNumber = 0;
            if (switcherInputNumber > 0)
            {
                videoEISC1.BooleanInput[(ushort)(switcherInputNumber + 100)].BoolValue = true;
                // FirstOrDefault returns default(KeyValuePair) — Key 0 — when no source is fed
                // from this switcher input, and VideoSourceZ[0] then throws, aborting the whole
                // handler before the recalculation below. The in-use lamps would stay frozen at
                // whatever they last were, which is exactly how a source gets stuck lit.
                ushort key = manager.VideoSourceZ.FirstOrDefault(p => p.Value.VidSwitcherInputNumber == switcherInputNumber).Key;
                if (manager.VideoSourceZ.ContainsKey(key))
                {
                    manager.VideoSourceZ[key].InUse = true;
                    sourceNumber = key;
                }
            }

            // Only update room/panel UI if the source actually changed (avoid redundant updates
            // since SelectDisplayVideoSource already sent panel feedback before the DM switch)
            bool sourceChanged = false;
            foreach (var kv in manager.VideoDisplayZ)
            {
                if (kv.Value.VideoOutputNum == dmOutNumber)
                {
                    // Same placeholder-room hazard as GetVideoAudioID above — AVR displays point at
                    // room numbers that aren't in RoomZ, and this runs on every DM route change.
                    if (!manager.RoomZ.ContainsKey(kv.Value.AssignedToRoomNum)) continue;
                    var room = manager.RoomZ[kv.Value.AssignedToRoomNum];
                    if (room.CurrentVideoSrc != sourceNumber)
                    {
                        sourceChanged = true;
                        break;
                    }
                }
            }

            if (sourceChanged)
            {
                videoSystemControl.UpdateRoomVideoStatusText(dmOutNumber, sourceNumber);
            }

            // Always recalculate InUse status. This used to be a second, subtly different copy
            // of RecalculateVideoSourceInUse: it had no local-source rule, and it only ever
            // CLEARED the flag (k == 0) — so once a source was marked in use it could never be
            // corrected here, only extinguished. It also walked VideoSourceZ/RoomZ as 1..Count,
            // which throws the moment either dictionary is not numbered contiguously from 1.
            videoSystemControl.RecalculateVideoSourceInUse();

            // Only update panel menus if source actually changed
            if (sourceChanged)
            {
                foreach (var tp in manager.touchpanelZ)
                {
                    ushort j = tp.Key;
                    ushort currentRoomNumber = manager.touchpanelZ[j].CurrentRoomNum;
                    ushort panelVideoOutputNumber = manager.RoomZ[currentRoomNumber].VideoOutputNum;
                    if (panelVideoOutputNumber == dmOutNumber)
                    {
                        videoSystemControl.UpdateTPVideoMenu(j);
                    }
                }
            }
        }

        /// <summary>Push the video source "in use" lamps to every panel that shows them.
        /// InUse is global state — one room selecting a source lights it on all the others —
        /// so it cannot be refreshed from the changed room's panels alone.</summary>
        public void RefreshVideoSourceInUseFeedback()
        {
            foreach (var tp in manager.touchpanelZ)
            {
                tp.Value.videoSourceInUseFB();
            }
        }

        #endregion
    }
}
