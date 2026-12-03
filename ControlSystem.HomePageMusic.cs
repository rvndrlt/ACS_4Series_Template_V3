using System;
using System.Collections.Generic;
using Crestron.SimplSharp;
using ACS_4Series_Template_V3.UI;
using Ch5_Sample_Contract;

namespace ACS_4Series_Template_V3
{
    public partial class ControlSystem
    {
        #region Home Page Music Zones

        // Track which rooms we've already subscribed to for home page music events
        private HashSet<ushort> _homePageMusicSubscribedRooms = new HashSet<ushort>();
        
        // Track which touchpanels have been initialized for home page music
        private HashSet<ushort> _homePageMusicInitializedTPs = new HashSet<ushort>();



        /// <summary>
        /// Initializes the Home Page Music Zones for HTML touchpanels
        /// Should be called after HomePageMusicRooms is populated
        /// </summary>
        public void InitializeHomePageMusicZones(ushort TPNumber)
        {
            if (!manager.touchpanelZ.ContainsKey(TPNumber))
                return;

            // Only initialize once per touchpanel
            if (_homePageMusicInitializedTPs.Contains(TPNumber))
                return;
            _homePageMusicInitializedTPs.Add(TPNumber);

            var tp = manager.touchpanelZ[TPNumber];
            
            //CrestronConsole.PrintLine("InitializeHomePageMusicZones TP-{0}", TPNumber);

            // Subscribe to music source changes for all rooms with AudioID (only once per room)
            // Use manager.RoomZ directly instead of HomePageMusicRooms since HomePageMusicRooms 
            // may not be populated yet at this point in startup
            foreach (var roomKvp in manager.RoomZ)
            {
                ushort roomNumber = roomKvp.Key;
                var room = roomKvp.Value;
                
                // Skip rooms without audio
                if (room.AudioID == 0)
                    continue;

                // Only subscribe once per room (across all touchpanels)
                if (!_homePageMusicSubscribedRooms.Contains(roomNumber))
                {
                    ushort capturedRoomNumber = roomNumber;

                    // When music source changes, rebuild the entire home page music list
                    room.MusicSrcStatusChanged += (musicSrc, flipsToPage, equipID, name, buttonNum) =>
                    {
                        CrestronConsole.PrintLine("HomePageMusic: Room {0} ({1}) music changed to src={2}", 
                            capturedRoomNumber, room.Name, musicSrc);
                        musicSystemControl.HomePageMusicStatusText();
                    };

                    // Volume changes - need to update the correct slot in the list
                    room.MusicVolumeChanged += (sender, e) =>
                    {
                        // Find which slot this room is in (if any). One reference: a rebuild on
                        // another thread replaces the list (see ActiveMusicRoomsList).
                        var active = musicSystemControl.ActiveMusicRoomsList;
                        for (int slotIndex = 0; slotIndex < active.Count; slotIndex++)
                        {
                            if (active[slotIndex] == capturedRoomNumber)
                            {
                                int capturedSlot = slotIndex;
                                foreach (var panel in manager.touchpanelZ)
                                {
                                    if (panel.Value.HTML_UI)
                                    {
                                        // Only panels showing the music menu (PanelWantsHomeList);
                                        // the rest get the whole list when they open it.
                                        if (capturedSlot < panel.Value._HTMLContract.HomeMusicZone.Length
                                            && musicSystemControl.PanelWantsHomeList(panel.Value))
                                        {
                                            panel.Value._HTMLContract.HomeMusicZone[capturedSlot].Volume(
                                                (sig, wh) => sig.UShortValue = room.MusicVolume);
                                        }
                                    }
                                    else {
                                        panel.Value.UserInterface.SmartObjects[35].UShortInput[(ushort)(1 * capturedSlot + 11)].UShortValue = room.MusicVolume;
                                    }
                                }
                                break;
                            }
                        }
                    };

                    // Mute changes - need to update the correct slot in the list
                    room.MusicMutedChanged += (sender, e) =>
                    {
                        CrestronConsole.PrintLine("HomePageMusic MutedChanged: Room {0} ({1}) mute={2}", 
                            capturedRoomNumber, room.Name, room.MusicMuted);
                        // Find which slot this room is in (if any). One reference - see above.
                        var active = musicSystemControl.ActiveMusicRoomsList;
                        for (int slotIndex = 0; slotIndex < active.Count; slotIndex++)
                        {
                            if (active[slotIndex] == capturedRoomNumber)
                            {
                                int capturedSlot = slotIndex;
                                CrestronConsole.PrintLine("HomePageMusic: Room {0} mute changed to {1}, slot={2}",
                                    capturedRoomNumber, room.MusicMuted, capturedSlot);
                                foreach (var panel in manager.touchpanelZ)
                                {
                                    if (panel.Value.HTML_UI)
                                    {
                                        if (capturedSlot < panel.Value._HTMLContract.HomeMusicZone.Length
                                            && musicSystemControl.PanelWantsHomeList(panel.Value))
                                        {
                                            panel.Value._HTMLContract.HomeMusicZone[capturedSlot].isMuted(
                                                (sig, wh) => sig.BoolValue = room.MusicMuted);
                                        }
                                    }
                                    else {
                                        panel.Value.UserInterface.SmartObjects[35].BooleanInput[(ushort)(5 * capturedSlot + 4014)].BoolValue = room.MusicMuted;
                                    }
                                }
                                break;
                            }
                        }
                    };

                    _homePageMusicSubscribedRooms.Add(roomNumber);
                    
                    //CrestronConsole.PrintLine("  Subscribed to room {0} ({1}) AudioID={2}", roomNumber, room.Name, room.AudioID);
                }
            }

            // Subscribe to HTML contract button events for all possible zone slots
            // These handlers look up which room is at that position in ActiveMusicRoomsList
            if (tp.HTML_UI)
            {
                if (logging) CrestronConsole.PrintLine("HMZDIAG Subscribing HomeMusicZone button events TP-{0} zoneSlots={1}", TPNumber, tp._HTMLContract.HomeMusicZone.Length);
                for (int i = 0; i < tp._HTMLContract.HomeMusicZone.Length; i++)
                {
                    int capturedIndex = i;

                    // Volume Up
                    tp._HTMLContract.HomeMusicZone[capturedIndex].VolumeUp += (sender, args) =>
                    {
                        ushort roomNumber = GetRoomAtSlot(capturedIndex);
                        ushort audioID = manager.RoomZ[roomNumber].AudioID;
                        musicEISC1.BooleanInput[(ushort)(audioID)].BoolValue = args.SigArgs.Sig.BoolValue;

                    };

                    // Volume Down
                    tp._HTMLContract.HomeMusicZone[capturedIndex].VolumeDown += (sender, args) =>
                    {
                        ushort roomNumber = GetRoomAtSlot(capturedIndex);
                        ushort audioID = manager.RoomZ[roomNumber].AudioID;
                        musicEISC1.BooleanInput[(ushort)(audioID + 100)].BoolValue = args.SigArgs.Sig.BoolValue;
                    };

                    // Mute toggle
                    tp._HTMLContract.HomeMusicZone[capturedIndex].SendMute += (sender, args) =>
                    {
                        if (!args.SigArgs.Sig.BoolValue) return;

                        ushort roomNumber = GetRoomAtSlot(capturedIndex);
                        if (logging) CrestronConsole.PrintLine("HMZDIAG Mute slot={0} room={1} activeCount={2}", capturedIndex, roomNumber, musicSystemControl.ActiveMusicRoomsList.Count);
                        if (roomNumber > 0 && manager.RoomZ.ContainsKey(roomNumber))
                        {
                            var room = manager.RoomZ[roomNumber];
                            ushort audioID = room.AudioID;
                            if (logging) CrestronConsole.PrintLine("HMZDIAG Mute slot={0} Room={1} AudioID={2} CurrentMute={3}", capturedIndex, room.Name, audioID, room.MusicMuted);
                            if (audioID > 0)
                            {
                                musicEISC1.BooleanInput[(ushort)(audioID + 200)].BoolValue = true;
                                musicEISC1.BooleanInput[(ushort)(audioID + 200)].BoolValue = false;
                            }
                        }
                    };

                    // Power Off - turns off music for the room at this slot
                    tp._HTMLContract.HomeMusicZone[capturedIndex].SendPowerOff += (sender, args) =>
                    {
                        if (!args.SigArgs.Sig.BoolValue) return;

                        ushort roomNumber = GetRoomAtSlot(capturedIndex);
                        if (logging) CrestronConsole.PrintLine("HMZDIAG PowerOff slot={0} room={1} activeCount={2}", capturedIndex, roomNumber, musicSystemControl.ActiveMusicRoomsList.Count);
                        if (roomNumber > 0 && manager.RoomZ.ContainsKey(roomNumber))
                        {
                            var room = manager.RoomZ[roomNumber];
                            ushort audioID = room.AudioID;
                            if (logging) CrestronConsole.PrintLine("HMZDIAG PowerOff slot={0} Room={1} AudioID={2}", capturedIndex, room.Name, audioID);
                            if (audioID > 0)
                                musicSystemControl.SwitcherSelectMusicSource(audioID, 0, PanelLabel(TPNumber) + " - home page Audio: room power off");
                            // HomePageMusicStatusText will be called via MusicSrcStatusChanged event
                        }
                    };
                    tp._HTMLContract.HomeMusicZone[capturedIndex].LaunchSource += (sender, args) =>
                    {
                        if (!args.SigArgs.Sig.BoolValue) return;
                        CrestronConsole.PrintLine("HomeMusicZone Slot[{0}] LaunchSource", capturedIndex);
                        ushort roomNumber = GetRoomAtSlot(capturedIndex);
                        if (roomNumber > 0 && manager.RoomZ.ContainsKey(roomNumber))
                        {
                            var room = manager.RoomZ[roomNumber];
                            ushort currentSrc = room.CurrentMusicSrc;
                            if (currentSrc == 0 || !manager.MusicSourceZ.ContainsKey(currentSrc)) return;
                            // Send source number to musicEISC1 analog 100+TPNumber
                            // so the media player instance is routed correctly.
                            musicEISC1.UShortInput[(ushort)(100 + TPNumber)].UShortValue = currentSrc;
                            ushort pageNum = manager.MusicSourceZ[currentSrc].FlipsToPageNumber;
                            if (pageNum == 0) return;
                            // Bypass musicPageFlips — it guards against flipping while b 21
                            // is open. This is intentional navigation (chevron tap), so drive
                            // the placement directly. HTML panels take the descriptor path;
                            // this handler only ever runs for them (it is wired from
                            // InitializeHomePageMusicZonesForHTML), but the dumb-panel join
                            // write is kept for symmetry with musicPageFlips.
                            if (tp.HTML_UI)
                            {
                                tp.ShowMusicSourceAt(currentSrc, "home");
                            }
                            else
                            {
                                for (ushort k = 0; k < 20; k++)
                                    tp.UserInterface.BooleanInput[(ushort)(k + 1021)].BoolValue = false;
                                tp.UserInterface.BooleanInput[(ushort)(pageNum + 1020)].BoolValue = true;
                            }
                        }
                    };
                    // Set Volume (slider)
                    tp._HTMLContract.HomeMusicZone[capturedIndex].SetVolume += (sender, args) =>
                    {
                        ushort roomNumber = GetRoomAtSlot(capturedIndex);
                        if (logging) CrestronConsole.PrintLine("HMZDIAG SetVolume slot={0} room={1} activeCount={2} val={3}", capturedIndex, roomNumber, musicSystemControl.ActiveMusicRoomsList.Count, args.SigArgs.Sig.UShortValue);
                        if (roomNumber > 0 && manager.RoomZ.ContainsKey(roomNumber))
                        {
                            ushort audioID = manager.RoomZ[roomNumber].AudioID;
                            if (logging) CrestronConsole.PrintLine("HMZDIAG SetVolume slot={0} Room={1} AudioID={2} val={3}", capturedIndex, manager.RoomZ[roomNumber].Name, audioID, args.SigArgs.Sig.UShortValue);
                            if (audioID > 0)
                                musicEISC1.UShortInput[audioID].UShortValue = args.SigArgs.Sig.UShortValue;
                        }
                    };
                }
            }

            // Initial population of the list
            musicSystemControl.HomePageMusicStatusText();
            
            //CrestronConsole.PrintLine("InitializeHomePageMusicZonesForHTML complete for TP-{0}", TPNumber);
        }

