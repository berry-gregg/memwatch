# MemWatch - stateless memory watchdog, run by Task Scheduler every 2 min and on Windows
# low-memory events (Resource-Exhaustion-Detector 2004). Observes and alerts only: it never kills anything.
param(
    [int]$RunawayMB   = 4096,   # single node/claude/codex/python process above this = runaway
    [int]$CooldownMin = 15
)
$ErrorActionPreference = 'SilentlyContinue'
$dir   = Split-Path -Parent $MyInvocation.MyCommand.Path
$state = "$dir\state.json"
$csv   = "$dir\memwatch.csv"

# ---- self-heal: relaunch the tray app if it died (not if the user quit it from its menu) ----
$trayExe = "$dir\MemWatchTray.exe"
if ((Test-Path $trayExe) -and -not (Test-Path "$dir\tray.quit") -and -not (Get-Process MemWatchTray -ErrorAction SilentlyContinue)) {
    Start-Process $trayExe
}

# ---- sample (perf counters + process table; all built in) ----
$os       = Get-CimInstance Win32_OperatingSystem
$availMB  = [int]($os.FreePhysicalMemory / 1KB)          # FreePhysicalMemory = free + standby, i.e. "Available"
$commitMB = [int](($os.TotalVirtualMemorySize - $os.FreeVirtualMemory) / 1KB)
$limitMB  = [int]($os.TotalVirtualMemorySize / 1KB)
$commitP  = [math]::Round(100 * $commitMB / $limitMB, 1)

$procs  = Get-Process
$groups = $procs | Group-Object ProcessName | ForEach-Object {
    [pscustomobject]@{ Name = $_.Name; Count = $_.Count; MB = [int](($_.Group | Measure-Object PrivateMemorySize64 -Sum).Sum / 1MB) }
} | Sort-Object MB -Descending
$top   = $groups | Select-Object -First 5
$wslMB = [int](($procs | Where-Object Name -like 'vmmem*' | Measure-Object WorkingSet64 -Sum).Sum / 1MB)
$agentMB = [int](($procs | Where-Object { $_.Name -in 'node','claude','codex','bun','python' } | Measure-Object PrivateMemorySize64 -Sum).Sum / 1MB)

# ---- log every run (CSV, rotated at 5 MB) ----
if ((Test-Path $csv) -and (Get-Item $csv).Length -gt 5MB) { Move-Item $csv "$csv.old" -Force }
if (-not (Test-Path $csv)) { 'time,availMB,commitMB,commitPct,wslMB,agentsMB,top' | Out-File $csv -Encoding utf8 }
$topStr = ($top | ForEach-Object { "$($_.Name)x$($_.Count)=$($_.MB)" }) -join ';'
"{0:s},{1},{2},{3},{4},{5},{6}" -f (Get-Date), $availMB, $commitMB, $commitP, $wslMB, $agentMB, $topStr | Out-File $csv -Append -Encoding utf8

# ---- evaluate ----
$s = if (Test-Path $state) { Get-Content $state -Raw | ConvertFrom-Json } else { [pscustomobject]@{ lowStreak = 0; lastAlert = '2000-01-01T00:00:00' } }
$free = $os.FreePhysicalMemory
$total = $os.TotalVisibleMemorySize
$level = 'healthy'
if ($total -gt 0 -and $free * 100 -lt $total * 20) {
    $level = 'tight'
    $trayStatus = Get-Content -LiteralPath "$dir\status.json" -Raw -Encoding UTF8 | ConvertFrom-Json
    $nowMs = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
    $statusAgeMs = $nowMs - $trayStatus.updated_unix_ms
    $sustainedPaging = $statusAgeMs -ge 0 -and $statusAgeMs -le 15000 -and $trayStatus.pressure.sustained_heavy -eq $true
    if ($free * 100 -lt $total * 8 -or $sustainedPaging) { $level = 'critical' }
}
$s.lowStreak = if ($level -eq 'healthy') { 0 } else { $s.lowStreak + 1 }

$runaway = $procs | Where-Object { $_.Name -in 'node','claude','codex','bun','python' -and $_.PrivateMemorySize64 -gt $RunawayMB * 1MB } |
    ForEach-Object { "$($_.Name) PID $($_.Id) = $([int]($_.PrivateMemorySize64/1MB)) MB" }

$alert = $null
if ($runaway)                                   { $alert = "Runaway agent process: " + ($runaway -join ', ') }
elseif ($level -eq 'critical')                  { $alert = "Critical memory pressure: $availMB MB available." }
elseif ($level -eq 'tight' -and $s.lowStreak -ge 2) { $alert = "Low memory for $($s.lowStreak * 2)+ min: $availMB MB free." }

$cooled = ((Get-Date) - [datetime]$s.lastAlert).TotalMinutes -ge $CooldownMin
if ($alert -and $cooled) {
    $detail = "Top: " + (($top | Select-Object -First 3 | ForEach-Object { "$($_.Name) $([math]::Round($_.MB/1024,1))G" }) -join ', ')
    if ($wslMB -gt 1024) { $detail += " | WSL/Docker $([math]::Round($wslMB/1024,1))G" }

    # Windows toast - skipped when the tray app is alive (it alerts itself and its toast opens the flyout)
    $hb = "$dir\tray.heartbeat"
    $trayAlive = (Test-Path $hb) -and (((Get-Date) - (Get-Item $hb).LastWriteTime).TotalSeconds -lt 90)
    if (-not $trayAlive) { try {
        [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime] | Out-Null
        [Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime] | Out-Null
        $x = New-Object Windows.Data.Xml.Dom.XmlDocument
        $esc = { param($t) [Security.SecurityElement]::Escape($t) }
        $x.LoadXml("<toast><visual><binding template='ToastGeneric'><text>MemWatch</text><text>$(& $esc $alert)</text><text>$(& $esc $detail)</text></binding></visual></toast>")
        $appId = '{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe'
        [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($appId).Show([Windows.UI.Notifications.ToastNotification]::new($x))
    } catch {} }

    # Application event log (skipped unless the MemWatch source is registered, see docs/SETUP.md)
    if ([System.Diagnostics.EventLog]::SourceExists('MemWatch')) {
        Write-EventLog -LogName Application -Source MemWatch -EventId 1001 -EntryType Warning -Message "$alert`n$detail`n$topStr"
    }
    $s.lastAlert = (Get-Date).ToString('s')
}
$s | ConvertTo-Json | Out-File $state -Encoding utf8
