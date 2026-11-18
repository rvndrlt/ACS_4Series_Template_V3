using System;
using System.Collections.Generic;
using System.Text;
using Crestron.SimplSharp;

namespace ACS_4Series_Template_V3
{
    /// <summary>
    /// Heater bridge: LutronLighting4Series' HeaterManager joins on the lighting EISC on one
    /// side, panel joins 1650-1653 on the other. The fireplace bridge's sibling, with two
    /// differences:
    ///   - no hold-to-confirm. A heater button acts on a tap.
    ///   - each heater has its own list of buttons ("On"/"Off", "High"/"Medium"/"Low"/"Off",
    ///     ...), named in the Lutron config. Every button's LED comes back, so the panel lights
    ///     whichever one Lutron says is lit.
    ///
    /// EISC side: each heater owns a fixed block of HEATER_MAX_BUTTONS slots,
    /// slot = heater * HEATER_MAX_BUTTONS + button. Panel side: one compact JSON catalog,
    /// same reasons as the fireplace one (see LightingScenario2Control.Fireplaces.cs).
    ///
    /// A button named "Off" is the off state: the heater counts as on when any OTHER button's
    /// LED is lit. That is what the room and whole-house status text are built from.
    ///
    /// See html/DIRECT-JOINS.md before touching any number in here.
    /// </summary>
    public partial class LightingScenario2Control
    {
        public const int MAX_HEATERS = 10;
        public const int HEATER_MAX_BUTTONS = 6;
        private const int HEATER_SLOTS = MAX_HEATERS * HEATER_MAX_BUTTONS;

        // EISC side — must match HeaterManager in LutronLighting4Series.
        private const uint HT_D_LIT_BASE = 1401;        // 1401-1460  from lighting: slot's LED is lit
        private const uint HT_D_PRESS_BASE = 1461;      // 1461-1520  to lighting:   press slot
        private const uint HT_A_COUNT = 524;            // from lighting: how many are configured
        private const uint HT_A_ROOM_BASE = 541;        // 541-550  from lighting: N's lightsID
        private const uint HT_A_BUTTONS_BASE = 551;     // 551-560  from lighting: N's button count
        private const uint HT_S_NAME_BASE = 640;        // 640-649  from lighting: N's name
        private const uint HT_S_BUTTON_NAME_BASE = 650; // 650-709  from lighting: slot's button name

        // Panel side — html/DIRECT-JOINS.md, 1650-1669.
        public const ushort HeaterCatalogJoin = 1650;    // s  C#→HTML
        public const ushort HeaterCommandJoin = 1651;    // s  HTML→C#  "<heater>:<button>"
        public const ushort HeaterRevJoin = 1652;        // n  C#→HTML
        public const ushort HeaterRepublishJoin = 1653;  // n  HTML→C#

        /// <summary>
        /// The EISC delivers a heater as ~10 separate joins at connect (name, room, count, six
        /// button names, LEDs). Publishing on each would push the catalog to every panel dozens
        /// of times in a burst, so changes are gathered for this long and published once.
        /// </summary>
        private const int HEATER_PUBLISH_SETTLE_MS = 150;

        private readonly string[] htName = new string[MAX_HEATERS];
        private readonly ushort[] htRoom = new ushort[MAX_HEATERS];
        private readonly ushort[] htButtonCount = new ushort[MAX_HEATERS];
        private readonly string[] htButtonName = new string[HEATER_SLOTS];
        private readonly bool[] htLit = new bool[HEATER_SLOTS];
        private int htCount;
        private ushort htRev;

        private readonly object htPublishLock = new object();
        private CTimer htPublishTimer;

        // ── EISC → here ────────────────────────────────────────────────────

        /// <summary>True if this digital was a heater join and has been consumed.</summary>
        private bool HandleHeaterBool(uint sigNumber, bool value)
        {
            if (sigNumber < HT_D_LIT_BASE || sigNumber >= HT_D_LIT_BASE + HEATER_SLOTS) return false;
            int slot = (int)(sigNumber - HT_D_LIT_BASE);
            if (htLit[slot] == value) return true;
            htLit[slot] = value;
            if (cs.logging) CrestronConsole.PrintLine("LightsS2: heater[{0}] button {1} LED {2}",
                slot / HEATER_MAX_BUTTONS, slot % HEATER_MAX_BUTTONS, value ? "ON" : "off");
            SchedulePublishHeaters();
            return true;
        }

