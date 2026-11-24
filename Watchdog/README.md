# ACSWatchdog

A small SIMPL# Pro program that recovers slot 1 (the ACS template) when it jams, within hard caps. First it restarts slot 1. If that restart fails, it reboots the processor. Load it into any free slot **except slot 1**; it refuses to run in slot 1.

## Why it exists

On 2026-11-19 at 30 BPT, App01 and Crestron's message router (TLDM) filled each other's queues (`Error Code 0xb`). Every panel, Crestron One session and NVX receiver dropped. It stayed that way for about ten hours, until someone ran `progreset -p:1` by hand. The same thing had happened at 30 BPT on 10-29 and three times at PBM.

On 2026-11-21 the watchdog caught it and restarted slot 1, but the restart didn't help. TLDM's own thread for slot 1 stayed stuck (`App Specific Rx Thread has not exited`), so the restarted App01 couldn't register anything. Only a processor reboot cleared it, about an hour later, by hand. The reboot step exists because of this.

## When it restarts slot 1

All of these must be true at the same time:

1. **App01 is running.** The heartbeat EISC 0xC8 is online. If it's offline, App01 is stopped, loading or restarting, and the watchdog leaves it alone.
2. **The grace period has passed.** Both App01's start and the watchdog's start were more than 10 minutes ago.
3. **App01 has stopped echoing.** It hasn't echoed the watchdog's probe for 5 minutes. The echo travels the same path that jams.
4. **App01's own timer has stopped.** Its alive counter hasn't moved for 5 minutes either.
5. **The processor's error log confirms it.** `err` shows at least 3 queue-full errors naming App01 or App1Queue in the last 10 minutes. If `err` can't be read, it does not restart.
6. **It's switched on.** The kill switch is on and the watchdog isn't latched.
7. **The caps allow it.** There has been no restart in the last 30 minutes, and fewer than 2 in the last 24 hours.

If a third restart would be needed within 24 hours, it **latches**: no more restarts until someone clears it.

Each restart is written to `\user\watchdog\restarts.txt` *before* the command is sent, so it counts against the caps even if something hangs.

## When it reboots the processor

Only after a restart it issued has **failed**, as proven by one of these:

- **Fast (usually 5–6 minutes after the restart):** the error log shows, timestamped after the restart, either:
  - 3 or more `Unable to get registration response` lines from App01. The restarted program can't register its devices.
  - TLDM's `App Specific Rx Thread has not exited`.

  Both appeared on 11-21 when the restart failed. Neither appeared in any normal program start in the logs (10-29, 11-02, 11-18, 11-19 after a restart that worked, 11-20, and 11-21 after the reboot).
- **Fallback:** App01 still isn't echoing 10 minutes after the restart, **and** the error log shows some sign of the jam since the restart (at least one registration failure, or 3 queue-full errors). With no such sign it does **not** reboot: something else is going on, so it waits for a person.

And all of these still apply:

- The kill switch is on and it isn't latched.
- **At most 1 reboot in 24 hours.** If a second one would be needed, it latches instead.

The reboot is written to `restarts.txt` (as a line ending in `reboot`) *before* the command is sent. After the reboot the watchdog starts again, finds that line, and checks that App01 comes back with a real echo within 20 minutes of the reboot. If App01 doesn't come back, or if the processor never actually went down (still running 3 minutes after the command), it latches and waits for a person.

Worst case, from the jam starting to App01 back: about 5 minutes to detect, 5–6 minutes for the restart to fail, and about 4 minutes to reboot, so roughly 15 minutes.

## Scheduled reboot (since 2026-11-24)

Off unless the file `\user\watchdog\SCHEDULED_REBOOT` exists. `wdog schedule <days>` creates it and `wdog schedule off` deletes it. When it's on:

- On **Mondays between 04:45 and 05:15**, it reboots the processor if it has been up for **at least the number of days in the file**, read from the `uptime` console command.
  - `5` means every Monday.
  - `8` means every other Monday. After a scheduled reboot, the next Monday finds 7 days of uptime, which isn't enough. After any unplanned reboot, the next one comes 8 to 14 days later. Uptime never passes 14 days.
- **Why:** all three 30 BPT lock-ups came 17–20 days after a processor reboot, and RAM in use grows over a boot.
- **Why that time:** in 30 days of usage logs there was no TV or music use from 04:00 to 05:59 on any day. The latest night-time use was 03:51 (a Sunday) and the earliest morning use was 06:12.
- **What stops it:** the kill switch (`DISABLED`), a jam recovery already in progress, uptime under the minimum, uptime that can't be read, or a scheduled reboot in the last 20 hours. Each skip is logged once.
- **What doesn't:** it ignores the latch. A latch means jam recovery gave up, and a reboot once a week or two can't loop.
- **Separate from jam recovery:** it is written to `restarts.txt` as `... scheduled`, so it never counts against the jam caps. After it, the watchdog checks that App01 comes back within 20 minutes, the same as after a recovery reboot, and latches if it doesn't.

