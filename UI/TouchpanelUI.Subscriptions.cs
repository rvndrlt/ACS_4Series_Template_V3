//-----------------------------------------------------------------------
// <copyright file="TouchpanelUI.Subscriptions.cs" company="Crestron">
//     Copyright (c) Crestron Electronics. All rights reserved.
// </copyright>
//-----------------------------------------------------------------------
using System;
using System.Linq;
using ACS_4Series_Template_V3.Room;
using Crestron.SimplSharp;
using Crestron.SimplSharpPro.CrestronThread;

namespace ACS_4Series_Template_V3.UI
{
    /// <summary>
    /// Event subscription handling for TouchpanelUI
    /// </summary>
    public partial class TouchpanelUI
    {
        // Media player handler tracking — prevents duplicate subscriptions on reconnect
        private EventHandler<Ch5_Sample_Contract.UIEventArgs> _mpCrpcTxHandler;
        private EventHandler<Ch5_Sample_Contract.UIEventArgs> _mpMessageTxHandler;
        private Crestron.SimplSharpPro.DeviceSupport.SigEventHandler _mpVolumeEiscHandler;

        #region Volume/Mute Subscriptions
        public void UnsubscribeTouchpanelFromAllVolMuteChanges()
        {
            foreach (var kvp in this.MuteChangeHandlers)
            {
                var room = kvp.Key;
                var handler = kvp.Value;
                room.MusicMutedChanged -= handler;
            }
            this.MuteChangeHandlers.Clear();

            foreach (var kvp in this.VolumeChangeHandlers)
            {
                var room = kvp.Key;
                var handler = kvp.Value;
                room.MusicVolumeChanged -= handler;
            }
            this.VolumeChangeHandlers.Clear();
        }
        #endregion

        #region Room Subsystem Subscriptions
        /// <summary>
        /// Subscribes to status events of the subsystems available for the current room
        /// </summary>
        public void SubscribeToRoomSubsystemEvents(ushort roomNumber, ushort previousRoom)
        {
            // Tear down the previous room's subsystem-button subscriptions. The scope tracker holds
            // the exact inverse of every '+=' done below, so this removes them from whatever rooms
            // they were attached to regardless of which room is "current".
            ClearScope("subsystem");

            if (_parent.manager == null)
            {
                CrestronConsole.PrintLine("_parent.manager is null.");
                return;
            }

            if (!_parent.manager.RoomZ.ContainsKey(roomNumber))
            {
                CrestronConsole.PrintLine($"Room {roomNumber} does not exist in RoomZ.");
                return;
            }

            RoomConfig room = _parent.manager.RoomZ[roomNumber];
            ushort subsystemScenario = room.SubSystemScenario;

            if (!_parent.manager.SubsystemScenarioZ.ContainsKey(subsystemScenario))
            {
                CrestronConsole.PrintLine($"Subsystem scenario {subsystemScenario} does not exist for room {roomNumber}. Subscription aborted.");
                return;
            }

            ushort numSubsystems = (ushort)_parent.manager.SubsystemScenarioZ[subsystemScenario].IncludedSubsystems.Count;

            for (ushort i = 0; i < numSubsystems; i++)
            {
                ushort capturedIndex = i;
                ushort capturedRoomNumber = roomNumber; // Capture room number for closure
                string subName = _parent.manager.SubsystemZ[_parent.manager.SubsystemScenarioZ[subsystemScenario].IncludedSubsystems[i]].Name;

                // Per-subsystem isolation. ClearScope() above has ALREADY torn down the previous
                // room's subscriptions, so anything that throws in here used to abandon the rest of
                // the loop and leave the panel with no subscriptions and no status writes at all —
                // every button from this index on kept whatever text the PREVIOUS room had left in
                // those serials. That is why a single bad subsystem presented as "the whole list is
                // blank" or "the statuses belong to the room I was in before", with nothing in the
                // console pointing at the actual culprit. One subsystem failing must cost only that
                // subsystem, and it must say so.
                try
                {
                    if (subName.Contains("Climate") || subName.Contains("HVAC"))
                    {
                        SubscribeToClimateSubsystem(room, capturedIndex, capturedRoomNumber);
                    }
                    else if (subName.ToUpper().Contains("LIGHT"))
                    {
                        SubscribeToLightSubsystem(room, capturedIndex, capturedRoomNumber);
                    }
                    else if (subName.ToUpper().Contains("SHADE") || subName.ToUpper().Contains("DRAPE"))
                    {
                        SubscribeToShadeSubsystem(room, capturedIndex, capturedRoomNumber);
                    }
                    else if (subName.ToUpper().Contains("AUDIO") || subName.ToUpper().Contains("MUSIC"))
                    {
                        SubscribeToAudioSubsystem(room, capturedIndex, capturedRoomNumber);
                    }
                    else if (subName.ToUpper().Contains("VIDEO") || subName.ToUpper().Contains("WATCH"))
                    {
                        SubscribeToVideoSubsystem(room, capturedIndex, capturedRoomNumber);
                    }
                    else if (subName.ToUpper().Contains("FIREPLACE"))
                    {
                        SubscribeToFireplaceSubsystem(room, capturedIndex, capturedRoomNumber);
                    }
                    else if (subName.ToUpper().Contains("HEATER"))
                    {
                        SubscribeToHeaterSubsystem(room, capturedIndex, capturedRoomNumber);
                    }
                    else
                    {
                        SetSubsystemStatus(capturedIndex, "");
                    }
                }
                catch (Exception ex)
                {
                    string msg = string.Format(
                        "SUBSYSTEM SUBSCRIBE FAILED: TP-{0} room {1} index {2} subsystem '{3}' -> {4}: {5}",
                        this.Number, roomNumber, capturedIndex, subName, ex.GetType().Name, ex.Message);
                    // Console for whoever is watching a session, ErrorLog so it SURVIVES: this
                    // class of failure is usually a bad config value, and it is invisible to anyone
                    // who was not connected to the console at the moment it happened.
                    CrestronConsole.PrintLine(msg + "\r\n" + ex.StackTrace);
                    ErrorLog.Error(msg);
                    // Blank this one button rather than leaving the previous room's text stranded
                    // on it, and keep going so the remaining subsystems still get wired up.
                    try { SetSubsystemStatus(capturedIndex, ""); } catch { }
                }
            }
        }

