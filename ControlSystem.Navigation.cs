using System;
using System.Collections.Generic;
using System.Linq;
using Crestron.SimplSharp;
using ACS_4Series_Template_V3.UI;

namespace ACS_4Series_Template_V3
{
    public partial class ControlSystem
    {
        #region Floor and Zone Navigation

        public ushort FindOutWhichFloorThisRoomIsOn(ushort TPNumber, ushort roomNumber)
        {
            ushort floorNumber = 0;
            ushort floorScenario = manager.touchpanelZ[TPNumber].FloorScenario;
            for (ushort i = 0; i < manager.FloorScenarioZ[floorScenario].IncludedFloors.Count; i++)
            {
                ushort actualFloorNum = manager.FloorScenarioZ[floorScenario].IncludedFloors[i];
                if (manager.Floorz.ContainsKey(actualFloorNum) &&
                    manager.Floorz[actualFloorNum].IncludedRooms.Contains(roomNumber) &&
                    manager.Floorz[actualFloorNum].Name.ToUpper() != "ALL")
                {
                    floorNumber = actualFloorNum;
                    break;
                }
            }
            return floorNumber;
        }

        public ushort FloorButtonNumberToHighLight(ushort TPNumber, ushort floorNumber)
        {
            ushort floorScenario = 0;
            ushort buttonNumber = 0;

            if (TPNumber > 0 && floorNumber > 0)
            {
                floorScenario = manager.touchpanelZ[TPNumber].FloorScenario;
                buttonNumber = (ushort)manager.FloorScenarioZ[floorScenario].IncludedFloors.IndexOf(floorNumber);
            }
            // +1 converts the 0-based index to a 1-based button; +1 more for the Favorites button
            // at position 1 on HTML panels. Dumb panels have no Favorites floor, so no extra shift.
            buttonNumber += manager.touchpanelZ[TPNumber].HTML_UI ? (ushort)2 : (ushort)1;
            return buttonNumber;
        }

        public void SelectFloor(ushort TPNumber, ushort floorButtonNumber)
        {
            ushort floorScenarioNum = manager.touchpanelZ[TPNumber].FloorScenario;
            bool htmlUI = manager.touchpanelZ[TPNumber].HTML_UI;

            // floorButtonNumber 1 = Favorites virtual floor — HTML panels only. Dumb panels never
            // built out Favorites, so their button 1 is the first real floor (handled below).
            if (htmlUI && floorButtonNumber == 1)
            {
                manager.touchpanelZ[TPNumber].CurrentFloorNum = 0; // 0 = favorites sentinel
                ushort favCount = (ushort)FavoriteRooms.Count;
                manager.touchpanelZ[TPNumber]._HTMLContract.roomList.numberOfZones(
                    (sig, wh) => sig.UShortValue = favCount);
                manager.touchpanelZ[TPNumber].floorButtonFB(floorButtonNumber);
                manager.touchpanelZ[TPNumber].SubscribeToFavoritesRoomStatusEvents();
                UpdateFavoritesRoomList(TPNumber);
                return;
            }

            // Real floors. favOffset = 2 on HTML (button 1 = Favorites, so IncludedFloors[button-2]),
            // 1 on dumb panels (no Favorites, so IncludedFloors[button-1]).
            ushort favOffset = htmlUI ? (ushort)2 : (ushort)1;
            ushort currentFloor = 1;
            if (floorButtonNumber >= favOffset)
            {
                currentFloor = this.manager.FloorScenarioZ[floorScenarioNum].IncludedFloors[floorButtonNumber - favOffset];
            }
            else if (this.manager.touchpanelZ[TPNumber].CurrentFloorNum > 0)
            {
                currentFloor = this.manager.touchpanelZ[TPNumber].CurrentFloorNum;
                floorButtonNumber = FloorButtonNumberToHighLight(TPNumber, currentFloor);
            }
            else
            {
                // First time / no floor set yet - default to first real floor
                if (manager.FloorScenarioZ[floorScenarioNum].IncludedFloors.Count > 0)
                    currentFloor = manager.FloorScenarioZ[floorScenarioNum].IncludedFloors[0];
                floorButtonNumber = favOffset; // first real floor button
            }
            if (manager.FloorScenarioZ[floorScenarioNum].IncludedFloors.Count > 1)
            {
                this.manager.touchpanelZ[TPNumber].CurrentFloorNum = currentFloor;
            }
            ushort currentNumberOfZones = (ushort)this.manager.Floorz[currentFloor].IncludedRooms.Count();
            if (manager.touchpanelZ[TPNumber].HTML_UI)
            {
                manager.touchpanelZ[TPNumber]._HTMLContract.roomList.numberOfZones(
                        (sig, wh) => sig.UShortValue = currentNumberOfZones);
            }
            else
            {
                manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[4].UShortInput[3].UShortValue = currentNumberOfZones;
            }
            manager.touchpanelZ[TPNumber].floorButtonFB(floorButtonNumber);
            manager.touchpanelZ[TPNumber].SubscribeToListOfRoomsStatusEvents(currentFloor);
            UpdateRoomListNameAndImage(TPNumber);//from SelectFloor
        }

        /// <summary>
        /// Pulls a room's live lights-off status straight off the active lighting EISC
        /// and refreshes LightStatusText. Called when (re)building the whole-house room
        /// list so the status text is correct even for rooms whose feedback digital never
        /// re-fired after an EISC reconnect (scenario-2 uses digital 1000+lightsID;
        /// scenario-1 uses digital lightsID). Rooms whose lights are ON drive a FALSE
        /// digital — the default state — which no longer generates a change event on
        /// reconnect, so relying on cached LightStatusText alone leaves them blank.
        /// </summary>
        internal void RefreshRoomLightsStatus(Room.RoomConfig room)
        {
            if (room == null || room.LightsID == 0 || room.Name.ToUpper() == "GLOBAL") return;

            if (lightingScenario2Control != null)
            {
                // Link down: keep what we have rather than reading every room as on. Either this
                // program has just loaded, or the lighting program is mid-load.
                if (lightingScenario2Control.RoomStatusLive)
                    room.LightsAreOff = lightingScenario2Control.GetRoomLightsAreOff(room.LightsID);
            }
            else if (lightingEISC != null)
                room.LightsAreOff = lightingEISC.BooleanOutput[room.LightsID].BoolValue;
        }

        /// <summary>The lighting program has finished reading every room, so read them all back.</summary>
        internal void RefreshAllRoomLightsStatus()
        {
            if (manager == null || manager.RoomZ == null) return;
            foreach (var room in manager.RoomZ)
            {
                RefreshRoomLightsStatus(room.Value);
            }
        }