        /// <summary>
        /// Gets the room number at the given slot in the active music list.
        /// Returns 0 if the slot is invalid or empty.
        /// </summary>
        internal ushort GetRoomAtSlot(int slotIndex)
        {
            var active = musicSystemControl.ActiveMusicRoomsList; // one reference - a rebuild replaces it
            if (slotIndex >= 0 && slotIndex < active.Count)
            {
                return active[slotIndex];
            }
            return 0;
        }

        #endregion

        #region Music Sharing

        public void UpdateMusicSharingPage(ushort TPNumber, ushort currentRoomNumber)
        {
            ushort numRooms = 0;
            ushort roomNumber = 0;
            ushort flag = 0;
            manager.touchpanelZ[TPNumber].MusicRoomsToShareSourceTo.Clear();
            manager.touchpanelZ[TPNumber].MusicRoomsToShareCheckbox.Clear();

            if (manager.RoomZ[currentRoomNumber].AudioSrcSharingScenario > 0)
            {
                if (manager.RoomZ[currentRoomNumber].CurrentMusicSrc > 0)
                {
                    manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[1001].BoolValue = true;
                }
                else
                {
                    manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[1001].BoolValue = false;
                }

                if (manager.RoomZ[currentRoomNumber].AudioSrcSharingScenario > 50)
                {
                    // Keep music floor in sync with the room-list floor when
                    // the sharing dialog isn't actively open (normal navigation).
                    if (!manager.touchpanelZ[TPNumber].SrcSharingButtonFB)
                    {
                        manager.touchpanelZ[TPNumber].CurrentMusicFloorNum = manager.touchpanelZ[TPNumber].CurrentFloorNum;
                    }

                    ushort currentFloor = manager.touchpanelZ[TPNumber].CurrentMusicFloorNum;
                    if (manager.touchpanelZ[TPNumber].CurrentSubsystemIsAudio && manager.touchpanelZ[TPNumber].SrcSharingButtonFB)
                    {
                        manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[998].BoolValue = false;
                        manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[999].BoolValue = true;
                        manager.touchpanelZ[TPNumber].SendMenuCommand(TouchpanelUI.MenuShareSource, true, "floors");
                    }
                    else
                    {
                        manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[999].BoolValue = false;
                    }

                    // currentFloor == 0 means Favorites
                    List<ushort> roomsToIterate;
                    if (currentFloor == 0)
                    {
                        roomsToIterate = FavoriteRooms;
                    }
                    else
                    {
                        roomsToIterate = this.manager.Floorz[currentFloor].IncludedRooms;
                    }
                    numRooms = (ushort)roomsToIterate.Count;

                    for (ushort i = 0; i < numRooms; i++)
                    {
                        if (manager.touchpanelZ[TPNumber].HTML_UI)
                        {
                            manager.touchpanelZ[TPNumber]._HTMLContract.MusicRoomControl[i].musicZoneSelected(
                                (sig, wh) => sig.BoolValue = false);
                        }
                        else
                        {
                            manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[7].BooleanInput[(ushort)(i * 7 + 4011)].BoolValue = false;
                        }
                        roomNumber = roomsToIterate[i];
                        if (roomNumber == currentRoomNumber || manager.RoomZ[roomNumber].AudioID == 0)
                        {
                            flag++;
                        }
                        else
                        {
                            manager.touchpanelZ[TPNumber].MusicRoomsToShareSourceTo.Add(roomNumber);
                            manager.touchpanelZ[TPNumber].MusicRoomsToShareCheckbox.Add(false);
                        }
                    }
                }
                else
                {
                    // A room pointing at an audioSrcSharingScenario that is not defined in the
                    // config used to throw KeyNotFoundException right here, taking out the whole
                    // room-selection chain and blanking that room's subsystem buttons with nothing
                    // in the log. Values > 50 are the "use the floor room list" sentinel and never
                    // reach this branch — which is why a bad 38 fails while 98 is harmless.
                    ushort sharingScenarioNum = manager.RoomZ[currentRoomNumber].AudioSrcSharingScenario;
                    if (!manager.AudioSrcSharingScenarioZ.ContainsKey(sharingScenarioNum))
                    {
                        string cfgMsg = string.Format(
                            "CONFIG ERROR: room {0} ({1}) has audioSrcSharingScenario {2}, which is not defined in audioSrcSharingScenarios. Music sharing disabled for this room.",
                            currentRoomNumber, manager.RoomZ[currentRoomNumber].Name, sharingScenarioNum);
                        CrestronConsole.PrintLine(cfgMsg);
                        ErrorLog.Error(cfgMsg);
                        return;
                    }
                    numRooms = (ushort)manager.AudioSrcSharingScenarioZ[sharingScenarioNum].IncludedZones.Count;
                    manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[999].BoolValue = false;
                    for (ushort i = 0; i < numRooms; i++)
                    {
                        if (manager.touchpanelZ[TPNumber].HTML_UI)
                        {
                            manager.touchpanelZ[TPNumber]._HTMLContract.MusicRoomControl[i].musicZoneSelected(
                                (sig, wh) => sig.BoolValue = false);
                        }
                        else
                        {
                            manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[7].BooleanInput[(ushort)(i * 7 + 4011)].BoolValue = false;
                        }
                        roomNumber = manager.AudioSrcSharingScenarioZ[manager.RoomZ[currentRoomNumber].AudioSrcSharingScenario].IncludedZones[i];
                        if (roomNumber == currentRoomNumber) { flag = 1; }
                        else
                        {
                            manager.touchpanelZ[TPNumber].MusicRoomsToShareSourceTo.Add(roomNumber);
                            manager.touchpanelZ[TPNumber].MusicRoomsToShareCheckbox.Add(false);
                        }
                    }
                }
                manager.touchpanelZ[TPNumber].UnsubscribeTouchpanelFromAllVolMuteChanges();
                manager.touchpanelZ[TPNumber].UserInterface.UShortInput[2].UShortValue = manager.RoomZ[currentRoomNumber].MusicVolume;
                manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[1009].BoolValue = manager.RoomZ[currentRoomNumber].MusicMuted;
                EventHandler volumeHandler = (sender, e) => manager.touchpanelZ[TPNumber].UserInterface.UShortInput[2].UShortValue = manager.RoomZ[currentRoomNumber].MusicVolume;
                manager.RoomZ[currentRoomNumber].MusicVolumeChanged += volumeHandler;
                manager.touchpanelZ[TPNumber].VolumeChangeHandlers[manager.RoomZ[currentRoomNumber]] = volumeHandler;
                for (ushort j = 0; j < manager.touchpanelZ[TPNumber].MusicRoomsToShareSourceTo.Count; j++)
                {
                    ushort roomNum = manager.touchpanelZ[TPNumber].MusicRoomsToShareSourceTo[j];
                    var rm = manager.RoomZ[roomNum];
                    ushort currentMusicSource = manager.RoomZ[manager.touchpanelZ[TPNumber].MusicRoomsToShareSourceTo[j]].CurrentMusicSrc;
                    if (manager.touchpanelZ[TPNumber].HTML_UI)
                    {
                        manager.touchpanelZ[TPNumber]._HTMLContract.MusicRoomControl[j].musicZoneName(
                            (sig, wh) => sig.StringValue = manager.RoomZ[manager.touchpanelZ[TPNumber].MusicRoomsToShareSourceTo[j]].Name);
                        if (currentMusicSource > 0)
                        {
                            manager.touchpanelZ[TPNumber]._HTMLContract.MusicRoomControl[j].musicZoneSource(
                                (sig, wh) => sig.StringValue = manager.MusicSourceZ[currentMusicSource].Name);
                            manager.touchpanelZ[TPNumber]._HTMLContract.MusicRoomControl[j].musicVolEnable(
                                (sig, wh) => sig.BoolValue = true);
                            manager.touchpanelZ[TPNumber]._HTMLContract.MusicRoomControl[j].musicVolume(
                                (sig, wh) => sig.UShortValue = rm.MusicVolume);
                            manager.touchpanelZ[TPNumber]._HTMLContract.MusicRoomControl[j].musicZoneMuted(
                                (sig, wh) => sig.BoolValue = rm.MusicMuted);
                        }
                        else
                        {
                            manager.touchpanelZ[TPNumber]._HTMLContract.MusicRoomControl[j].musicZoneSource(
                                (sig, wh) => sig.StringValue = "Off");
                            manager.touchpanelZ[TPNumber]._HTMLContract.MusicRoomControl[j].musicVolEnable(
                                (sig, wh) => sig.BoolValue = false);
                        }
                    }
                    else
                    {
                        manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[7].StringInput[(ushort)(2 * j + 11)].StringValue = BuildHTMLString(TPNumber, manager.RoomZ[manager.touchpanelZ[TPNumber].MusicRoomsToShareSourceTo[j]].Name, "24");
                        if (currentMusicSource > 0)
                        {
                            manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[7].StringInput[(ushort)(2 * j + 12)].StringValue = BuildHTMLString(TPNumber, manager.MusicSourceZ[currentMusicSource].Name, "24");
                            manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[7].BooleanInput[(ushort)(7 * j + 4016)].BoolValue = true;
                            manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[7].UShortInput[(ushort)(1 * j + 11)].UShortValue = rm.MusicVolume;
                            manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[7].BooleanInput[(ushort)(7 * j + 4014)].BoolValue = manager.RoomZ[manager.touchpanelZ[TPNumber].MusicRoomsToShareSourceTo[j]].MusicMuted;
                        }
                        else
                        {
                            manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[7].StringInput[(ushort)(2 * j + 12)].StringValue = BuildHTMLString(TPNumber, "Off", "24");
                            manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[7].BooleanInput[(ushort)(7 * j + 4016)].BoolValue = false;
                        }
                    }

                    SubscribeToVolMuteChange(rm, manager.touchpanelZ[TPNumber], j);
                }
                if (manager.touchpanelZ[TPNumber].HTML_UI)
                {
                    manager.touchpanelZ[TPNumber]._HTMLContract.musicNumberOfRooms.numberOfMusicZones(
                            (sig, wh) => sig.UShortValue = (ushort)manager.touchpanelZ[TPNumber].MusicRoomsToShareSourceTo.Count);
                }
                else
                {
                    manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[7].UShortInput[3].UShortValue = (ushort)manager.touchpanelZ[TPNumber].MusicRoomsToShareSourceTo.Count;
                }
            }
            else
            {
                manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[1001].BoolValue = false;
            }
        }