        private void SetSubsystemStatus(ushort index, string status)
        {
            // Never hand a null to a StringInput/contract sig — it throws, and every caller of
            // this runs inside the un-try/catch'd subsystem loop in SubscribeToRoomSubsystemEvents,
            // so ONE null blanks every subsystem button from that index onward.
            status = status ?? string.Empty;

            if (this.HTML_UI)
            {
                this._HTMLContract.SubsystemButton[index].SubsystemStatus((sig, wh) => sig.StringValue = status);
            }
            else if (!this.Type.ToUpper().Contains("TSR"))//skip TSR-310's
            {
                this.UserInterface.SmartObjects[2].StringInput[(ushort)(3 * index + 12)].StringValue = status;
            }
        }

        private void SubscribeToClimateSubsystem(RoomConfig room, ushort index, ushort expectedRoomNumber)
        {
            SetSubsystemStatus(index, this.HTML_UI ? room.HVACStatusTextPlain : room.HVACStatusText);

            Action<ushort, string> subscription = (rNumber, status) =>
            {
                // Only update if this is still for our current room
                if (rNumber == expectedRoomNumber && this.CurrentRoomNum == expectedRoomNumber)
                {
                    if (this.HTML_UI)
                    {
                        this._HTMLContract.SubsystemButton[index].SubsystemStatus((sig, wh) => sig.StringValue = room.HVACStatusTextPlain);
                    }
                    else if (!this.Type.ToUpper().Contains("TSR"))//skip TSR-310's
                    {
                        this.UserInterface.SmartObjects[2].StringInput[(ushort)(3 * index + 12)].StringValue = status;
                    }
                }
            };
            room.HVACStatusChanged += subscription;
            TrackSubscription("subsystem", () => room.HVACStatusChanged -= subscription);
        }

        private void SubscribeToLightSubsystem(RoomConfig room, ushort index, ushort expectedRoomNumber)
        {
            // Same reason as SubscribeWholeHouseToLights: a lights-on room raises no event of its
            // own, so the cached text can still be blank when the panel arrives here.
            _parent.RefreshRoomLightsStatus(room);
            SetSubsystemStatus(index, room.LightStatusText);

            Action<ushort, string> subscription = (rNumber, status) =>
            {
                // Only update if this is still for our current room
                if (rNumber == expectedRoomNumber && this.CurrentRoomNum == expectedRoomNumber)
                {
                    if (this.HTML_UI)
                    {
                        this._HTMLContract.SubsystemButton[index].SubsystemStatus((sig, wh) => sig.StringValue = status);
                    }
                    else if (!this.Type.ToUpper().Contains("TSR"))//skip TSR-310's
                    {
                        this.UserInterface.SmartObjects[2].StringInput[(ushort)(3 * index + 12)].StringValue = status;
                    }
                }
            };
            room.LightStatusChanged += subscription;
            TrackSubscription("subsystem", () => room.LightStatusChanged -= subscription);
        }

        private void SubscribeToAudioSubsystem(RoomConfig room, ushort index, ushort expectedRoomNumber)
        {
            SetSubsystemStatus(index, room.MusicStatusTextOff);

            Action<ushort, string> subscription = (rNumber, status) =>
            {
                // Only update if this is still for our current room
                if (rNumber == expectedRoomNumber && this.CurrentRoomNum == expectedRoomNumber)
                {
                    if (this.HTML_UI)
                    {
                        this._HTMLContract.SubsystemButton[index].SubsystemStatus((sig, wh) => sig.StringValue = status);
                    }
                    else if (!this.Type.ToUpper().Contains("TSR"))//skip TSR-310's
                    {
                        this.UserInterface.SmartObjects[2].StringInput[(ushort)(3 * index + 12)].StringValue = status;
                    }
                }
            };

            Action<ushort, ushort, ushort, string, ushort> musicSourceUpdateHandler =
                (musicSrc, flipsToPage, equipID, name, buttonNum) =>
                {
                    // Only update if this is still for our current room
                    if (this.CurrentRoomNum == expectedRoomNumber)
                    {
                        this.UserInterface.StringInput[3].StringValue = name;
                        this.musicButtonFB(buttonNum);
                        CrestronConsole.PrintLine("Music source name updated to: {0} for room {1}", name, expectedRoomNumber);
                    }
                };

            EventHandler currentRoomVolumeHandler = (sender, e) =>
            {
                // Only update if this is still for our current room
                if (this.CurrentRoomNum == expectedRoomNumber)
                {
                    this.UserInterface.UShortInput[2].UShortValue = room.MusicVolume;
                }
            };

            this.UserInterface.UShortInput[2].UShortValue = room.MusicVolume;

            if (room.CurrentMusicSrc > 0 && _parent.manager.MusicSourceZ.ContainsKey(room.CurrentMusicSrc))
            {
                ushort asrcScenarioNum = room.AudioSrcScenario;
                ushort buttonNum = 0;

                if (_parent.manager.AudioSrcScenarioZ.ContainsKey(asrcScenarioNum))
                {
                    ushort numSrcs = (ushort)_parent.manager.AudioSrcScenarioZ[asrcScenarioNum].IncludedSources.Count;
                    for (ushort j = 0; j < numSrcs; j++)
                    {
                        ushort srcNum = _parent.manager.AudioSrcScenarioZ[asrcScenarioNum].IncludedSources[j];
                        if (srcNum == room.CurrentMusicSrc)
                        {
                            buttonNum = (ushort)(j + 1);
                            break;
                        }
                    }
                }

                this.UserInterface.StringInput[3].StringValue = _parent.manager.MusicSourceZ[room.CurrentMusicSrc].Name;
                this.musicButtonFB(buttonNum);
            }
            else
            {
                this.UserInterface.StringInput[3].StringValue = "Off";
                this.musicButtonFB(0);
            }

            room.MusicStatusTextOffChanged += subscription;
            TrackSubscription("subsystem", () => room.MusicStatusTextOffChanged -= subscription);

            room.MusicSrcStatusChanged += musicSourceUpdateHandler;
            TrackSubscription("subsystem", () => room.MusicSrcStatusChanged -= musicSourceUpdateHandler);

            room.MusicVolumeChanged += currentRoomVolumeHandler;
            TrackSubscription("subsystem", () => room.MusicVolumeChanged -= currentRoomVolumeHandler);
        }