        private bool HandleHeaterAnalog(uint sigNumber, ushort value)
        {
            if (sigNumber == HT_A_COUNT)
            {
                htCount = value < MAX_HEATERS ? value : MAX_HEATERS;
                SchedulePublishHeaters();
                return true;
            }
            if (sigNumber >= HT_A_ROOM_BASE && sigNumber < HT_A_ROOM_BASE + MAX_HEATERS)
            {
                htRoom[(int)(sigNumber - HT_A_ROOM_BASE)] = value;
                SchedulePublishHeaters();
                return true;
            }
            if (sigNumber >= HT_A_BUTTONS_BASE && sigNumber < HT_A_BUTTONS_BASE + MAX_HEATERS)
            {
                htButtonCount[(int)(sigNumber - HT_A_BUTTONS_BASE)] =
                    value < HEATER_MAX_BUTTONS ? value : (ushort)HEATER_MAX_BUTTONS;
                SchedulePublishHeaters();
                return true;
            }
            return false;
        }

        private bool HandleHeaterString(uint sigNumber, string value)
        {
            if (sigNumber >= HT_S_NAME_BASE && sigNumber < HT_S_NAME_BASE + MAX_HEATERS)
            {
                htName[(int)(sigNumber - HT_S_NAME_BASE)] = value ?? string.Empty;
                SchedulePublishHeaters();
                return true;
            }
            if (sigNumber >= HT_S_BUTTON_NAME_BASE && sigNumber < HT_S_BUTTON_NAME_BASE + HEATER_SLOTS)
            {
                htButtonName[(int)(sigNumber - HT_S_BUTTON_NAME_BASE)] = value ?? string.Empty;
                SchedulePublishHeaters();
                return true;
            }
            return false;
        }

        // ── state helpers ──────────────────────────────────────────────────