        private void SubscribeToVolMuteChange(Room.RoomConfig room, UI.TouchpanelUI touchpanel, int smartGraphicIndex)
        {
            if (touchpanel.HTML_UI)
            {
                EventHandler muteHandler = (sender, e) => manager.touchpanelZ[touchpanel.Number]._HTMLContract.MusicRoomControl[smartGraphicIndex].musicZoneMuted(
                                (sig, wh) => sig.BoolValue = room.MusicMuted);
                EventHandler volumeHandler = (sender, e) => manager.touchpanelZ[touchpanel.Number]._HTMLContract.MusicRoomControl[smartGraphicIndex].musicVolume(
                                (sig, wh) => sig.UShortValue = room.MusicVolume);
                room.MusicMutedChanged += muteHandler;
                room.MusicVolumeChanged += volumeHandler;
                touchpanel.MuteChangeHandlers[room] = muteHandler;
                touchpanel.VolumeChangeHandlers[room] = volumeHandler;
            }
            else
            {
                EventHandler muteHandler = (sender, e) => touchpanel.UserInterface.SmartObjects[7].BooleanInput[(ushort)(7 * smartGraphicIndex + 4014)].BoolValue = room.MusicMuted;
                EventHandler volumeHandler = (sender, e) => touchpanel.UserInterface.SmartObjects[7].UShortInput[(ushort)(1 * smartGraphicIndex + 11)].UShortValue = room.MusicVolume;
                room.MusicMutedChanged += muteHandler;
                room.MusicVolumeChanged += volumeHandler;
                touchpanel.MuteChangeHandlers[room] = muteHandler;
                touchpanel.VolumeChangeHandlers[room] = volumeHandler;
            }
        }

