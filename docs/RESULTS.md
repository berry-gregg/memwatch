# How we measured

One 24 GB Windows 11 laptop, December 2026. MemWatch does not free memory by itself: it showed where memory was going, and these savings came from acting on that.

## What changed
1. Removed a browser-automation MCP server from the defaults of Claude Code and Codex.
2. Disabled an interactive PDF viewer plugin in Claude Code.
3. Turned off and uninstalled unused Windows AI background components.

## MCP servers
Each agent starts its own copy, used or not. Size of the whole process tree after startup:

| Server | Active | Reserved |
|---|---:|---:|
| Browser automation, through `npx` | 90 MB | 183 MB |
| PDF viewer, through `npx` | 80 MB | 220 MB |

For the browser server, `npx` itself was about half of that: started directly with `node`, it used 37 MB active and 84 MB reserved.

## Per session
MemWatch reports reserved (private) memory.

| | Before | After | Basis |
|---|---:|---:|---|
| Claude Code, reserved | 815 MB | 410 MB | One idle session measured; "before" adds back both servers |
| Claude Code, active | 320 MB | 150 MB | Same |
| Codex, reserved | 505 MB | 320 MB | "Before" is the average of four logged agents; "after" subtracts the browser server |

## Free memory at idle
Average available memory 11 to 13 minutes after a restart, adding back any running agent: 16.0 GB before and 17.4 GB after. This is one restart each way, so treat it as indicative.

## Not measured yet
Several agents running a real workload after these changes.

## Try it yourself
Run `memwatch agents --json` and compare `mcp_mb` with `mb`. If most of an agent is MCP servers, turn off the ones that project doesn't use.
