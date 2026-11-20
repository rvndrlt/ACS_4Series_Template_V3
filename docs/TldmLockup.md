# TLDM lock-up ("running but nothing connects")

This is the working record of the incidents, the evidence, what has been built and what has been ruled out. Add to it after every incident.

## What it looks like

- Slot 1 (this program) shows as running, but panels, Crestron One and NVX receivers can't connect, or keep dropping and reconnecting.
- The CPU is mostly idle.
- In `err`, both queues between Crestron's message router (TLDM) and App01 are full:
  - `SendMessageToQueue : Unable to send message to queue App1Queue. Error Code 0xb` (TLDM to App01)
  - `SendMessageToTLDM. Error on send. Error Code 0xb` (App01 to TLDM)
  - `HandleIncomingCIPPacketFromESA: Unable to send packet to app for Id 0x..`
- "NVX OFFLINE" in our usage log during an incident is the **processor** closing the control session (`Socket getting closed because of blocking timeout`). It is not a network fault. The network was checked and was fine.
- `progreset -p:1` clears it. While stopping, App01 works through its backlog, which looks like a second boot. It isn't one.

## Incidents at 30 BPT (192.168.22.10)

| Date | Build running | How long it had run | Onset | Notes |
|---|---|---|---|---|
| 2026-10-29 | loaded 10-27 12:20 | 44 h | 08:36 | No reboot or power event before it. Overnight, the five TST-1080s (0x0F–0x13) dropped more and more often, from about 12 an hour at 18:00 to about 100 an hour by 08:00. The log stops abruptly at 09:17:29, then "Power On" at 11:38 (a power cut or hard reboot *after* the lock-up). |
| 2026-11-19 | e05ff97, loaded 11-18 12:30 | 13 h | 01:42–02:09 | App01's usage log stops at 01:41:53. Crestron's own log is silent from 00:46 to 02:32, then floods. TST-1080s TP-15 and TP-19 had been cycling online and offline all night. Recovered with progreset at 11:57. |

The build loaded around 11-02 ran 16 days without a single 0xb error. PBM has had the same signature three times, on a **different program** (ACS_4Series_Template_V2), so the failure isn't unique to this code.

**Open lead, not proven:** both 30 BPT incidents were preceded by hours of TST-1080 reconnect churn. Each reconnect runs `StartupPanel`, a full re-send of the panel's state. The flight recorder below will confirm or rule this out.

## What has been built (2026-11-19)

- **Flight recorder:** `Diagnostics/DispatchMonitor.cs`, writing to `\user\diag\diag-yyyyMMdd.log`. On the console: `diag` and `diag dump`.
  - It times every handler and names slow or stuck ones.
  - On the first stall it dumps the last 400 handler calls, which is the answer to "what started it".
  - CH5 contract events are recorded when they arrive (panel, smart object, join), but the contract's handler isn't timed.
- **Watchdog:** `Watchdog/`, loaded into any slot except 1. On the slot 1 console: `wdog`, `wdog off`, `wdog on`, `wdog clear`. It restarts slot 1 only when every condition and cap in `Watchdog/README.md` is met.

## Planned fix

**Single-thread dispatcher** (branch `single-thread-dispatcher`, to be tested at home and on the office demo system before any site):

- Crestron's callback threads only queue the event and return, so they never block on a write.
- That breaks the circular wait between App01 and TLDM.
- It also removes the shared-state races, such as `Collection was modified`.

## Deferred ideas (kept so they aren't lost)

- **Only write joins when their value changes.** Probably won't fix the lock-up: at best it lowers the odds by sending less, and it adds a stale-value risk. A cache that thinks a value is set can suppress a re-send the panel needed. Only worth doing on paths the recorder shows are busy, with a full re-send on every reconnect and every page-open request.
- **Remove the CH5 contract** (`.cse2j`, `Contract/*.g.cs`, `ACS_Contract.txt`). The goal is to get rid of it eventually, in small steps, one object at a time, each tested on its own. Until then the contract files stay editor-owned and must not be hand-edited.

## Ruled out

- **The network:** switches, the firewall and NVX links stayed up through 11-19, as confirmed by the network admin.
- **Memory:** about 500 MB free during the incident.
- **CPU:** 93% idle during the incident.
- **The heater code loaded 11-18** (template and Lutron): reviewed, with no loops, polling or bursts. The 10-29 incident happened before it existed.
- **The thread-safety exception** (`Collection was modified`): it throws but doesn't block anything. It's a symptom of the same design.
- **App01's subscription count** stayed flat until the jam started, then grew. That makes it a result, not the cause.
- **The Apple TV that was flapping on 11-19** has no IP control from Crestron, and it kept flapping after the processor recovered.