        #endregion

        #region Add Room To Group Menu (HomeMusicScenario2)

        /// <summary>
        /// Returns the audio subsystem's IncludedFloors list from the TP's
        /// whole-house scenario, or null if nothing is configured.
        /// The audio subsystem is identified by name (case-insensitive "Audio").
        /// </summary>
        private List<ushort> GetAudioSubsystemIncludedFloors(UI.TouchpanelUI tp)
        {
            ushort audioSubsystemNum = 0;
            foreach (var kvp in manager.SubsystemZ)
            {
                if (kvp.Value != null && string.Equals(kvp.Value.Name, "Audio", StringComparison.OrdinalIgnoreCase))
                {
                    audioSubsystemNum = kvp.Key;
                    break;
                }
            }
            if (audioSubsystemNum == 0) return null;

            ushort whScenario = tp.HomePageScenario;
            if (!manager.WholeHouseSubsystemScenarioZ.ContainsKey(whScenario)) return null;

            var whSubs = manager.WholeHouseSubsystemScenarioZ[whScenario].WholeHouseSubsystems;
            if (whSubs == null) return null;
            for (int i = 0; i < whSubs.Count; i++)
            {
                if (whSubs[i].SubsystemNumber == audioSubsystemNum)
                    return whSubs[i].IncludedFloors;
            }
            return null;
        }


