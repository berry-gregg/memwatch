<div align="center">

# MemWatch

**Run more coding agents on Windows without running out of memory.**

A tray app that shows what every agent is using, and a CLI that lets agents check for room before they start.

[![License: MIT](https://img.shields.io/badge/license-MIT-60CDFF?style=flat-square)](LICENSE)
![Windows 10 | 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?style=flat-square)
![Node 18+](https://img.shields.io/badge/Node-18%2B-6CCB5F?style=flat-square)
![No dependencies](https://img.shields.io/badge/dependencies-none-9D9D9D?style=flat-square)

[Results](#results) · [Install](#install) · [Usage](#usage) · [Set up your agents](#set-up-your-agents) · [Docs](#docs)

</div>

## See it in action

**In your taskbar:** the icon shows how much memory is in use, and changes color as it fills up.

<div align="center">
<img src="docs/images/tray.png" width="720" alt="The MemWatch taskbar icon in three states: white 64, amber 85 and red 94">

<sub>White: healthy &nbsp;·&nbsp; Amber: tight, above 80% &nbsp;·&nbsp; Red: critical, above 92% or paging heavily</sub>
</div>

**When you click it:** see your agents, apps and containers, with one suggested fix when something needs attention.

<div align="center">

| Agents | Apps | Docker |
|:---:|:---:|:---:|
| <img src="docs/images/agents.png" width="260" alt="Agents tab warning that one agent is growing by 85 MB per minute"> | <img src="docs/images/apps.png" width="260" alt="Apps tab listing the largest apps"> | <img src="docs/images/docker.png" width="260" alt="Docker tab listing containers and the WSL total"> |

<sub>Shown with sample data</sub>
</div>

## Features

| | |
|---|---|
| 🤖 **Per-agent memory** | Each agent's total, including its MCP servers, shells and builds |
| 🚦 **Room check** | How many more agents fit right now |
| ⏳ **Build queue** | Heavy commands wait until there is memory for them |
| 📈 **Leak alerts** | Spots steady growth before the machine slows down |
| 🐳 **Docker and WSL** | See container memory, and stop what you don't need |
| 🔒 **Local by default** | No telemetry and no account |

Works with **Claude Code**, **Codex**, **Cursor** and **Gemini** command-line agents.

## Results

MemWatch showed that much of each agent's memory was MCP servers it rarely used. Removing two of them, plus unused Windows background features, on one 24 GB laptop:

| | Before | After | Change |
|---|---:|---:|---:|
| **Claude Code**, per idle session | 815 MB | 410 MB | **−50%** |
| **Codex**, per session | 505 MB | 320 MB | **−36%** |
| **Free memory** after a restart, no agents | 16.0 GB | 17.4 GB | **+1.4 GB** |

<sub>Free memory was measured. Per-session figures are estimates based on measured server sizes. Your results will vary. [How we measured](docs/RESULTS.md)</sub>

### Get the same savings

Start with MCP servers, because every agent loads its own copy:

```powershell
claude mcp list                     # then: claude mcp remove <name> -s user
codex mcp list                      # then: codex mcp remove <name>
```

The [trimming guide](docs/TRIM.md) covers the rest, with undo steps: Windows AI background service, Docker limit and startup apps.

## Install

```powershell
git clone https://github.com/berry-gregg/memwatch
cd memwatch
powershell -ExecutionPolicy Bypass -File .\build.ps1
powershell -ExecutionPolicy Bypass -File .\cli\install-cli.ps1
.\MemWatchTray.exe
```

It builds with the compiler included in Windows. Press <kbd>Win</kbd>+<kbd>Alt</kbd>+<kbd>M</kbd> to open it.

## Usage

```powershell
memwatch status        # what is using memory now
memwatch budget        # how much room is left for new work
memwatch agents        # every agent, largest first

# Wait for 3 GB to be free, reserve it, then build
memwatch run 3G --label "api: build" -- npm run build
```

Add `--json` to `status`, `budget` or `agents` for scripts.

## Set up your agents

Add this to your `AGENTS.md` or `CLAUDE.md`:

```markdown
Before starting sub-agents or builds, run `memwatch budget --json` and stay within `room_for_agents`.
Wrap heavy commands: `memwatch run <size> --label "<what>" -- <command>`.
```

The [full agent guide](docs/AGENTS-memwatch.md) covers sizing, memory levels and leaks.

## Docs

- [Setup and privacy](docs/SETUP.md): start with Windows, daily digest, stored data, uninstall
- [Agent guide](docs/AGENTS-memwatch.md): the full protocol for coding agents
- [Data contract](docs/CONTRACT.md): file formats for building on top of MemWatch
- [Trimming guide](docs/TRIM.md): commands to cut memory use on Windows
- [Results](docs/RESULTS.md): how the savings were measured

## Contributing

Issues and pull requests are welcome. Run `node test\test-cli.mjs` before opening one, and remove project names from any logs you attach.

## License

[MIT](LICENSE)
