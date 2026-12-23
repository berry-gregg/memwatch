<div align="center">

# MemWatch

**Run more coding agents on Windows without running out of memory.**

A tray app that shows what every agent is using, and a CLI that lets agents check for room before they start.

[![License: MIT](https://img.shields.io/badge/license-MIT-60CDFF?style=flat-square)](LICENSE)
![Windows 10 | 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?style=flat-square)
![Node 18+](https://img.shields.io/badge/Node-18%2B-6CCB5F?style=flat-square)
![No dependencies](https://img.shields.io/badge/dependencies-none-9D9D9D?style=flat-square)

### [⬇ Download for Windows](https://github.com/berry-gregg/memwatch/releases/latest/download/MemWatch-Setup.exe)

[Alerts](#alerts) | [Agent tools](#built-for-agents) | [Results](#results) | [Install](#install) | [Docs](#docs)

</div>

## See it in action

**In your taskbar:** the icon shows how much memory is in use, and changes color as it fills up.

<div align="center">
<img src="docs/images/tray.png" width="720" alt="The MemWatch taskbar icon in three states: white 64, amber 85 and red 94">

<sub>White: healthy  |  Amber: tight, above 80%  |  Red: critical, above 92% or paging heavily</sub>
</div>

**When you click it:** see your agents, apps and containers, with one suggested fix when something needs attention.

<div align="center">

| Agents | Apps | Docker |
|:---:|:---:|:---:|
| <img src="docs/images/agents.png" width="260" alt="Agents tab warning that one agent is growing by 85 MB per minute"> | <img src="docs/images/apps.png" width="260" alt="Apps tab listing the largest apps"> | <img src="docs/images/docker.png" width="260" alt="Docker tab listing containers and the WSL total"> |

<sub>Shown with sample data</sub>
</div>

## Alerts

MemWatch notifies you when something goes wrong, so you can stop it before the machine slows down.

<div align="center">
<img src="docs/images/alerts.png" width="720" alt="Two notifications: a possible memory leak growing by 85 MB per minute, and a runaway process using 4.6 GB">
</div>

| Alert | When you get it |
|---|---|
| 📈 **Possible memory leak** | Steady growth of at least 40 MB a minute, adding 400 MB or more over 5 to 10 minutes |
| 🔥 **Runaway process** | An agent, or a tool it started, passes 4 GB |
| 🚨 **Memory critical** | More than 92% in use, or paging heavily above 80% |

Click the alert to see the cause and end it. MemWatch never ends anything by itself.

## Built for agents

MemWatch comes with a command-line tool and a ready-made **skill**, so agents check for room before they start work.

| Agents can | With |
|---|---|
| Check how many more agents fit | `memwatch budget --json` |
| Queue a heavy build until there is room | `memwatch run 3G --label "api: build" -- npm run build` |
| Reserve memory for a dev server or worker | `memwatch reserve 2G --label "dev server"` |
| Find what is using memory, and what is leaking | `memwatch agents` |

The installer adds the [skill](skills/memwatch/SKILL.md) to **Claude Code** and **Codex**. For other agents, add this to your `AGENTS.md`:

```markdown
Before starting sub-agents or builds, run `memwatch budget --json` and stay within `room_for_agents`.
Wrap heavy commands: `memwatch run <size> --label "<what>" -- <command>`.
```

MemWatch recognizes Claude Code, Codex, Cursor and Gemini command-line agents.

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

1. [Download **MemWatch-Setup.exe**](https://github.com/berry-gregg/memwatch/releases/latest/download/MemWatch-Setup.exe) and run it.
2. Press <kbd>Win</kbd>+<kbd>Alt</kbd>+<kbd>M</kbd> to open MemWatch.

No administrator rights needed. The command-line tool and skill need [Node.js](https://nodejs.org) 18 or later. Uninstall from Windows Settings like any other app.

> [!NOTE]
> The installer isn't code-signed yet, so Windows may show "Windows protected your PC". To check your download first, compare it with `SHA256SUMS.txt` on the [release page](https://github.com/berry-gregg/memwatch/releases/latest).

Everything stays on your machine by default: no telemetry and no account.

<details>
<summary>Build from source</summary>

<br>

```powershell
git clone https://github.com/berry-gregg/memwatch
cd memwatch
powershell -ExecutionPolicy Bypass -File .\build.ps1
powershell -ExecutionPolicy Bypass -File .\cli\install-cli.ps1
powershell -ExecutionPolicy Bypass -File .\install-skill.ps1
.\MemWatchTray.exe
```

It builds with the compiler included in Windows.

</details>

## Docs

- [Setup and privacy](docs/SETUP.md): start with Windows, daily digest, stored data, uninstall
- [Agent skill](skills/memwatch/SKILL.md): the full protocol for coding agents
- [Data contract](docs/CONTRACT.md): file formats for building on top of MemWatch
- [Trimming guide](docs/TRIM.md): commands to cut memory use on Windows
- [Results](docs/RESULTS.md): how the savings were measured

## Contributing

Issues and pull requests are welcome. Run `node test\test-cli.mjs` before opening one, and remove project names from any logs you attach.

## License

[MIT](LICENSE)