        // Raw join numbers shared with homeMusicAddToGroup HTML binding.
        // Distinct from audio-sharing dialog joins (998/999) so they don't interfere.
        private const ushort AddToGroupShowJoin     = 1500; // b/s: C# -> HTML (visibility + title)
        private const ushort AddToGroupSlotJoin     = 1500; // n:   HTML -> C# (slot index before trigger)
        private const ushort AddToGroupOpenJoin     = 1501; // b:   HTML -> C# (rising edge)
        private const ushort AddToGroupDoneJoin     = 1502; // b:   HTML -> C# (rising edge)

        /// <summary>
        /// Opens the "Add room to this group" menu for a touchpanel.
        /// slotIndex is the position in the scenario-2 list the user tapped; the
        /// room's current music source becomes the target of the add-to-group action.
        /// </summary>
        public void OpenAddToGroupMenu(ushort TPNumber, ushort slotIndex)
        {
            if (!manager.touchpanelZ.ContainsKey(TPNumber)) return;
            var tp = manager.touchpanelZ[TPNumber];

            var active = musicSystemControl.ActiveMusicRoomsList; // one reference - a rebuild replaces it
            if (slotIndex >= active.Count) return;
            ushort roomNum = active[slotIndex];
            if (!manager.RoomZ.ContainsKey(roomNum)) return;

            ushort srcNum = manager.RoomZ[roomNum].CurrentMusicSrc;
            if (srcNum == 0 || !manager.MusicSourceZ.ContainsKey(srcNum)) return;

            tp.AddToGroupTargetSource = srcNum;

            // Populate the floor list from the audio subsystem's IncludedFloors
            // on the TP's whole-house scenario (NOT the TP's FloorScenario).
            // This lets the integrator exclude floors that have no audio-capable
            // rooms via config rather than runtime logic.
            var audioFloors = GetAudioSubsystemIncludedFloors(tp);
            if (audioFloors != null && audioFloors.Count > 0)
            {
                bool currentFloorInList = false;
                for (int k = 0; k < audioFloors.Count; k++)
                {
                    if (audioFloors[k] == tp.CurrentMusicFloorNum) { currentFloorInList = true; break; }
                }
                if (!currentFloorInList)
                {
                    tp.CurrentMusicFloorNum = audioFloors[0];
                }

                tp._HTMLContract.FloorList.NumberOfFloors(
                    (sig, wh) => sig.UShortValue = (ushort)audioFloors.Count);
                for (int fi = 0; fi < audioFloors.Count && fi < tp._HTMLContract.FloorSelect.Length; fi++)
                {
                    ushort fNum = audioFloors[fi];
                    int capturedFi = fi;
                    string fName = manager.Floorz.ContainsKey(fNum) ? manager.Floorz[fNum].Name : "";
                    tp._HTMLContract.FloorSelect[capturedFi].FloorName(
                        (sig, wh) => sig.StringValue = fName);
                    tp._HTMLContract.FloorSelect[capturedFi].FloorIsSelected(
                        (sig, wh) => sig.BoolValue = (fNum == tp.CurrentMusicFloorNum));
                }
            }

            UpdateAddToGroupPage(TPNumber);

            // Push title and show dialog.
            string srcName = manager.MusicSourceZ[srcNum].Name;
            if (tp.HTML_UI)
            {
                // Title stays on the serial join — it is content, and content keeps its joins.
                // Only the "is it showing" boolean moves to the menu command channel.
                tp.UserInterface.StringInput[AddToGroupShowJoin].StringValue = "Add rooms to: " + srcName;
                tp.SendMenuCommand(TouchpanelUI.MenuAddToGroup, true);
            }
        }

        /// <summary>
        /// Closes the "Add room to this group" menu and resets add-to-group state
        /// so the existing audio-sharing flow is unaffected.
        /// </summary>
        public void CloseAddToGroupMenu(ushort TPNumber)
        {
            if (!manager.touchpanelZ.ContainsKey(TPNumber)) return;
            var tp = manager.touchpanelZ[TPNumber];

            bool wasInitiateMode = tp.InitiateMusicMode;

            tp.AddToGroupTargetSource = 0;
            tp.MusicRoomsToShareSourceTo.Clear();
            tp.MusicRoomsToShareCheckbox.Clear();
            tp.InitiateMusicMode = false;

            if (tp.HTML_UI)
            {
                tp.SendMenuCommand(TouchpanelUI.MenuAddToGroup, false);
                tp._HTMLContract.musicNumberOfRooms.numberOfMusicZones(
                    (sig, wh) => sig.UShortValue = 0);
            }

            if (wasInitiateMode)
            {
                // Initiate mode complete: rebuild groups, then show S2 — but only if a group
                // actually formed. If the user pressed Done without selecting any rooms, there is
                // no group to control, so showing S2 lands on a blank page. In that case leave
                // S2 hidden and reveal the home page behind the closed menu.
                musicSystemControl.HomePageMusicStatusText();
                bool haveGroup = musicSystemControl.ActiveMusicRoomsList.Count > 0;
                // S2 is not open yet, so that rebuild may have skipped this panel's list.
                if (haveGroup) musicSystemControl.SendHomeMusicListTo(tp.Number);
                tp.UserInterface.BooleanInput[20].BoolValue = false;
                tp.UserInterface.BooleanInput[21].BoolValue = haveGroup;
                tp.SendMenuCommand(TouchpanelUI.MenuHomeMusicControl, haveGroup);
            }
        }

