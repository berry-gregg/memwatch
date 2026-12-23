# Installs, upgrades and uninstalls dist\MemWatch-Setup.exe for real. For clean CI machines: it changes the current user's setup.
$ErrorActionPreference = 'Stop'
if (-not $env:CI) { throw 'This changes your user PATH, startup apps and scheduled tasks. It only runs in CI.' }
$setup = Join-Path (Split-Path -Parent $PSScriptRoot) 'dist\MemWatch-Setup.exe'
$app   = "$env:LOCALAPPDATA\Programs\MemWatch"
$run   = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$unins = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*'
$claudeSkill = "$env:USERPROFILE\.claude\skills\memwatch\SKILL.md"; $codexSkill = "$env:USERPROFILE\.agents\skills\memwatch\SKILL.md"
$failed = 0
function Check($name, $ok) { if ($ok) { "PASS $name" } else { "FAIL $name"; $script:failed++ } }
function UserPath { [Environment]::GetEnvironmentVariable('Path', 'User') }
function Entry { Get-ItemProperty $unins -ErrorAction SilentlyContinue | Where-Object DisplayName -like 'MemWatch*' }
function TaskExists($n) { [bool](Get-ScheduledTask -TaskName $n -ErrorAction SilentlyContinue) }
function WaitFor([scriptblock]$test, $seconds = 40) { for ($i = 0; $i -lt $seconds; $i++) { if (& $test) { return $true }; Start-Sleep 1 }; return $false }
# Not Start-Process -Wait: that also waits for the tray app that setup opens.
function RunExe($file, $arguments) {
    $p = [Diagnostics.Process]::Start($file, $arguments)
    if (-not $p.WaitForExit(120000)) { $p.Kill(); return 'timed out' }
    $p.ExitCode
}
function Install { RunExe $setup '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /TASKS="startup,cli,skill,digest,watchdog"' }

New-Item -ItemType Directory -Force "$env:USERPROFILE\.claude", "$env:USERPROFILE\.codex" | Out-Null
Check 'install exits 0' ((Install) -eq 0)
Check 'tray app is running' (WaitFor { Get-Process MemWatchTray -ErrorAction SilentlyContinue | Where-Object Path -eq "$app\MemWatchTray.exe" })
Check 'live status is written' (WaitFor { Test-Path "$app\status.json" })
Check 'CLI folder is on the user PATH' ((UserPath) -like "*$app\cli*")
& "$app\cli\memwatch.cmd" budget --json; Check 'CLI reads the live tray budget' ($LASTEXITCODE -in 0, 1, 2)
& "$app\cli\memwatch.cmd" run 100M --label ci --wait 1m '--' node -e 'process.exit(7)'; Check 'memwatch run returns the exit code' ($LASTEXITCODE -eq 7)
Check 'starts at sign-in' ((Get-ItemProperty $run).'MemWatch Tray' -eq "`"$app\MemWatchTray.exe`"")
Check 'Claude Code and Codex skills' ((Test-Path $claudeSkill) -and (Test-Path $codexSkill))
Check 'scheduled tasks' ((TaskExists 'MemWatch') -and (TaskExists 'MemWatch Digest'))
Check 'Start menu shortcut' (Test-Path "$env:APPDATA\Microsoft\Windows\Start Menu\Programs\MemWatch.lnk")
Check 'listed in installed apps' ([bool](Entry))

Check 'upgrade over a running copy exits 0' ((Install) -eq 0)
Check 'running again after upgrade' (WaitFor { Get-Process MemWatchTray -ErrorAction SilentlyContinue })
Check 'PATH entry not duplicated' (@((UserPath) -split ';' | Where-Object { $_ -like "$app\cli*" }).Count -eq 1)

Check 'uninstall exits 0' ((RunExe "$app\unins000.exe" '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART') -eq 0)
Check 'uninstall removes the folder' (WaitFor { -not (Test-Path $app) })
Check 'uninstall stops the app' (-not (Get-Process MemWatchTray -ErrorAction SilentlyContinue))
Check 'uninstall cleans the PATH' ((UserPath) -notlike "*$app*")
Check 'uninstall cleans startup' (-not (Get-ItemProperty $run -ErrorAction SilentlyContinue).'MemWatch Tray')
Check 'uninstall removes the skills' (-not (Test-Path $claudeSkill) -and -not (Test-Path $codexSkill))
Check 'uninstall removes scheduled tasks' (-not (TaskExists 'MemWatch') -and -not (TaskExists 'MemWatch Digest'))
Check 'removed from installed apps' (-not (Entry))
if ($failed) { throw "$failed check(s) failed" }
'All install checks passed'
exit 0   # the exit-code check above leaves a non-zero LASTEXITCODE behind