## Operating it (from the App01 console, slot 1)

Only slot 1 answers program console commands on these processors, so the controls live in App01:

| Command | What it does |
|---|---|
| `wdog` | Status: link, last echo, restarts and reboots in 24 h, kill switch, latch, self-test |
| `wdog off` | Kill switch. It keeps logging but never restarts or reboots anything |
| `wdog on` | Allows restarts and reboots again, within the caps |
| `wdog clear` | Clears the latch and the restart and reboot history |
| `wdog schedule 5` / `wdog schedule 8` / `wdog schedule off` | Scheduled reboot on (minimum uptime in days) or off. See below |
| `diag` / `diag dump` | App01's handler flight recorder (see below) |

If App01 itself won't answer, use the Toolbox file manager instead:

- Create the file `\user\watchdog\DISABLED` to turn restarts and reboots off.
- Delete `\user\watchdog\LATCHED` to re-arm after a latch.

## Files (all in `\user\watchdog\`)

- `watchdog-yyyyMMdd.log`: every decision, with the evidence behind it. Kept for 60 days.
- `status.txt`: the current state, rewritten every 30 seconds.
- `restarts.txt`: restart and reboot history, read by the caps. One line per action; reboot lines end in `reboot`.
- `DISABLED` / `LATCHED`: the switches described above.

App01's flight recorder writes to `\user\diag\diag-yyyyMMdd.log`, kept for 21 days. After any incident, pull both folders.

## Socket evidence (`NET` lines, since 2026-11-24)

`NetWatch.cs` runs `netstat` from its own thread and writes what it finds to the watchdog log. It only reads; it never restarts or reboots anything, and a slow `netstat` can't delay the watchdog's decisions.

- `NET QUEUES` (every 60 s, only when something is waiting): established connections with bytes in their queues. Send-Q is data the processor sent that the device hasn't acknowledged; a panel that went to sleep mid-transfer keeps it full. Recv-Q is data that arrived and hasn't been read.
- `NET ECHO LATE` (App01 hasn't echoed a probe for 3 s): the same queue list, straight away and then every 10 s while it lasts (at most 30 snapshots). `NET ECHO BACK` when it ends.
- `NET SOCKETS` (every 10 min): socket counts by state, `CLOSE_WAIT` by remote port, and how many devices are connected on 41794.
- `NET PROCS` (every hour, from `taskstat`): memory (RSS, MB) and thread count of each program slot and of Crestron's `CIPCommandProcessor` and `TLDM`. Over the 11-02 boot, RAM in use rose from about 43% to 83%. Restarting slot 1 gave back only App01's share; only a reboot cleared the rest. This line shows which process grows.

Why: on 11-21 two short stalls ended in the same second that Crestron closed a sleeping TST-1080's socket, and the lock-ups began with a TST-1080 session that never closed. The `SOCKETS` line also tracks the `CLOSE_WAIT` leak from slot 3's Tyba module (port 55555), because all three lock-ups came 17–20 days after a processor reboot.

`netstat` lists every socket, leaked ones included. If one run returns more than 2 MB (about 20,000 sockets) or takes more than 20 s, the routine samples back off to every 10 minutes and the log says so once. `ECHO LATE` snapshots still run.

## Heartbeat protocol (EISC 0xC8 at 127.0.0.2)

| Join | Direction | Meaning |
|---|---|---|
| analog 1 | watchdog → App01 | probe counter, every 10 s |
| analog 1 | App01 → watchdog | echo of the probe, sent from App01's SigChange handler |
| analog 2 | App01 → watchdog | alive counter, every 5 s from a CTimer |
| serial 1 | App01 → watchdog | short status (handlers in flight, oldest age), every 30 s |
| analog 3 | App01 → watchdog | write probe, every 1 s. The watchdog ignores it; App01 times the write and logs any stall of 200 ms or more as `STALL` in its diag log |

The IPID is a constant on both sides: `Watchdog.EiscIpid` and `Diagnostics.WatchdogLink.EiscIpid`. Change both together.

## After loading it

Check `wdog` on the App01 console after about a minute:

- The link should say ONLINE.
- `self-test` should say `err readable`. If it says `err NOT readable`, the watchdog can never confirm a jam and so will never restart anything. In that case, tell whoever maintains this.