        /// <summary>
        /// Opens the "Add room to group" menu during initiate-music flow.
        /// Uses the specified source directly rather than looking up from a slot
        /// in ActiveMusicRoomsList (which is empty during initiation).
        /// </summary>
        public void OpenInitiateAddToGroupMenu(ushort TPNumber, ushort srcNum)
        {
            if (!manager.touchpanelZ.ContainsKey(TPNumber)) return;
            var tp = manager.touchpanelZ[TPNumber];
            if (srcNum == 0 || !manager.MusicSourceZ.ContainsKey(srcNum)) return;

            tp.AddToGroupTargetSource = srcNum;

            var audioFloors = GetAudioSubsystemIncludedFloors(tp);
            if (audioFloors != null && audioFloors.Count > 0)
            {
                bool currentFloorInList = false;
                for (int k = 0; k < audioFloors.Count; k++)
                {
                    if (audioFloors[k] == tp.CurrentMusicFloorNum) { currentFloorInList = true; break; }
                }
                if (!currentFloorInList)
                {
                    tp.CurrentMusicFloorNum = audioFloors[0];
                }

                tp._HTMLContract.FloorList.NumberOfFloors(
                    (sig, wh) => sig.UShortValue = (ushort)audioFloors.Count);
                for (int fi = 0; fi < audioFloors.Count && fi < tp._HTMLContract.FloorSelect.Length; fi++)
                {
                    ushort fNum = audioFloors[fi];
                    int capturedFi = fi;
                    string fName = manager.Floorz.ContainsKey(fNum) ? manager.Floorz[fNum].Name : "";
                    tp._HTMLContract.FloorSelect[capturedFi].FloorName(
                        (sig, wh) => sig.StringValue = fName);
                    tp._HTMLContract.FloorSelect[capturedFi].FloorIsSelected(
                        (sig, wh) => sig.BoolValue = (fNum == tp.CurrentMusicFloorNum));
                }
            }

            UpdateAddToGroupPage(TPNumber);

            string srcName = manager.MusicSourceZ[srcNum].Name;
            if (tp.HTML_UI)
            {
                tp.UserInterface.StringInput[AddToGroupShowJoin].StringValue = "Select rooms for: " + srcName;
                tp.SendMenuCommand(TouchpanelUI.MenuAddToGroup, true);
            }
        }

        /// <summary>
        /// Handles a floor-button press while the add-to-group menu is open.
        /// Resolves the button number against the audio subsystem's IncludedFloors
        /// (the list the menu was populated from), updates feedback, and rebuilds
        /// the room list for the new floor.
        /// </summary>
        public void SelectAddToGroupFloor(ushort TPNumber, ushort floorButtonNumber)
        {
            if (!manager.touchpanelZ.ContainsKey(TPNumber)) return;
            var tp = manager.touchpanelZ[TPNumber];
            if (tp.AddToGroupTargetSource == 0) return;

            var audioFloors = GetAudioSubsystemIncludedFloors(tp);
            if (audioFloors == null || floorButtonNumber == 0) return;
            int idx = floorButtonNumber - 1;
            if (idx < 0 || idx >= audioFloors.Count) return;

            tp.CurrentMusicFloorNum = audioFloors[idx];
            tp.musicFloorButtonFB(floorButtonNumber);
            UpdateAddToGroupPage(TPNumber);
        }

        /// <summary>
        /// Populates MusicRoomControl[] for the add-to-group menu based on the
        /// touchpanel's CurrentMusicFloorNum, filtered by AudioID > 0 and by
        /// whether the target source exists in the room's AudioSrcScenario.
        /// Checkbox state reflects whether the room is already playing the
        /// target source.
        /// </summary>
        public void UpdateAddToGroupPage(ushort TPNumber)
        {
            if (!manager.touchpanelZ.ContainsKey(TPNumber)) return;
            var tp = manager.touchpanelZ[TPNumber];
            if (tp.AddToGroupTargetSource == 0) return;
            if (!tp.HTML_UI) return;

            ushort targetSrc = tp.AddToGroupTargetSource;
            ushort floorNum = tp.CurrentMusicFloorNum;
            if (!manager.Floorz.ContainsKey(floorNum)) return;

            tp.UnsubscribeTouchpanelFromAllVolMuteChanges();
            tp.MusicRoomsToShareSourceTo.Clear();
            tp.MusicRoomsToShareCheckbox.Clear();

            var floorRooms = manager.Floorz[floorNum].IncludedRooms;
            for (int i = 0; i < floorRooms.Count; i++)
            {
                ushort roomNum = floorRooms[i];
                if (!manager.RoomZ.ContainsKey(roomNum)) continue;
                var room = manager.RoomZ[roomNum];
                if (room.AudioID == 0) continue;

                // Skip rooms whose audio-source scenario doesn't include the
                // target source — they can't play it anyway.
                if (!manager.AudioSrcScenarioZ.ContainsKey(room.AudioSrcScenario)) continue;
                if (!manager.AudioSrcScenarioZ[room.AudioSrcScenario].IncludedSources.Contains(targetSrc)) continue;

                bool isOnTargetSrc = room.CurrentMusicSrc == targetSrc;
                tp.MusicRoomsToShareSourceTo.Add(roomNum);
                tp.MusicRoomsToShareCheckbox.Add(isOnTargetSrc);
            }

            int count = tp.MusicRoomsToShareSourceTo.Count;
            tp._HTMLContract.musicNumberOfRooms.numberOfMusicZones(
                (sig, wh) => sig.UShortValue = (ushort)count);

            for (int j = 0; j < count && j < tp._HTMLContract.MusicRoomControl.Length; j++)
            {
                ushort roomNum = tp.MusicRoomsToShareSourceTo[j];
                var room = manager.RoomZ[roomNum];
                bool isChecked = tp.MusicRoomsToShareCheckbox[j];

                int capturedIndex = j;
                string roomName = room.Name;
                string sourceLabel = room.CurrentMusicSrc > 0 && manager.MusicSourceZ.ContainsKey(room.CurrentMusicSrc)
                    ? manager.MusicSourceZ[room.CurrentMusicSrc].Name
                    : "Off";

                tp._HTMLContract.MusicRoomControl[capturedIndex].musicZoneName(
                    (sig, wh) => sig.StringValue = roomName);
                tp._HTMLContract.MusicRoomControl[capturedIndex].musicZoneSource(
                    (sig, wh) => sig.StringValue = sourceLabel);
                tp._HTMLContract.MusicRoomControl[capturedIndex].musicZoneSelected(
                    (sig, wh) => sig.BoolValue = isChecked);
                // No per-room volume in the add-to-group menu.
                tp._HTMLContract.MusicRoomControl[capturedIndex].musicVolEnable(
                    (sig, wh) => sig.BoolValue = false);
            }
        }

        #endregion

        #region Change Group Source Menu (HomeMusicScenario2)