        public void SelectWholeHouseFloor(ushort TPNumber, ushort floorButtonNumber)
        {
            ushort wholeHouseSubsystemScenarioNum = manager.touchpanelZ[TPNumber].HomePageScenario;
            ushort currentSubsystem = manager.touchpanelZ[TPNumber].CurrentSubsystemNumber;

            for (ushort i = 0; i < manager.WholeHouseSubsystemScenarioZ[wholeHouseSubsystemScenarioNum].WholeHouseSubsystems.Count; i++)
            {
                if (manager.WholeHouseSubsystemScenarioZ[wholeHouseSubsystemScenarioNum].WholeHouseSubsystems[i].SubsystemNumber == currentSubsystem)
                {
                    ushort floorNumber = manager.WholeHouseSubsystemScenarioZ[wholeHouseSubsystemScenarioNum].WholeHouseSubsystems[i].IncludedFloors[floorButtonNumber - 1];
                    manager.touchpanelZ[TPNumber].CurrentFloorNum = floorNumber;
                    manager.touchpanelZ[TPNumber].WholeHouseRoomList.Clear();
                    string subsystemName = manager.SubsystemZ[currentSubsystem].Name.ToUpper();
                    string subsystemIcon = manager.SubsystemZ[currentSubsystem].IconSerial;
                    string subsystemIconHTML = manager.SubsystemZ[currentSubsystem].IconHTML;

                    foreach (ushort roomNumber in manager.Floorz[floorNumber].IncludedRooms)
                    {
                        // Device-presence membership, shared with BuildWholeHouseRoomListFromSubsys so
                        // the close/rebuild list matches this floor list exactly. NOT filtered by the
                        // room's SubSystemScenario — that only governs the per-room controls menu.
                        if (RoomHasWholeHouseSubsystem(roomNumber, subsystemName))
                        {
                            manager.touchpanelZ[TPNumber].WholeHouseRoomList.Add(roomNumber);
                        }
                    }

                    ushort currentNumberOfZones = (ushort)manager.touchpanelZ[TPNumber].WholeHouseRoomList.Count;

                    if (manager.touchpanelZ[TPNumber].HTML_UI)
                    {
                        manager.touchpanelZ[TPNumber]._HTMLContract.WholeHouseZoneList.numberOfWholeHouseZones(
                                (sig, wh) => sig.UShortValue = currentNumberOfZones);
                    }
                    else if (!manager.touchpanelZ[TPNumber].Type.ToUpper().Contains("TSR"))//skip TSR-310's
                    {
                        manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[10].UShortInput[3].UShortValue = currentNumberOfZones;
                    }

                    for (ushort j = 0; j < currentNumberOfZones; j++)
                    {
                        ushort roomNumber = manager.touchpanelZ[TPNumber].WholeHouseRoomList[j];
                        var room = manager.RoomZ[roomNumber];
                        string roomName = room.Name;
                        string statusText = "";

                        if (subsystemName.Contains("CLIMATE") || subsystemName.Contains("HVAC"))
                        {
                            statusText = room.HVACStatusText ?? "";
                        }
                        else if (subsystemName.Contains("LIGHT"))
                        {
                            RefreshRoomLightsStatus(room);
                            statusText = room.LightStatusText ?? "";
                            CrestronConsole.PrintLine("Room {0} LightStatusText: {1}", room.Name, statusText);
                        }
                        else if ((subsystemName.Contains("SHADE") || subsystemName.Contains("DRAPE")) && shadesScenario2Control != null)
                        {
                            statusText = shadesScenario2Control.RoomShadeStatus(room.ShadesID);
                        }

                        ushort index = j;
                        string capturedRoomName = roomName;
                        string capturedStatusText = statusText;
                        string capturedIcon = subsystemIconHTML;

                        if (manager.touchpanelZ[TPNumber].HTML_UI)
                        {
                            manager.touchpanelZ[TPNumber]._HTMLContract.WholeHouseZone[index].HouseZoneName(
                                    (sig, wh) => sig.StringValue = capturedRoomName);
                            manager.touchpanelZ[TPNumber]._HTMLContract.WholeHouseZone[index].HouseZoneStatus(
                                    (sig, wh) => sig.StringValue = capturedStatusText);
                            manager.touchpanelZ[TPNumber]._HTMLContract.WholeHouseZone[index].HouseZoneIcon(
                                    (sig, wh) => sig.StringValue = capturedIcon);
                        }
                        else if (!manager.touchpanelZ[TPNumber].Type.ToUpper().Contains("TSR"))//skip TSR-310's
                        {
                            manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[10].StringInput[(ushort)(3 * j + 11)].StringValue = roomName;
                            manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[10].StringInput[(ushort)(3 * j + 12)].StringValue = statusText;
                            manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[10].StringInput[(ushort)(3 * j + 13)].StringValue = subsystemIcon;
                        }
                    }

                    CrestronConsole.PrintLine("SelectWholeHouseFloor TP-{0} floor{1} numZones{2}", TPNumber, floorNumber, currentNumberOfZones);
                    manager.touchpanelZ[TPNumber].floorButtonFB(floorButtonNumber);
                    manager.touchpanelZ[TPNumber].SubscribeToWholeHouseListEvents();

                    break;
                }
            }
        }

        public void SelectMusicFloor(ushort TPNumber, ushort floorButtonNumber)
        {
            ushort floorScenarioNum = manager.touchpanelZ[TPNumber].FloorScenario;
            ushort currentRoomNumber = manager.touchpanelZ[TPNumber].CurrentRoomNum;

            // floorButtonNumber 1 = Favorites (mirrors SelectFloor behavior)
            if (floorButtonNumber == 1)
            {
                manager.touchpanelZ[TPNumber].CurrentMusicFloorNum = 0; // 0 = favorites sentinel
                manager.touchpanelZ[TPNumber].musicFloorButtonFB(floorButtonNumber);
                UpdateMusicSharingPage(TPNumber, currentRoomNumber);
                if (manager.touchpanelZ[TPNumber].SrcSharingButtonFB)
                {
                    manager.touchpanelZ[TPNumber].SubscribeToMusicSharingChanges();
                }
                return;
            }

            // Real floors: button 2+ maps to IncludedFloors[button - 2]
            ushort currentFloor = 1;
            if (floorButtonNumber > 1)
            {
                currentFloor = this.manager.FloorScenarioZ[floorScenarioNum].IncludedFloors[floorButtonNumber - 2];
                manager.touchpanelZ[TPNumber].CurrentMusicFloorNum = currentFloor;
                manager.touchpanelZ[TPNumber].musicFloorButtonFB(floorButtonNumber);

                foreach (var rm in manager.Floorz[currentFloor].IncludedRooms)
                {
                    var room = manager.RoomZ[rm];
                    room.MusicVolume = room.MusicVolume;
                }

                UpdateMusicSharingPage(TPNumber, currentRoomNumber);
                if (manager.touchpanelZ[TPNumber].SrcSharingButtonFB)
                {
                    manager.touchpanelZ[TPNumber].SubscribeToMusicSharingChanges();
                }
            }
        }

        public void SelectOnlyFloor(ushort TPNumber)
        {
            ushort floorScenarioNum = manager.touchpanelZ[TPNumber].FloorScenario;
            if (manager.FloorScenarioZ[floorScenarioNum].IncludedFloors.Count == 1)
            {
                SelectFloor((ushort)(TPNumber), 2); // button 2 = first real floor (1 = Favorites)
            }
        }

