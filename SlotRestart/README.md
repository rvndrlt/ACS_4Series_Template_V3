# ACSSlotRestart

Restarts one program slot on a weekly schedule (`progreset -p:N`) and logs that slot's memory every hour. It never reboots the processor and never touches another slot.

**Why:** at 30 BPT the Tyba thermostat program grows about 52 MB a day and leaks connections. Restarting just its slot gives all of that back in about 30 seconds. A reboot would also interrupt everything else on the processor.

## Install

Load `bin\Debug\ACSSlotRestart.cpz` into any free slot. At 30 BPT that is slot 7 on the Sub CP4 (192.168.22.11), and the slot it restarts is 6 (Tyba).

## Defaults

The defaults are slot 6, Mondays 05:00-05:30, at most once per 6 days. No config file is needed for these.

## Files in `\user\slotrestart`

| File | Purpose |
|---|---|
| `config.txt` | Optional `key=value` lines: `slot=6`, `day=Monday`, `time=05:00`, `mindays=6`. It is read every 30 s. |
| `DISABLED` | While this file exists, no restarts happen. Logging continues. |
| `RESTART_NOW` | Restarts the slot once within a minute, then the program deletes the file. Use it for testing. |
| `last.txt` | Time of the last restart. It is written before the command runs, so a restart can't loop. |
| `status.txt` | Rewritten every hour. |
| `slotrestart-YYYYMMDD.log` | Hourly `MEM` lines, plus every restart and its result. Kept for 60 days. |

## Checking a restart

After each restart the program waits up to 3 minutes for the slot's processes to come back with new PIDs. The log then shows one of these:

- `RESTART OK ... back after N s`
- `RESTART PROBLEM ...`, which also writes an `[SLOTRESTART]` entry to the error log.
