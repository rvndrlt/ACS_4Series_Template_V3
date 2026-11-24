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

| 2026-11-21 | updated-EISCs 0f5ebf8 + recorder + watchdog (slot 4), loaded 11-20 | 32 h | 17:44:41 | First incident with the recorder running. Load was flat (about 800–1000 events a minute, at most 2 handlers running at once) right up to the jam: no burst, nothing slow. The first call to block was an ordinary HVAC join write; after that every write blocked, and blocked writes completed one every ~20 s. TP-19 (TST-1080) had come online 37 s earlier and usually drops 10–80 s after connecting. The watchdog ran `progreset -p:1` at 17:49:07, which worked ("** Restarting Program **"); App01 restarted at 17:54:45 but took 24 min to get through startup, and no panel, NVX or EISC (including the watchdog link) ever connected. Only a processor reboot (~18:55) fixed it. |

**Crestron's own log for 11-21** (Information Tool, 11-22):

- 17:44:04: TP-19 (IPID 0x13) connects. 17:44:24: `Did not receive End of Query Acknowledge from Ethernet Device IP-ID-13`. The usual `Socket not writeable for Device Id 13. Closing socket` never follows for this session. 17:44:41: the jam starts. (An End of Query failure on its own is routine, about 10 a day on the TST-1080s.)
- Only App01's queues report errors (`App1Queue`, `SEND_1_QUEUE`, `RECEIVE_1_QUEUE`). Slots 2 (SIMPL AV), 3 (TYBA) and 5 (Lutron) log nothing at all.
- On the watchdog's restart, App01 would not stop. At 17:54:07 TLDM force-killed it, then logged `CTLDMBaseApp: App Specific Rx Thread has not exited. Error Code 258`. **Crestron's router thread that serves slot 1 was itself stuck and outlived the program.** So the restarted App01 couldn't register anything; every registration timed out after 20 s.
- Socket-not-writeable closures from 11-19 11:25 to 11-21 18:55: TP-15 143, TP-19 141, TP-18 112, TP-17 62. All the TST-1080s drop except TP-16, not just TP-15 and TP-19.

**What 11-21 changed:** the jam started inside Crestron's router (TLDM), not from App01 overloading it. App01 was quiet and its handlers were fast, and restarting App01 alone didn't clear it. That makes the single-thread dispatcher much less likely to help. A progreset is not always enough; a full reboot was.

The build loaded around 11-02 ran 16 days without a single 0xb error. PBM has had the same signature three times, on a **different program** (ACS_4Series_Template_V2), so the failure isn't unique to this code.

**Open lead, not proven:** both 30 BPT incidents were preceded by hours of TST-1080 reconnect churn. Each reconnect runs `StartupPanel`, a full re-send of the panel's state. The flight recorder below will confirm or rule this out.

## What has been built (2026-11-19)

- **Flight recorder:** `Diagnostics/DispatchMonitor.cs`, writing to `\user\diag\diag-yyyyMMdd.log`. On the console: `diag` and `diag dump`.
  - It times every handler and names slow or stuck ones.
  - On the first stall it dumps the last 400 handler calls, which is the answer to "what started it".
  - CH5 contract events are recorded when they arrive (panel, smart object, join), but the contract's handler isn't timed.
- **Watchdog:** `Watchdog/`, loaded into any slot except 1. On the slot 1 console: `wdog`, `wdog off`, `wdog on`, `wdog clear`. It restarts slot 1 only when every condition and cap in `Watchdog/README.md` is met. Since 11-22, if that restart provably fails (the 11-21 signs: registration failures or "Rx Thread has not exited"), it reboots the processor, at most once in 24 hours.

## Findings and logging added (2026-11-24)

- **Queue-full errors have never cleared on their own.** From 07-20 to 11-22, App01/TLDM 0xb errors appear only on the three incident days. Crestron logs a 0xb only after a write has been blocked for 20 s, so shorter stalls never show up in its log.
- **Short stalls do clear, and they end when a sleeping panel's socket is closed.** On 11-21:
  - 08:49:48: the recorder shows `SLOW 2241ms WDOG alive timer tick` and `SLOW 2308ms TP-17 StartupPanel (reconnect)`. Crestron logs `Socket not writeable for Device Id 13. Closing socket` in the same second.
  - 13:40:28: the recorder shows `SLOW 3042ms TP-17 StartupPanel (reconnect)`. Crestron logs `Socket not writeable for Device Id F` in the same second.
  - The alive tick is one EISC write, so all of App01's output stalled, not just writes to that panel.
- **The lock-ups began with a TST-1080 session that was never closed.** On 10-29 at 08:36:51 and 08:36:57, and on 11-21 at 17:44:24, End of Query failed and that session never got a closing line. Of 293 End of Query failures since July, 279 sessions were closed within 10 minutes. The 14 that weren't include those three onsets. The rest fall inside the 11-19 jam, on 10-30 (a day Crestron's log missed most of TP-15's drops), or are a one-second matching edge case. This is a lead, not proof.
- **Processor uptime:** all three lock-ups came 17–20 days after a processor reboot (10-09 → 10-29, 11-02 → 11-19 and 11-21). One earlier run reached 18 days without one (09-21 → 10-09).
- **Slot 3 leaks sockets.** The Tyba thermostat module (`Tyba TY-K-TURN Crestron IP 3.0.11.umc`, 19 instances, TCP port 55555) leaves connections in `CLOSE_WAIT`:
  - 1,472 at 11-22 11:47, 17 h after the reboot.
  - 10,234 at 11-23 15:22, by then growing about 2,000 an hour.
  - No kernel memory or file-limit errors appear in the logs, but the kernel's own messages aren't captured there, so this is unresolved.
- **Something outside slot 1 builds up over a boot.** App01's hourly `[RAM]` line shows RAM in use rising from 43% (11-03) to 82–84% (11-20/21).
  - Restarting slot 1 gave back only App01's share: 77.5% before the 11-19 restart, 64.4% right after it, and 73.4% after the watchdog's restart on 11-21.
  - The reboot dropped it to 19.8%, and normal running since is 41–45%.
  - That fits the history: a slot 1 restart helped once and failed the second time, and a reboot always worked.
  - On 11-22, 17 h after the reboot, slot 3's `SimplPlus[App03]` (Tyba) was already 116 MB with 126 threads, second only to App01 (173 MB).
- **Crestron's queue settings:** `esatldmqtimeoutms` = `INFINITE timeout`; `esatldmlogicqsize` = 500 ("Queuesize between Logic<->TLDM<->ESA"). With an infinite timeout, a writer stuck on a full queue never gives up, which may be why a jam never clears by itself. This is a question for Crestron, not something to change ourselves.
- **The QuickActions "Index was out of range" floods** were a side effect, not a cause. The repeating 120 ms frame timer piled up behind blocked writes. It is fixed: `SendFramesPaced` is now a self-chained one-shot timer, and the write happens outside the shared lock.
- **New logging:**
  - App01 diag log: `STALL` lines from a 1 s write probe (EISC 0xC8 analog 3), `PANELSEND` lines with per-step timing of every `StartupPanel`, and each Quick Actions frame timed as `QA TP-n`.
  - Watchdog log: `NET QUEUES`, `NET ECHO LATE` and `NET SOCKETS` from `netstat` (see `Watchdog/README.md`).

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