        private void SubscribeToVideoSubsystem(RoomConfig room, ushort index, ushort expectedRoomNumber)
        {
            SetSubsystemStatus(index, room.VideoStatusTextOff);

            Action<ushort, string> subscription = (rNumber, status) =>
            {
                // Only update if this is still for our current room
                if (rNumber == expectedRoomNumber && this.CurrentRoomNum == expectedRoomNumber)
                {
                    if (this.HTML_UI)
                    {
                        this._HTMLContract.SubsystemButton[index].SubsystemStatus((sig, wh) => sig.StringValue = status);
                    }
                    else if (!this.Type.ToUpper().Contains("TSR"))//skip TSR-310's
                    {
                        this.UserInterface.SmartObjects[2].StringInput[(ushort)(3 * index + 12)].StringValue = status;
                    }
                }
            };
            room.VideoStatusTextOffChanged += subscription;
            TrackSubscription("subsystem", () => room.VideoStatusTextOffChanged -= subscription);
        }

        private void SubscribeToShadeSubsystem(RoomConfig room, ushort index, ushort expectedRoomNumber)
        {
            var shades = _parent.shadesScenario2Control;
            if (shades == null)
            {
                SetSubsystemStatus(index, "");
                return;
            }

            SetSubsystemStatus(index, shades.RoomShadeStatus(room.ShadesID));
            if (shades.SummaryLogging)
                CrestronConsole.PrintLine("ShadesS2: TP-{0} subscribed, room {1} button {2}: \"{3}\"",
                    this.Number, expectedRoomNumber, index, shades.RoomShadeStatus(room.ShadesID));

            Action subscription = () =>
            {
                // Only update if this is still for our current room
                if (this.CurrentRoomNum == expectedRoomNumber)
                {
                    string status = shades.RoomShadeStatus(room.ShadesID);
                    if (shades.SummaryLogging)
                        CrestronConsole.PrintLine("ShadesS2: TP-{0} room {1} button {2} <- \"{3}\"{4}",
                            this.Number, expectedRoomNumber, index, status,
                            !this.HTML_UI && this.Type.ToUpper().Contains("TSR") ? " (TSR, not written)" : "");
                    SetSubsystemStatus(index, status);
                }
                else if (shades.SummaryLogging)
                {
                    CrestronConsole.PrintLine("ShadesS2: TP-{0} skipped - subscribed for room {1}, now on room {2}",
                        this.Number, expectedRoomNumber, this.CurrentRoomNum);
                }
            };
            shades.ShadeStatusChanged += subscription;
            TrackSubscription("subsystem", () => shades.ShadeStatusChanged -= subscription);
        }

        private void SubscribeToFireplaceSubsystem(RoomConfig room, ushort index, ushort expectedRoomNumber)
        {
            var lights = _parent.lightingScenario2Control;
            if (lights == null)
            {
                SetSubsystemStatus(index, "");
                return;
            }

            SetSubsystemStatus(index, lights.RoomFireplaceStatus(room));

            Action subscription = () =>
            {
                // Only update if this is still for our current room
                if (this.CurrentRoomNum == expectedRoomNumber)
                {
                    SetSubsystemStatus(index, lights.RoomFireplaceStatus(room));
                }
            };
            lights.FireplaceStatusChanged += subscription;
            TrackSubscription("subsystem", () => lights.FireplaceStatusChanged -= subscription);
        }

        private void SubscribeToHeaterSubsystem(RoomConfig room, ushort index, ushort expectedRoomNumber)
        {
            var lights = _parent.lightingScenario2Control;
            if (lights == null)
            {
                SetSubsystemStatus(index, "");
                return;
            }

            SetSubsystemStatus(index, lights.RoomHeaterStatus(room));

            Action subscription = () =>
            {
                // Only update if this is still for our current room
                if (this.CurrentRoomNum == expectedRoomNumber)
                {
                    SetSubsystemStatus(index, lights.RoomHeaterStatus(room));
                }
            };
            lights.HeaterStatusChanged += subscription;
            TrackSubscription("subsystem", () => lights.HeaterStatusChanged -= subscription);
        }
        #endregion

        #region Room List Status Subscriptions
        /// <summary>
        /// Subscribe to events for list of rooms status
        /// </summary>
        public void SubscribeToFavoritesRoomStatusEvents()
        {
            if (_parent.manager == null)
            {
                CrestronConsole.PrintLine("_parent.manager is null.");
                return;
            }

            ClearRoomListSubscriptions();

            // Clear all room button status text first
            if (this.HTML_UI)
            {
                for (int i = 0; i < _HTMLContract.Room.Length; i++)
                {
                    int capturedIndex = i;
                    this._HTMLContract.Room[capturedIndex].zoneStatus1((sig, wh) => sig.StringValue = "");
                    this._HTMLContract.Room[capturedIndex].zoneStatus2((sig, wh) => sig.StringValue = "");
                }
            }
            else
            {
                for (ushort i = 0; i < 30; i++)
                {
                    this.UserInterface.SmartObjects[4].StringInput[(ushort)(4 * i + 12)].StringValue = "";
                    this.UserInterface.SmartObjects[4].StringInput[(ushort)(4 * i + 13)].StringValue = "";
                }
            }

            ushort subscriptionCounter = 0;
            for (ushort j = 0; j < _parent.FavoriteRooms.Count; j++)
            {
                ushort capturedRoomIndex = j;

                if (this.HTML_UI && capturedRoomIndex >= _HTMLContract.Room.Length)
                    continue;

                ushort roomNumber = _parent.FavoriteRooms[j];
                if (!_parent.manager.RoomZ.ContainsKey(roomNumber))
                    continue;

                RoomConfig room = _parent.manager.RoomZ[roomNumber];
                ushort subsystemScenario = room.SubSystemScenario;

                if (!_parent.manager.SubsystemScenarioZ.ContainsKey(subsystemScenario))
                    continue;

                ushort numSubsystems = (ushort)_parent.manager.SubsystemScenarioZ[subsystemScenario].IncludedSubsystems.Count;
                bool hasClimate = false;
                bool hasLightsMusicVideo = false;

                for (ushort i = 0; i < numSubsystems; i++)
                {
                    string subName = _parent.manager.SubsystemZ[_parent.manager.SubsystemScenarioZ[subsystemScenario].IncludedSubsystems[i]].Name;
                    if (subName.ToUpper().Contains("CLIMATE") || subName.ToUpper().Contains("HVAC"))
                    {
                        hasClimate = true;
                    }
                    if (subName.ToUpper().Contains("LIGHT") || subName.ToUpper().Contains("MUSIC") ||
                        subName.ToUpper().Contains("AUDIO") || subName.ToUpper().Contains("VIDEO"))
                    {
                        hasLightsMusicVideo = true;
                    }
                }

                if (hasClimate)
                {
                    SubscribeRoomListToClimate(room, capturedRoomIndex, ref subscriptionCounter);
                }

                if (hasLightsMusicVideo)
                {
                    SubscribeRoomListToStatus(room, capturedRoomIndex, ref subscriptionCounter);
                }
            }
        }