        public void ToggleRoomFavorite(ushort TPNumber, ushort buttonIndex)
        {
            ushort currentFloor = manager.touchpanelZ[TPNumber].CurrentFloorNum;
            ushort roomNumber = 0;

            if (currentFloor == 0)
            {
                // On favorites floor - buttonIndex maps into FavoriteRooms
                if (buttonIndex < FavoriteRooms.Count)
                    roomNumber = FavoriteRooms[buttonIndex];
            }
            else
            {
                // On a real floor
                if (buttonIndex < manager.Floorz[currentFloor].IncludedRooms.Count)
                    roomNumber = manager.Floorz[currentFloor].IncludedRooms[buttonIndex];
            }

            if (roomNumber == 0) return;

            bool isFavorite;
            if (FavoriteRooms.Contains(roomNumber))
            {
                FavoriteRooms.Remove(roomNumber);
                isFavorite = false;
            }
            else
            {
                FavoriteRooms.Add(roomNumber);
                isFavorite = true;
            }

            ScheduleFavoritesSave();

            // Update heart feedback on ALL panels showing this room
            foreach (var kvp in manager.touchpanelZ)
            {
                var tp = kvp.Value;
                if (!tp.HTML_UI) continue;

                ushort tpFloor = tp.CurrentFloorNum;
                int roomIdx = -1;

                if (tpFloor == 0)
                {
                    // Favorites floor
                    roomIdx = FavoriteRooms.IndexOf(roomNumber);
                }
                else if (manager.Floorz.ContainsKey(tpFloor))
                {
                    roomIdx = manager.Floorz[tpFloor].IncludedRooms.IndexOf(roomNumber);
                }

                if (roomIdx >= 0)
                {
                    bool captured = isFavorite;
                    tp._HTMLContract.Room[roomIdx].zoneIsFavorite(
                        (sig, wh) => sig.BoolValue = captured);
                }
            }

            // If user unfavorited while on favorites floor, refresh that panel's list
            if (currentFloor == 0 && !isFavorite)
            {
                ushort favCount = (ushort)FavoriteRooms.Count;
                manager.touchpanelZ[TPNumber]._HTMLContract.roomList.numberOfZones(
                    (sig, wh) => sig.UShortValue = favCount);
                manager.touchpanelZ[TPNumber].SubscribeToFavoritesRoomStatusEvents();
                UpdateFavoritesRoomList(TPNumber);
            }
        }

        #endregion

        #region Zone Selection

        public void SelectZone(ushort TPNumber, ushort zoneListButtonNumber, bool selectDefaultSubsystem)
        {
            //VOLUME BINDING - only a Video/Audio selection may change these joins: videoEISC1.BooleanInput[(ushort)(ControlSystem.CurrentSubsystemIsAudioJoinBase + TPNumber)].BoolValue = false;
            //VOLUME BINDING - only a Video/Audio selection may change these joins: videoEISC1.BooleanInput[(ushort)(ControlSystem.CurrentSubsystemIsVideoJoinBase + TPNumber)].BoolValue = false;
            manager.touchpanelZ[TPNumber].CurrentSubsystemIsAudio = false;
            manager.touchpanelZ[TPNumber].CurrentSubsystemIsVideo = false;
            
            // Reset button feedback and page flip tracking when changing rooms to ensure proper updates
            manager.touchpanelZ[TPNumber].ResetVideoButtonFBTracking();
            manager.touchpanelZ[TPNumber].ResetMusicButtonFBTracking();
            manager.touchpanelZ[TPNumber].ResetVideoPageFlipTracking();
            manager.touchpanelZ[TPNumber].ResetMusicPageFlipTracking();
            
            ushort currentRoomNumber = 0;
            ushort previousRoomNumber = 0;
            if (manager.touchpanelZ[TPNumber].CurrentRoomNum > 0)
            {
                previousRoomNumber = manager.touchpanelZ[TPNumber].CurrentRoomNum;
            }
            if (zoneListButtonNumber > 0)
            {
                if (manager.touchpanelZ[TPNumber].CurrentFloorNum == 0)
                {
                    // Favorites virtual floor
                    int favIdx = zoneListButtonNumber - 1;
                    if (favIdx < FavoriteRooms.Count)
                        currentRoomNumber = FavoriteRooms[favIdx];
                }
                else
                {
                    currentRoomNumber = manager.Floorz[manager.touchpanelZ[TPNumber].CurrentFloorNum].IncludedRooms[zoneListButtonNumber - 1];
                }
                manager.touchpanelZ[TPNumber].CurrentRoomNum = currentRoomNumber;

                // The Alchemy relay only publishes to panels that are in a theater room, so a
                // panel entering one has been receiving nothing and needs the current state,
                // and one leaving needs its warming/cooling overlays cleared.
                if (alchemyRelay != null) alchemyRelay.OnPanelRoomChanged(TPNumber);
                if (lightingScenario2Control != null) lightingScenario2Control.OnTsrRoomChangedFireplace(TPNumber);
            }
            if (currentRoomNumber > 0)
            {
                if (manager.RoomZ[currentRoomNumber].CurrentDisplayNumber > 0)
                {
                    manager.touchpanelZ[TPNumber].CurrentDisplayNumber = manager.RoomZ[currentRoomNumber].CurrentDisplayNumber;
                }
                // 0 = follow the selected room; non-zero = this panel's menu is fixed.
                // See the matching comment in ControlSystem.cs StartupPanels.
                if (manager.touchpanelZ[TPNumber].ConfiguredSubSystemScenario == 0)
                {
                    manager.touchpanelZ[TPNumber].SubSystemScenario = manager.RoomZ[currentRoomNumber].SubSystemScenario;
                }
                ushort currentMusicSource = manager.RoomZ[currentRoomNumber].CurrentMusicSrc;

                if (currentMusicSource > 0)
                {
                    manager.touchpanelZ[TPNumber].UserInterface.StringInput[3].StringValue = manager.MusicSourceZ[currentMusicSource].Name;
                }
                manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[1009].BoolValue = manager.RoomZ[currentRoomNumber].MusicMuted;
                manager.touchpanelZ[TPNumber].UserInterface.UShortInput[2].UShortValue = manager.RoomZ[currentRoomNumber].MusicVolume;
                UpdateSubsystems(TPNumber);
                UpdateEquipIDsForSubsystems(TPNumber, currentRoomNumber);
                climateControl.SyncPanelToClimateZone(TPNumber);
                string imagePath;
                if (manager.touchpanelZ[TPNumber].HTML_UI)
                {
                    imagePath = (manager.touchpanelZ[TPNumber].IsConnectedRemotely)
                        ? string.Format("https://{0}:{1}/{2}", manager.ProjectInfoZ[0].DDNSAdress, httpsPort, manager.RoomZ[currentRoomNumber].ImageURL)
                        : string.Format("https://{0}:{1}/{2}", IPaddress, httpsPort, manager.RoomZ[currentRoomNumber].ImageURL);
                }
                else
                {
                    imagePath = (manager.touchpanelZ[TPNumber].IsConnectedRemotely)
                        ? string.Format("http://{0}:{1}/{2}", manager.ProjectInfoZ[0].DDNSAdress, httpPort, manager.RoomZ[currentRoomNumber].ImageURL)
                        : string.Format("http://{0}:{1}/{2}", IPaddress, httpPort, manager.RoomZ[currentRoomNumber].ImageURL);
                }
                //CrestronConsole.PrintLine("TP-{0} {1}", TPNumber, imagePath);
                manager.touchpanelZ[TPNumber].UserInterface.StringInput[5].StringValue = imagePath;
                ushort asrcScenarioNum = manager.RoomZ[currentRoomNumber].AudioSrcScenario;

                if (currentMusicSource == 0)
                {
                    musicSystemControl.UpdatePanelToMusicZoneOff(TPNumber);
                }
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
                        manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[6].UShortInput[4].UShortValue = numASrcs;
                    }
                    bool useAnalogModes = manager.touchpanelZ[TPNumber].UseAnalogModes;
                    if (useAnalogModes && numASrcs > 6)
                    {
                        for (ushort i = 0; i < 6; i++)
                        {
                            manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[(ushort)(541 + i)].BoolValue = true;//this enables 6 buttons
                        }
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
                            manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[6].StringInput[(ushort)(i + 11)].StringValue = BuildHTMLString(TPNumber, manager.MusicSourceZ[srcNum].Name, "26");
                            manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[6].StringInput[(ushort)(i + 2011)].StringValue = manager.MusicSourceZ[srcNum].IconSerial;
                        }
                        if (useAnalogModes)
                        {
                            manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[(ushort)(541 + i)].BoolValue = true;//this enables numAsrcs buttons
                            manager.touchpanelZ[TPNumber].UserInterface.UShortInput[(ushort)(i + 211)].UShortValue = manager.MusicSourceZ[srcNum].AnalogModeNumber;
                            manager.touchpanelZ[TPNumber].UserInterface.StringInput[(ushort)(i + 211)].StringValue = manager.MusicSourceZ[srcNum].Name;
                        }
                        if (srcNum == currentMusicSource)
                        {
                            manager.touchpanelZ[TPNumber].musicButtonFB((ushort)(i + 1));
                            manager.touchpanelZ[TPNumber].musicPageFlips(manager.MusicSourceZ[srcNum].FlipsToPageNumber, srcNum);
                        }
                    }
                }

