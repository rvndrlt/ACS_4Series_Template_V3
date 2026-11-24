using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Crestron.SimplSharp;
using Crestron.SimplSharp.CrestronIO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ACS_4Series_Template_V3.QuickActions
{
    /// <summary>
    /// Quick Actions for HTML panels. Persists named whole-house snapshots to
    /// \NVRAM\quickActions.json and exposes them to the panels as a JSON descriptor
    /// over raw serial joins (no contract/cse2j involvement — same style as the
    /// page descriptor on serial 1520):
    ///
    ///   1530 (C#→HTML): descriptor — full action list + canCreate/slotsFull capabilities
    ///   1531 (HTML→C#): command — {seq, cmd:"recall"|"create"|"delete"|"favorite", ...}
    ///   1532 (C#→HTML): result — {seq, forCmd, ok, reason, message}
    ///
    /// Music/climate actions store their payload here and recall through the same
    /// device paths the legacy XML presets use. Lights/shades actions reference an
    /// App03 (Lighting4Series) house scene by index; create/delete are forwarded to
    /// App03 over the scenario-2 EISCs (command values 301+idx / 401+idx, pending
    /// name on serial 620) and confirmed by App03's metadata re-push.
    ///
    /// The legacy Smart-Graphics quick action path (quickActionConfig.xml) is a
    /// completely separate store and is not touched by this class.
    /// </summary>
    public class QuickActionManager
    {
        private readonly ControlSystem _parent;

        private const string StoreFilePath = @"\NVRAM\quickActions.json";

        public const ushort DescriptorJoin = 1530; // serial C#→HTML
        public const ushort CommandJoin = 1531;    // serial HTML→C#
        public const ushort ResultJoin = 1532;     // serial C#→HTML
        public const ushort RoomsJoin = 1533;      // serial C#→HTML: rooms-by-floor catalog for the include picker
        public const ushort MembershipJoin = 1534; // serial C#→HTML: one action's includedRooms (on-demand, edit pencil)

        private const int MaxHouseScenes = 10;      // App03 hard ceiling per subsystem
        private const ushort HouseSceneSetRoomsCmdBase = 501; // 501+idx = edit scene membership (App03)
        private const int MaxNameLength = 40;
        private const int SceneOpTimeoutMs = 4000;  // wait for App03 metadata re-push
        private const int MaxSchedules = 5;         // schedule instances per action
        private const int MaxAstroOffsetMin = 240;  // ±4 h around sunrise/sunset

        // Rooms catalog (1533) is chunked: the catalog grows with room count (50-75 rooms
        // ≈ 7-8 KB as one string), which overruns the panel serial-join cap and truncates on
        // hardware/mobile. Frames are kept well under any plausible cap and PACED so rapid
        // same-join serial writes aren't coalesced (the panel could otherwise only see the
        // last frame). HTML side reassembles by seq/part/total — see handleRoomsFrame.
        private const int RoomsFrameBudget = 800;   // approx JSON bytes per 1533 frame — must stay
                                                    // under the panel serial-join cap (~1 KB, measured:
                                                    // a 961-byte descriptor works, 1162 truncates)
        private const int RoomsFrameBaseBytes = 48; // {"seq":N,"part":P,"total":T,"floors":[]}
        private const long RoomsFrameGapMs = 120;   // pace between frames on the same join
                                                    // (catalog is on-demand now, so a comfortable margin is free)

        // The descriptor/strip feed (1530) is the ALWAYS-ON channel and was historically a
        // single JSON string. It grows with the number of quick actions AND their per-action
        // schedules, so on large projects it too overruns the panel serial-join cap and
        // truncates on hardware/mobile (xpanel has no cap, which masks it) — blanking the whole
        // strip. It's now CHUNKED and PACED with the same machinery as the rooms catalog: the
        // small header (seq/sun/canCreate/slotsFull) rides in every frame, the actions array is
        // packed greedily across frames under this budget. A set that fits is one frame, so
        // small projects are unchanged. HTML reassembles by seq/part/total — see handleDescriptor.
        private const int DescriptorFrameBudget = 800; // JSON bytes per 1530 frame — under the ~1 KB cap
        private const long DescriptorFrameGapMs = 120; // pace between descriptor frames on the join

        // Membership (1534) was historically a single write (one action's includedRooms is small).
        // Adding per-room MUSIC SOURCE names made it scale with room count (a whole-house music
        // action on a 50-75 room home can carry that many source entries), so it too can now
        // overrun the ~1 KB serial-join cap and truncate on hardware/mobile. It's CHUNKED and
        // PACED with the same machinery as 1530/1533: includedRooms (bounded) rides in every
        // frame header; the roomSources map is greedily packed across frames under this budget.
        // A membership that fits stays one frame (the common case). HTML reassembles by
        // seq/part/total — see handleMembership.
        private const int MembershipFrameBudget = 800; // JSON bytes per 1534 frame — under the ~1 KB cap
        private const int MembershipFrameBaseBytes = 96; // header w/ includedRooms is variable; padded floor for a frame w/ empty roomSources
        private const long MembershipFrameGapMs = 120;  // pace between membership frames on the join

        private QuickActionStore store = new QuickActionStore();
        private readonly object storeLock = new object();

        private CTimer saveTimer;
        private CTimer volumeTimer;
        private CTimer revalidateTimer;
        private CTimer schedulerTimer;
        // Paces the per-zone source switching on a music recall. Switching every zone in one
        // synchronous pass floods the EISC/NAX with a burst of analog + multicast-string writes;
        // the AES67 side can't negotiate that many streams at once and silently drops most of
        // them, so only the first few zones turn on (symptom: must press a music quick action
        // 2-3× to get every zone). Applying one zone per tick lets each stream settle.
        private CTimer musicRecallTimer;
        // Bumped on every music recall. The paced switcher is a self-chained one-shot timer; if a
        // NEW recall starts mid-sweep, the in-flight chain sees a stale generation and bails so
        // two recalls can't interleave zone switches.
        private int musicRecallGen;
        // Gap between zone switches on a music recall. Now that the sweep is STRICTLY SEQUENTIAL
        // (self-chained one-shot — ticks can never overlap), this is purely NAX/EISC breathing
        // room, not race mitigation. Can likely come back down toward ~150-200 ms now that the
        // re-entrancy that made a larger gap "feel" more reliable is gone. Raise if a NAX needs more.
        private const long MusicZoneSwitchGapMs = 250;
        // Paces a climate recall the same way musicRecallTimer paces a music recall: a
        // self-chained ONE-SHOT timer, never a repeating one (see the long note in RecallMusic —
        // a repeating CTimer's callback can overrun its own period and two ticks then race on the
        // shared index, double-sending some zones and skipping others).
        private CTimer climateRecallTimer;
        // Bumped on every climate recall so a newer recall supersedes an in-flight sweep.
        private int climateRecallGen;
        // Gap between individual mode pulses on a climate recall. The zones behind this EISC are
        // a CoolMaster gateway fronting a VRF bus: it processes one ASCII command at a time and
        // the bus behind it is slow, so a 20-zone whole-house recall fired in one synchronous
        // pass (what this used to do) hands it 40 commands with zero spacing.
        private const long ClimateModeGapMs = 250;
        // Settle time between the LAST mode pulse and the FIRST setpoint. Mode changes are the
        // expensive operation on a VRF bus; let them drain before setpoints ride in.
        private const long ClimateModeToSetpointGapMs = 1000;
        // Gap between individual setpoint writes on a climate recall.
        private const long ClimateSetpointGapMs = 250;
        // in-flight paced rooms-catalog sends, keyed by tp.Number (so a fresh catalog
        // cancels a prior paced send to that panel instead of interleaving frames)
        private readonly Dictionary<ushort, PacedSend> activeRoomSends = new Dictionary<ushort, PacedSend>();
        private readonly object roomSendLock = new object();
        // in-flight paced descriptor (1530) sends, keyed by tp.Number — same purpose as
        // activeRoomSends: a fresh descriptor cancels a prior paced send to that panel so
        // frames of two different seqs never interleave on the join.
        private readonly Dictionary<ushort, PacedSend> activeDescriptorSends = new Dictionary<ushort, PacedSend>();
        private readonly object descSendLock = new object();
        // in-flight paced membership (1534) sends, keyed by tp.Number — same purpose as the
        // above: a fresh membership fetch cancels a prior paced send to that panel so frames of
        // two different seqs never interleave on the join.
        private readonly Dictionary<ushort, PacedSend> activeMembershipSends = new Dictionary<ushort, PacedSend>();
        private readonly object membershipSendLock = new object();
        private string lastTickKey = "";
        private int descriptorSeq;
        private int resultSeq;
        // Bumped on every membership (1534) write so re-requesting the SAME action produces a
        // DISTINCT serial value. A serial join fires the panel's subscribe callback only on a
        // value CHANGE, so without this, re-opening the same edit pencil (identical id +
        // includedRooms) would write an unchanged string, the HTML callback would never fire,
        // and the editor would time out with "Could not load rooms" (opening a different pencil
        // first changed the value, which is why that worked around it).
        private int membershipSeq;

        // One in-flight App03 create/delete at a time (per whole system — these are rare,
        // user-driven operations; a second request while busy gets a "busy" result).
        private PendingSceneOp pendingOp;
        private CTimer pendingOpTimer;

        // One zone's switch on a paced music recall (see musicRecallTimer / RecallMusic).
        private class ZoneSwitchStep
        {
            public ushort Output;      // switcher output number (= room's AudioID)
            public ushort RoomNumber;  // room number, for ReceiverOnOffFromDistAudio
            public ushort Source;      // source number to select (0 = zone off)
        }

        // One zone's worth of work on a paced climate recall (see climateRecallTimer /
        // RecallClimate). Resolved up front from the payload + room config so the timer ticks
        // only touch the EISC — no config lookups on a threadpool thread mid-sweep.
        private class ClimateStep
        {
            public ushort Zone;          // ClimateID
            public ushort Mode;          // 1 auto, 2 heat, 3 cool, 4 off
            public bool WriteHeatJoin;   // write HeatValue to zone+100
            public bool WriteCoolJoin;   // write CoolValue to zone+200
            public ushort HeatValue;     // ALREADY scaled ×10, ready for the join
            public ushort CoolValue;     // ALREADY scaled ×10, ready for the join
        }

        private class PendingSceneOp
        {
            public string Kind;        // "create" | "delete"
            public string Subsystem;   // "lights" | "shades"
            public string Name;        // create: new scene/action name
            public int SceneIndex;     // create: append slot; delete: slot being removed
            public ushort ExpectedCount;
            public ushort TpNumber;    // panel to answer on
            public int ActionId;       // delete: quick action being removed
            public List<ushort> IncludedRooms; // create: room numbers in the snapshot (null = all)
        }

        public QuickActionManager(ControlSystem parent)
        {
            _parent = parent;
        }

        // ─── Persistence ───────────────────────────────────────────────────

        public void Load()
        {
            try
            {
                if (File.Exists(StoreFilePath))
                {
                    string json = File.ReadToEnd(StoreFilePath, Encoding.UTF8);
                    var loaded = JsonConvert.DeserializeObject<QuickActionStore>(json);
                    if (loaded != null && loaded.Actions != null)
                    {
                        store = loaded;
                    }
                    CrestronConsole.PrintLine("QuickActions: loaded {0} actions from {1}", store.Actions.Count, StoreFilePath);
                }
                else
                {
                    CrestronConsole.PrintLine("QuickActions: no store file yet ({0})", StoreFilePath);
                }
            }
            catch (Exception ex)
            {
                ErrorLog.Error("QuickActions Load error: {0}", ex.Message);
                store = new QuickActionStore();
            }

            RegisterConsoleCommands();
            AutoLoadProcessorLocation();
            ScheduleNextTick();
        }

        // ─── Site location auto-read ───────────────────────────────────────

        /// <summary>
        /// Populate the astronomical site location from the processor's Toolbox-configured
        /// latitude/longitude so sunrise/sunset schedules work without the manual
        /// "quickactionloc" console command. Runs each boot:
        ///   - a "manual" location (set via quickactionloc) is never overwritten;
        ///   - an "auto" location is refreshed so Toolbox edits propagate on the next reboot;
        ///   - only runs on Appliance platforms — VC-4 (Server) has no single site location,
        ///     so it keeps relying on the stored/manual value.
        /// The manual command remains available as an override in all cases.
        /// </summary>
        private void AutoLoadProcessorLocation()
        {
            // Skip if the user pinned a manual override. Legacy stores have no Source; treat
            // them as manual so a previously hand-set value is preserved on upgrade.
            lock (storeLock)
            {
                if (store.Location != null && store.Location.Source != "auto")
                    return;
            }

            if (CrestronEnvironment.DevicePlatform != eDevicePlatform.Appliance)
                return;

            double lat, lng;
            if (TryReadProcessorLocation(out lat, out lng))
            {
                lock (storeLock)
                {
                    store.Location = new SiteLocation { Latitude = lat, Longitude = lng, Source = "auto" };
                }
                ScheduleSave();
                CrestronConsole.PrintLine(
                    "QuickActions: site location auto-loaded from processor: {0}, {1}\r\n", lat, lng);
            }
            else
            {
                CrestronConsole.PrintLine(
                    "QuickActions: processor latitude/longitude unavailable or unset; " +
                    "astronomical schedules need 'quickactionloc <lat> <long>'\r\n");
            }
        }

        /// <summary>
        /// Read the processor's configured latitude and longitude via the console and
        /// validate them. Returns false if either can't be read/parsed, is out of range,
        /// or is the (0,0) "null island" that Toolbox reports when location is unset.
        /// </summary>
        private bool TryReadProcessorLocation(out double lat, out double lng)
        {
            lat = 0; lng = 0;
            double latVal, lngVal;
            if (!TryReadConsoleDouble("latitude", out latVal)) return false;
            if (!TryReadConsoleDouble("longitude", out lngVal)) return false;

            if (latVal < -90 || latVal > 90 || lngVal < -180 || lngVal > 180) return false;
            // (0,0) is off the coast of Africa — in practice it means "not configured".
            if (Math.Abs(latVal) < 0.0001 && Math.Abs(lngVal) < 0.0001) return false;

            lat = latVal; lng = lngVal;
            return true;
        }

        /// <summary>
        /// Issue a control-system console command and extract the first signed decimal
        /// number from its response (e.g. the value out of "Latitude: 34.052235").
        /// </summary>
        private static bool TryReadConsoleDouble(string command, out double value)
        {
            value = 0;
            try
            {
                string resp = string.Empty;
                // Ignore the return value — its type varies across SimplSharp versions;
                // the populated response string is the reliable signal.
                CrestronConsole.SendControlSystemCommand(command, ref resp);
                if (string.IsNullOrEmpty(resp))
                    return false;

                var m = System.Text.RegularExpressions.Regex.Match(resp, @"-?\d+(\.\d+)?");
                if (!m.Success)
                {
                    CrestronConsole.PrintLine(
                        "QuickActions: could not parse a number from '{0}' response: {1}",
                        command, resp.Trim());
                    return false;
                }
                return double.TryParse(m.Value, out value);
            }
            catch (Exception ex)
            {
                ErrorLog.Error("QuickActions: reading '{0}' from processor failed: {1}", command, ex.Message);
                return false;
            }
        }

        private void RegisterConsoleCommands()
        {
            try
            {
                // Help must stay <= 79 bytes or AddNewConsoleCommand throws (see console API limit).
                CrestronConsole.AddNewConsoleCommand(HandleLocationCommand, "quickactionloc",
                    "Set lat/long for sunrise/sunset schedules: quickactionloc <lat> <long>",
                    ConsoleAccessLevelEnum.AccessOperator);
            }
            catch (Exception ex)
            {
                ErrorLog.Error("QuickActions console cmd registration error: {0}", ex.Message);
            }
        }

        private void HandleLocationCommand(string args)
        {
            var parts = (args ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            double lat, lng;
            if (parts.Length != 2 ||
                !double.TryParse(parts[0], out lat) || !double.TryParse(parts[1], out lng) ||
                lat < -90 || lat > 90 || lng < -180 || lng > 180)
            {
                CrestronConsole.ConsoleCommandResponse(BuildLocationStatus());
                return;
            }
            lock (storeLock)
            {
                store.Location = new SiteLocation { Latitude = lat, Longitude = lng, Source = "manual" };
            }
            ScheduleSave();
            SendDescriptorToAll();
            CrestronConsole.ConsoleCommandResponse("Location saved.\r\n" + BuildLocationStatus());
        }

        /// <summary>
        /// Human-readable summary of the current site location: source (auto from the
        /// processor vs. manual override), the timezone SunCalc uses, and today's resolved
        /// sunrise/sunset — so you can confirm at a glance where the value came from and
        /// that it computes sensibly. Also prints the usage line as a reminder.
        /// </summary>
        private string BuildLocationStatus()
        {
            SiteLocation cur;
            lock (storeLock) { cur = store.Location; }

            var sb = new StringBuilder();
            sb.Append("usage: quickactionloc <latitude> <longitude>\r\n");

            if (cur == null)
            {
                sb.Append("current: (not set — astronomical schedules disabled)\r\n");
                sb.Append("Set the processor's latitude/longitude in Toolbox (auto-loads on reboot), ");
                sb.Append("or set it here manually with the command above.\r\n");
                return sb.ToString();
            }

            string source = string.IsNullOrEmpty(cur.Source) ? "manual (legacy)"
                : cur.Source == "auto" ? "auto (from processor / Toolbox)"
                : "manual (override)";

            sb.Append("current:  ").Append(cur.Latitude).Append(", ").Append(cur.Longitude).Append("\r\n");
            sb.Append("source:   ").Append(source).Append("\r\n");
            sb.Append("timezone: ").Append(TimeZoneInfo.Local.StandardName)
              .Append(" (UTC").Append(TimeZoneInfo.Local.GetUtcOffset(DateTime.Now).TotalHours.ToString("+0.##;-0.##"))
              .Append(")\r\n");

            DateTime rise, set;
            if (SunCalc.TryGetSunTimes(DateTime.Now, cur.Latitude, cur.Longitude, out rise, out set))
                sb.Append("today:    sunrise ").Append(rise.ToString("HH:mm"))
                  .Append(", sunset ").Append(set.ToString("HH:mm")).Append("\r\n");
            else
                sb.Append("today:    (no sunrise/sunset at this latitude today)\r\n");

            return sb.ToString();
        }

        private void SaveNow()
        {
            try
            {
                string json;
                lock (storeLock)
                {
                    json = JsonConvert.SerializeObject(store, Formatting.Indented);
                }
                using (var fs = new FileStream(StoreFilePath, FileMode.Create))
                using (var writer = new StreamWriter(fs))
                {
                    writer.Write(json);
                }

                // A quick-action change is activity — (re)arm the removable-media backup
                // so the config + quick-actions files get backed up once editing settles.
                if (_parent != null && _parent.ConfigBackup != null) _parent.ConfigBackup.NotifyActivity();
            }
            catch (Exception ex)
            {
                ErrorLog.Error("QuickActions Save error: {0}", ex.Message);
            }
        }

        private void ScheduleSave()
        {
            if (saveTimer != null)
                saveTimer.Stop();
            saveTimer = new CTimer(o => SaveNow(), 5000);
        }

        // ─── Descriptor (1530) ─────────────────────────────────────────────

        private bool SystemHasMusic()
        {
            return _parent.manager.RoomZ.Any(rm => rm.Value.AudioID > 0);
        }

        /// <summary>
        /// Honor the per-subsystem "quickActionsEnabled" config flag. The quick-action
        /// categories (music/lights/shades/climate) are matched to the configured
        /// subsystems by their conventional name; a category is disabled only when a
        /// matching subsystem entry explicitly sets quickActionsEnabled=false.
        /// No matching subsystem -> enabled (default), so existing configs are unaffected.
        /// </summary>
        private bool QuickActionsEnabledFor(string category)
        {
            foreach (var s in _parent.manager.SubsystemZ.Values)
            {
                if (SubsystemMatchesCategory(s.Name, category) && !s.QuickActionsEnabled)
                    return false;
            }
            return true;
        }

        private static bool SubsystemMatchesCategory(string name, string category)
        {
            if (string.IsNullOrEmpty(name)) return false;
            name = name.ToLower();
            switch (category)
            {
                case "music":   return name.Contains("audio") || name.Contains("music") || name.Contains("sound");
                case "lights":  return name.Contains("light");
                case "shades":  return name.Contains("shade") || name.Contains("blind") || name.Contains("drape");
                case "climate": return name.Contains("climate") || name.Contains("hvac") || name.Contains("therm");
                default:        return false;
            }
        }

        private bool SystemHasClimate()
        {
            return _parent.manager.RoomZ.Any(rm => rm.Value.ClimateID > 0);
        }

        private ushort LightsSceneCount()
        {
            return _parent.lightingScenario2Control != null ? _parent.lightingScenario2Control.GetHouseSceneCount() : (ushort)0;
        }

        private ushort ShadesSceneCount()
        {
            return _parent.shadesScenario2Control != null ? _parent.shadesScenario2Control.GetHouseSceneCount() : (ushort)0;
        }

        private object BuildSunInfo()
        {
            SiteLocation loc;
            lock (storeLock) { loc = store.Location; }
            DateTime rise, set;
            if (loc != null && SunCalc.TryGetSunTimes(DateTime.Now, loc.Latitude, loc.Longitude, out rise, out set))
            {
                return new { hasLocation = true, sunrise = rise.ToString("HH:mm"), sunset = set.ToString("HH:mm") };
            }
            return new { hasLocation = false, sunrise = "", sunset = "" };
        }

        /// <summary>
        /// Build the strip descriptor for 1530 as CHUNKED, paced frames. The header
        /// (seq/sun/canCreate/slotsFull) is small and rides in EVERY frame; the actions array —
        /// which grows with action count and per-action schedules — is greedily packed across
        /// frames that each stay under DescriptorFrameBudget (well under the panel serial-join
        /// cap). A set that fits is a single frame (part 1 of 1), so small projects behave
        /// exactly as before. HTML reassembles by seq/part/total in part order — see
        /// handleDescriptor. NOTE: the rooms catalog and per-action includedRooms are NOT here
        /// (own joins 1533/1534) — nothing that scales should be crammed into the always-on feed,
        /// but even the actions themselves scale, hence chunking.
        /// </summary>
        private List<string> BuildDescriptorFrames()
        {
            object sun = BuildSunInfo();
            int seq;
            List<object> actionObjs;
            object canCreate, slotsFull;
            lock (storeLock)
            {
                seq = ++descriptorSeq;
                actionObjs = store.Actions.Select(a => (object)new
                {
                    id = a.Id,
                    name = a.Name,
                    subsystem = a.Subsystem,
                    favorite = a.Favorite,
                    schedules = a.Schedules ?? new List<QuickSchedule>()
                }).ToList();
                canCreate = new
                {
                    music = SystemHasMusic() && QuickActionsEnabledFor("music"),
                    climate = SystemHasClimate() && QuickActionsEnabledFor("climate"),
                    lights = _parent.lightingScenario2Control != null && _parent.lightingScenario2Control.IsConfigured && QuickActionsEnabledFor("lights"),
                    shades = _parent.shadesScenario2Control != null && _parent.shadesScenario2Control.IsConfigured && QuickActionsEnabledFor("shades")
                };
                slotsFull = new
                {
                    lights = LightsSceneCount() >= MaxHouseScenes,
                    shades = ShadesSceneCount() >= MaxHouseScenes
                };
            }

            // Measure the repeated header so the per-frame actions budget is what's left over.
            int headerBytes = JsonConvert.SerializeObject(
                new { seq, part = 99, total = 99, sun, canCreate, slotsFull, actions = new object[0] }).Length + 8;

            // Greedy-pack actions into frames under budget (never flush an empty frame, so a
            // lone oversized action still gets placed — same policy as the rooms chunker).
            var frames = new List<List<object>>();
            var cur = new List<object>();
            int curBytes = headerBytes;
            foreach (var ao in actionObjs)
            {
                int aBytes = JsonConvert.SerializeObject(ao).Length + 1; // +1 for the comma
                if (cur.Count > 0 && curBytes + aBytes > DescriptorFrameBudget)
                {
                    frames.Add(cur);
                    cur = new List<object>();
                    curBytes = headerBytes;
                }
                cur.Add(ao);
                curBytes += aBytes;
            }
            frames.Add(cur); // always at least one frame (empty action set -> one empty frame)

            int total = frames.Count;
            var result = new List<string>(total);
            for (int i = 0; i < total; i++)
            {
                result.Add(JsonConvert.SerializeObject(new
                {
                    seq,
                    part = i + 1,
                    total,
                    sun,
                    canCreate,
                    slotsFull,
                    actions = frames[i].ToArray()
                }));
            }
            return result;
        }

        // Typed catalog structures so the chunker can measure/split at the room level.
        private class CatRoom { public ushort num; public string name; public bool music, lights, shades, climate; }
        private class CatFloor { public ushort num; public string name; public List<CatRoom> rooms = new List<CatRoom>(); }

        /// <summary>
        /// Rooms-by-floor catalog for the HTML "rooms to include" picker, SCOPED to one
        /// panel's floor scenario (the same rooms it can control via normal navigation).
        /// A room can belong to several floor-groups (that's how per-panel room access is
        /// configured) — we dedupe so each room appears exactly ONCE, under the first floor
        /// in the scenario that contains it. Floors named "ALL" are skipped (whole-house
        /// group). An unknown/zero scenario falls back to the whole house (every floor +
        /// an "Other" group for orphan rooms). This list also defines the panel's editable
        /// scope — see PanelVisibleRoomNums, which must stay in lockstep with it.
        /// </summary>
        private List<CatFloor> BuildFloorsTyped(ushort floorScenario)
        {
            var floors = new List<CatFloor>();
            var seen = new HashSet<ushort>(); // dedupe rooms across floor-groups (first wins)

            List<ushort> floorNums = FloorNumsForScenario(floorScenario);
            bool wholeHouse = !_parent.manager.FloorScenarioZ.ContainsKey(floorScenario);

            foreach (ushort fnum in floorNums)
            {
                if (!_parent.manager.Floorz.ContainsKey(fnum)) continue;
                var flr = _parent.manager.Floorz[fnum];
                if (flr.Name != null && flr.Name.ToUpper() == "ALL") continue; // whole-house group
                var cf = new CatFloor { num = flr.FloorNumber, name = flr.Name };
                if (flr.IncludedRooms != null)
                {
                    foreach (ushort roomNum in flr.IncludedRooms)
                    {
                        if (seen.Contains(roomNum)) continue; // already shown under an earlier floor
                        if (!_parent.manager.RoomZ.ContainsKey(roomNum)) continue;
                        seen.Add(roomNum);
                        var rm = _parent.manager.RoomZ[roomNum];
                        cf.rooms.Add(new CatRoom
                        {
                            num = roomNum,
                            name = rm.Name,
                            music = rm.AudioID > 0,
                            lights = rm.LightsID > 0,
                            shades = rm.ShadesID > 0,
                            climate = rm.ClimateID > 0
                        });
                    }
                }
                if (cf.rooms.Count > 0) floors.Add(cf);
            }

            // Orphan rooms (in no floor) only make sense for the whole-house fallback; a
            // scoped panel must not see rooms outside its scenario.
            if (wholeHouse)
            {
                var other = new CatFloor { num = 0, name = "Other" };
                foreach (var rm in _parent.manager.RoomZ)
                {
                    if (seen.Contains(rm.Key)) continue;
                    other.rooms.Add(new CatRoom
                    {
                        num = rm.Key,
                        name = rm.Value.Name,
                        music = rm.Value.AudioID > 0,
                        lights = rm.Value.LightsID > 0,
                        shades = rm.Value.ShadesID > 0,
                        climate = rm.Value.ClimateID > 0
                    });
                }
                if (other.rooms.Count > 0) floors.Add(other);
            }

            return floors;
        }

        /// <summary>Ordered floor numbers for a scenario; unknown scenario = every floor
        /// (whole-house fallback).</summary>
        private List<ushort> FloorNumsForScenario(ushort floorScenario)
        {
            if (_parent.manager.FloorScenarioZ.ContainsKey(floorScenario) &&
                _parent.manager.FloorScenarioZ[floorScenario].IncludedFloors != null)
            {
                return _parent.manager.FloorScenarioZ[floorScenario].IncludedFloors;
            }
            return _parent.manager.Floorz.Values.OrderBy(f => f.FloorNumber).Select(f => f.FloorNumber).ToList();
        }

        /// <summary>The set of room numbers a panel can see/edit in the quick-action picker —
        /// exactly the rooms BuildFloorsTyped shows for that panel's floor scenario. Rooms
        /// outside this set are preserved untouched when the panel edits an action.</summary>
        private HashSet<ushort> PanelVisibleRoomNums(ushort tpNumber)
        {
            var set = new HashSet<ushort>();
            ushort fs = _parent.manager.touchpanelZ.ContainsKey(tpNumber)
                ? _parent.manager.touchpanelZ[tpNumber].FloorScenario : (ushort)0;
            bool wholeHouse = !_parent.manager.FloorScenarioZ.ContainsKey(fs);
            if (wholeHouse)
            {
                foreach (var k in _parent.manager.RoomZ.Keys) set.Add(k);
                return set;
            }
            foreach (ushort fnum in FloorNumsForScenario(fs))
            {
                if (!_parent.manager.Floorz.ContainsKey(fnum)) continue;
                var flr = _parent.manager.Floorz[fnum];
                if (flr.Name != null && flr.Name.ToUpper() == "ALL") continue;
                if (flr.IncludedRooms == null) continue;
                foreach (ushort r in flr.IncludedRooms)
                    if (_parent.manager.RoomZ.ContainsKey(r)) set.Add(r);
            }
            return set;
        }

        private static object RoomToObj(CatRoom r)
        {
            return new { num = r.num, name = r.name, music = r.music, lights = r.lights, shades = r.shades, climate = r.climate };
        }

        private static int RoomBytes(CatRoom r)
        {
            return JsonConvert.SerializeObject(RoomToObj(r)).Length + 1; // +1 for the comma
        }

        private static int FloorHeaderBytes(CatFloor f)
        {
            return JsonConvert.SerializeObject(new { num = f.num, name = f.name, rooms = new object[0] }).Length + 1;
        }

        /// <summary>
        /// Build the rooms catalog for serial 1533 as chunked frames, each well under the
        /// panel serial-join cap. Greedy-packs rooms by BYTE size (room names vary, so a
        /// fixed room count would be wrong). A single floor's rooms may split across frames;
        /// each frame re-emits the floor header (num/name) for its subset — the HTML merges
        /// floors by num. Frame shape: { seq, part(1-based), total, floors:[...] }. All frames
        /// of one build share one seq so the HTML treats them as a single catalog version.
        /// </summary>
        private List<string> BuildRoomsCatalogFrames(ushort floorScenario)
        {
            int seq;
            lock (storeLock) { seq = ++descriptorSeq; }
            var floors = BuildFloorsTyped(floorScenario);

            var frames = new List<List<CatFloor>>();
            var cur = new List<CatFloor>();
            CatFloor curFloor = null;
            int curBytes = RoomsFrameBaseBytes;

            foreach (var f in floors)
            {
                curFloor = null; // a new source floor always needs its own header in this frame
                foreach (var r in f.rooms)
                {
                    int roomBytes = RoomBytes(r);
                    int headerBytes = (curFloor != null) ? 0 : FloorHeaderBytes(f);
                    // flush the frame if this room (plus a header if the floor isn't open yet)
                    // would push it over budget — but never flush an empty frame (a lone
                    // oversized room, which won't happen at ~100 B/room, still gets placed).
                    if (cur.Count > 0 && curBytes + headerBytes + roomBytes > RoomsFrameBudget)
                    {
                        frames.Add(cur);
                        cur = new List<CatFloor>();
                        curFloor = null;
                        curBytes = RoomsFrameBaseBytes;
                        headerBytes = FloorHeaderBytes(f);
                    }
                    if (curFloor == null)
                    {
                        curFloor = new CatFloor { num = f.num, name = f.name };
                        cur.Add(curFloor);
                        curBytes += headerBytes;
                    }
                    curFloor.rooms.Add(r);
                    curBytes += roomBytes;
                }
            }
            if (cur.Count > 0) frames.Add(cur);
            if (frames.Count == 0) frames.Add(new List<CatFloor>()); // empty catalog -> one empty frame

            int total = frames.Count;
            var result = new List<string>(total);
            for (int i = 0; i < total; i++)
            {
                var floorObjs = frames[i].Select(cf => new
                {
                    num = cf.num,
                    name = cf.name,
                    rooms = cf.rooms.Select(RoomToObj).ToArray()
                }).ToArray();
                result.Add(JsonConvert.SerializeObject(new { seq, part = i + 1, total, floors = floorObjs }));
            }
            return result;
        }

        /// <summary>
        /// Push the chunked rooms catalog to one HTML panel, PACED. A serial join holds one
        /// current value, so writing all frames back-to-back can let the panel miss
        /// intermediate frames; we send the first immediately and space the rest by
        /// RoomsFrameGapMs. A fresh catalog cancels any in-flight paced send to this panel so
        /// frames of two different seqs never interleave on the join.
        /// </summary>
        private void SendRoomsCatalogPaced(UI.TouchpanelUI tp, List<string> frames)
        {
            SendFramesPaced(tp, RoomsJoin, frames, activeRoomSends, roomSendLock, RoomsFrameGapMs);
        }

        /// <summary>Push the chunked descriptor (1530) to one HTML panel, PACED — see
        /// SendFramesPaced. A fresh descriptor cancels any in-flight paced send to this panel.</summary>
        private void SendDescriptorPaced(UI.TouchpanelUI tp, List<string> frames)
        {
            SendFramesPaced(tp, DescriptorJoin, frames, activeDescriptorSends, descSendLock, DescriptorFrameGapMs);
        }

        /// <summary>One paced multi-frame send to one panel on one serial join (see SendFramesPaced).</summary>
        private sealed class PacedSend
        {
            public UI.TouchpanelUI Tp;
            public ushort Join;
            public List<string> Frames;
            public long GapMs;
            public int Next;                  // next frame to write; only one WritePacedFrame runs at a time
            public volatile bool Cancelled;
            public CTimer Timer;              // the one-shot that writes the next frame (guarded by lock(this))
        }

        /// <summary>
        /// Push a list of chunked JSON frames to one panel on a single serial join, PACED. A
        /// serial join holds one current value, so writing all frames back-to-back can let the
        /// panel miss intermediate frames; we send the first immediately and each next one gapMs
        /// after the previous write RETURNS. A fresh send cancels any in-flight paced send to this
        /// panel (tracked in `active`, keyed by tp.Number) so frames of two different seqs never
        /// interleave on the join. Shared by the rooms catalog (1533), the descriptor (1530) and
        /// membership (1534).
        ///
        /// SELF-CHAINED ONE-SHOT TIMER, never a repeating one (2026-11-24). The repeating 120 ms
        /// timer this replaces kept firing while a write was blocked. During a TLDM stall every
        /// tick started another thread waiting on the same write, and when they were released the
        /// shared index ran past the end: thousands of "Index was out of range" errors in a second
        /// (30 BPT 11-19), the first frame written over and over, the later frames skipped, and
        /// extra threads blocked while App01 was already stuck. Now a slow write only delays the
        /// rest of the set. The write is also made OUTSIDE activeLock, which is shared by every
        /// panel, so a write stuck on one panel can't hold up sends to all the others.
        /// </summary>
        private void SendFramesPaced(UI.TouchpanelUI tp, ushort join, List<string> frames,
                                     Dictionary<ushort, PacedSend> active, object activeLock, long gapMs)
        {
            if (tp == null || !tp.HTML_UI || tp.UserInterface == null || frames == null || frames.Count == 0) return;

            var send = new PacedSend { Tp = tp, Join = join, Frames = frames, GapMs = gapMs };
            lock (activeLock)
            {
                PacedSend prior;
                if (active.TryGetValue(tp.Number, out prior) && prior != null) CancelPacedSend(prior);
                active[tp.Number] = send;
            }
            WritePacedFrame(send, active, activeLock);   // first frame now, on the caller's thread
        }

        // One lock per panel+join, held only while a frame is written to that panel on that join.
        // It keeps frames of two sets in order: the page restarts its buffer whenever seq changes
        // (quickActions.js), so an old set's frame landing after a new set's first frame would
        // leave the new set incomplete. A stuck write to one panel blocks only that panel's join.
        private readonly Dictionary<int, object> frameWriteLocks = new Dictionary<int, object>();

        private object FrameWriteLock(ushort tpNumber, ushort join)
        {
            int key = (join << 16) | tpNumber;
            lock (frameWriteLocks)
            {
                object o;
                if (!frameWriteLocks.TryGetValue(key, out o)) { o = new object(); frameWriteLocks[key] = o; }
                return o;
            }
        }

        private static void CancelPacedSend(PacedSend s)
        {
            CTimer t;
            lock (s)
            {
                s.Cancelled = true;
                t = s.Timer;
                s.Timer = null;
            }
            if (t != null) { try { t.Stop(); t.Dispose(); } catch { } }
        }

        /// <summary>Write the next frame of a paced send, then schedule the one after it. The next
        /// one is scheduled only after this write returns, so calls for one send never overlap.</summary>
        private void WritePacedFrame(PacedSend s, Dictionary<ushort, PacedSend> active, object activeLock)
        {
            if (s.Cancelled) return;
            int i = s.Next;
            if (i >= s.Frames.Count) { FinishPacedSend(s, active, activeLock); return; }
            s.Next = i + 1;

            string frame = s.Frames[i];
            lock (FrameWriteLock(s.Tp.Number, s.Join))
            {
                // Checked again under the lock: a newer set may have replaced this one while we
                // waited, and nothing of the old set may follow the new set's frames.
                if (s.Cancelled) return;
                try
                {
                    if (s.Tp.HTML_UI && s.Tp.UserInterface != null)
                    {
                        // Timed by the flight recorder: a frame stuck in its write shows up in a
                        // STUCK dump and its HISTORY by panel, join and frame number.
                        Diagnostics.DispatchMonitor.Run("QA TP-" + s.Tp.Number,
                            string.Format("frame join-{0} {1}/{2} len {3}", s.Join, i + 1, s.Frames.Count, frame.Length),
                            () => { s.Tp.UserInterface.StringInput[s.Join].StringValue = frame; });
                    }
                }
                catch (Exception ex) { ErrorLog.Error("QuickActions frame join-{0} TP-{1} error: {2}", s.Join, s.Tp.Number, ex.Message); }
            }

            if (s.Next >= s.Frames.Count) { FinishPacedSend(s, active, activeLock); return; }

            CTimer fired;
            lock (s)
            {
                if (s.Cancelled) return;          // CancelPacedSend disposes the timer that fired
                fired = s.Timer;                  // the one-shot that ran this call; null for frame 1
                // 2-arg (callback, dueTime) = ONE-SHOT.
                s.Timer = new CTimer(_ => WritePacedFrame(s, active, activeLock), s.GapMs);
            }
            if (fired != null) { try { fired.Dispose(); } catch { } }
        }

        private static void FinishPacedSend(PacedSend s, Dictionary<ushort, PacedSend> active, object activeLock)
        {
            CTimer t;
            lock (s) { t = s.Timer; s.Timer = null; }
            if (t != null) { try { t.Dispose(); } catch { } }
            lock (activeLock)
            {
                PacedSend cur;
                if (active.TryGetValue(s.Tp.Number, out cur) && ReferenceEquals(cur, s)) active.Remove(s.Tp.Number);
            }
        }

        /// <summary>Push the descriptor + rooms catalog to one HTML panel (boot / panel-online re-send).</summary>
        public void SendDescriptorTo(UI.TouchpanelUI tp)
        {
            try
            {
                if (tp == null || !tp.HTML_UI || tp.UserInterface == null) return;
                SendDescriptorPaced(tp, BuildDescriptorFrames());
                SendRoomsCatalogPaced(tp, BuildRoomsCatalogFrames(tp.FloorScenario)); // scoped to this panel
            }
            catch (Exception ex)
            {
                ErrorLog.Error("QuickActions SendDescriptorTo error: {0}", ex.Message);
            }
        }

        /// <summary>Descriptor only. The rooms catalog is NOT re-sent here: it's a chunked,
        /// paced multi-frame send that takes ~1s, and this is called on every action edit
        /// (favorite/move/schedule/create/delete) — re-sending would cancel an in-flight
        /// catalog mid-stream. The catalog is essentially static (rooms/floors config), so
        /// it's sent on panel connect (SendDescriptorTo) and on demand (requestCatalog).</summary>
        public void SendDescriptorToAll()
        {
            // Build the frames ONCE — the descriptor content is identical for every panel
            // (unlike the rooms catalog, which is panel-scoped) — then paced-send to each.
            var frames = BuildDescriptorFrames();
            foreach (var tp in _parent.manager.touchpanelZ)
            {
                try
                {
                    if (tp.Value.HTML_UI && tp.Value.UserInterface != null)
                        SendDescriptorPaced(tp.Value, frames);
                }
                catch (Exception ex)
                {
                    ErrorLog.Error("QuickActions descriptor to TP-{0} error: {1}", tp.Key, ex.Message);
                }
            }
        }

        /// <summary>Send just the strip descriptor to one panel (HTML "requestDescriptor"
        /// pull on load). Small single write — safe even mid-load.</summary>
        public void SendDescriptorOnly(UI.TouchpanelUI tp)
        {
            if (tp == null || !tp.HTML_UI || tp.UserInterface == null) return;
            try { SendDescriptorPaced(tp, BuildDescriptorFrames()); }
            catch (Exception ex) { ErrorLog.Error("QuickActions SendDescriptorOnly error: {0}", ex.Message); }
        }

        /// <summary>(Re)send just the rooms catalog to one panel — panel connect and the
        /// HTML "requestCatalog" command both land here.</summary>
        public void SendRoomsCatalogTo(UI.TouchpanelUI tp)
        {
            if (tp == null || !tp.HTML_UI || tp.UserInterface == null) return;
            SendRoomsCatalogPaced(tp, BuildRoomsCatalogFrames(tp.FloorScenario)); // scoped to this panel
        }

        /// <summary>Send one action's room membership to a panel on demand (edit pencil), CHUNKED
        /// and PACED. includedRooms is small, but MUSIC actions also carry a per-room source-name
        /// map that scales with room count and can exceed the serial cap on a large home, so this
        /// goes through the same frame machinery as 1530/1533. null includedRooms = whole-house.</summary>
        private void SendMembership(ushort tpNumber, int id)
        {
            if (!_parent.manager.touchpanelZ.ContainsKey(tpNumber)) return;
            var tp = _parent.manager.touchpanelZ[tpNumber];
            if (!tp.HTML_UI || tp.UserInterface == null) return;
            SendFramesPaced(tp, MembershipJoin, BuildMembershipFrames(id),
                            activeMembershipSends, membershipSendLock, MembershipFrameGapMs);
        }

        /// <summary>Rooms with a music source on right now, sent on the membership join (1534)
        /// for the create-music picker to pre-check and label. Frame shape:
        /// {seq, playingRooms:[roomNum...], roomSrc:{roomNum:srcNum}, srcNames:{srcNum:name}}
        /// — no id, which is how the HTML tells it apart from a membership frame. Numbers per
        /// room plus one name per distinct source keeps this to a single frame even on a large
        /// home. Older HTML reads only playingRooms and ignores the rest.</summary>
        private void SendPlayingRooms(ushort tpNumber)
        {
            if (!_parent.manager.touchpanelZ.ContainsKey(tpNumber)) return;
            var tp = _parent.manager.touchpanelZ[tpNumber];
            if (!tp.HTML_UI || tp.UserInterface == null) return;
            int seq;
            lock (storeLock) { seq = ++membershipSeq; }
            var playing = new List<ushort>();
            // What each playing room is playing, for the source label beside it in the picker.
            // Sent as roomNum → source NUMBER plus one name per DISTINCT source, so the frame
            // grows by a few bytes per room instead of a full name per room — a large home with
            // every room on stays under the ~1 KB serial cap. Rooms absent from roomSrc are off.
            var roomSrc = new Dictionary<string, ushort>();
            var srcNames = new Dictionary<string, string>();
            foreach (var rm in _parent.manager.RoomZ)
            {
                ushort src = rm.Value.CurrentMusicSrc;
                if (rm.Value.AudioID == 0 || src == 0) continue;
                playing.Add(rm.Key);
                roomSrc[rm.Key.ToString()] = src;
                string key = src.ToString();
                if (!srcNames.ContainsKey(key))
                    srcNames[key] = _parent.manager.MusicSourceZ.ContainsKey(src)
                        ? _parent.manager.MusicSourceZ[src].Name
                        : ("Source " + src);
            }
            string json = JsonConvert.SerializeObject(new { seq, playingRooms = playing, roomSrc, srcNames });
            SendFramesPaced(tp, MembershipJoin, new List<string> { json },
                            activeMembershipSends, membershipSendLock, MembershipFrameGapMs);
        }

        /// <summary>Build the chunked membership frames for one action. includedRooms (bounded)
        /// rides in every frame header so any single frame seeds the picker's checks; the music
        /// roomSources map (source 0 = "Off") is greedily packed across frames under the budget.
        /// Non-music / small actions produce exactly one frame (part=1,total=1). seq makes each
        /// write distinct so re-requesting the SAME action still fires the panel's subscribe
        /// callback (see membershipSeq). Frame shape:
        /// {seq, part, total, id, includedRooms:[...]|null, roomSources:{roomNum:name}|null}.</summary>
        private List<string> BuildMembershipFrames(int id)
        {
            int seq;
            lock (storeLock) { seq = ++membershipSeq; }
            var action = FindAction(id);
            List<ushort> inc = action != null ? action.IncludedRooms : null;

            // Music actions carry each room's saved source NAME so the edit-rooms picker can show
            // it beside the room (source 0 = "Off"). Keyed by room number to match the picker
            // rows; null for non-music (HTML ignores it then). Snapshot stores zones by audioId,
            // so map audioId → room number first.
            Dictionary<string, string> roomSources = null;
            if (action != null && action.Subsystem == "music" && action.Music != null)
            {
                roomSources = new Dictionary<string, string>();
                var audioToRoom = new Dictionary<ushort, ushort>();
                foreach (var rm in _parent.manager.RoomZ)
                    if (rm.Value.AudioID > 0 && !audioToRoom.ContainsKey(rm.Value.AudioID))
                        audioToRoom[rm.Value.AudioID] = rm.Key;
                foreach (var z in action.Music.Zones)
                {
                    if (!audioToRoom.ContainsKey(z.AudioId)) continue;
                    string srcName = z.Source == 0
                        ? "Off"
                        : (_parent.manager.MusicSourceZ.ContainsKey(z.Source)
                            ? _parent.manager.MusicSourceZ[z.Source].Name
                            : ("Source " + z.Source));
                    roomSources[audioToRoom[z.AudioId].ToString()] = srcName;
                }
            }

            // Non-music (or empty source map): a single frame — includedRooms alone is bounded.
            if (roomSources == null || roomSources.Count == 0)
                return new List<string> {
                    JsonConvert.SerializeObject(new { seq, part = 1, total = 1, id, includedRooms = inc, roomSources })
                };

            // Header size (seq/part/total/id + full includedRooms) is repeated in every frame, so
            // it counts against each frame's budget. Measure it once from a real empty-body frame.
            int headerBytes = JsonConvert.SerializeObject(
                new { seq, part = 99, total = 99, id, includedRooms = inc, roomSources = new Dictionary<string, string>() }).Length
                + MembershipFrameBaseBytes;

            var frames = new List<Dictionary<string, string>>();
            var cur = new Dictionary<string, string>();
            int curBytes = headerBytes;
            foreach (var kv in roomSources)
            {
                int entryBytes = kv.Key.Length + (kv.Value != null ? kv.Value.Length : 0) + 8; // "key":"val",
                // flush if this entry would push the frame over budget — but never flush an empty
                // frame (a lone oversized entry still gets placed on its own frame).
                if (cur.Count > 0 && curBytes + entryBytes > MembershipFrameBudget)
                {
                    frames.Add(cur);
                    cur = new Dictionary<string, string>();
                    curBytes = headerBytes;
                }
                cur[kv.Key] = kv.Value;
                curBytes += entryBytes;
            }
            if (cur.Count > 0) frames.Add(cur);

            int total = frames.Count;
            var result = new List<string>(total);
            for (int i = 0; i < total; i++)
                result.Add(JsonConvert.SerializeObject(
                    new { seq, part = i + 1, total, id, includedRooms = inc, roomSources = frames[i] }));
            return result;
        }

        // ─── Result (1532) ─────────────────────────────────────────────────

        private void SendResult(ushort tpNumber, string forCmd, bool ok, string reason, string message)
        {
            try
            {
                if (!_parent.manager.touchpanelZ.ContainsKey(tpNumber)) return;
                var tp = _parent.manager.touchpanelZ[tpNumber];
                if (!tp.HTML_UI || tp.UserInterface == null) return;
                string json = JsonConvert.SerializeObject(new
                {
                    seq = ++resultSeq,
                    forCmd,
                    ok,
                    reason = reason ?? string.Empty,
                    message = message ?? string.Empty
                });
                tp.UserInterface.StringInput[ResultJoin].StringValue = json;
            }
            catch (Exception ex)
            {
                ErrorLog.Error("QuickActions SendResult error: {0}", ex.Message);
            }
        }

        // ─── Command (1531) ────────────────────────────────────────────────

        /// <summary>Entry point from TouchpanelUI.SigChange for serial join 1531.</summary>
        public void HandleCommand(ushort tpNumber, string json)
        {
            if (string.IsNullOrEmpty(json)) return;
            try
            {
                var obj = JObject.Parse(json);
                string cmd = (string)obj["cmd"] ?? string.Empty;
                CrestronConsole.PrintLine("QuickActions: TP-{0} cmd \"{1}\"", tpNumber, cmd);
                switch (cmd)
                {
                    case "recall":
                        Recall(tpNumber, (int?)obj["id"] ?? 0);
                        break;
                    case "create":
                        List<ushort> includeRooms = null;
                        var arr = obj["includeRooms"] as JArray;
                        if (arr != null && arr.Count > 0)
                        {
                            includeRooms = arr.Select(t => (ushort)t).ToList();
                        }
                        Create(tpNumber, ((string)obj["subsystem"] ?? string.Empty).ToLower(), (string)obj["name"], includeRooms);
                        break;
                    case "delete":
                        Delete(tpNumber, (int?)obj["id"] ?? 0);
                        break;
                    case "favorite":
                        SetFavorite(tpNumber, (int?)obj["id"] ?? 0, (bool?)obj["value"] ?? false);
                        break;
                    case "rename":
                        Rename(tpNumber, (int?)obj["id"] ?? 0, (string)obj["name"]);
                        break;
                    case "setSchedules":
                        SetSchedules(tpNumber, (int?)obj["id"] ?? 0, obj["schedules"] as JArray);
                        break;
                    case "move":
                        Move((int?)obj["id"] ?? 0, (int?)obj["dir"] ?? 0);
                        break;
                    case "setRooms":
                        List<ushort> setRoomsList = null;
                        var setArr = obj["includeRooms"] as JArray;
                        if (setArr != null && setArr.Count > 0)
                        {
                            setRoomsList = setArr.Select(t => (ushort)t).ToList();
                        }
                        SetRooms(tpNumber, (int?)obj["id"] ?? 0, setRoomsList);
                        break;
                    case "requestCatalog":
                        // HTML asks for the rooms catalog on demand (e.g. opening the room
                        // picker with an empty catalog) — isolated, reliable re-send.
                        if (_parent.manager.touchpanelZ.ContainsKey(tpNumber))
                            SendRoomsCatalogTo(_parent.manager.touchpanelZ[tpNumber]);
                        break;
                    case "requestDescriptor":
                        // HTML pulls the strip descriptor on load. Server-side re-send on
                        // panel-online can fire before this page subscribed (panel reload
                        // race); this pull closes that gap.
                        if (_parent.manager.touchpanelZ.ContainsKey(tpNumber))
                            SendDescriptorOnly(_parent.manager.touchpanelZ[tpNumber]);
                        break;
                    case "getRooms":
                        // HTML asks for ONE action's room membership (edit pencil). Kept off
                        // the always-on descriptor because it's variable-length per action.
                        SendMembership(tpNumber, (int?)obj["id"] ?? 0);
                        break;
                    case "getPlayingRooms":
                        // HTML asks which rooms have music on right now, to pre-check them
                        // in the create-music room picker.
                        SendPlayingRooms(tpNumber);
                        break;
                    default:
                        CrestronConsole.PrintLine("QuickActions: unknown cmd \"{0}\"", cmd);
                        break;
                }
            }
            catch (Exception ex)
            {
                ErrorLog.Error("QuickActions HandleCommand error: {0} json: {1}", ex.Message, json);
            }
        }

        private QuickAction FindAction(int id)
        {
            lock (storeLock)
            {
                return store.Actions.FirstOrDefault(a => a.Id == id);
            }
        }

        // ─── Recall ────────────────────────────────────────────────────────

        private void Recall(ushort tpNumber, int id)
        {
            var action = FindAction(id);
            if (action == null)
            {
                SendResult(tpNumber, "recall", false, "notFound", "Quick action not found");
                return;
            }
            switch (action.Subsystem)
            {
                case "music":
                    RecallMusic(action.Music, _parent.PanelLabel(tpNumber) + " quick action \"" + action.Name + "\"");
                    SendResult(tpNumber, "recall", true, "", action.Name);
                    break;
                case "climate":
                    RecallClimate(action.Climate);
                    SendResult(tpNumber, "recall", true, "", action.Name);
                    break;
                case "lights":
                case "shades":
                    RecallHouseScene(tpNumber, action);
                    break;
                default:
                    SendResult(tpNumber, "recall", false, "badSubsystem", "Unknown subsystem");
                    break;
            }
        }

        /// <summary>
        /// Whole-house music recall from a JSON payload. Mirrors
        /// MusicSystemControl.RecallMusicPreset (which reads the legacy XML arrays):
        /// switch every zone first, then send volumes on a 3 s timer so switching
        /// settles. Shares RecallMusicPresetTimerBusy / the NAX panel-refresh timer
        /// so XML and JSON recalls can't run interleaved refresh cycles.
        /// </summary>
        private void RecallMusic(MusicPayload payload, string via)
        {
            if (payload == null || payload.Zones == null) return;
            var music = _parent.musicSystemControl;

            // Hold the "recall in progress" flag for the WHOLE paced sweep. It used to be cleared
            // by a CTimer(cb, 0, 5000) — dueTime 0, so the "settle" callback actually ran
            // IMMEDIATELY, on another thread, at the same moment as the first zone's tick. That
            // cleared the flag before the sweep had begun (so NAX output feedback and media-player
            // flips were no longer suppressed) and ran the whole-panel text refresh concurrently
            // with the first zone's source-change handlers. The settle/refresh is now scheduled
            // from the END of the sweep instead (see applyNext below).
            if (_parent.nax.NAXoutputChangedTimer != null)
            {
                _parent.nax.NAXoutputChangedTimer.Stop();
                _parent.nax.NAXoutputChangedTimer.Dispose();
                _parent.nax.NAXoutputChangedTimer = null;
            }
            music.RecallMusicPresetTimerBusy = true;

            // Build the ordered switch list (one entry per snapshot zone that maps to a real
            // audio output) up front, then apply it PACED — one zone per tick. Doing all the
            // source-select + multicast-string writes synchronously floods the EISC/NAX and most
            // zones never negotiate their AES67 stream (see musicRecallTimer). Volumes go out
            // once, AFTER every zone has switched and had a moment to settle.
            var byAudioId = payload.Zones.ToDictionary(z => z.AudioId, z => z);
            var steps = new List<ZoneSwitchStep>();
            foreach (var rm in _parent.manager.RoomZ)
            {
                ushort switcherOutputNum = rm.Value.AudioID;
                if (switcherOutputNum > 0 && byAudioId.ContainsKey(switcherOutputNum))
                {
                    steps.Add(new ZoneSwitchStep
                    {
                        Output = switcherOutputNum,
                        RoomNumber = rm.Value.Number,
                        Source = byAudioId[switcherOutputNum].Source // 0 = zone off
                    });
                }
            }

            var zones = payload.Zones;
            if (musicRecallTimer != null) { musicRecallTimer.Stop(); musicRecallTimer.Dispose(); musicRecallTimer = null; }
            if (volumeTimer != null) { volumeTimer.Stop(); volumeTimer.Dispose(); }

            // Apply the switch list one zone at a time via a SELF-CHAINED ONE-SHOT timer: each
            // tick does its zone, then schedules the NEXT. Do NOT use a repeating CTimer here —
            // its callback runs on a threadpool thread, and SwitcherSelectMusicSource + the NAX
            // feedback it triggers can overrun the period. When a tick overruns, the next fires
            // CONCURRENTLY and two overlapping ticks race on the shared index: some zones get
            // switched twice and others are SKIPPED entirely (observed in the console: out 11/14
            // sent twice, out 13 never sent → that room stayed off). One-shot chaining guarantees
            // strictly sequential, non-overlapping execution — the next timer isn't even created
            // until the current tick finishes its work.
            int idx = 0;
            int myGen = ++musicRecallGen; // a newer recall supersedes this chain (guard below)
            CTimerCallbackFunction applyNext = null;
            applyNext = o =>
            {
                if (myGen != musicRecallGen) return; // a newer recall started — abandon this sweep

                if (idx >= steps.Count)
                {
                    // all zones switched — send volumes after a short settle so the streams are up
                    // before volume rides in (mirrors the original 3 s volume stagger).
                    volumeTimer = new CTimer(v =>
                    {
                        foreach (var z in zones)
                        {
                            if (z.AudioId > 0 && z.Source > 0)
                            {
                                _parent.musicEISC1.UShortInput[z.AudioId].UShortValue = z.Volume;
                            }
                        }
                    }, 3000);

                    // Settle: once every zone has switched (and the NAX has had a moment to
                    // report back), refresh every panel's text once and release the busy flag.
                    // One-shot, scheduled from here so it can never overlap a zone tick.
                    _parent.nax.NAXoutputChangedTimer = new CTimer(st =>
                    {
                        if (myGen != musicRecallGen) return; // a newer recall owns the flag now
                        try
                        {
                            music.UpdateAllPanelsTextWhenAudioChanges(suppressPageFlip: true); // recall is whole-house from the home page — update text but never flip a panel to the media player
                        }
                        catch (Exception ex)
                        {
                            ErrorLog.Error("QuickActions: music recall panel refresh failed: {0}", ex);
                            CrestronConsole.PrintLine("QuickActions: music recall panel refresh failed: {0}", ex.Message);
                        }
                        finally
                        {
                            music.RecallMusicPresetTimerBusy = false;
                        }
                    }, 3000);
                    return;
                }

                var s = steps[idx];
                idx++;
                try
                {
                    // Same two calls as the original synchronous loop, now one zone per tick.
                    // (SwitcherSelectMusicSource internally calls ReceiverOnOff for src>0; the explicit
                    // call still matters for src==0 receiver rooms, so keep both.)
                    music.SwitcherSelectMusicSource(s.Output, s.Source, via); // src 0 = zone off
                    music.ReceiverOnOffFromDistAudio(s.RoomNumber, s.Source);
                }
                catch (Exception ex)
                {
                    // An exception escaping a CTimer callback goes to the error log only and —
                    // because the next tick is scheduled at the END of this one — silently ended
                    // the whole sweep after that zone ("quick action only turns on the first
                    // room"). Log it where it will be seen and carry on with the next zone.
                    ErrorLog.Error("QuickActions: music recall zone out {0} room {1} src {2} failed: {3}", s.Output, s.RoomNumber, s.Source, ex);
                    CrestronConsole.PrintLine("QuickActions: music recall zone out {0} room {1} src {2} FAILED: {3}\r\n{4}", s.Output, s.RoomNumber, s.Source, ex.Message, ex.StackTrace);
                }
                if (myGen != musicRecallGen) return; // superseded while this zone was switching
                musicRecallTimer = new CTimer(applyNext, MusicZoneSwitchGapMs); // schedule next zone
            };
            musicRecallTimer = new CTimer(applyNext, 0); // first zone immediately
        }

        /// <summary>
        /// Whole-house climate recall from a JSON payload. Join scheme matches
        /// QuickActionControl.RecallClimatePreset: HVACEISC mode pulse bools at
        /// zone/+100/+200/+300, setpoints ushort at +100/+200 scaled ×10.
        ///
        /// Several rooms may share one Climate ID (a single HVAC zone covering more than
        /// one room), so the payload can hold repeated entries for the same zone and the
        /// room loop can reach the same zone more than once. Build the lookup
        /// duplicate-tolerantly — ToDictionary throws on a repeated key, which used to abort
        /// the whole recall before a single join was written — and pulse each zone once.
        ///
        /// STAGGERED IN TWO PHASES: ALL mode pulses first (one per ClimateModeGapMs), then —
        /// after ClimateModeToSetpointGapMs of settle — ALL setpoints (one zone per
        /// ClimateSetpointGapMs). This used to fire every zone's mode and setpoints
        /// back-to-back in one synchronous pass; behind this EISC is a CoolMaster gateway onto
        /// a VRF bus that takes one command at a time, so a whole-house recall handed it dozens
        /// of writes with zero spacing.
        ///
        /// SIMPL-SIDE CONSEQUENCE: the setpoint analog no longer arrives INSIDE the mode pulse.
        /// Each pulse now completes on its own and the matching analog lands at least
        /// ClimateModeToSetpointGapMs later, so logic that latched the setpoint on the mode
        /// pulse's edge must act on the analog's own change instead.
        /// </summary>
        public void RecallClimatePayload(ClimatePayload payload)
        {
            // Entry point for callers outside the JSON store — the native-panel XML preset path
            // in QuickActionControl.RecallClimatePreset. Routing it through the same sweep keeps
            // ONE pacing implementation, and makes a recall from either quick-action system
            // supersede an in-flight sweep from the other instead of interleaving with it.
            RecallClimate(payload);
        }

        private void RecallClimate(ClimatePayload payload)
        {
            if (payload == null || payload.Zones == null) return;
            var byClimateId = new Dictionary<ushort, ClimateZoneSetting>();
            foreach (var saved in payload.Zones)
            {
                if (saved == null) continue;
                byClimateId[saved.ClimateId] = saved; // repeats describe the same zone; last wins
            }

            // Resolve every zone's work up front (config lookups, mode/setpoint join selection,
            // ×10 scaling) so the timer ticks below only touch the EISC.
            var steps = new List<ClimateStep>();
            var zonesSent = new HashSet<ushort>();
            foreach (var rm in _parent.manager.RoomZ)
            {
                ushort zone = rm.Value.ClimateID;
                if (zone == 0 || !byClimateId.ContainsKey(zone)) continue;
                if (!zonesSent.Add(zone)) continue; // an earlier room already drove this zone
                var z = byClimateId[zone];
                if (z.Mode < 1 || z.Mode > 4) continue;

                var step = new ClimateStep { Zone = zone, Mode = z.Mode };
                if (z.Mode != 4) // Off carries no setpoint
                {
                    if (rm.Value.ClimateAutoModeIsSingleSetpoint)
                    {
                        // One physical setpoint no matter the mode, so send it to BOTH join
                        // groups (+100 and +200) and let it land on whichever one the gateway
                        // reads. Resolving the value is the other half of this: such a stat
                        // usually reports ONLY on the auto feedback joins (301-400), leaving
                        // HeatSp/CoolSp at 0 — a Heat- or Cool-mode recall used to write a
                        // literal 0 to the EISC because of that.
                        ushort sp = EffectiveSingleSetpoint(z);
                        step.WriteHeatJoin = step.WriteCoolJoin = sp > 0;
                        step.HeatValue = step.CoolValue = (ushort)(sp * 10);
                    }
                    else
                    {
                        // Dual-setpoint zone: unchanged join selection — auto drives both,
                        // heat only +100, cool only +200.
                        step.WriteHeatJoin = z.Mode == 1 || z.Mode == 2;
                        step.WriteCoolJoin = z.Mode == 1 || z.Mode == 3;
                        step.HeatValue = (ushort)(z.HeatSp * 10);
                        step.CoolValue = (ushort)(z.CoolSp * 10);
                    }
                }
                steps.Add(step);
            }
            if (steps.Count == 0) return;

            if (climateRecallTimer != null) { climateRecallTimer.Stop(); climateRecallTimer.Dispose(); climateRecallTimer = null; }

            // Self-chained ONE-SHOT sweep, same shape as the music recall above: each tick does
            // its one write and then schedules the next, which guarantees strictly sequential,
            // non-overlapping execution. A repeating CTimer would let a slow tick overrun its
            // period and race the next one on the shared index.
            int idx = 0;
            bool sendingSetpoints = false;
            int myGen = ++climateRecallGen; // a newer recall supersedes this chain (guard below)
            CTimerCallbackFunction applyNext = null;
            applyNext = o =>
            {
                if (myGen != climateRecallGen) return; // a newer recall started — abandon this sweep

                if (idx >= steps.Count)
                {
                    if (sendingSetpoints) return; // both phases complete
                    sendingSetpoints = true;      // modes are out — let them settle, then setpoints
                    idx = 0;
                    climateRecallTimer = new CTimer(applyNext, ClimateModeToSetpointGapMs);
                    return;
                }

                var s = steps[idx];
                idx++;

                if (!sendingSetpoints)
                {
                    // Phase 1 — mode pulse: 1 auto → zone, 2 heat → +100, 3 cool → +200,
                    // 4 off → +300.
                    ushort join = (ushort)(s.Mode == 1 ? s.Zone
                                         : s.Mode == 2 ? s.Zone + 100
                                         : s.Mode == 3 ? s.Zone + 200
                                                       : s.Zone + 300);
                    _parent.HVACEISC.BooleanInput[join].BoolValue = true;
                    _parent.HVACEISC.BooleanInput[join].BoolValue = false;
                    climateRecallTimer = new CTimer(applyNext, ClimateModeGapMs);
                    return;
                }

                // Phase 2 — setpoints.
                bool wrote = false;
                if (s.WriteHeatJoin)
                {
                    _parent.HVACEISC.UShortInput[(ushort)(s.Zone + 100)].UShortValue = s.HeatValue;
                    wrote = true;
                }
                if (s.WriteCoolJoin)
                {
                    _parent.HVACEISC.UShortInput[(ushort)(s.Zone + 200)].UShortValue = s.CoolValue;
                    wrote = true;
                }
                // Zones with nothing to send (Off, or no usable setpoint) don't cost a gap.
                climateRecallTimer = new CTimer(applyNext, wrote ? ClimateSetpointGapMs : 0);
            };
            climateRecallTimer = new CTimer(applyNext, 0); // first mode pulse immediately
        }

        /// <summary>The one physical setpoint of a single-setpoint zone. Prefers the field
        /// matching the saved mode, then falls back to any non-zero reading — which field is
        /// populated depends on which feedback joins that thermostat actually reports on
        /// (101-200 heat, 201-300 cool, 301-400 auto single setpoint, analog or serial).</summary>
        private static ushort EffectiveSingleSetpoint(ClimateZoneSetting z)
        {
            ushort preferred = z.Mode == 2 ? z.HeatSp : z.Mode == 3 ? z.CoolSp : z.AutoSp;
            if (preferred > 0) return preferred;
            if (z.AutoSp > 0) return z.AutoSp;
            if (z.HeatSp > 0) return z.HeatSp;
            return z.CoolSp;
        }

        private void RecallHouseScene(ushort tpNumber, QuickAction action)
        {
            var ctrl = SceneControl(action.Subsystem);
            if (ctrl == null || !ctrl.IsConfigured)
            {
                SendResult(tpNumber, "recall", false, "eiscOffline", "Lighting system is not available");
                return;
            }
            if (!action.SceneIndex.HasValue)
            {
                SendResult(tpNumber, "recall", false, "notFound", "Scene reference missing");
                return;
            }
            // 201 + index = whole-house recall (Lighting4Series HandleSaveCommand)
            bool sent = ctrl.SendHouseSceneCommand(tpNumber, (ushort)(201 + action.SceneIndex.Value));
            SendResult(tpNumber, "recall", sent, sent ? "" : "eiscOffline", sent ? action.Name : "Lighting system is not available");
        }

        // ─── Create ────────────────────────────────────────────────────────

        /// <param name="includeRooms">Room numbers to include in the snapshot; null = all
        /// rooms (whole-house). Excluded rooms are left untouched when recalling.</param>
        private void Create(ushort tpNumber, string subsystem, string name, List<ushort> includeRooms)
        {
            name = (name ?? string.Empty).Trim();
            if (name.Length == 0)
            {
                SendResult(tpNumber, "create", false, "badName", "Name cannot be empty");
                return;
            }
            if (name.Length > MaxNameLength) name = name.Substring(0, MaxNameLength);

            if (!QuickActionsEnabledFor(subsystem))
            {
                SendResult(tpNumber, "create", false, "disabled", "Quick actions are disabled for this subsystem");
                return;
            }

            switch (subsystem)
            {
                case "music":
                    if (!SystemHasMusic())
                    {
                        SendResult(tpNumber, "create", false, "noSubsystem", "No music zones in this system");
                        return;
                    }
                    AddAction(SnapshotMusic(name, includeRooms));
                    SendResult(tpNumber, "create", true, "", name);
                    break;
                case "climate":
                    if (!SystemHasClimate())
                    {
                        SendResult(tpNumber, "create", false, "noSubsystem", "No climate zones in this system");
                        return;
                    }
                    AddAction(SnapshotClimate(name, includeRooms));
                    SendResult(tpNumber, "create", true, "", name);
                    break;
                case "lights":
                case "shades":
                    CreateHouseSceneAction(tpNumber, subsystem, name, includeRooms);
                    break;
                default:
                    SendResult(tpNumber, "create", false, "badSubsystem", "Unknown subsystem");
                    break;
            }
        }

        private static bool RoomIncluded(List<ushort> includeRooms, ushort roomNum)
        {
            return includeRooms == null || includeRooms.Contains(roomNum);
        }

        private void AddAction(QuickAction action)
        {
            lock (storeLock)
            {
                action.Id = store.NextId++;
                store.Actions.Add(action);
            }
            ScheduleSave();
            SendDescriptorToAll();
        }

        /// <summary>Snapshot included audio zones' cached state — same reads the legacy
        /// old XML writeSubsystems() did (CurrentMusicSrc + zone volume feedback). Zones for
        /// excluded rooms are omitted from the payload entirely, so recall never
        /// touches them.</summary>
        private QuickAction SnapshotMusic(string name, List<ushort> includeRooms)
        {
            var payload = new MusicPayload();
            foreach (var rm in _parent.manager.RoomZ)
            {
                if (rm.Value.AudioID > 0 && RoomIncluded(includeRooms, rm.Key))
                {
                    payload.Zones.Add(new MusicZoneSetting
                    {
                        AudioId = rm.Value.AudioID,
                        Source = rm.Value.CurrentMusicSrc,
                        Volume = _parent.musicEISC1.UShortOutput[rm.Value.AudioID].UShortValue
                    });
                }
            }
            return new QuickAction { Name = name, Subsystem = "music", Music = payload, IncludedRooms = includeRooms };
        }

        /// <summary>Climate snapshot. Keyed by Climate ID, not by room: rooms sharing one
        /// HVAC zone would otherwise each contribute an entry for the same zone (their
        /// state is identical — the feedback handlers fan one zone out to every room that
        /// carries the ID), and the duplicates break recall.</summary>
        private QuickAction SnapshotClimate(string name, List<ushort> includeRooms)
        {
            var payload = new ClimatePayload();
            var zonesAdded = new HashSet<ushort>();
            foreach (var rm in _parent.manager.RoomZ)
            {
                if (rm.Value.ClimateID > 0 && RoomIncluded(includeRooms, rm.Key)
                    && zonesAdded.Add(rm.Value.ClimateID))
                {
                    payload.Zones.Add(new ClimateZoneSetting
                    {
                        ClimateId = rm.Value.ClimateID,
                        Mode = rm.Value.ClimateModeNumber,
                        HeatSp = rm.Value.CurrentHeatSetpoint,
                        CoolSp = rm.Value.CurrentCoolSetpoint,
                        AutoSp = rm.Value.CurrentAutoSingleSetpoint,
                        SingleSetpoint = rm.Value.ClimateAutoModeIsSingleSetpoint
                    });
                }
            }
            return new QuickAction { Name = name, Subsystem = "climate", Climate = payload, IncludedRooms = includeRooms };
        }

        private IHouseSceneBridge SceneControl(string subsystem)
        {
            if (subsystem == "lights") return _parent.lightingScenario2Control;
            if (subsystem == "shades") return _parent.shadesScenario2Control;
            return null;
        }

        /// <summary>
        /// Lights/shades create = tell App03 to snapshot the (included rooms of the)
        /// house into a new scene slot: send the include-list on serial 621 and the
        /// name on serial 620, then command 301+idx. App03 persists and re-pushes
        /// count+names; that re-push is our confirmation.
        /// </summary>
        private void CreateHouseSceneAction(ushort tpNumber, string subsystem, string name, List<ushort> includeRooms)
        {
            var ctrl = SceneControl(subsystem);
            if (ctrl == null || !ctrl.IsConfigured || !ctrl.EiscOnline)
            {
                SendResult(tpNumber, "create", false, "eiscOffline", "Lighting system is offline");
                return;
            }
            if (pendingOp != null)
            {
                SendResult(tpNumber, "create", false, "busy", "Another scene operation is in progress");
                return;
            }
            ushort count = ctrl.GetHouseSceneCount();
            if (count >= MaxHouseScenes)
            {
                SendResult(tpNumber, "create", false, "slotsFull",
                    string.Format("All {0} {1} scene slots are in use", MaxHouseScenes, subsystem));
                return;
            }

            pendingOp = new PendingSceneOp
            {
                Kind = "create",
                Subsystem = subsystem,
                Name = name,
                SceneIndex = count,
                ExpectedCount = (ushort)(count + 1),
                TpNumber = tpNumber,
                IncludedRooms = includeRooms
            };
            StartPendingOpTimeout();

            // Include-list = CSV of App03 room IDs (LightsID/ShadesID). Empty = all rooms.
            string includeCsv = "";
            if (includeRooms != null)
            {
                var ids = new List<string>();
                foreach (ushort roomNum in includeRooms)
                {
                    if (!_parent.manager.RoomZ.ContainsKey(roomNum)) continue;
                    var rm = _parent.manager.RoomZ[roomNum];
                    ushort id = subsystem == "lights" ? rm.LightsID : rm.ShadesID;
                    if (id > 0) ids.Add(id.ToString());
                }
                includeCsv = string.Join(",", ids);
            }
            ctrl.SendPendingIncludeRooms(includeCsv);
            ctrl.SendPendingSceneName(name);
            ctrl.SendHouseSceneCommand(tpNumber, (ushort)(301 + count));
        }

        // ─── Edit rooms (setRooms) ─────────────────────────────────────────

        /// <summary>
        /// Change which rooms an existing action affects. `checkedRooms` is the checked set
        /// from the editing panel — ONLY rooms that panel can see (its floor scenario). We
        /// PRESERVE any room the action already affects that lies outside this panel's scope,
        /// so editing from a room-limited panel never silently strips rooms it can't see. The
        /// resulting full membership is then applied consistently: newly-included rooms
        /// capture their CURRENT state, already-included rooms keep their saved state, excluded
        /// (visible + unchecked) rooms are dropped. music/climate reconcile the template
        /// payload; lights/shades forward the full membership to App03.
        /// </summary>
        private void SetRooms(ushort tpNumber, int id, List<ushort> checkedRooms)
        {
            var action = FindAction(id);
            if (action == null)
            {
                SendResult(tpNumber, "setRooms", false, "notFound", "Quick action not found");
                return;
            }

            List<ushort> newMembership = ResolveScopedMembership(action, tpNumber, checkedRooms);

            switch (action.Subsystem)
            {
                case "music":
                    lock (storeLock)
                    {
                        ReconcileMusicRooms(action, newMembership);
                        action.IncludedRooms = newMembership;
                    }
                    ScheduleSave();
                    SendDescriptorToAll();
                    SendResult(tpNumber, "setRooms", true, "", action.Name);
                    break;
                case "climate":
                    lock (storeLock)
                    {
                        ReconcileClimateRooms(action, newMembership);
                        action.IncludedRooms = newMembership;
                    }
                    ScheduleSave();
                    SendDescriptorToAll();
                    SendResult(tpNumber, "setRooms", true, "", action.Name);
                    break;
                case "lights":
                case "shades":
                    SetHouseSceneRooms(tpNumber, action, newMembership);
                    break;
                default:
                    SendResult(tpNumber, "setRooms", false, "badSubsystem", "Unknown subsystem");
                    break;
            }
        }

        /// <summary>
        /// Merge the editing panel's checked set into the action's full membership, preserving
        /// rooms outside that panel's scope. new = (old − visibleScope) ∪ (checked ∩ visibleScope).
        /// A previously whole-house action (IncludedRooms == null) is materialised to all
        /// participating rooms first, so scoping an untouched room off one panel doesn't wipe
        /// the rest of the house.
        /// </summary>
        private List<ushort> ResolveScopedMembership(QuickAction action, ushort tpNumber, List<ushort> checkedRooms)
        {
            HashSet<ushort> visible = PanelVisibleRoomNums(tpNumber);

            HashSet<ushort> oldSet;
            if (action.IncludedRooms != null)
            {
                oldSet = new HashSet<ushort>(action.IncludedRooms);
            }
            else
            {
                oldSet = new HashSet<ushort>();
                foreach (var rm in _parent.manager.RoomZ)
                    if (RoomParticipates(action.Subsystem, rm.Value)) oldSet.Add(rm.Key);
            }

            var result = new HashSet<ushort>();
            foreach (var r in oldSet) if (!visible.Contains(r)) result.Add(r); // preserve out-of-scope
            if (checkedRooms != null)
                foreach (var r in checkedRooms) if (visible.Contains(r)) result.Add(r); // apply visible edits
            return result.ToList();
        }

        private static bool RoomParticipates(string subsystem, Room.RoomConfig rm)
        {
            switch (subsystem)
            {
                case "music":   return rm.AudioID > 0;
                case "lights":  return rm.LightsID > 0;
                case "shades":  return rm.ShadesID > 0;
                case "climate": return rm.ClimateID > 0;
                default:        return false;
            }
        }

        /// <summary>Rebuild the music payload for the new membership: keep existing zones,
        /// capture current state for newly-included rooms, drop excluded rooms.</summary>
        private void ReconcileMusicRooms(QuickAction action, List<ushort> includeRooms)
        {
            var payload = action.Music ?? new MusicPayload();
            var existing = new Dictionary<ushort, MusicZoneSetting>();
            foreach (var z in payload.Zones) existing[z.AudioId] = z;

            var newZones = new List<MusicZoneSetting>();
            foreach (var rm in _parent.manager.RoomZ)
            {
                if (rm.Value.AudioID <= 0 || !RoomIncluded(includeRooms, rm.Key)) continue;
                MusicZoneSetting z;
                if (existing.TryGetValue(rm.Value.AudioID, out z))
                {
                    newZones.Add(z); // already included — keep the saved snapshot
                }
                else
                {
                    newZones.Add(new MusicZoneSetting
                    {
                        AudioId = rm.Value.AudioID,
                        Source = rm.Value.CurrentMusicSrc,
                        Volume = _parent.musicEISC1.UShortOutput[rm.Value.AudioID].UShortValue
                    });
                }
            }
            payload.Zones = newZones;
            action.Music = payload;
        }

        /// <summary>Climate counterpart of ReconcileMusicRooms.</summary>
        private void ReconcileClimateRooms(QuickAction action, List<ushort> includeRooms)
        {
            var payload = action.Climate ?? new ClimatePayload();
            var existing = new Dictionary<ushort, ClimateZoneSetting>();
            foreach (var z in payload.Zones) existing[z.ClimateId] = z;

            var newZones = new List<ClimateZoneSetting>();
            var zonesAdded = new HashSet<ushort>();
            foreach (var rm in _parent.manager.RoomZ)
            {
                if (rm.Value.ClimateID <= 0 || !RoomIncluded(includeRooms, rm.Key)) continue;
                if (!zonesAdded.Add(rm.Value.ClimateID)) continue; // shared zone — one entry only
                ClimateZoneSetting z;
                if (existing.TryGetValue(rm.Value.ClimateID, out z))
                {
                    newZones.Add(z);
                }
                else
                {
                    newZones.Add(new ClimateZoneSetting
                    {
                        ClimateId = rm.Value.ClimateID,
                        Mode = rm.Value.ClimateModeNumber,
                        HeatSp = rm.Value.CurrentHeatSetpoint,
                        CoolSp = rm.Value.CurrentCoolSetpoint,
                        AutoSp = rm.Value.CurrentAutoSingleSetpoint,
                        SingleSetpoint = rm.Value.ClimateAutoModeIsSingleSetpoint
                    });
                }
            }
            payload.Zones = newZones;
            action.Climate = payload;
        }

        /// <summary>Lights/shades: forward the new membership to App03. App03 adds newly
        /// included rooms (capturing their current levels), removes excluded rooms, and
        /// persists — command 501+idx with the include-CSV on the pending-rooms serial.
        /// Membership doesn't change scene count/names, so there's no metadata re-push to
        /// wait on; we optimistically update our IncludedRooms mirror.</summary>
        private void SetHouseSceneRooms(ushort tpNumber, QuickAction action, List<ushort> includeRooms)
        {
            var ctrl = SceneControl(action.Subsystem);
            if (ctrl == null || !ctrl.IsConfigured || !ctrl.EiscOnline)
            {
                SendResult(tpNumber, "setRooms", false, "eiscOffline", "Lighting system is offline");
                return;
            }
            if (pendingOp != null)
            {
                SendResult(tpNumber, "setRooms", false, "busy", "Another scene operation is in progress");
                return;
            }
            if (!action.SceneIndex.HasValue)
            {
                SendResult(tpNumber, "setRooms", false, "noScene", "Quick action has no scene");
                return;
            }
            int idx = action.SceneIndex.Value;

            // Include-list = CSV of App03 room IDs (LightsID/ShadesID). Empty = all rooms.
            string includeCsv = "";
            if (includeRooms != null)
            {
                var ids = new List<string>();
                foreach (ushort roomNum in includeRooms)
                {
                    if (!_parent.manager.RoomZ.ContainsKey(roomNum)) continue;
                    var rm = _parent.manager.RoomZ[roomNum];
                    ushort rid = action.Subsystem == "lights" ? rm.LightsID : rm.ShadesID;
                    if (rid > 0) ids.Add(rid.ToString());
                }
                includeCsv = string.Join(",", ids);
            }
            ctrl.SendPendingIncludeRooms(includeCsv);
            ctrl.SendHouseSceneCommand(tpNumber, (ushort)(HouseSceneSetRoomsCmdBase + idx));

            lock (storeLock) { action.IncludedRooms = includeRooms; }
            ScheduleSave();
            SendDescriptorToAll();
            SendResult(tpNumber, "setRooms", true, "", action.Name);
        }

        // ─── Delete / favorite ─────────────────────────────────────────────

        private void Delete(ushort tpNumber, int id)
        {
            var action = FindAction(id);
            if (action == null)
            {
                SendResult(tpNumber, "delete", false, "notFound", "Quick action not found");
                return;
            }

            if (action.Subsystem == "music" || action.Subsystem == "climate")
            {
                lock (storeLock)
                {
                    store.Actions.Remove(action);
                }
                ScheduleSave();
                SendDescriptorToAll();
                SendResult(tpNumber, "delete", true, "", action.Name);
                return;
            }

            // lights/shades: delete the App03 scene too
            var ctrl = SceneControl(action.Subsystem);
            if (ctrl == null || !ctrl.IsConfigured || !ctrl.EiscOnline)
            {
                SendResult(tpNumber, "delete", false, "eiscOffline", "Lighting system is offline");
                return;
            }
            if (pendingOp != null)
            {
                SendResult(tpNumber, "delete", false, "busy", "Another scene operation is in progress");
                return;
            }
            if (!action.SceneIndex.HasValue)
            {
                // dangling reference — just drop the action
                lock (storeLock) { store.Actions.Remove(action); }
                ScheduleSave();
                SendDescriptorToAll();
                SendResult(tpNumber, "delete", true, "", action.Name);
                return;
            }

            ushort count = ctrl.GetHouseSceneCount();
            pendingOp = new PendingSceneOp
            {
                Kind = "delete",
                Subsystem = action.Subsystem,
                SceneIndex = action.SceneIndex.Value,
                ExpectedCount = (ushort)(count > 0 ? count - 1 : 0),
                TpNumber = tpNumber,
                ActionId = action.Id
            };
            StartPendingOpTimeout();

            ctrl.SendHouseSceneCommand(tpNumber, (ushort)(401 + action.SceneIndex.Value));
        }

        private void SetFavorite(ushort tpNumber, int id, bool value)
        {
            var action = FindAction(id);
            if (action == null)
            {
                SendResult(tpNumber, "favorite", false, "notFound", "Quick action not found");
                return;
            }
            lock (storeLock)
            {
                action.Favorite = value;
            }
            ScheduleSave();
            SendDescriptorToAll();
        }

        /// <summary>Rename an existing action (edit-rooms menu name tap). Same name rules as
        /// Create: trimmed, non-empty, capped at MaxNameLength. Persists and re-broadcasts the
        /// descriptor so every panel's strip updates.</summary>
        private void Rename(ushort tpNumber, int id, string name)
        {
            var action = FindAction(id);
            if (action == null)
            {
                SendResult(tpNumber, "rename", false, "notFound", "Quick action not found");
                return;
            }
            name = (name ?? string.Empty).Trim();
            if (name.Length == 0)
            {
                SendResult(tpNumber, "rename", false, "badName", "Name cannot be empty");
                return;
            }
            if (name.Length > MaxNameLength) name = name.Substring(0, MaxNameLength);
            lock (storeLock)
            {
                action.Name = name;
            }
            ScheduleSave();
            SendDescriptorToAll();
            SendResult(tpNumber, "rename", true, "", name);
        }

        /// <summary>
        /// Reorder an action within its subsystem group: swap it with the nearest
        /// same-subsystem neighbor in the store array (dir -1 = up, +1 = down). The
        /// array order is the display order within each group — the UI groups by
        /// subsystem, so cross-group position has no visual meaning. Boundary moves
        /// are silent no-ops; favorites are untouched (the flag rides on the action).
        /// </summary>
        private void Move(int id, int dir)
        {
            if (dir != 1 && dir != -1) return;
            bool changed = false;
            lock (storeLock)
            {
                int idx = store.Actions.FindIndex(a => a.Id == id);
                if (idx < 0) return;
                string sub = store.Actions[idx].Subsystem;
                int j = idx + dir;
                while (j >= 0 && j < store.Actions.Count && store.Actions[j].Subsystem != sub)
                    j += dir;
                if (j >= 0 && j < store.Actions.Count)
                {
                    var tmp = store.Actions[idx];
                    store.Actions[idx] = store.Actions[j];
                    store.Actions[j] = tmp;
                    changed = true;
                }
            }
            if (changed)
            {
                ScheduleSave();
                SendDescriptorToAll();
            }
        }

        // ─── Scheduler ─────────────────────────────────────────────────────

        /// <summary>Replace the full schedule list for one action (UI sends the whole
        /// edited set each save — simplest replace semantics, max 5).</summary>
        private void SetSchedules(ushort tpNumber, int id, JArray schedulesJson)
        {
            var action = FindAction(id);
            if (action == null)
            {
                SendResult(tpNumber, "setSchedules", false, "notFound", "Quick action not found");
                return;
            }

            var schedules = new List<QuickSchedule>();
            if (schedulesJson != null)
            {
                foreach (var t in schedulesJson)
                {
                    if (schedules.Count >= MaxSchedules) break;
                    var s = new QuickSchedule
                    {
                        Mode = ((string)t["mode"] ?? "clock").ToLower(),
                        Time = (string)t["time"],
                        Offset = (int?)t["offset"] ?? 0,
                        Days = (t["days"] as JArray ?? new JArray())
                            .Select(d => (int)d).Where(d => d >= 0 && d <= 6).Distinct().OrderBy(d => d).ToList()
                    };
                    if (s.Days.Count == 0) continue; // no days = dead schedule, drop it
                    if (s.Mode == "clock")
                    {
                        int min = ParseClockMinutes(s.Time);
                        if (min < 0) continue;
                        s.Offset = 0;
                    }
                    else if (s.Mode == "sunrise" || s.Mode == "sunset")
                    {
                        s.Time = null;
                        s.Offset = Math.Max(-MaxAstroOffsetMin, Math.Min(MaxAstroOffsetMin, s.Offset));
                    }
                    else
                    {
                        continue;
                    }
                    schedules.Add(s);
                }
            }

            lock (storeLock)
            {
                action.Schedules = schedules.Count > 0 ? schedules : null;
            }
            ScheduleSave();
            SendDescriptorToAll();
            SendResult(tpNumber, "setSchedules", true, "", action.Name);
        }

        private static int ParseClockMinutes(string hhmm)
        {
            if (string.IsNullOrEmpty(hhmm)) return -1;
            var parts = hhmm.Split(':');
            int h, m;
            if (parts.Length != 2 || !int.TryParse(parts[0], out h) || !int.TryParse(parts[1], out m)) return -1;
            if (h < 0 || h > 23 || m < 0 || m > 59) return -1;
            return h * 60 + m;
        }

        private void ScheduleNextTick()
        {
            var now = DateTime.Now;
            int ms = (60 - now.Second) * 1000 - now.Millisecond + 250; // just past the minute boundary
            if (ms < 500) ms += 60000;
            if (schedulerTimer != null)
            {
                schedulerTimer.Stop();
                schedulerTimer.Dispose();
            }
            schedulerTimer = new CTimer(o =>
            {
                try { SchedulerTick(); }
                catch (Exception ex) { ErrorLog.Error("QuickActions scheduler tick error: {0}", ex.Message); }
                finally { ScheduleNextTick(); }
            }, ms);
        }

        private void SchedulerTick()
        {
            var now = DateTime.Now;
            string key = now.ToString("yyyyMMddHHmm");
            if (key == lastTickKey) return; // never double-fire the same minute
            lastTickKey = key;

            int today = (int)now.DayOfWeek; // 0=Sunday, matches the stored convention
            int nowMin = now.Hour * 60 + now.Minute;

            SiteLocation loc;
            var toFire = new List<QuickAction>();
            lock (storeLock)
            {
                loc = store.Location;
                foreach (var a in store.Actions)
                {
                    if (a.Schedules == null) continue;
                    foreach (var s in a.Schedules)
                    {
                        if (s.Days == null || !s.Days.Contains(today)) continue;
                        if (ResolveScheduleMinutes(s, now, loc) != nowMin) continue;
                        toFire.Add(a);
                        break; // one fire per action per minute even if schedules overlap
                    }
                }
            }

            foreach (var a in toFire)
            {
                CrestronConsole.PrintLine("QuickActions: scheduled fire \"{0}\" ({1}) at {2:HH:mm}", a.Name, a.Subsystem, now);
                RecallInternal(a);
            }
        }

        /// <summary>Minute-of-day this schedule resolves to for the given date, or -1 if
        /// it can't fire (bad data, astronomical mode without a location, or an offset
        /// that lands outside the same calendar day).</summary>
        private static int ResolveScheduleMinutes(QuickSchedule s, DateTime date, SiteLocation loc)
        {
            if (s.Mode == "clock") return ParseClockMinutes(s.Time);

            if (loc == null) return -1;
            DateTime rise, set;
            if (!SunCalc.TryGetSunTimes(date, loc.Latitude, loc.Longitude, out rise, out set)) return -1;
            DateTime baseTime = s.Mode == "sunrise" ? rise : (s.Mode == "sunset" ? set : DateTime.MinValue);
            if (baseTime == DateTime.MinValue) return -1;

            int offset = Math.Max(-MaxAstroOffsetMin, Math.Min(MaxAstroOffsetMin, s.Offset));
            int minutes = baseTime.Hour * 60 + baseTime.Minute + offset;
            if (minutes < 0 || minutes > 1439) return -1; // crossed midnight — day semantics get ambiguous, skip
            return minutes;
        }

        /// <summary>Recall without a requesting panel (scheduler path) — no result join.
        /// Lights/shades commands fall back to the first assigned panel slot.</summary>
        private void RecallInternal(QuickAction action)
        {
            switch (action.Subsystem)
            {
                case "music":
                    RecallMusic(action.Music, "SCHEDULED quick action \"" + action.Name + "\"");
                    break;
                case "climate":
                    RecallClimate(action.Climate);
                    break;
                case "lights":
                case "shades":
                    var ctrl = SceneControl(action.Subsystem);
                    if (ctrl != null && ctrl.IsConfigured && action.SceneIndex.HasValue)
                        ctrl.SendHouseSceneCommand(0, (ushort)(201 + action.SceneIndex.Value));
                    else
                        CrestronConsole.PrintLine("QuickActions: scheduled \"{0}\" skipped — lighting bridge unavailable", action.Name);
                    break;
                default:
                    break;
            }
        }

        // ─── App03 confirmation / drift handling ───────────────────────────

        private void StartPendingOpTimeout()
        {
            if (pendingOpTimer != null)
            {
                pendingOpTimer.Stop();
                pendingOpTimer.Dispose();
            }
            pendingOpTimer = new CTimer(o =>
            {
                var op = pendingOp;
                pendingOp = null;
                if (op != null)
                {
                    CrestronConsole.PrintLine("QuickActions: {0} {1} timed out waiting for App03", op.Kind, op.Subsystem);
                    SendResult(op.TpNumber, op.Kind, false, "timeout", "Lighting system did not respond");
                }
            }, SceneOpTimeoutMs);
        }

        /// <summary>
        /// Called (via ControlSystem wiring) whenever LightingScenario2Control /
        /// ShadesScenario2Control see the house-scene count or names change on the
        /// EISC. Completes any pending create/delete, then re-validates stored
        /// sceneIndex↔sceneName bindings (scenes can be edited from native lighting
        /// panels — positional indexes shift on delete).
        /// </summary>
        public void OnHouseSceneMetadataChanged(string subsystem)
        {
            try
            {
                var op = pendingOp;
                if (op != null && op.Subsystem == subsystem)
                {
                    var ctrl = SceneControl(subsystem);
                    if (ctrl != null && ctrl.GetHouseSceneCount() == op.ExpectedCount)
                    {
                        pendingOp = null;
                        if (pendingOpTimer != null) pendingOpTimer.Stop();
                        FinalizePendingOp(op);
                    }
                }
                ScheduleRevalidate();
            }
            catch (Exception ex)
            {
                ErrorLog.Error("QuickActions OnHouseSceneMetadataChanged error: {0}", ex.Message);
            }
        }

        private void FinalizePendingOp(PendingSceneOp op)
        {
            if (op.Kind == "create")
            {
                AddAction(new QuickAction
                {
                    Name = op.Name,
                    Subsystem = op.Subsystem,
                    SceneIndex = op.SceneIndex,
                    SceneName = op.Name,
                    IncludedRooms = op.IncludedRooms
                });
                SendResult(op.TpNumber, "create", true, "", op.Name);
            }
            else // delete
            {
                lock (storeLock)
                {
                    var action = store.Actions.FirstOrDefault(a => a.Id == op.ActionId);
                    if (action != null) store.Actions.Remove(action);
                    // App03 shifts higher scenes down one slot — compensate our references
                    foreach (var a in store.Actions)
                    {
                        if (a.Subsystem == op.Subsystem && a.SceneIndex.HasValue && a.SceneIndex.Value > op.SceneIndex)
                        {
                            a.SceneIndex = a.SceneIndex.Value - 1;
                        }
                    }
                }
                ScheduleSave();
                SendDescriptorToAll();
                SendResult(op.TpNumber, "delete", true, "", "");
            }
        }

        /// <summary>Debounced — App03 pushes names one serial at a time.</summary>
        private void ScheduleRevalidate()
        {
            if (revalidateTimer != null)
                revalidateTimer.Stop();
            revalidateTimer = new CTimer(o => RevalidateSceneBindings(), 1000);
        }

        private void RevalidateSceneBindings()
        {
            try
            {
                if (pendingOp != null) return; // don't fight an in-flight operation
                bool changed = false;
                lock (storeLock)
                {
                    var toRemove = new List<QuickAction>();
                    foreach (var a in store.Actions)
                    {
                        if (a.Subsystem != "lights" && a.Subsystem != "shades") continue;
                        var ctrl = SceneControl(a.Subsystem);
                        if (ctrl == null || !ctrl.IsConfigured || !ctrl.EiscOnline) continue; // can't verify — leave alone
                        ushort count = ctrl.GetHouseSceneCount();
                        if (count == 0) continue; // App03 may still be booting — don't drop on empty data

                        int idx = a.SceneIndex.HasValue ? a.SceneIndex.Value : -1;
                        if (idx >= 0 && idx < count && ctrl.GetHouseSceneName(idx) == a.SceneName)
                            continue; // binding intact

                        // scene moved (delete shifted indexes) — re-find by name
                        int found = -1;
                        for (int i = 0; i < count; i++)
                        {
                            if (ctrl.GetHouseSceneName(i) == a.SceneName) { found = i; break; }
                        }
                        if (found >= 0)
                        {
                            if (a.SceneIndex != found)
                            {
                                a.SceneIndex = found;
                                changed = true;
                                CrestronConsole.PrintLine("QuickActions: rebound \"{0}\" to {1} scene {2}", a.Name, a.Subsystem, found);
                            }
                        }
                        else
                        {
                            toRemove.Add(a);
                            CrestronConsole.PrintLine("QuickActions: dropping \"{0}\" — {1} scene \"{2}\" no longer exists", a.Name, a.Subsystem, a.SceneName);
                        }
                    }
                    foreach (var a in toRemove)
                    {
                        store.Actions.Remove(a);
                        changed = true;
                    }
                }
                if (changed)
                {
                    ScheduleSave();
                    SendDescriptorToAll();
                }
            }
            catch (Exception ex)
            {
                ErrorLog.Error("QuickActions Revalidate error: {0}", ex.Message);
            }
        }
    }

    /// <summary>
    /// The slice of LightingScenario2Control / ShadesScenario2Control that
    /// QuickActionManager needs — both bridges implement it identically apart
    /// from their join layouts.
    /// </summary>
    public interface IHouseSceneBridge
    {
        bool IsConfigured { get; }
        bool EiscOnline { get; }
        ushort GetHouseSceneCount();
        string GetHouseSceneName(int index);
        /// <summary>Write a save-command value on the requesting panel's slot
        /// (falls back to the first assigned slot). Returns false if impossible.</summary>
        bool SendHouseSceneCommand(ushort tpNumber, ushort commandValue);
        /// <summary>Send the pending scene name (serial 620) ahead of a 301+idx create.</summary>
        bool SendPendingSceneName(string name);
        /// <summary>Send the pending include-list (serial 621) ahead of a 301+idx create:
        /// CSV of App03 room IDs (LightsID/ShadesID) to capture. Empty = all rooms.</summary>
        bool SendPendingIncludeRooms(string csv);
    }
}