        public void SubscribeToListOfRoomsStatusEvents(ushort newFloorNumber)
        {
            if (_parent.manager == null)
            {
                CrestronConsole.PrintLine("_parent.manager is null.");
                return;
            }
            if (newFloorNumber == 0)
            {
                CrestronConsole.PrintLine("newFloorNumber is 0. Subscription aborted.");
                return;
            }

            ClearRoomListSubscriptions();

            // Clear all room button status text first
            if (this.HTML_UI)
            {
                for (int i = 0; i < _HTMLContract.Room.Length; i++)
                {
                    int capturedIndex = i;
                    this._HTMLContract.Room[capturedIndex].zoneStatus1((sig, wh) => sig.StringValue = "");
                    this._HTMLContract.Room[capturedIndex].zoneStatus2((sig, wh) => sig.StringValue = "");
                }
            }
            else
            {
                for (ushort i = 0; i < 30; i++)
                {
                    this.UserInterface.SmartObjects[4].StringInput[(ushort)(4 * i + 12)].StringValue = "";
                    this.UserInterface.SmartObjects[4].StringInput[(ushort)(4 * i + 13)].StringValue = "";
                }
            }

            ushort subscriptionCounter = 0;
            for (ushort j = 0; j < _parent.manager.Floorz[newFloorNumber].IncludedRooms.Count; j++)
            {
                ushort capturedRoomIndex = j;

                if (this.HTML_UI && capturedRoomIndex >= _HTMLContract.Room.Length)
                {
                    CrestronConsole.PrintLine("Room index {0} exceeds roomButton array length {1}", capturedRoomIndex, _HTMLContract.Room.Length);
                    continue;
                }

                ushort roomNumber = _parent.manager.Floorz[newFloorNumber].IncludedRooms[j];
                RoomConfig room = _parent.manager.RoomZ[roomNumber];
                ushort subsystemScenario = room.SubSystemScenario;

                if (!_parent.manager.SubsystemScenarioZ.ContainsKey(subsystemScenario))
                {
                    CrestronConsole.PrintLine($"Subsystem scenario {subsystemScenario} does not exist for room {room.Name}. Skipping room.");
                    continue;
                }

                ushort numSubsystems = (ushort)_parent.manager.SubsystemScenarioZ[subsystemScenario].IncludedSubsystems.Count;
                bool hasClimate = false;
                bool hasLightsMusicVideo = false;

                for (ushort i = 0; i < numSubsystems; i++)
                {
                    string subName = _parent.manager.SubsystemZ[_parent.manager.SubsystemScenarioZ[subsystemScenario].IncludedSubsystems[i]].Name;
                    if (subName.ToUpper().Contains("CLIMATE") || subName.ToUpper().Contains("HVAC"))
                    {
                        hasClimate = true;
                    }
                    if (subName.ToUpper().Contains("LIGHT") || subName.ToUpper().Contains("MUSIC") ||
                        subName.ToUpper().Contains("AUDIO") || subName.ToUpper().Contains("VIDEO"))
                    {
                        hasLightsMusicVideo = true;
                    }
                }

                if (hasClimate)
                {
                    SubscribeRoomListToClimate(room, capturedRoomIndex, ref subscriptionCounter);
                }

                if (hasLightsMusicVideo)
                {
                    SubscribeRoomListToStatus(room, capturedRoomIndex, ref subscriptionCounter);
                }
            }
        }

        private void SubscribeRoomListToClimate(RoomConfig room, ushort roomIndex, ref ushort counter)
        {
            ushort capturedRoomNumber = room.Number;
            ushort capturedIndex = roomIndex;
            
            if (this.HTML_UI)
            {
                this._HTMLContract.Room[roomIndex].zoneStatus1((sig, wh) => sig.StringValue = room.HVACStatusTextPlain);
            }
            else
            {
                this.UserInterface.SmartObjects[4].StringInput[(ushort)(4 * roomIndex + 12)].StringValue = room.HVACStatusText;
            }

            Action<ushort, string> statusSubscription = (rNumber, status) =>
            {
                // Verify this is for the expected room
                if (rNumber == capturedRoomNumber)
                {
                    if (this.HTML_UI)
                    {
                        this._HTMLContract.Room[capturedIndex].zoneStatus1((sig, wh) => sig.StringValue = _parent.manager.RoomZ[capturedRoomNumber].HVACStatusTextPlain);
                    }
                    else
                    {
                        this.UserInterface.SmartObjects[4].StringInput[(ushort)(4 * capturedIndex + 12)].StringValue = status;
                    }
                }
            };
            room.HVACStatusChanged += statusSubscription;
            TrackSubscription("roomList", () => room.HVACStatusChanged -= statusSubscription);
        }

        private void SubscribeRoomListToStatus(RoomConfig room, ushort roomIndex, ref ushort counter)
        {
            ushort capturedRoomNumber = room.Number;
            ushort capturedIndex = roomIndex;

            // Same reason as SubscribeWholeHouseToLights: a lights-on room raises no event of its
            // own, so without this RoomStatusText has no lights part until something else reads it.
            _parent.RefreshRoomLightsStatus(room);

            if (this.HTML_UI)
            {
                this._HTMLContract.Room[roomIndex].zoneStatus2((sig, wh) => sig.StringValue = room.RoomStatusText);
            }
            else
            {
                this.UserInterface.SmartObjects[4].StringInput[(ushort)(4 * roomIndex + 13)].StringValue = room.RoomStatusText;
            }

            Action<ushort, string> statusSubscription = (rNumber, status) =>
            {
                // Verify this is for the expected room
                if (rNumber == capturedRoomNumber)
                {
                    if (this.HTML_UI)
                    {
                        this._HTMLContract.Room[capturedIndex].zoneStatus2((sig, wh) => sig.StringValue = status);
                    }
                    else
                    {
                        this.UserInterface.SmartObjects[4].StringInput[(ushort)(4 * capturedIndex + 13)].StringValue = status;
                    }
                }
            };
            room.RoomStatusTextChanged += statusSubscription;
            TrackSubscription("roomList", () => room.RoomStatusTextChanged -= statusSubscription);
        }



