---
name: memwatch
description: Memory admission control for Windows. Use BEFORE starting builds, test suites, Docker, dev servers or parallel workers, before spawning sub-agents, and whenever asked about memory, RAM, slowness, or how many agents can run.
---

# MemWatch protocol

Many coding agents and builds may share this machine. The `memwatch` CLI reads the MemWatch tray app's live memory budget. Use `--json` when you act on a result.

## Before spawning workers or sub-agents
1. Run `memwatch budget --json` and read `level`, `room_for_agents` and `available_for_new_work_mb`.
   Exit code: 0 healthy, 1 tight, 2 critical, 3 tray app not running (numbers are then a rough fallback).
2. Never start more agents than `room_for_agents`.
3. Check again before each launch. Reserve the expected size with `memwatch reserve <size> --label "<agent>"` and release it when the worker exits. If you know the worker's PID, add `--owner-pid` so only its unused share is held back.

## Wrap heavy commands
`memwatch run <size> --label "<repo>: <what>" -- <command> [args...]`

- Waits for room (up to 20 minutes, change with `--wait`), reserves it, runs the command, releases it, and returns the command's exit code.
- Exit 75: no room in time, and the command did not run. Wait or do less in parallel. Don't retry in a tight loop.
- Exit 127: the command could not start.
- Check without running: `memwatch can-run 3G` (exit 0 = fits).
- Background work such as a dev server: `memwatch reserve 2G --label "<repo>: dev server" --ttl 2h` prints an id. Run `memwatch release <id>` when it stops.

Starting estimates. Adjust them to what `memwatch agents` shows:

| Work | Size |
|---|---|
| tsc / vite build | 1-2G |
| next build | 2-4G |
| docker compose up | 1-4G |
| jest / vitest with parallel workers | 1-3G |
| cargo build | 2-4G |
| one agent worker, with its MCP servers | 400-800M |

## React to the level
- **Healthy** (80% of RAM or less in use): proceed within `room_for_agents`.
- **Tight** (above 80%, up to 92%): launch one worker at a time, with a reservation.
- **Critical** (above 92%, or above 80% with severe sustained paging): pause launches and builds. Let running work finish and stop idle workers, servers and containers you started. Show the user the `recommendation` from `memwatch status --json`.
- **Tray app not running**: treat as tight, one heavy job at a time.

## Leaks
`memwatch agents` marks steady growth with `LEAK?`. If you started the process, stop and restart it. If not, report its label, size and growth rate to the user. Never end a process you didn't start without asking.

## Reference
`status`, `budget`, `agents`, `can-run <size>`, `wait <size> --timeout 10m`, `reserve <size> --label T [--ttl 30m]`, `release <id>`, `reservations`, `run`, `help`.
Sizes: `3G`, `1500M`, `1500` (MB). Durations: `90s`, `30m`, `2h`.