                //CrestronConsole.PrintLine("current room {0} vsrcscenario {1}", manager.RoomZ[currentRoomNumber].Name, manager.RoomZ[currentRoomNumber].VideoSrcScenario);
                if (manager.RoomZ[currentRoomNumber].VideoSrcScenario > 0)
                {
                    videoSystemControl.UpdateTPVideoMenu(TPNumber);//from select zone
                }
                UpdateRoomOptions(TPNumber);
                videoSystemControl.UpdateDisplaysAvailableForSelection(TPNumber, currentRoomNumber);

                UpdateMusicSharingPage(TPNumber, currentRoomNumber);
                ushort configScenario = manager.RoomZ[currentRoomNumber].ConfigurationScenario;
                if (configScenario > 0 && manager.VideoConfigScenarioZ[configScenario].HasReceiver && manager.VideoConfigScenarioZ[configScenario].MusicThroughReceiver > 0 && !manager.VideoConfigScenarioZ[configScenario].ReceiverHasVolFB)
                {
                    manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[1000].BoolValue = false;
                }
                else
                {
                    manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[1000].BoolValue = true;
                }
                musicSystemControl.UpdateTPMusicMenu((ushort)(TPNumber));
                try
                {
                    manager.touchpanelZ[TPNumber].SubscribeToMusicMenuEvents(currentRoomNumber);
                }
                catch (System.Collections.Generic.KeyNotFoundException ex)
                {
                    CrestronConsole.PrintLine("Warning: Error in SubscribeToMusicMenuEvents for room {0}: {1}",
                        currentRoomNumber, ex.Message);
                }

                try
                {
                    manager.touchpanelZ[TPNumber].SubscribeToVideoMenuEvents(currentRoomNumber);
                }
                catch (System.Collections.Generic.KeyNotFoundException ex)
                {
                    CrestronConsole.PrintLine("Warning: Error in SubscribeToVideoMenuEvents for room {0}: {1}",
                        currentRoomNumber, ex.Message);
                }
                manager.touchpanelZ[TPNumber].SubscribeToRoomSubsystemEvents(currentRoomNumber, previousRoomNumber);