        // The room list and the whole-house list each clear only themselves. They used to share
        // one routine that cleared both, so opening the room list also dropped the whole-house
        // list's live subscriptions and blanked all 30 of its statuses (seen 2026-11-06: TP-5's
        // whole-house Shades list read "" for every room), and opening the whole-house list
        // stopped the room list's status updates.

        /// <summary>Drop the per-floor / favorites room list's status subscriptions.</summary>
        public void ClearRoomListSubscriptions()
        {
            ClearScope("roomList");
        }

        /// <summary>Drop the whole-house list's status subscriptions and blank its statuses.</summary>
        public void ClearWholeHouseSubscriptions()
        {
            try
            {
                // Each recorded inverse removes exactly the event it subscribed (including
                // ShadeStatusChanged, which the old hand-written cleanup forgot).
                ClearScope("wholeHouse");

                for (ushort i = 0; i < 30; i++)
                {
                    if (this.HTML_UI)
                    {
                        this._HTMLContract.WholeHouseZone[i].HouseZoneStatus((sig, wh) => sig.StringValue = "");
                    }
                    else if (!this.Type.ToUpper().Contains("TSR"))//skip TSR-310's
                    {
                        this.UserInterface.SmartObjects[10].StringInput[(ushort)(3 * i + 12)].StringValue = "";
                    }
                }
            }
            catch (Exception ex)
            {
                CrestronConsole.PrintLine("Error in ClearWholeHouseSubscriptions: {0}", ex.Message);
            }
        }
        #endregion

        #region Music Menu Subscriptions
        public void SubscribeToMusicMenuEvents(ushort roomNumber)
        {
            SubscribeToPowerOffChoice(roomNumber);// first: runs on every room set, nothing below may skip it
            ClearScope("musicMenu");

            if (_parent.manager.RoomZ[roomNumber].AudioID > 0)
            {
                RoomConfig room = _parent.manager.RoomZ[roomNumber];
                ushort currentMusicSrc = room.CurrentMusicSrc;

                if (currentMusicSrc > 0)
                {
                    this.musicPageFlips(_parent.manager.MusicSourceZ[currentMusicSrc].FlipsToPageNumber, currentMusicSrc);
                    _parent.musicEISC1.UShortInput[(ushort)(Number + 300)].UShortValue = _parent.manager.MusicSourceZ[currentMusicSrc].EquipID;
                    this.UserInterface.StringInput[3].StringValue = _parent.manager.MusicSourceZ[currentMusicSrc].Name;
                    ushort asrcScenarioNum = _parent.manager.RoomZ[roomNumber].AudioSrcScenario;
                    ushort numSrcs = (ushort)_parent.manager.AudioSrcScenarioZ[asrcScenarioNum].IncludedSources.Count;
                    for (ushort i = 0; i < numSrcs; i++)
                    {
                        ushort srcNum = _parent.manager.AudioSrcScenarioZ[asrcScenarioNum].IncludedSources[i];
                        if (srcNum == _parent.manager.RoomZ[roomNumber].CurrentMusicSrc)
                        {
                            this.musicButtonFB((ushort)(i + 1));
                        }
                    }
                }
                else
                {
                    this.musicPageFlips(0);
                    _parent.musicEISC1.UShortInput[(ushort)(Number + 300)].UShortValue = 0;
                    this.UserInterface.StringInput[3].StringValue = "Off";
                    this.musicButtonFB(0);
                }
                _parent.musicEISC1.UShortInput[(ushort)(Number + 100)].UShortValue = currentMusicSrc;

                room.MusicSrcStatusChanged += MusicSrcStatusChangedHandler;
                TrackSubscription("musicMenu", () => room.MusicSrcStatusChanged -= MusicSrcStatusChangedHandler);
            }
        }

