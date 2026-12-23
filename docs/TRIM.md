# Trim memory on Windows

The changes behind our [results](RESULTS.md), biggest wins first. Each one is optional. Check what you have before you change it.

| Step | Typical saving | Admin? |
|---|---|:---:|
| [1. Unused MCP servers](#1-unused-mcp-servers) | 180 to 220 MB reserved per server, **per agent** | No |
| [2. Windows AI background service](#2-windows-ai-background-service) | About 1.2 GB, if your PC runs it | Yes |
| [3. Docker and WSL limit](#3-docker-and-wsl-limit) | Several GB at peak | No |
| [4. Startup apps](#4-startup-apps) | Up to 1 GB or more per app | No |

## See what is using memory

```powershell
Get-Process | Group-Object Name | ForEach-Object {
    [pscustomobject]@{ App = $_.Name; Count = $_.Count; MB = [int](($_.Group | Measure-Object PrivateMemorySize64 -Sum).Sum / 1MB) }
} | Sort-Object MB -Descending | Select-Object -First 15
```

## 1. Unused MCP servers

Every agent starts its own copy of each server, whether it uses it or not. List them, then remove the ones you don't need in every project.

**Claude Code**
```powershell
claude mcp list
claude mcp remove <name> -s user

claude plugin list               # plugins can start servers too
claude plugin disable <plugin>
```

**Codex**
```powershell
codex mcp list
codex mcp remove <name>
```

Note a server's command before you remove it, so you can add it back. To add one to a single project, run this in its folder:
```powershell
claude mcp add <name> -s local -- <command>
```
Changes apply to new sessions.

## 2. Windows AI background service

Some PCs, mainly Copilot+ models, keep AI models loaded in the background. Check for them:
```powershell
Get-Service WSAIFabricSvc -ErrorAction SilentlyContinue
Get-Process WorkloadsSession* -ErrorAction SilentlyContinue
```
If both print nothing, skip this step.

**You lose** AI-powered Windows search and some on-device AI features in apps such as Photos and Paint.

Turn it off, in PowerShell **as administrator**:
```powershell
Set-Service WSAIFabricSvc -StartupType Disabled
Stop-Service WSAIFabricSvc -Force
Get-Process WorkloadsSession* -ErrorAction SilentlyContinue | Stop-Process -Force
```
Undo:
```powershell
Set-Service WSAIFabricSvc -StartupType Automatic
Start-Service WSAIFabricSvc
```

<details>
<summary><b>Optional: uninstall the AI model packages</b> (frees disk space, not memory)</summary>

<br>

There is no simple undo. Windows Update may reinstall them. List them first:
```powershell
Get-AppxPackage WindowsWorkload.* | Select-Object Name, Version
```
Then, as administrator:
```powershell
Get-AppxPackage -AllUsers WindowsWorkload.* | Where-Object { -not $_.NonRemovable } | Sort-Object IsFramework |
    ForEach-Object { Remove-AppxPackage -Package $_.PackageFullName -AllUsers }
```
If some fail because another package needs them, run it a second time.

</details>

## 3. Docker and WSL limit

By default WSL can use up to half of your memory. This creates a 4 GB limit, or opens your settings file if you already have one:
```powershell
$f = "$env:USERPROFILE\.wslconfig"
if (Test-Path $f) { notepad $f } else { "[wsl2]", "memory=4GB", "", "[experimental]", "autoMemoryReclaim=gradual" | Set-Content $f }
```
To apply it, stop your containers and run `wsl --shutdown`. If large builds get killed, raise the limit.

Undo: remove the `memory=` line, then run `wsl --shutdown` again.

## 4. Startup apps

Turn off apps you don't need as soon as you sign in. They still open normally when you want them.
```powershell
start ms-settings:startupapps
```
Good candidates are chat apps, Docker Desktop, game launchers and updaters.

## Leave these alone

- **Microsoft Defender and memory integrity:** you would lose protection for little memory.
- **Search indexing:** it uses little, and turning it off slows down search.
- **"RAM cleaner" apps:** they push data out of memory that Windows then has to load again.

High memory use isn't a problem by itself. Windows uses spare memory to speed things up and gives it back when needed.