                ushort flipToSubsysNumOnSelect = manager.RoomZ[currentRoomNumber].OpenSubsysNumOnRmSelect;
                ushort currentSubsystemScenario = manager.RoomZ[currentRoomNumber].SubSystemScenario;
                if (selectDefaultSubsystem && manager.SubsystemScenarioZ[currentSubsystemScenario].IncludedSubsystems.Contains(flipToSubsysNumOnSelect) && manager.touchpanelZ[TPNumber].Type.ToUpper() != "CRESTRONAPP" && manager.touchpanelZ[TPNumber].Type.ToUpper() != "TSR310")
                {
                    SelectSubsystemPage(TPNumber, flipToSubsysNumOnSelect);
                }
            }
        }

        /// <summary>
        /// Whether a room belongs in the whole-house room list for the given subsystem, based on
        /// device presence (LightsID / ClimateID / ShadesID &gt; 0). Single source of truth for
        /// whole-house room membership: <see cref="SelectWholeHouseFloor"/> (floor button) and
        /// <see cref="BuildWholeHouseRoomListFromSubsys"/> (close/rebuild from the Home / whole-house
        /// context) both call it, so the list is identical on entry and on close.
        ///
        /// Deliberately does NOT filter by the room's SubSystemScenario. That scenario governs the
        /// per-room "room controls" subsystem menu (e.g. hiding the Climate button for one room) and
        /// is unrelated to whole-house access. The close-rebuild previously filtered on it, which
        /// wrongly dropped rooms that had a valid device but whose room-controls menu omitted the
        /// subsystem — the card count changed (e.g. 4 -> 1) when closing a climate/shades page.
        /// </summary>
        private bool RoomHasWholeHouseSubsystem(ushort roomNumber, string subsystemNameUpper)
        {
            var room = manager.RoomZ[roomNumber];
            if (subsystemNameUpper.Contains("LIGHT")) { return room.LightsID > 0; }
            if (subsystemNameUpper.Contains("CLIMATE") || subsystemNameUpper.Contains("HVAC")) { return room.ClimateID > 0; }
            if (subsystemNameUpper.Contains("SHADE") || subsystemNameUpper.Contains("DRAPE")) { return room.ShadesID > 0; }
            return true;
        }

        public void BuildWholeHouseRoomListFromSubsys(ushort TPNumber)
        {
            ushort subsystemNumber = manager.touchpanelZ[TPNumber].CurrentSubsystemNumber;
            ushort floorNumber = manager.touchpanelZ[TPNumber].CurrentFloorNum;

            if (subsystemNumber > 0 && floorNumber > 0)
            {
                var tp = manager.touchpanelZ[TPNumber];
                tp.WholeHouseRoomList.Clear();
                string subsystemName = manager.SubsystemZ[subsystemNumber].Name.ToUpper();
                foreach (ushort roomNumber in manager.Floorz[floorNumber].IncludedRooms)
                {
                    // Device-presence filter only (see RoomHasWholeHouseSubsystem). Matches
                    // SelectWholeHouseFloor so the list is identical on entry and on close/rebuild.
                    if (RoomHasWholeHouseSubsystem(roomNumber, subsystemName))
                    {
                        tp.WholeHouseRoomList.Add(roomNumber);
                    }
                }
            }
        }

        public void WholeHouseUpdateZoneList(ushort TPNumber)
        {
            if (logging) { CrestronConsole.PrintLine("&&& start WholeHouseUpdateZoneList TP-{0} {1}:{2}", TPNumber, DateTime.Now.Second, DateTime.Now.Millisecond); }
            BuildWholeHouseRoomListFromSubsys(TPNumber);
            manager.touchpanelZ[TPNumber].SubscribeToWholeHouseListEvents();
            if (logging) { CrestronConsole.PrintLine("&&& end WholeHouseUpdateZoneList TP-{0} {1}:{2}", TPNumber, DateTime.Now.Second, DateTime.Now.Millisecond); }
        }

        #endregion

        #region Room Page Updates

        public void UpdateRoomListNameAndImage(ushort TPNumber)
        {
            if (!manager.touchpanelZ.ContainsKey(TPNumber))
            {
                ErrorLog.Error("Error: Invalid TPNumber {0} in UpdateRoomListNameAndImage", TPNumber);
                CrestronConsole.PrintLine("Error: Invalid TPNumber {0} in UpdateRoomListNameAndImage", TPNumber);
                return;
            }

            ushort currentFloorNum = manager.touchpanelZ[TPNumber].CurrentFloorNum;
            if (currentFloorNum == 0 || !manager.Floorz.ContainsKey(currentFloorNum))
            {
                CrestronConsole.PrintLine("Error: Invalid floor {0} for TP-{1}", currentFloorNum, TPNumber);
                return;
            }

            ushort currentNumberOfZones = (ushort)this.manager.Floorz[currentFloorNum].IncludedRooms.Count();
            for (ushort i = 0; i < currentNumberOfZones; i++)
            {
                ushort zoneTemp = this.manager.Floorz[currentFloorNum].IncludedRooms[i];
                if (!manager.RoomZ.ContainsKey(zoneTemp))
                {
                    ErrorLog.Error("UpdateRoomsPageStatusText: Room {0} doesn't exist in RoomZ from TP-{1}", zoneTemp, TPNumber);
                    CrestronConsole.PrintLine("UpdateRoomsPageStatusText: Room {0} doesn't exist in RoomZ from TP-{1}", zoneTemp, TPNumber);
                    continue;
                }

                string imageUrl = manager.RoomZ[zoneTemp].ImageURL ?? "";
                string imagePath = "";

                if (!string.IsNullOrEmpty(imageUrl))
                {
                    if (manager.touchpanelZ[TPNumber].HTML_UI)
                    {
                        imagePath = HtmlRoomImagePath(TPNumber, imageUrl);
                        //CrestronConsole.PrintLine("TP-{0} UpdateRoomListNameAndImage HTML imagePath: {1}", TPNumber, imagePath);
                    }
                    else
                    {
                        imagePath = (manager.touchpanelZ[TPNumber].IsConnectedRemotely)
                            ? string.Format("http://{0}:{1}/{2}", manager.ProjectInfoZ[0].DDNSAdress ?? "", httpPort ?? "", imageUrl)
                            : string.Format("http://{0}:{1}/{2}", IPaddress ?? "", httpPort ?? "", imageUrl);
                    }
                }

                if (manager.touchpanelZ[TPNumber].HTML_UI)
                {
                    manager.touchpanelZ[TPNumber]._HTMLContract.Room[i].zoneName(
                            (sig, wh) => sig.StringValue = this.manager.RoomZ[zoneTemp].Name ?? "");
                    manager.touchpanelZ[TPNumber]._HTMLContract.Room[i].zoneImage(
                            (sig, wh) => sig.StringValue = imagePath);
                    bool isFav = FavoriteRooms.Contains(zoneTemp);
                    manager.touchpanelZ[TPNumber]._HTMLContract.Room[i].zoneIsFavorite(
                            (sig, wh) => sig.BoolValue = isFav);
                }
                else
                {
                    manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[4].StringInput[(ushort)(4 * i + 11)].StringValue = this.manager.RoomZ[zoneTemp].Name ?? "";
                    manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[4].StringInput[(ushort)(4 * i + 14)].StringValue = imagePath;
                    //CrestronConsole.PrintLine("TP-{0} UpdateRoomListNameAndImage zone{1} name{2} image{3}", TPNumber, zoneTemp, this.manager.RoomZ[zoneTemp].Name ?? "", imagePath);
                }
            }
        }

        /// <summary>
        /// Room image URL for HTML panels (room list and Favorites).
        ///   local  -> http://LAN-IP:httpPort/file
        ///   remote -> https://DDNS:httpsPort/file (the page also tries http://DDNS:8080 and :80)
        /// Proven 11-16-26 at 1527 Pontius with [IMG] logging from Crestron One on an iPhone:
        /// the page runs from file:// so plain http is allowed, and the app refuses every https
        /// image (the processor's self-signed cert), local or remote. Remote images only ever
        /// loaded through the http :8080 fallback. Favorites used https://LAN-IP and so never
        /// loaded locally. Do not "upgrade" local to https or DDNS - both were tried and fail.
        /// Locally Crestron One rewrites this URL to ch5-img-auth:// before the page sees it;
        /// the page JS must accept that. Full write-up: docs/RoomImagesTroubleshooting.md
        /// </summary>
        private string HtmlRoomImagePath(ushort TPNumber, string imageUrl)
        {
            return manager.touchpanelZ[TPNumber].IsConnectedRemotely
                ? string.Format("https://{0}:{1}/{2}", manager.ProjectInfoZ[0].DDNSAdress ?? "", httpsPort ?? "", imageUrl)
                : string.Format("http://{0}:{1}/{2}", IPaddress ?? "", httpPort ?? "", imageUrl);
        }

        public void UpdateFavoritesRoomList(ushort TPNumber)
        {
            for (ushort i = 0; i < FavoriteRooms.Count; i++)
            {
                ushort roomNum = FavoriteRooms[i];
                if (!manager.RoomZ.ContainsKey(roomNum)) continue;

                string imageUrl = manager.RoomZ[roomNum].ImageURL ?? "";
                string imagePath = "";
                if (!string.IsNullOrEmpty(imageUrl))
                {
                    if (manager.touchpanelZ[TPNumber].HTML_UI)
                    {
                        imagePath = HtmlRoomImagePath(TPNumber, imageUrl);
                    }
                    else
                    {
                        imagePath = (manager.touchpanelZ[TPNumber].IsConnectedRemotely)
                            ? string.Format("http://{0}:{1}/{2}", manager.ProjectInfoZ[0].DDNSAdress ?? "", httpPort ?? "", imageUrl)
                            : string.Format("http://{0}:{1}/{2}", IPaddress ?? "", httpPort ?? "", imageUrl);
                    }
                }

                if (manager.touchpanelZ[TPNumber].HTML_UI)
                {
                    ushort capturedI = i;
                    ushort capturedRoom = roomNum;
                    manager.touchpanelZ[TPNumber]._HTMLContract.Room[capturedI].zoneName(
                        (sig, wh) => sig.StringValue = manager.RoomZ[capturedRoom].Name ?? "");
                    manager.touchpanelZ[TPNumber]._HTMLContract.Room[capturedI].zoneImage(
                        (sig, wh) => sig.StringValue = imagePath);
                    manager.touchpanelZ[TPNumber]._HTMLContract.Room[capturedI].zoneIsFavorite(
                        (sig, wh) => sig.BoolValue = true);
                }
                else
                {
                    manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[4].StringInput[(ushort)(4 * i + 11)].StringValue = manager.RoomZ[roomNum].Name ?? "";
                    manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[4].StringInput[(ushort)(4 * i + 14)].StringValue = imagePath;
                }
            }
        }

        public void UpdateTPFloorNames(ushort TPNumber)
        {
            bool htmlUI = manager.touchpanelZ[TPNumber].HTML_UI;
            ushort floorScenarioNum = manager.touchpanelZ[TPNumber].FloorScenario;
            ushort realFloorCount = (ushort)manager.FloorScenarioZ[floorScenarioNum].IncludedFloors.Count;
            // HTML panels prepend a Favorites entry at position 1; dumb panels have no Favorites,
            // so their real floors start at position 1 with no shift.
            ushort favSlots = htmlUI ? (ushort)1 : (ushort)0;
            ushort totalFloors = (ushort)(realFloorCount + favSlots);

            if (htmlUI)
            {
                manager.touchpanelZ[TPNumber]._HTMLContract.FloorList.NumberOfFloors((sig, wh) => sig.UShortValue = totalFloors);
                // Index 0 = Favorites (HTML only)
                manager.touchpanelZ[TPNumber]._HTMLContract.FloorSelect[0].FloorName(
                    (sig, wh) => sig.StringValue = "Favorites");
            }
            else
            {
                manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[3].UShortInput[4].UShortValue = totalFloors;
            }

            // Real floors: shifted past Favorites on HTML (index 1+), from index 0 on dumb panels.
            for (ushort i = 0; i < realFloorCount; i++)
            {
                ushort displayIdx = (ushort)(i + favSlots);
                if (htmlUI)
                {
                    ushort capturedI = i;
                    manager.touchpanelZ[TPNumber]._HTMLContract.FloorSelect[displayIdx].FloorName(
                            (sig, wh) => sig.StringValue = manager.Floorz[manager.FloorScenarioZ[floorScenarioNum].IncludedFloors[capturedI]].Name);
                }
                else
                {
                    string floorName = string.Format(@"<FONT size=""26"">{0}</FONT>", manager.Floorz[manager.FloorScenarioZ[floorScenarioNum].IncludedFloors[i]].Name);
                    manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[3].StringInput[(ushort)(displayIdx + 11)].StringValue = floorName;
                    manager.touchpanelZ[TPNumber].UserInterface.SmartObjects[9].StringInput[(ushort)(displayIdx + 11)].StringValue = floorName;
                }
            }
        }

        #endregion

        #region Button Press Handlers

        public void PressCloseXButton(ushort TPNumber)
        {
            //CrestronConsole.PrintLine("TP-{0} closeX page{1}", TPNumber, manager.touchpanelZ[TPNumber].CurrentPageNumber);
            ushort currentRoomNum = manager.touchpanelZ[TPNumber].CurrentRoomNum;

            
            // userPress: the close X must always hide the player, whatever the duplicate-flip
            // state says, and the hide must reach the panel even if it matches the last one.
            manager.touchpanelZ[TPNumber].musicPageFlips(0, 0, true);
            manager.touchpanelZ[TPNumber].videoPageFlips(0);
            manager.touchpanelZ[TPNumber].SleepFormatLiftMenu("CLOSE", 0);
            manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[351].BoolValue = false;
            manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[998].BoolValue = false;
            manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[999].BoolValue = false;
            manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[1002].BoolValue = false;
            manager.touchpanelZ[TPNumber].SrcSharingButtonFB = false;
            manager.touchpanelZ[TPNumber].CloseAllMusicMenus();
            if (manager.touchpanelZ[TPNumber].Type.ToUpper().Contains("TSR"))
            {
                return;
            }
            manager.touchpanelZ[TPNumber].CurrentSubsystemIsAudio = false;
            manager.touchpanelZ[TPNumber].subsystemPageFlips(0);

            if (manager.touchpanelZ[TPNumber].CurrentPageNumber == (ushort)TouchpanelUI.CurrentPageType.Home)
            {
                //subsystemEISC.UShortInput[(ushort)(TPNumber + 200)].UShortValue = (ushort)(300 + TPNumber);//TODO - this looks wrong - investigate it should update the EQUIPID for the subsystem
            }
            else
            {
                subsystemEISC.UShortInput[(ushort)(TPNumber + 200)].UShortValue = 0;//this disconnects the subsystem EQUIPID
            }
            if (manager.touchpanelZ[TPNumber].CurrentPageNumber > 0)
            {
                manager.touchpanelZ[TPNumber].CurrentPageNumber = 2;
                //VOLUME BINDING - only a Video/Audio selection may change these joins: videoEISC1.BooleanInput[(ushort)(ControlSystem.CurrentSubsystemIsVideoJoinBase + TPNumber)].BoolValue = false;//current subsystem is not video
                manager.touchpanelZ[TPNumber].CurrentSubsystemIsVideo = false;
                //VOLUME BINDING - only a Video/Audio selection may change these joins: videoEISC1.BooleanInput[(ushort)(ControlSystem.CurrentSubsystemIsAudioJoinBase + TPNumber)].BoolValue = false;//current subsystem is not audio
            }
            else
            {
                WholeHouseUpdateZoneList(TPNumber);
                SendSubsystemZonesPageNumber(TPNumber, true);
            }
        }

        public void RoomButtonPress(ushort TPNumber, bool TimedOut)
        {
            CrestronConsole.PrintLine("TP-{0} roomButtonPress", TPNumber);
            if (!manager.touchpanelZ.ContainsKey(TPNumber))
            {
                CrestronConsole.PrintLine("Error: touchpanelZ does not contain key: {0}", TPNumber);
                return;
            }
            // Only a REAL room selection counts as activity. TimedOut == true means we got here from
            // the idle timeout via GoToDefaultPage — resetting the timer on that path made the panel
            // re-arm its own idle timer from inside its own idle callback, so every panel configured
            // with defaultPage "room" looped forever: idle -> GoToDefaultPage -> RoomButtonPress ->
            // ResetIdleTimer -> idle, rebuilding its whole navigation once a minute with nobody
            // touching it. (Panels with defaultPage "home" were unaffected, because HomeButtonPress
            // never calls ResetIdleTimer — which is exactly why they were the only ones missing from
            // the endless console output.)
            if (!TimedOut) manager.touchpanelZ[TPNumber].ResetIdleTimer();
            manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[91].BoolValue = false;// whole house zone list
            manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[94].BoolValue = false;// whole house zone list WITH floors
            manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[50].BoolValue = false;// room list sub
            manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[51].BoolValue = false;// room list sub no floors
            manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[20].BoolValue = false;// close x zones of music are playing notification sub
            manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[21].BoolValue = false;
            manager.touchpanelZ[TPNumber].CloseAllMusicMenus();
            CloseHomePageAudioSource(TPNumber);
            manager.touchpanelZ[TPNumber].videoPageFlips(0);
            ushort currentRoom = 0;
            if (TimedOut) { currentRoom = manager.touchpanelZ[TPNumber].DefaultRoom; }
            else { currentRoom = manager.touchpanelZ[TPNumber].CurrentRoomNum; }
            if (currentRoom == 0)
            {
                CrestronConsole.PrintLine("Error: TP-{0} has no valid room assigned (currentRoom=0)", TPNumber);
                HomeButtonPress(TPNumber);
                return;
            }

            if (!manager.RoomZ.ContainsKey(currentRoom))
            {
                CrestronConsole.PrintLine("Error: Room {0} does not exist in RoomZ for TP-{1}", currentRoom, TPNumber);
                HomeButtonPress(TPNumber);
                return;
            }
            ushort floorNumber = FindOutWhichFloorThisRoomIsOn(TPNumber, currentRoom);
            CrestronConsole.PrintLine("TP-{0} room={1} floorNumber={2} floorScenario={3}",
                TPNumber, currentRoom, floorNumber, manager.touchpanelZ[TPNumber].FloorScenario);

            if (floorNumber == 0)
            {
                CrestronConsole.PrintLine("Error: Could not find floor for room {0} in floorScenario {1} for TP-{2}",
                    currentRoom, manager.touchpanelZ[TPNumber].FloorScenario, TPNumber);
                HomeButtonPress(TPNumber);
                return;
            }

            if (!manager.Floorz.ContainsKey(floorNumber))
            {
                CrestronConsole.PrintLine("Error: Floorz does not contain key: {0}", floorNumber);
                HomeButtonPress(TPNumber);
                return;
            }

            if (!manager.Floorz[floorNumber].IncludedRooms.Contains(currentRoom))
            {
                CrestronConsole.PrintLine("Error: Floor {0} does not include room {1}", floorNumber, currentRoom);
                HomeButtonPress(TPNumber);
                return;
            }
            ushort zoneButtonNumber = (ushort)(manager.Floorz[floorNumber].IncludedRooms.IndexOf(currentRoom) + 1);
            manager.touchpanelZ[TPNumber].CurrentPageNumber = (ushort)TouchpanelUI.CurrentPageType.RoomSubsystemList;
            //VOLUME BINDING - only a Video/Audio selection may change these joins: videoEISC1.BooleanInput[(ushort)(ControlSystem.CurrentSubsystemIsAudioJoinBase + TPNumber)].BoolValue = false;
            //VOLUME BINDING - only a Video/Audio selection may change these joins: videoEISC1.BooleanInput[(ushort)(ControlSystem.CurrentSubsystemIsVideoJoinBase + TPNumber)].BoolValue = false;
            manager.touchpanelZ[TPNumber].CurrentSubsystemIsVideo = false;
            manager.touchpanelZ[TPNumber].CurrentFloorNum = floorNumber;

            //CrestronConsole.PrintLine("TP-{0} calling SelectFloor", TPNumber);
            try
            {
                SelectFloor(TPNumber, 0);
                //CrestronConsole.PrintLine("TP-{0} SelectFloor completed", TPNumber);
            }
            catch (Exception ex)
            {
                CrestronConsole.PrintLine("TP-{0} SelectFloor failed: {1}", TPNumber, ex.Message);
                return;
            }

            //CrestronConsole.PrintLine("TP-{0} calling SelectZone", TPNumber);
            try
            {
                SelectZone(TPNumber, zoneButtonNumber, TimedOut);
                //CrestronConsole.PrintLine("TP-{0} SelectZone completed", TPNumber);
            }
            catch (Exception ex)
            {
                CrestronConsole.PrintLine("TP-{0} SelectZone failed: {1}", TPNumber, ex.Message);
                return;
            }

            //CrestronConsole.PrintLine("TP-{0} setting BooleanInput[100] to TRUE", TPNumber);
            manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[100].BoolValue = true;
            //CrestronConsole.PrintLine("TP-{0} BooleanInput[100] is now: {1}", TPNumber, manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[100].BoolValue);

            // Re-bind the volume to its equipment. SelectZone above skips SelectSubsystemPage for
            // TSR310, so on this path (notably the idle timeout) nothing re-establishes the
            // subsystem EquipID and the panel is left bound to whatever the last flip left behind.
            // The hard volume keys keep working from any page, so the binding has to as well.
            UpdateVolumeSubsystemFlags(TPNumber);
            SyncPanelToVideoVolume(TPNumber);
            SyncPanelToVideoMute(TPNumber);
        }

        public void RoomListButtonPress(ushort TPNumber)
        {
            manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[91].BoolValue = false;
            manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[94].BoolValue = false;
            CloseHomePageAudioSource(TPNumber);
            manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[20].BoolValue = false;// close x zones of music are playing notification sub
            manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[21].BoolValue = false;
            manager.touchpanelZ[TPNumber].CloseAllMusicMenus();
            manager.touchpanelZ[TPNumber].CurrentPageNumber = (ushort)TouchpanelUI.CurrentPageType.RoomList;
            //VOLUME BINDING - only a Video/Audio selection may change these joins: videoEISC1.BooleanInput[(ushort)(ControlSystem.CurrentSubsystemIsAudioJoinBase + TPNumber)].BoolValue = false;
            manager.touchpanelZ[TPNumber].CurrentSubsystemIsAudio = false;
            manager.touchpanelZ[TPNumber].videoPageFlips(0);
            if (manager.FloorScenarioZ[manager.touchpanelZ[TPNumber].FloorScenario].IncludedFloors.Count > 1)
            {
                UpdateTPFloorNames(TPNumber);
            }

            //VOLUME BINDING - only a Video/Audio selection may change these joins: videoEISC1.BooleanInput[(ushort)(ControlSystem.CurrentSubsystemIsVideoJoinBase + TPNumber)].BoolValue = false;
            manager.touchpanelZ[TPNumber].CurrentSubsystemIsVideo = false;
            manager.touchpanelZ[TPNumber].subsystemPageFlips(1000);

            SelectFloor(TPNumber, 0);
            subsystemEISC.BooleanInput[(ushort)(TPNumber + 200)].BoolValue = false;

            // The two subsystem-flag clears above are page state. The volume binding is not — restore
            // it to the last selected subsystem so the hard keys keep working from the room list.
            UpdateVolumeSubsystemFlags(TPNumber);
        }
        public void CloseHomePageAudioSource(ushort TPNumber)
        {
            if (manager.touchpanelZ[TPNumber].CurrentPageNumber != (ushort)TouchpanelUI.CurrentPageType.Home)
            {
                return;
            }
            manager.touchpanelZ[TPNumber].ClearMusicSourcePage();
        }
        /// <summary>
        /// Navigate a panel to its configured default page. Used at program start, on
        /// panel reconnect (StartupPanel), and on the idle timeout.
        ///   defaultPage "room" → the default room's subsystem list (falls back to home
        ///                        when no default room is set);
        ///   defaultPage "home" → whole-house subsystems page;
        ///   unset (legacy)     → startup: room page when a default room is set, else home;
        ///                        idle: always home.
        /// </summary>
        public void GoToDefaultPage(ushort TPNumber, bool atStartup)
        {
            if (!manager.touchpanelZ.ContainsKey(TPNumber)) return;
            var tp = manager.touchpanelZ[TPNumber];
            string pref = tp.DefaultPage ?? "";
            bool goRoom;
            if (pref == "room") goRoom = tp.DefaultRoom > 0;
            else if (pref == "home") goRoom = false;
            else goRoom = atStartup && tp.DefaultRoom > 0; // legacy behavior when not configured
            if (goRoom) RoomButtonPress(TPNumber, true);
            else HomeButtonPress(TPNumber);
        }

        public void HomeButtonPress(ushort TPNumber)
        {
            CrestronConsole.PrintLine("TP-{0} homebuttonpress", TPNumber);
            // Going home means the panel no longer needs any per-room/per-view subscriptions.
            // Release them all (keeps only the home-page music status subscriptions). This is the
            // main lever for a large idle fleet — idle panels return here and drop their handlers.
            manager.touchpanelZ[TPNumber].ReleaseTransientSubscriptions();
            if (manager.touchpanelZ[TPNumber].Type != "Tsr310" && manager.touchpanelZ[TPNumber].Type != "HR310")
            {
                ushort homePageScenario = manager.touchpanelZ[TPNumber].HomePageScenario;
                string homeImagePath;
                if (manager.touchpanelZ[TPNumber].HTML_UI)
                {
                    homeImagePath = (manager.touchpanelZ[TPNumber].IsConnectedRemotely)
                        ? string.Format("https://{0}:{1}/HOME.JPG", manager.ProjectInfoZ[0].DDNSAdress, httpsPort)
                        : string.Format("https://{0}:{1}/HOME.JPG", IPaddress, httpsPort);
                }
                else
                {
                    homeImagePath = (manager.touchpanelZ[TPNumber].IsConnectedRemotely)
                        ? string.Format("http://{0}:{1}/HOME.JPG", manager.ProjectInfoZ[0].DDNSAdress, httpPort)
                        : string.Format("http://{0}:{1}/HOME.JPG", IPaddress, httpPort);
                }
                CloseHomePageAudioSource(TPNumber);
                // Close the initiate-music menus if Home was pressed while the source picker
                // (ChangeGroupSrcShowJoin 1503) or the add-rooms list (AddToGroupShowJoin 1500) was
                // open. Clear InitiateMusicMode FIRST so CloseAddToGroupMenu does not chain into the
                // S2 page (BooleanInput[21]) — Home must land on the home page, not homeMusicControlS2.
                // HTML-only: these menus exist only on HTML panels, and CloseChangeGroupSourceMenu
                // touches _HTMLContract (null on dumb panels). Calling it unconditionally threw and
                // aborted HomeButtonPress before the go-home flip, so Home did nothing on dumb panels.
                if (manager.touchpanelZ[TPNumber].HTML_UI)
                {
                    manager.touchpanelZ[TPNumber].InitiateMusicMode = false;
                    CloseAddToGroupMenu(TPNumber);
                    CloseChangeGroupSourceMenu(TPNumber);
                }
                CrestronConsole.PrintLine("TP-{0} HomeButtonPress number of active music rooms: {1}", TPNumber, musicSystemControl.ActiveMusicRoomsList.Count);
                manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[20].BoolValue = !manager.touchpanelZ[TPNumber].HTML_UI && musicSystemControl.ActiveMusicRoomsList.Count > 0;
                //subsystemEISC.UShortInput[(ushort)(TPNumber + 200)].UShortValue = (ushort)(300 + TPNumber);//TODO - this looks wrong - investigate it should update the EQUIPID for the subsystem
                quickActionControl.RefreshQuickAction(TPNumber);//from home button press
                manager.touchpanelZ[TPNumber].UserInterface.StringInput[5].StringValue = homeImagePath;
                for (ushort i = 0; i < 10; i++)
                {
                    manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[(ushort)(i + 91)].BoolValue = false;
                }
                manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[50].BoolValue = false;
                manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[51].BoolValue = false;
                // Show the whole-house home page. The interactive Home button sets this in
                // HandleHomeButton AFTER calling us, but programmatic callers (idle timeout via
                // GoToDefaultPage, startup/reconnect page-ready pull, and the RoomButtonPress
                // error fallbacks) reach HomeButtonPress directly. Without join 11 the home
                // content is filled but pageSlideAnimations.js never slides the page in, leaving
                // an HTML panel blank (e.g. idle-timeout from a subsystem page -> empty screen).
                // Setting it here covers every go-home path; HandleHomeButton's set is now a
                // harmless no-op. Join 12 mirrors the interactive path's home/room nav state.
                manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[11].BoolValue = true;
                manager.touchpanelZ[TPNumber].UserInterface.BooleanInput[12].BoolValue = false;
                manager.touchpanelZ[TPNumber].subsystemPageFlips(10000);
                UpdateSubsystemListSelectedFeedback(TPNumber, 0);//home: no room subsystem is selected any more
                //VOLUME BINDING - only a Video/Audio selection may change these joins: videoEISC1.BooleanInput[(ushort)(ControlSystem.CurrentSubsystemIsVideoJoinBase + TPNumber)].BoolValue = false;
                manager.touchpanelZ[TPNumber].CurrentSubsystemIsVideo = false;
                manager.touchpanelZ[TPNumber].CurrentPageNumber = 0;
                // CurrentSubsystemIsVideo just went false, but the volume buttons still ramp video
                // (that target is room-level and sticky). Re-pull analog 1 so the home page volume
                // bar shows the live level instead of whatever it held when we left the video page.
                UpdateVolumeSubsystemFlags(TPNumber);
                SyncPanelToVideoVolume(TPNumber);
                SyncPanelToVideoMute(TPNumber);
                if (homePageScenario > 0 && homePageScenario <= this.config.RoomConfig.WholeHouseSubsystemScenarios.Length)
                {
                    updateSubsystemListSmartObject(TPNumber, true);//from home button
                }
            }
        }

        #endregion
    }
}