        private static bool IsOffButtonName(string name)
        {
            return string.Equals((name ?? string.Empty).Trim(), "off", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The lit button that says what the heater is doing, or null when it is off: the
        /// first lit button not named "Off". Nothing lit at all also reads as off.
        /// </summary>
        private string HeaterActiveButton(int h)
        {
            for (int b = 0; b < htButtonCount[h]; b++)
            {
                int slot = h * HEATER_MAX_BUTTONS + b;
                if (htLit[slot] && !IsOffButtonName(htButtonName[slot]))
                {
                    return string.IsNullOrEmpty(htButtonName[slot]) ? "on" : htButtonName[slot];
                }
            }
            return null;
        }

        /// <summary>"Heater is on" for an On/Off heater, "Heater is high" for a level.</summary>
        private static string HeaterStateWords(string activeButton)
        {
            return "is " + activeButton.Trim().ToLower();
        }

        // ── here → panels ──────────────────────────────────────────────────

        /// <summary>
        /// [{"i":0,"n":"Office","r":[13],"b":["High","Low","Off"],"l":1}, …]
        /// Short keys on purpose: ten heaters of six buttons each must still fit one serial.
        /// "l" is a bitmask of lit buttons, bit b = button b.
        /// </summary>
        private string BuildHeaterCatalog()
        {
            var sb = new StringBuilder("[");
            for (int h = 0; h < htCount; h++)
            {
                if (h > 0) sb.Append(',');
                sb.Append("{\"i\":").Append(h)
                  .Append(",\"n\":\"").Append(JsonEscape(htName[h] ?? string.Empty)).Append('"')
                  .Append(",\"r\":[").Append(string.Join(",", RoomNumbersForLightsID(htRoom[h]))).Append(']')
                  .Append(",\"b\":[");
                int lit = 0;
                for (int b = 0; b < htButtonCount[h]; b++)
                {
                    int slot = h * HEATER_MAX_BUTTONS + b;
                    if (b > 0) sb.Append(',');
                    sb.Append('"').Append(JsonEscape(htButtonName[slot] ?? string.Empty)).Append('"');
                    if (htLit[slot]) lit |= 1 << b;
                }
                sb.Append("],\"l\":").Append(lit).Append('}');
            }
            return sb.Append(']').ToString();
        }

        private void SchedulePublishHeaters()
        {
            lock (htPublishLock)
            {
                if (htPublishTimer != null)
                {
                    htPublishTimer.Reset(HEATER_PUBLISH_SETTLE_MS);
                    return;
                }
                htPublishTimer = new CTimer(o =>
                {
                    lock (htPublishLock)
                    {
                        if (htPublishTimer != null) htPublishTimer.Dispose();
                        htPublishTimer = null;
                    }
                    try { PublishHeaters(); }
                    catch (Exception ex)
                    {
                        CrestronConsole.PrintLine("LightsS2: heater publish failed: {0}", ex.Message);
                        ErrorLog.Error("LightsS2: heater publish failed: {0}", ex.ToString());
                    }
                }, HEATER_PUBLISH_SETTLE_MS);
            }
        }

        /// <summary>Push the catalog to every HTML panel, and refresh the status text.</summary>
        public void PublishHeaters()
        {
            if (cs == null || cs.manager == null || cs.manager.touchpanelZ == null) return;
            string json = BuildHeaterCatalog();

            // A counter, for the same reason as the fireplace's: an identical string is not a
            // change, and a page that opens late would otherwise see nothing. Skips zero.
            htRev = (ushort)(htRev + 1);
            if (htRev == 0) htRev = 1;

            foreach (var kv in cs.manager.touchpanelZ)
            {
                var tp = kv.Value;
                if (tp == null || !tp.HTML_UI || tp.UserInterface == null) continue;
                tp.UserInterface.StringInput[HeaterCatalogJoin].StringValue = json;
                tp.UserInterface.UShortInput[HeaterRevJoin].UShortValue = htRev;
            }
            if (cs.logging) CrestronConsole.PrintLine("LightsS2: heater catalog rev {0} ({1} chars) -> {2}", htRev, json.Length, json);

            foreach (var kv in cs.manager.touchpanelZ) PushWholeHouseHeaterStatus(kv.Key);
            var changed = HeaterStatusChanged;
            if (changed != null) changed();
        }

        // ── subsystem button status text ───────────────────────────────────

        /// <summary>Some heater changed. Room subsystem buttons re-read their text on this.</summary>
        public event Action HeaterStatusChanged;

        /// <summary>
        /// A room's Heater button. Matched on lightsID, like the fireplace. Blank when the room
        /// offers a Heater button but no heater is mapped to it.
        /// </summary>
        public string RoomHeaterStatus(Room.RoomConfig room)
        {
            if (room == null || room.LightsID == 0) return string.Empty;
            bool found = false;
            for (int h = 0; h < htCount; h++)
            {
                if (htRoom[h] != room.LightsID) continue;
                string active = HeaterActiveButton(h);
                if (active != null) return "Heater " + HeaterStateWords(active);
                found = true;
            }
            return found ? "Heater is off" : string.Empty;
        }

        /// <summary>The whole-house Heater button. A house with one heater has no need to name it.</summary>
        private string WholeHouseHeaterStatus()
        {
            if (htCount == 0) return string.Empty;

            int onCount = 0;
            int lastOn = -1;
            string lastActive = null;
            for (int h = 0; h < htCount; h++)
            {
                string active = HeaterActiveButton(h);
                if (active == null) continue;
                onCount++;
                lastOn = h;
                lastActive = active;
            }

            if (htCount == 1) return onCount == 1 ? "Heater " + HeaterStateWords(lastActive) : "Heater is off";
            if (onCount == 0) return "All heaters are off";
            if (onCount > 1) return onCount + " heaters are on";
            return string.IsNullOrEmpty(htName[lastOn])
                ? "Heater " + HeaterStateWords(lastActive)
                : htName[lastOn] + " heater " + HeaterStateWords(lastActive);
        }

        /// <summary>Writes the whole-house text to this panel's Heater tile, if its home page has one.</summary>
        public void PushWholeHouseHeaterStatus(ushort tpNumber)
        {
            if (cs == null || cs.manager == null || !cs.manager.touchpanelZ.ContainsKey(tpNumber)) return;
            var tp = cs.manager.touchpanelZ[tpNumber];
            if (tp == null || !tp.HTML_UI || tp._HTMLContract == null) return;

            ushort scenario = tp.HomePageScenario;
            if (scenario == 0 || !cs.manager.WholeHouseSubsystemScenarioZ.ContainsKey(scenario)) return;

            string status = WholeHouseHeaterStatus();
            var subs = cs.manager.WholeHouseSubsystemScenarioZ[scenario].WholeHouseSubsystems;
            for (int i = 0; i < subs.Count && i < tp._HTMLContract.WholeHouseSubsystem.Length; i++)
            {
                ushort subNum = subs[i].SubsystemNumber;
                if (!cs.manager.SubsystemZ.ContainsKey(subNum)) continue;
                if (!cs.manager.SubsystemZ[subNum].Name.ToUpper().Contains("HEATER")) continue;
                tp._HTMLContract.WholeHouseSubsystem[i].SubsystemStatus((sig, wh) => sig.StringValue = status);
            }
        }

        /// <summary>One panel asked for the current state (its page just opened).</summary>
        public void HandleHeaterRepublish(ushort tpNumber)
        {
            if (cs == null || cs.manager == null || !cs.manager.touchpanelZ.ContainsKey(tpNumber)) return;
            var tp = cs.manager.touchpanelZ[tpNumber];
            if (tp == null || !tp.HTML_UI || tp.UserInterface == null) return;

            htRev = (ushort)(htRev + 1);
            if (htRev == 0) htRev = 1;
            tp.UserInterface.StringInput[HeaterCatalogJoin].StringValue = BuildHeaterCatalog();
            tp.UserInterface.UShortInput[HeaterRevJoin].UShortValue = htRev;
            if (cs.logging) CrestronConsole.PrintLine("LightsS2: TP-{0} asked for the heater catalog", tpNumber);
        }

        // ── panels → here ──────────────────────────────────────────────────

        /// <summary>"&lt;heater&gt;:&lt;button&gt;" from a panel, both zero-based. Acts immediately.</summary>
        public void HandleHeaterCommand(ushort tpNumber, string payload)
        {
            if (string.IsNullOrEmpty(payload)) return;

            int colon = payload.IndexOf(':');
            int h, b;
            if (colon <= 0
                || !int.TryParse(payload.Substring(0, colon).Trim(), out h)
                || !int.TryParse(payload.Substring(colon + 1).Trim(), out b)
                || h < 0 || h >= MAX_HEATERS || b < 0 || b >= HEATER_MAX_BUTTONS)
            {
                CrestronConsole.PrintLine("LightsS2: TP-{0} bad heater command \"{1}\"", tpNumber, payload);
                return;
            }
            if (h >= htCount || b >= htButtonCount[h])
            {
                CrestronConsole.PrintLine("LightsS2: TP-{0} heater command \"{1}\" for a heater/button that is not configured",
                    tpNumber, payload);
                return;
            }

            var eisc = lightingEISC2;
            if (eisc == null)
            {
                CrestronConsole.PrintLine("LightsS2: no lighting EISC; dropped heater[{0}] button {1}", h, b);
                return;
            }

            int slot = h * HEATER_MAX_BUTTONS + b;
            // Always logged, like the fireplace.
            CrestronConsole.PrintLine("LightsS2: TP-{0} heater[{1}] '{2}' -> {3}",
                tpNumber, h, htName[h], htButtonName[slot]);

            // Pulse: HeaterManager acts on the rising edge, and leaving it high would re-fire on
            // the next reconnect when the EISC re-sends its state.
            uint join = HT_D_PRESS_BASE + (uint)slot;
            eisc.BooleanInput[join].BoolValue = true;
            eisc.BooleanInput[join].BoolValue = false;
        }
    }
}
