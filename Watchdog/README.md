# ACSWatchdog

A small SIMPL# Pro program that restarts slot 1 (the ACS template) when it jams, within hard caps. Load it into any free slot **except slot 1**; it refuses to run in slot 1.

## Why it exists

On 2026-11-19 at 30 BPT, App01 and Crestron's message router (TLDM) filled each other's queues (`Error Code 0xb`). Every panel, Crestron One session and NVX receiver dropped. It stayed that way for about ten hours, until someone ran `progreset -p:1` by hand. The same thing had happened at 30 BPT on 10-29 and three times at PBM.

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

Each restart is written to `\user\watchdog\restarts.txt` *before* the command is sent, so it counts against the caps even if something hangs. The only action it ever takes is `progreset -p:1`. It never reboots the processor. If App01 hasn't recovered 15 minutes after a restart, the watchdog logs it and waits for a person.

## Operating it (from the App01 console, slot 1)

Only slot 1 answers program console commands on these processors, so the controls live in App01:

| Command | What it does |
|---|---|
| `wdog` | Status: link, last echo, restarts in 24 h, kill switch, latch, self-test |
| `wdog off` | Kill switch. It keeps logging but never restarts anything |
| `wdog on` | Allows restarts again, within the caps |
| `wdog clear` | Clears the latch and the restart history |
| `diag` / `diag dump` | App01's handler flight recorder (see below) |

If App01 itself won't answer, use the Toolbox file manager instead:

- Create the file `\user\watchdog\DISABLED` to turn restarts off.
- Delete `\user\watchdog\LATCHED` to re-arm after a latch.

## Files (all in `\user\watchdog\`)

- `watchdog-yyyyMMdd.log`: every decision, with the evidence behind it. Kept for 60 days.
- `status.txt`: the current state, rewritten every 30 seconds.
- `restarts.txt`: restart history, read by the caps.
- `DISABLED` / `LATCHED`: the switches described above.

App01's flight recorder writes to `\user\diag\diag-yyyyMMdd.log`, kept for 21 days. After any incident, pull both folders.

## Heartbeat protocol (EISC 0xC8 at 127.0.0.2)

| Join | Direction | Meaning |
|---|---|---|
| analog 1 | watchdog → App01 | probe counter, every 10 s |
| analog 1 | App01 → watchdog | echo of the probe, sent from App01's SigChange handler |
| analog 2 | App01 → watchdog | alive counter, every 5 s from a CTimer |
| serial 1 | App01 → watchdog | short status (handlers in flight, oldest age), every 30 s |

The IPID is a constant on both sides: `Watchdog.EiscIpid` and `Diagnostics.WatchdogLink.EiscIpid`. Change both together.

## After loading it

Check `wdog` on the App01 console after about a minute:

- The link should say ONLINE.
- `self-test` should say `err readable`. If it says `err NOT readable`, the watchdog can never confirm a jam and so will never restart anything. In that case, tell whoever maintains this.