        // Raw joins for the "Change music source for this group" menu.
        private const ushort ChangeGroupSrcShowJoin      = 1503; // b/s: C# -> HTML (visibility + title)
        private const ushort ChangeGroupSrcSlotJoin      = 1501; // n:   HTML -> C#
        private const ushort ChangeGroupSrcOpenJoin      = 1504; // b:   HTML -> C# pulse
        private const ushort ChangeGroupSrcCancelJoin    = 1505; // b:   HTML -> C# pulse
        private const ushort ChangeGroupSrcEmptyJoin     = 1506; // b:   C# -> HTML (shows empty-state message)

        /// <summary>
        /// Opens the "Change music source for this group" menu for the group that
        /// contains the room at slotIndex. Populates musicSourceSelect[] with the
        /// intersection of each group-room's AudioSrcScenario.IncludedSources,
        /// excluding the current group source.
        /// </summary>
        public void OpenChangeGroupSourceMenu(ushort TPNumber, ushort slotIndex)
        {
            if (!manager.touchpanelZ.ContainsKey(TPNumber)) return;
            var tp = manager.touchpanelZ[TPNumber];

            var active = musicSystemControl.ActiveMusicRoomsList; // one reference - a rebuild replaces it
            if (slotIndex >= active.Count) return;
            ushort anchorRoom = active[slotIndex];
            if (!manager.RoomZ.ContainsKey(anchorRoom)) return;
            ushort groupSrc = manager.RoomZ[anchorRoom].CurrentMusicSrc;
            if (groupSrc == 0 || !manager.MusicSourceZ.ContainsKey(groupSrc)) return;

            tp.ChangeGroupSourceCurrentSrc = groupSrc;

            // Compute intersection of IncludedSources across all rooms in this group.
            List<ushort> commonSrcs = null;
            for (int i = 0; i < active.Count; i++)
            {
                ushort rn = active[i];
                if (!manager.RoomZ.ContainsKey(rn)) continue;
                var r = manager.RoomZ[rn];
                if (r.CurrentMusicSrc != groupSrc) continue;
                if (!manager.AudioSrcScenarioZ.ContainsKey(r.AudioSrcScenario)) continue;

                var roomSrcs = manager.AudioSrcScenarioZ[r.AudioSrcScenario].IncludedSources;
                if (commonSrcs == null)
                {
                    commonSrcs = new List<ushort>(roomSrcs);
                }
                else
                {
                    var next = new List<ushort>();
                    for (int j = 0; j < commonSrcs.Count; j++)
                    {
                        if (roomSrcs.Contains(commonSrcs[j])) next.Add(commonSrcs[j]);
                    }
                    commonSrcs = next;
                }
            }
            if (commonSrcs == null) commonSrcs = new List<ushort>();

            // Exclude the current group source — picking it is a no-op.
            commonSrcs.RemoveAll(s => s == groupSrc);

            tp.ChangeGroupSourceCommonSrcs = commonSrcs;

            // Push tile data.
            ushort count = (ushort)commonSrcs.Count;
            tp._HTMLContract.musicSourceList.numberOfMusicSources(
                (sig, wh) => sig.UShortValue = count);
            for (int i = 0; i < commonSrcs.Count && i < tp._HTMLContract.musicSourceSelect.Length; i++)
            {
                int ci = i;
                ushort sNum = commonSrcs[ci];
                var src = manager.MusicSourceZ.ContainsKey(sNum) ? manager.MusicSourceZ[sNum] : null;
                string nm = src != null ? src.Name : "";
                string ic = src != null ? src.IconHTML : "";
                tp._HTMLContract.musicSourceSelect[ci].musicSourceName(
                    (sig, wh) => sig.StringValue = nm);
                tp._HTMLContract.musicSourceSelect[ci].musicSourceIcon(
                    (sig, wh) => sig.StringValue = ic);
                tp._HTMLContract.musicSourceSelect[ci].musicSourceSelected(
                    (sig, wh) => sig.BoolValue = false);
            }

            string groupSrcName = manager.MusicSourceZ[groupSrc].Name;
            tp.UserInterface.StringInput[ChangeGroupSrcShowJoin].StringValue =
                "Change source for: " + groupSrcName;
            // Empty-state stays a join: it is CONTENT ("there are no sources in common"), not
            // navigation, and the panel cannot work it out for itself.
            tp.UserInterface.BooleanInput[ChangeGroupSrcEmptyJoin].BoolValue = (count == 0);
            tp.SendMenuCommand(TouchpanelUI.MenuChangeGroupSource, true);
        }

        /// <summary>
        /// Closes the "Change music source for this group" menu and resets state.
        /// Does not change any room sources.
        /// </summary>
        public void CloseChangeGroupSourceMenu(ushort TPNumber)
        {
            if (!manager.touchpanelZ.ContainsKey(TPNumber)) return;
            var tp = manager.touchpanelZ[TPNumber];

            tp.ChangeGroupSourceCurrentSrc = 0;
            tp.ChangeGroupSourceCommonSrcs.Clear();
            tp.InitiateMusicMode = false;

            // HTML-only menu: _HTMLContract is null on dumb panels, so guard like CloseAddToGroupMenu.
            if (tp.HTML_UI)
            {
                tp.SendMenuCommand(TouchpanelUI.MenuChangeGroupSource, false);
                tp.UserInterface.BooleanInput[ChangeGroupSrcEmptyJoin].BoolValue = false;
                tp._HTMLContract.musicSourceList.numberOfMusicSources(
                    (sig, wh) => sig.UShortValue = 0);
            }
        }