        /// <summary>
        /// HTML5 UI media player object signal routing.
        /// </summary>
        public void SubscribeToMediaPlayer()
        {
            if (!this.HTML_UI)
                return;

            // Unsubscribe previous handlers to prevent duplicates on reconnect
            if (_mpCrpcTxHandler != null)
                this._HTMLContract.MediaPlayerObject.CRPC_TX -= _mpCrpcTxHandler;
            if (_mpMessageTxHandler != null)
                this._HTMLContract.MediaPlayerObject.MESSAGE_TX -= _mpMessageTxHandler;
            if (_mpVolumeEiscHandler != null)
                _parent.musicEISC1.SigChange -= _mpVolumeEiscHandler;

            // Media player joins live on musicEISC1 (0x8B), moved from VOLUMEEISC (0x9C) 2026-11-03.
            // Join map: ControlSystem.Video.cs.
            ushort crpcJoin = (ushort)(ControlSystem.MediaCrpcJoinBase + this.Number);
            ushort messageJoin = (ushort)(ControlSystem.MediaMessageJoinBase + this.Number);
            ushort playerNameJoin = (ushort)(ControlSystem.MediaPlayerNameJoinBase + this.Number);
            ushort refreshJoin = (ushort)(ControlSystem.MediaRefreshJoinBase + this.Number);
            ushort offlineJoin = (ushort)(ControlSystem.MediaOfflineJoinBase + this.Number);
            ushort useMessageJoin = (ushort)(ControlSystem.MediaUseMessageJoinBase + this.Number);

            // Set initial values from current EISC state
            this._HTMLContract.MediaPlayerObject.CRPC_RX((sig, wh) => sig.StringValue = _parent.musicEISC1.StringOutput[crpcJoin].StringValue);
            this._HTMLContract.MediaPlayerObject.MESSAGE_RX((sig, wh) => sig.StringValue = _parent.musicEISC1.StringOutput[messageJoin].StringValue);
            this._HTMLContract.MediaPlayerObject.PLAYER_NAME((sig, wh) => sig.StringValue = _parent.musicEISC1.StringOutput[playerNameJoin].StringValue);
            this._HTMLContract.MediaPlayerObject.REFRESH((sig, wh) => sig.BoolValue = _parent.musicEISC1.BooleanOutput[refreshJoin].BoolValue);
            this._HTMLContract.MediaPlayerObject.OFFLINE((sig, wh) => sig.BoolValue = _parent.musicEISC1.BooleanOutput[offlineJoin].BoolValue);
            this._HTMLContract.MediaPlayerObject.USE_MESSAGE((sig, wh) => sig.BoolValue = _parent.musicEISC1.BooleanOutput[useMessageJoin].BoolValue);

            // Route EISC outputs (from SIMPL/NAX) to the contract
            _mpVolumeEiscHandler = (device, args) =>
            {
                if (args.Sig.IsInput) return;
                ushort sigNumber = (ushort)args.Sig.Number;

                if (args.Sig.Type == Crestron.SimplSharpPro.eSigType.String)
                {
                    if (sigNumber == crpcJoin)
                        this._HTMLContract.MediaPlayerObject.CRPC_RX((sig, wh) => sig.StringValue = args.Sig.StringValue);
                    else if (sigNumber == messageJoin)
                        this._HTMLContract.MediaPlayerObject.MESSAGE_RX((sig, wh) => sig.StringValue = args.Sig.StringValue);
                    else if (sigNumber == playerNameJoin)
                        this._HTMLContract.MediaPlayerObject.PLAYER_NAME((sig, wh) => sig.StringValue = args.Sig.StringValue);
                }
                else if (args.Sig.Type == Crestron.SimplSharpPro.eSigType.Bool)
                {
                    if (sigNumber == refreshJoin)
                        this._HTMLContract.MediaPlayerObject.REFRESH((sig, wh) => sig.BoolValue = args.Sig.BoolValue);
                    else if (sigNumber == offlineJoin)
                        this._HTMLContract.MediaPlayerObject.OFFLINE((sig, wh) => sig.BoolValue = args.Sig.BoolValue);
                    else if (sigNumber == useMessageJoin)
                        this._HTMLContract.MediaPlayerObject.USE_MESSAGE((sig, wh) => sig.BoolValue = args.Sig.BoolValue);
                }
            };
            // Wrapped once and stored, so the matching -= removes the same delegate.
            _mpVolumeEiscHandler = Diagnostics.DispatchMonitor.Wrap("EISC 8B music1 (TP-" + this.Number + " media player)", _mpVolumeEiscHandler);
            _parent.musicEISC1.SigChange += _mpVolumeEiscHandler;

            // Route contract TX events (from HTML media player) to the EISC
            _mpCrpcTxHandler = (sender, args) =>
            {
                _parent.musicEISC1.StringInput[crpcJoin].StringValue = args.SigArgs.Sig.StringValue;
            };
            _mpMessageTxHandler = (sender, args) =>
            {
                _parent.musicEISC1.StringInput[messageJoin].StringValue = args.SigArgs.Sig.StringValue;
            };
            this._HTMLContract.MediaPlayerObject.CRPC_TX += _mpCrpcTxHandler;
            this._HTMLContract.MediaPlayerObject.MESSAGE_TX += _mpMessageTxHandler;
        }

        private void MusicSrcStatusChangedHandler(ushort musicSrc, ushort flipsToPage, ushort equipID, string name, ushort buttonNum)
        {
            _parent.musicEISC1.UShortInput[(ushort)(Number + 100)].UShortValue = musicSrc;
            this.musicPageFlips(flipsToPage, musicSrc);
            _parent.musicEISC1.UShortInput[(ushort)(Number + 300)].UShortValue = equipID;
            this.UserInterface.StringInput[3].StringValue = name;
            this.musicButtonFB(buttonNum);

            if (this.TSR310 != null)
            {
                _parent.SetASRCGroup(this.Number, this.CurrentASrcGroupNum);
            }
        }
        #endregion

        #region Video Menu Subscriptions
        public void SubscribeToVideoMenuEvents(ushort roomNumber)
        {
            ClearScope("videoMenu");

            ushort displayAssignedToRoomNum = _parent.manager.VideoDisplayZ.Values.FirstOrDefault(display => display.AssignedToRoomNum == roomNumber)?.Number ?? 0;
            if (_parent.logging) CrestronConsole.PrintLine("SubscribeToVideoMenuEvents called for room {0} tp-{1} displayAssignedToRoomNum: {2}", roomNumber, Number, displayAssignedToRoomNum);

            if (displayAssignedToRoomNum > 0)
            {
                RoomConfig room = _parent.manager.RoomZ[roomNumber];
                ushort currentVidSrc = room.CurrentVideoSrc;

                if (currentVidSrc > 0)
                {
                    // Pass the source explicitly: this.CurrentVSrcNum is not assigned until later
                    // (updateTPVideoMenu / VideoSrcStatusChangedHandler), so it can still hold the
                    // previous room's source here — which the HTML source descriptor would name.
                    this.videoPageFlips(_parent.manager.VideoSourceZ[currentVidSrc].FlipsToPageNumber, currentVidSrc);
                    _parent.videoEISC1.UShortInput[(ushort)(Number + 300)].UShortValue = _parent.manager.VideoSourceZ[currentVidSrc].EquipID;
                    this.UserInterface.StringInput[2].StringValue = _parent.manager.VideoSourceZ[currentVidSrc].DisplayName;
                    ushort vsrcScenarioNum = _parent.manager.RoomZ[roomNumber].VideoSrcScenario;
                    ushort numSrcs = (ushort)_parent.manager.VideoSrcScenarioZ[vsrcScenarioNum].IncludedSources.Count;

                    for (ushort i = 0; i < numSrcs; i++)
                    {
                        ushort srcNum = _parent.manager.VideoSrcScenarioZ[vsrcScenarioNum].IncludedSources[i];
                        if (srcNum == _parent.manager.RoomZ[roomNumber].CurrentVideoSrc)
                        {
                            this.videoButtonFB((ushort)(i + 1));
                        }
                    }
                }
                else
                {
                    this.videoPageFlips(0);
                    _parent.videoEISC1.UShortInput[(ushort)(Number + 300)].UShortValue = 0;
                    this.UserInterface.StringInput[2].StringValue = "Off";
                    this.videoButtonFB(0);
                }

                room.VideoSrcStatusChanged += VideoSrcStatusChangedHandler;
                TrackSubscription("videoMenu", () => room.VideoSrcStatusChanged -= VideoSrcStatusChangedHandler);
                room.DisplayChanged += UpdateTouchpanelDisplayName;
                TrackSubscription("videoMenu", () => room.DisplayChanged -= UpdateTouchpanelDisplayName);
                if (room.CurrentDisplayNumber > 0 && _parent.manager.VideoDisplayZ.ContainsKey(room.CurrentDisplayNumber))
                {
                    UpdateTouchpanelDisplayName(room.Number, _parent.manager.VideoDisplayZ[room.CurrentDisplayNumber].DisplayName);
                }
                if (_parent.logging) CrestronConsole.PrintLine("FINISHED SubscribeToVideoMenuEvents called for room {0} tp-{1} currentVidSrc: {2}", room.Name, Number, currentVidSrc);
            }
        }

