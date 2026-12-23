# MemWatch data contract (schema `memwatch/1`)

Directory: `%MEMWATCH_DIR%`, default: the folder containing `MemWatchTray.exe` (below: `DIR`).

## Producer: MemWatchTray.exe
Writes `DIR\status.json` atomically (write `status.json.tmp`, then replace) every 2 s. Process-level data refreshes every 10 s (2 s while the flyout is open).
If `updated_unix_ms` is more than 15 s old, consumers must treat the tray as down.

Levels use physical RAM in use before rounding. Healthy is 80% or less. Tight is above 80% through 92%, and critical is above 92% or above 80% with severe sustained paging. Severe sustained paging means three consecutive samples above 1,500 pages input per second, normally sampled every two seconds. At 80% or less, paging can appear in `level_reason` without changing the healthy level.

The reserve floor is 8% of physical RAM, rounded up to a whole MB. Critical sets both admission budget and agent room to zero. Healthy and tight subtract the reserve floor and effective reservations from available memory. `can-run`, `wait`, reservations and `run` use this budget for normal admission. With the tray down, the CLI applies the same physical RAM thresholds and floor to OS memory readings.

```jsonc
{
  "schema": "memwatch/1",
  "updated": "2026-12-22T17:30:02.123-08:00",
  "updated_unix_ms": 1798000000000,
  "level": "healthy",              // healthy | tight | critical  (pressure-aware)
  "level_reason": "60.68% physical RAM used, 9.1 GB available",
  "memory": { "total_mb": 23650, "available_mb": 9300, "used_pct": 61,
              "commit_used_mb": 20000, "commit_limit_mb": 54000, "commit_pct": 37, "compressed_mb": 240 },
  "pressure": { "hard_faults_per_sec": 120, "paging": "none", "sustained_heavy": false },
  "budget": {
    "reserve_floor_mb": 1892,          // 8% of physical RAM, rounded up
    "reserved_mb": 1800,               // sum of effective_mb of active reservations (see below)
    "available_for_new_work_mb": 5608, // zero when critical
    "agent_avg_mb": 650,               // learned average footprint of one agent incl. its MCP servers
    "room_for_agents": 8               // floor(available_for_new_work / agent_avg)
  },
  "agents": [{
    "pid": 26228, "kind": "claude",    // claude | codex | cursor | gemini | other
    "host": "Orca",                    // Orca | Terminal | Codex app | VS Code | Cursor | Other
    "cwd": "C:\\src\\repo\\.worktrees\\feat-x",
    "label": "repo/feat-x",            // last two path segments of cwd
    "mb": 560, "processes": 5, "mcp_mb": 250,
    "growth_mb_per_min": 3.2, "leak_suspect": false, "age_min": 42
  }],
  "groups": [{ "name": "Chrome", "kind": "chrome", "count": 19, "mb": 1050 }],   // top 10 apps; kind: app|agent|wsl|chrome|system
  "wsl": { "running": false, "mb": 0 },
  "containers": [{ "id": "a1b2c3", "name": "postgres", "mem_mb": 512, "mem_pct": 6.4, "cpu_pct": 0.3 }],
  "leaks": [{ "pid": 1234, "name": "node", "label": "repo/feat-x", "mb": 2100, "growth_mb_per_min": 85, "window_min": 8 }],
  "recommendation": { "title": "...", "detail": "...", "action": "end_process|shutdown_wsl|stop_container|review_tabs|quit_app" } ,  // or null
  "reservations": [{ "id": "r-...", "label": "build api", "mb": 3000, "used_mb": 1200, "effective_mb": 1800,
                    "owner_pid": 1234, "expires": "ISO" }]
}
```

## Reservations (written by agents through the `memwatch` CLI)
One file per reservation: `DIR\reservations\<id>.json`
```json
{ "id": "r-20261222-173000-ab12", "label": "build api", "mb": 3000,
  "created": "ISO", "expires": "ISO", "owner_pid": 1234 }
```
Active means `expires` is in the future AND (if `owner_pid` is set) that process is still alive. The tray deletes stale files.

To avoid double counting a job that is already running (its memory is already gone from `available_mb`), the tray reports each
active reservation in `status.json` `reservations[]` with `used_mb` (current memory of `owner_pid`'s process tree, 0 if no owner),
`effective_mb` = max(0, mb - used_mb) and `owner_pid`; `budget.reserved_mb` = sum of `effective_mb`.

Consumers (the CLI) recompute `reserved_mb` from the files, applying the same active checks, and per active file count:
- tray fresh (< 15 s) and the file's `id` is listed in `status.reservations`: that entry's `effective_mb`;
- tray fresh but the id not listed yet (created after the tray's last tick): the full `mb`;
- tray down/stale: the full `mb` for every active file.
Entries in `status.reservations` without an active file are ignored.

## History (written by the tray, read by the digest)
`DIR\history\YYYY-MM-DD.csv`, one row per minute, header:
`time,used_pct,available_mb,commit_pct,hard_faults,paging,level,agents,agent_mb,wsl_mb,reserved_mb,top,agent_detail`
- `top`: `name=mb;name=mb;...` (top 5 groups)
- `agent_detail`: `label|kind|mb;...`
Fields containing `;` or `|` are never quoted. Commas inside names are replaced with spaces.

## Learned state
`DIR\tray-state.json`: `{ "agent_avg_mb": 650, "samples": 1234 }`
