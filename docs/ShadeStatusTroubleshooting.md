# Shade Status Text — How It Works and How to Debug It

The text on Shades buttons ("3 of 8 shades are open", "All shades are closed") comes through five steps across two programs. When it looks wrong, find the step that fails before changing any code. Every step below has a console command that shows its state, and all of the commands run from **slot 1**.

Last updated: 2026-11-06

---

## The pipeline

| # | Where | What happens |
|---|-------|--------------|
| 1 | Lutron QSX | Holds each shade zone's level. A motor reports its position when it stops. |
| 2 | LutronLighting4Series (`RoomShadeManager`) | Learns levels from Lutron status events and polls. Builds one summary per shade room: `shadesID;known;open;fullyOpen;unknown;percent;group`. Publishes them on shades EISC (0xB4) serials 701–800, after the shades have been quiet for 2.5 s. |
| 3 | ACS template (`ShadesScenario2Control`) | Receives 701–800, parses each summary, and turns it into wording (`RoomStatusText`, `WholeHouseStatusText`). |
| 4 | ACS template (`TouchpanelUI.Subscriptions`) | Each panel subscribes to `ShadeStatusChanged` for the room or list it is showing, and writes the text to the contract (`SubsystemButton[i].SubsystemStatus`, `WholeHouseZone[i].HouseZoneStatus`). |
| 5 | HTML panel | `roomSubsystemsList.js` / `houseRoomList*.js` show whatever text arrives for button i. They treat every subsystem the same way. |

**Counting rules (step 2):** a shade counts as **open** when it is above 10%, and as **fully open** at 70% or more. Only levels Lutron *reported* count. The level Crestron commanded is ignored on purpose, so a moving shade isn't called open early. As a result, a shade sitting at 22% or 35% counts as open even if it looks nearly closed. That's expected.

---

## Debug in this order

1. **`lutron shadestatus`** shows the Lutron program's side:
   - whether it is connected to Lutron;
   - whether summaries are "ready" (Lutron has answered a full refresh since startup);
   - how many times it has published;
   - poll counts;
   - for each room, the summary as built now next to the one actually on the EISC.
2. **`lutron shadestatus <shadesID>`**, e.g. `lutron shadestatus 4`: every shade in that room with its zone, the level Lutron **reported**, and the level last **commanded** (shown as "cached"). Reported and commanded disagreeing is the key clue.
3. **`lutron readzone /zone/N`**: what Lutron says for one zone right now (raw LEAP reply).
4. **`shadestatus`** shows the template's side: link state, the raw 701–800 values and the text each one produces, every room's button text, how many panel buttons are subscribed, and each panel's room and page.
5. **`shadestatus log on`** logs, live, each summary arriving, each panel subscribing, and each button write (`TP-x room y button z <- "text"`), or why one was skipped.
6. **Watch the panel itself.** Open the XPanel in Chrome and run `CrComLib.getState('s', 'SubsystemButton[3].SubsystemStatus')` in DevTools. If the template wrote the text but the panel doesn't have it, look at the HTML.

The live feed is on by default: every shade command, Lutron's answer, every level change from any source, and a check 15 s after each command all print as `LUTRON SHADE:` lines. `shadestatus events off` silences them.

Other relay commands: `lutron lutronstatus`, `lutron lutronrefresh`, `lutron wirelog [filter]` (the Lutron program's last 200 messages to and from Lutron), `lutron help`.

---

## Problems already solved — check these first

### Open/close "does nothing" on the office test system
The office QSX has shade zones but **no motors**. Open and close are sent as Lutron `Raise`/`Lower`, which start a motor moving. The level only changes when a motor reports where it stopped, so with no motor Lutron answers `204 NoContent` and keeps the old level.

Sliders, scenes and keypad presets send *go to level X*. Lutron records that target with or without a motor, so those do change the status.

**On the bench, test status text with sliders or scenes.** Real sites keep `Raise`/`Lower`: it's what Lutron keypads send, it never touches tilt, and real motors report their final level. A go-to-level "test mode" was considered and deliberately not built.

What you see: `LUTRON SHADE: ... accepted (204 NoContent)` followed by `check 15s after close: ... reported 40%, commanded 0% - MISMATCH`, and `readzone` shows the old `Level`.

### Whole-house room list blank after visiting the room list
The room list and the whole-house list used to share one clear routine. Opening the room list therefore blanked all 30 whole-house statuses and dropped that list's live updates; opening the whole-house list did the reverse to the room list. Each list now clears only itself (`ClearRoomListSubscriptions` / `ClearWholeHouseSubscriptions`, fixed 2026-11-06). Opening the Shades tile always rebuilt the list, which is why it seemed to work sometimes.

### One failing panel froze everyone's text
`ShadeStatusChanged` is a multicast event, so the first handler that threw stopped every handler after it. The whole-house push ran first, so an exception there meant no room button anywhere got the update. Each panel and handler now runs on its own and failures are logged (`ShadesS2: status subscriber failed`). `shadestatus` shows the failure count.

### Lutron missed reporting a final level
Lutron sometimes doesn't report a shade's final position. The Lutron program now polls as a safety net:
- each zone a Crestron command touched is read every 5 s for 60 s;
- all shade zones are swept every 5 min.

Don't make this poll tighter. The QSX answers zone reads one at a time (~90 ms each), and panel commands queue behind them.

---

## Wiring the diagnostics use

| Shades EISC 0xB4, bank 0 | Direction | Use |
|---|---|---|
| Serials 701–800 | Lutron → ACS | Room summaries |
| Serial 901 | ACS → Lutron | Relayed console command, `seq\|command args` |
| Serials 902–999 | Lutron → ACS | Relayed reply, in 240-character chunks |
| Serial 901 | Lutron → ACS | Reply done, `seq\|chunk count` |
| Serial 1000 | Lutron → ACS | Shade event feed, `seq\|text` |

The relay exists because custom console commands only register for the program in slot 1, and the Lutron program runs in another slot (slot 3 at the office, slot 5 at 30 BPT). It works in any slot as long as the shades EISC is online.
