# MemWatch: memory protocol for coding agents (tool-agnostic)

This Windows machine may run many coding agents and builds at once. Before you add load, ask MemWatch. The `memwatch` CLI is on the user PATH
(`cli\memwatch.cmd`, Node, no dependencies). Use `--json` when you act on results.
Paste or reference this file from an AGENTS.md if you want an agent to follow it.

## 1. Before spawning workers or sub-agents
- Run `memwatch budget --json`. Fields: `level`, `room_for_agents`, `available_for_new_work_mb`, `agent_avg_mb`.
- Exit code: 0 healthy, 1 tight, 2 critical, 3 tray down/stale (values come from an OS fallback).
- Stay within `room_for_agents`. Re-check before each launch and reserve the expected footprint with `memwatch reserve <size> --label "<agent>"`. Release the reservation when the worker exits. If the launch exposes a worker PID beforehand, use `--owner-pid` to count only unused reserved memory.

## 2. Wrap heavy commands
```
memwatch run <size> --label "<repo>: <what>" -- <command> [args...]
```
Waits (default up to 20 min, `--wait`) until the size fits, reserves it so other agents see it, runs the command
with inherited stdio, releases the reservation on exit, and returns the command's exit code.
Exit 75 = no room in time (command not run). Exit 127 = command could not start.
- Check only: `memwatch can-run 3G` (exit 0 fits, 1 doesn't, with a reason).
- Block until room: `memwatch wait 3G --timeout 10m`.
- Background/long-lived work: `memwatch reserve 2G --label "<repo>: dev server" --ttl 2h` prints an id;
  `memwatch release <id>` when done. Reservations expire at TTL anyway.

Starting estimates (adjust from what `memwatch agents` / `memwatch status` show):

| Work | Size |
|---|---|
| tsc / vite build | 1-2G |
| next build | 2-4G |
| docker compose up | 1-4G |
| jest / vitest with parallel workers | 1-3G |
| cargo build | 2-4G |
| one agent worker (incl. its MCP servers) | ~650M |

## 3. React to the level
- **Healthy** means 80% or less of physical RAM is in use. Proceed within `room_for_agents` and wrap builds with `memwatch run`. Paging appears in `level_reason` when detected.
- **Tight** means above 80% through 92% RAM use. Launch one worker at a time with a reservation within `room_for_agents` and wrap builds with `memwatch run`.
- **Critical** means above 92%, or above 80% with severe sustained paging. Pause launches and new builds. Let running work finish and stop idle workers, dev servers and containers you started.
  Show the user the `recommendation` from `memwatch status --json`. Do not kill processes you did not start.
- tray down (budget exit 3): be conservative, treat as tight, one heavy job at a time.

## 4. Leaks
`memwatch agents` marks `LEAK?` (sustained growth; `leak_suspect` in JSON). If the process is yours (watcher, test
runner, dev server), stop and restart it. If it belongs to another agent, report label, MB and growth rate to the
user or coordinator instead of killing it.

## Commands
`status`, `budget`, `agents`, `can-run <size>`, `reserve <size> --label T [--ttl 30m] [--owner-pid N] [--force]`,
`release <id> | --label T`, `reservations`, `wait <size> [--timeout 20m] [--poll 5s]`,
`run <size> --label T [--wait 20m] [--ttl 2h] -- <cmd...>`, `help`. All accept `--json`.
Sizes: `3G`, `3GB`, `1500M`, `1500` (MB). Durations: `90s`, `30m`, `2h` (bare number = seconds). Usage errors exit 64.