        private void VideoSrcStatusChangedHandler(ushort flipsToPage, ushort equipID, string name, ushort buttonNum)
        {
            CrestronConsole.PrintLine("VideoSrcStatusChangedHandler called for tp-{0} flipsToPage: {1}, equipID: {2}, name: {3}, buttonNum: {4}", Number, flipsToPage, equipID, name, buttonNum);

            // Update CurrentVSrcNum from the room's current video source BEFORE calling videoPageFlips
            // This is needed for DVR subpage logic (141/142) which depends on CurrentVSrcNum
            if (this.CurrentRoomNum > 0 && _parent.manager.RoomZ.ContainsKey(this.CurrentRoomNum))
            {
                this.CurrentVSrcNum = _parent.manager.RoomZ[this.CurrentRoomNum].CurrentVideoSrc;
            }
            
            this.videoPageFlips(flipsToPage);
            _parent.videoEISC1.UShortInput[(ushort)(Number + 300)].UShortValue = equipID;
            this.UserInterface.StringInput[2].StringValue = name;
            this.videoButtonFB(buttonNum);
        }

        private void UpdateTouchpanelDisplayName(ushort roomNumber, string displayName)
        {
            this.UserInterface.StringInput[10].StringValue = displayName;
            ushort displayNumber = _parent.manager.RoomZ[roomNumber].CurrentDisplayNumber;
            ushort videoOutputNumber = _parent.manager.VideoDisplayZ[displayNumber].VideoOutputNum;
            _parent.subsystemEISC.UShortInput[(ushort)((Number - 1) * 10 + 302)].UShortValue = videoOutputNumber;
        }
        #endregion

        #region Climate Subscriptions
        public void SubscribeToClimateEvents(ushort roomNumber)
        {
            ClearScope("climate");

            if (!_parent.manager.RoomZ.TryGetValue(roomNumber, out RoomConfig room) || room.ClimateID <= 0)
            {
                return;
            }

            this.CurrentSubsystemIsClimate = true;

            CurrentClimateSubscription = (rNumber, status) =>
            {
                if (rNumber == this.CurrentRoomNum && this.CurrentSubsystemIsClimate)
                {
                    UpdateClimateUI(room);
                }
            };

            _currentSetpointHandler = (newSetpoint) =>
            {
                if (this.CurrentSubsystemIsClimate)
                {
                    this.UserInterface.UShortInput[101].UShortValue = newSetpoint;
                }
            };

            // Capture stable local references so the scope's unsubscribe closures don't read the
            // fields after they've been reassigned on a later call.
            var climateSub = CurrentClimateSubscription;
            var setpointSub = _currentSetpointHandler;
            room.HVACStatusChanged += climateSub;
            TrackSubscription("climate", () => room.HVACStatusChanged -= climateSub);
            room.CurrentSetpointChanged += setpointSub;
            TrackSubscription("climate", () => room.CurrentSetpointChanged -= setpointSub);

            if (_climateDelayTimer != null)
            {
                _climateDelayTimer.Stop();
                _climateDelayTimer.Dispose();
            }
            _climateDelayTimer = new CTimer(_ =>
            {
                if (this.CurrentSubsystemIsClimate && this.CurrentRoomNum == roomNumber)
                {
                    UpdateClimateUI(room);
                }
            }, 200);
        }

        private void UpdateClimateUI(RoomConfig room)
        {
            this.UserInterface.UShortInput[101].UShortValue = room.CurrentSetpoint;
            this.UserInterface.UShortInput[102].UShortValue = room.CurrentTemperature;
            this.UserInterface.UShortInput[103].UShortValue = room.CurrentHeatSetpoint;
            this.UserInterface.UShortInput[104].UShortValue = room.CurrentCoolSetpoint;
        }
        #endregion

        #region Whole House List Subscriptions
        public void SubscribeToWholeHouseListEvents()
        {
            if (_parent.manager == null)
            {
                CrestronConsole.PrintLine("_parent.manager is null.");
                return;
            }
            ClearWholeHouseSubscriptions();

            string subName = _parent.manager.SubsystemZ[CurrentSubsystemNumber].Name;
            if (subName.ToUpper().Contains("HVAC") || subName.ToUpper().Contains("CLIMATE"))
            {
                SubscribeWholeHouseToClimate();
            }
            else if (subName.ToUpper().Contains("LIGHT"))
            {
                SubscribeWholeHouseToLights();
            }
            else if (subName.ToUpper().Contains("SHADE") || subName.ToUpper().Contains("DRAPE"))
            {
                SubscribeWholeHouseToShades();
            }

            if (this.HTML_UI)
            {
                this._HTMLContract.WholeHouseZoneList.numberOfWholeHouseZones((sig, wh) => sig.UShortValue = (ushort)WholeHouseRoomList.Count);
            }
            else if (!this.Type.ToUpper().Contains("TSR"))//skip TSR-310's
            {
                this.UserInterface.SmartObjects[10].UShortInput[3].UShortValue = (ushort)WholeHouseRoomList.Count;
            }
        }