        /// <summary>
        /// Opens the source picker in "initiate music" mode — all sources for the
        /// TP's current room are shown (no intersection, no exclusion). After the
        /// user selects a source, the flow chains to AddToGroup, then to S2.
        /// </summary>
        public void OpenInitiateMusicSourceMenu(ushort TPNumber)
        {
            if (!manager.touchpanelZ.ContainsKey(TPNumber)) return;
            var tp = manager.touchpanelZ[TPNumber];

            ushort roomNum = tp.CurrentRoomNum;
            if (!manager.RoomZ.ContainsKey(roomNum)) return;
            ushort asrcScenario = manager.RoomZ[roomNum].AudioSrcScenario;
            if (!manager.AudioSrcScenarioZ.ContainsKey(asrcScenario)) return;

            var allSrcs = manager.AudioSrcScenarioZ[asrcScenario].IncludedSources;
            if (allSrcs == null || allSrcs.Count == 0) return;

            tp.InitiateMusicMode = true;
            // Use ChangeGroupSourceCommonSrcs to hold the source list so that
            // the selectMusicSource handler can resolve tile index → source number.
            tp.ChangeGroupSourceCommonSrcs = new List<ushort>(allSrcs);
            // Set sentinel so the selectMusicSource handler takes the common-srcs branch.
            tp.ChangeGroupSourceCurrentSrc = ushort.MaxValue;

            // Push tile data.
            ushort count = (ushort)allSrcs.Count;
            tp._HTMLContract.musicSourceList.numberOfMusicSources(
                (sig, wh) => sig.UShortValue = count);
            for (int i = 0; i < allSrcs.Count && i < tp._HTMLContract.musicSourceSelect.Length; i++)
            {
                int ci = i;
                ushort sNum = allSrcs[ci];
                var src = manager.MusicSourceZ.ContainsKey(sNum) ? manager.MusicSourceZ[sNum] : null;
                string nm = src != null ? src.Name : "";
                string ic = src != null ? src.IconHTML : "";
                tp._HTMLContract.musicSourceSelect[ci].musicSourceName(
                    (sig, wh) => sig.StringValue = nm);
                tp._HTMLContract.musicSourceSelect[ci].musicSourceIcon(
                    (sig, wh) => sig.StringValue = ic);
                tp._HTMLContract.musicSourceSelect[ci].musicSourceSelected(
                    (sig, wh) => sig.BoolValue = false);
            }

            tp.UserInterface.StringInput[ChangeGroupSrcShowJoin].StringValue = "Select a music source";
            tp.UserInterface.BooleanInput[ChangeGroupSrcEmptyJoin].BoolValue = false;
            tp.SendMenuCommand(TouchpanelUI.MenuChangeGroupSource, true);
        }

        /// <summary>
        /// Applies a newly-selected source to every room in the current group
        /// (rooms whose CurrentMusicSrc equals the stored group source), then
        /// closes the menu.
        /// </summary>
        public void ApplyChangeGroupSource(ushort TPNumber, ushort newSrc)
        {
            if (!manager.touchpanelZ.ContainsKey(TPNumber)) return;
            var tp = manager.touchpanelZ[TPNumber];
            if (tp.ChangeGroupSourceCurrentSrc == 0) return;
            if (newSrc == 0) return;

            ushort oldSrc = tp.ChangeGroupSourceCurrentSrc;
            CrestronConsole.PrintLine("ApplyChangeGroupSource: oldSrc={0} newSrc={1} ActiveListCount={2}",
                oldSrc, newSrc, musicSystemControl.ActiveMusicRoomsList.Count);

            musicSystemControl.BeginSuppressRebuild();
            try
            {
                var roomsToSwitch = new List<ushort>();
                var active = musicSystemControl.ActiveMusicRoomsList; // one reference - a rebuild replaces it
                for (int i = 0; i < active.Count; i++)
                {
                    ushort rn = active[i];
                    if (!manager.RoomZ.ContainsKey(rn)) continue;
                    ushort roomSrc = manager.RoomZ[rn].CurrentMusicSrc;
                    CrestronConsole.PrintLine("  Scan slot[{0}] room={1} ({2}) audioID={3} src={4} match={5}",
                        i, rn, manager.RoomZ[rn].Name, manager.RoomZ[rn].AudioID, roomSrc, roomSrc == oldSrc);
                    if (roomSrc == oldSrc)
                    {
                        roomsToSwitch.Add(rn);
                    }
                }
                CrestronConsole.PrintLine("  roomsToSwitch count={0}", roomsToSwitch.Count);
                for (int i = 0; i < roomsToSwitch.Count; i++)
                {
                    ushort audioID = manager.RoomZ[roomsToSwitch[i]].AudioID;
                    CrestronConsole.PrintLine("  Switching room={0} ({1}) audioID={2} -> newSrc={3}",
                        roomsToSwitch[i], manager.RoomZ[roomsToSwitch[i]].Name, audioID, newSrc);
                    if (audioID > 0)
                    {
                        try
                        {
                            musicSystemControl.SwitcherSelectMusicSource(audioID, newSrc, PanelLabel(TPNumber) + " - home page Audio: change group source");
                        }
                        catch (Exception ex)
                        {
                            // Log but continue — don't let one room's handler failure
                            // prevent other rooms from being switched
                            CrestronConsole.PrintLine("  SwitcherSelectMusicSource error for room {0} audioID={1}: {2}\n{3}",
                                roomsToSwitch[i], audioID, ex.Message, ex.StackTrace);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                CrestronConsole.PrintLine("ApplyChangeGroupSource error: {0}\n{1}", e.Message, e.StackTrace);
            }
            finally
            {
                CloseChangeGroupSourceMenu(TPNumber);
                // Single rebuild with all rooms in their final state.
                musicSystemControl.EndSuppressRebuild();
            }
        }

        #endregion

        #region Music Source Catalog (JSON push for HTML panels)

        // Serial join for the music source catalog JSON — pushed once at boot.
        // HTML subscribes and builds a name→icon/flipsToPageNumber map.
        private const ushort MusicSourceCatalogJoin = 1510; // s: C# -> HTML

        /// <summary>
        /// Builds a JSON array of all music sources (number, name, iconHTML,
        /// flipsToPageNumber) and pushes it to every HTML touchpanel on serial
        /// join 1510. Called once at boot — music source definitions do not
        /// change at runtime.
        /// </summary>
        public void PushMusicSourceCatalog()
        {
            var sb = new System.Text.StringBuilder();
            sb.Append('[');
            bool first = true;
            foreach (var kvp in manager.MusicSourceZ)
            {
                if (!first) sb.Append(',');
                first = false;
                var src = kvp.Value;
                sb.Append("{\"n\":");
                sb.Append(src.Number);
                sb.Append(",\"name\":\"");
                sb.Append(EscapeJsonString(src.Name));
                sb.Append("\",\"icon\":\"");
                sb.Append(EscapeJsonString(src.IconHTML));
                sb.Append("\",\"fp\":");
                sb.Append(src.FlipsToPageNumber);
                sb.Append('}');
            }
            sb.Append(']');
            string json = sb.ToString();

            foreach (var tp in manager.touchpanelZ)
            {
                if (tp.Value.HTML_UI)
                {
                    tp.Value.UserInterface.StringInput[MusicSourceCatalogJoin].StringValue = json;
                }
            }
            CrestronConsole.PrintLine("PushMusicSourceCatalog: pushed {0} sources to HTML panels", manager.MusicSourceZ.Count);
        }

        private static string EscapeJsonString(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        #endregion
    }
}