        private void SubscribeWholeHouseToClimate()
        {
            for (ushort j = 0; j < WholeHouseRoomList.Count; j++)
            {
                RoomConfig room = _parent.manager.RoomZ[WholeHouseRoomList[j]];
                ushort capturedJ = j;
                ushort capturedRoomNumber = room.Number;

                if (this.HTML_UI)
                {
                    this._HTMLContract.WholeHouseZone[j].HouseZoneName((sig, wh) => sig.StringValue = room.Name);
                    this._HTMLContract.WholeHouseZone[j].HouseZoneStatus((sig, wh) => sig.StringValue = room.HVACStatusTextPlain);
                    this._HTMLContract.WholeHouseZone[j].HouseZoneIcon((sig, wh) => sig.StringValue = _parent.manager.SubsystemZ[CurrentSubsystemNumber].IconHTML);
                }
                else if (!this.Type.ToUpper().Contains("TSR"))//skip TSR-310's
                {
                    this.UserInterface.SmartObjects[10].StringInput[(ushort)(3 * j + 11)].StringValue = room.Name;
                    this.UserInterface.SmartObjects[10].StringInput[(ushort)(3 * j + 12)].StringValue = room.HVACStatusText;
                    this.UserInterface.SmartObjects[10].StringInput[(ushort)(3 * j + 13)].StringValue = _parent.manager.SubsystemZ[CurrentSubsystemNumber].IconSerial;
                }

                Action<ushort, string> statusSubscription = (rNumber, status) =>
                {
                    if (rNumber == capturedRoomNumber)
                    {
                        if (this.HTML_UI)
                        {
                            this._HTMLContract.WholeHouseZone[capturedJ].HouseZoneStatus((sig, wh) => sig.StringValue = _parent.manager.RoomZ[capturedRoomNumber].HVACStatusTextPlain);
                        }
                        else
                        {
                            this.UserInterface.SmartObjects[10].StringInput[(ushort)(3 * capturedJ + 12)].StringValue = status;
                        }
                    }
                };
                room.HVACStatusChanged += statusSubscription;
                TrackSubscription("wholeHouse", () => room.HVACStatusChanged -= statusSubscription);
            }
        }

        private void SubscribeWholeHouseToLights()
        {
            for (ushort j = 0; j < WholeHouseRoomList.Count; j++)
            {
                RoomConfig room = _parent.manager.RoomZ[WholeHouseRoomList[j]];
                ushort capturedIndex = j;
                ushort roomNumber = room.Number;

                // Pull the live on/off state off the EISC wire before reading LightStatusText.
                // On a program reload the "lights on" rooms drive their status digital FALSE
                // (the default), which does not re-fire a change event on EISC reconnect, so the
                // cached LightStatusText is stale/blank for exactly those rooms until refreshed.
                _parent.RefreshRoomLightsStatus(room);

                if (this.HTML_UI)
                {
                    this._HTMLContract.WholeHouseZone[j].HouseZoneName((sig, wh) => sig.StringValue = room.Name);
                    this._HTMLContract.WholeHouseZone[j].HouseZoneStatus((sig, wh) => sig.StringValue = room.LightStatusText);
                    this._HTMLContract.WholeHouseZone[j].HouseZoneIcon((sig, wh) => sig.StringValue = _parent.manager.SubsystemZ[CurrentSubsystemNumber].IconHTML);
                }
                else if (!this.Type.ToUpper().Contains("TSR"))//skip TSR-310's
                {
                    this.UserInterface.SmartObjects[10].StringInput[(ushort)(3 * j + 11)].StringValue = room.Name;
                    this.UserInterface.SmartObjects[10].StringInput[(ushort)(3 * capturedIndex + 12)].StringValue = room.LightStatusText;
                    this.UserInterface.SmartObjects[10].StringInput[(ushort)(3 * j + 13)].StringValue = _parent.manager.SubsystemZ[CurrentSubsystemNumber].IconSerial;
                }

                Action<ushort, string> statusSubscription = (rNumber, status) =>
                {
                    if (rNumber == roomNumber)
                    {
                        if (this.HTML_UI)
                        {
                            this._HTMLContract.WholeHouseZone[capturedIndex].HouseZoneStatus((sig, wh) => sig.StringValue = status);
                        }
                        else if (!this.Type.ToUpper().Contains("TSR"))//skip TSR-310's
                        {
                            this.UserInterface.SmartObjects[10].StringInput[(ushort)(3 * capturedIndex + 12)].StringValue = status;
                        }
                        CrestronConsole.PrintLine("Light status updated for room {0}: {1}", rNumber, status);
                    }
                };
                room.LightStatusChanged += statusSubscription;
                TrackSubscription("wholeHouse", () => room.LightStatusChanged -= statusSubscription);
            }
        }

        private void SubscribeWholeHouseToShades()
        {
            var shades = _parent.shadesScenario2Control;
            for (ushort j = 0; j < WholeHouseRoomList.Count; j++)
            {
                RoomConfig room = _parent.manager.RoomZ[WholeHouseRoomList[j]];
                ushort capturedIndex = j;
                string status = shades != null ? shades.RoomShadeStatus(room.ShadesID) : "";

                if (this.HTML_UI)
                {
                    this._HTMLContract.WholeHouseZone[j].HouseZoneName((sig, wh) => sig.StringValue = room.Name);
                    this._HTMLContract.WholeHouseZone[j].HouseZoneStatus((sig, wh) => sig.StringValue = status);
                    this._HTMLContract.WholeHouseZone[j].HouseZoneIcon((sig, wh) => sig.StringValue = _parent.manager.SubsystemZ[CurrentSubsystemNumber].IconHTML);
                }
                else if (!this.Type.ToUpper().Contains("TSR"))//skip TSR-310's
                {
                    this.UserInterface.SmartObjects[10].StringInput[(ushort)(3 * j + 11)].StringValue = room.Name;
                    this.UserInterface.SmartObjects[10].StringInput[(ushort)(3 * capturedIndex + 12)].StringValue = status;
                    this.UserInterface.SmartObjects[10].StringInput[(ushort)(3 * j + 13)].StringValue = _parent.manager.SubsystemZ[CurrentSubsystemNumber].IconSerial;
                }

                if (shades == null) continue;

                Action statusSubscription = () =>
                {
                    string updated = shades.RoomShadeStatus(room.ShadesID);
                    if (this.HTML_UI)
                    {
                        this._HTMLContract.WholeHouseZone[capturedIndex].HouseZoneStatus((sig, wh) => sig.StringValue = updated);
                    }
                    else if (!this.Type.ToUpper().Contains("TSR"))//skip TSR-310's
                    {
                        this.UserInterface.SmartObjects[10].StringInput[(ushort)(3 * capturedIndex + 12)].StringValue = updated;
                    }
                };
                shades.ShadeStatusChanged += statusSubscription;
                TrackSubscription("wholeHouse", () => shades.ShadeStatusChanged -= statusSubscription);
            }
        }
        #endregion
    }
}
