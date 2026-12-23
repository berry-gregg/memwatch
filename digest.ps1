<#
.SYNOPSIS
  MemWatch daily digest: reads history\YYYY-MM-DD.csv (written by MemWatchTray) and writes digests\YYYY-MM-DD.md.

.DESCRIPTION
  -Date      day to digest (yyyy-MM-dd). Default: yesterday if run before 06:00, else today.
  -Auto      scheduled-task mode: writes yesterday's digest if it is missing, and (re)writes today's when run at/after 21:00.
  -Dir       MemWatch data dir. Default: $env:MEMWATCH_DIR, else this script's folder.
  -Llm       opt in to an LLM-written summary. OFF by default: it sends data to a third party.
  With -Llm: GEMINI_API_KEY (gemini-2.5-flash) preferred, else OPENAI_API_KEY (gpt-4.1-mini).
  It sends aggregate stats INCLUDING agent labels (such as "repo/branch") and app names; no command lines or full paths. Any failure -> skipped.
#>
[CmdletBinding()]
param(
    [string]$Date,
    [switch]$Auto,
    [string]$Dir,
    [switch]$Llm
)
$ErrorActionPreference = 'Stop'
$inv = [Globalization.CultureInfo]::InvariantCulture

if (-not $Dir) { $Dir = if ($env:MEMWATCH_DIR) { $env:MEMWATCH_DIR } else { $PSScriptRoot } }
$histDir   = Join-Path $Dir 'history'
$digestDir = Join-Path $Dir 'digests'
$DOT = [string][char]0x00B7

function Log([string]$msg) {
    try {
        New-Item -ItemType Directory -Force -Path $digestDir | Out-Null
        Add-Content -Path (Join-Path $digestDir 'digest.log') -Value ("{0} {1}" -f (Get-Date -Format s), $msg) -Encoding UTF8
    } catch {}
}
function D([object]$v) { $d = 0.0; if ([double]::TryParse([string]$v, [Globalization.NumberStyles]::Float, $inv, [ref]$d)) { $d } else { 0.0 } }
function GB([double]$mb) { if ([math]::Abs($mb) -ge 1024) { ($mb / 1024).ToString('0.0', $inv) + ' GB' } else { ([math]::Round($mb)).ToString($inv) + ' MB' } }
function Dur([double]$min) {
    $m = [int][math]::Round($min)
    if ($m -lt 60) { return "$m min" }
    return ('{0} h {1:00} min' -f [math]::Floor($m / 60), ($m % 60))
}
function Pct([double]$a, [double]$b) { if ($b -le 0) { '0%' } else { ([math]::Round(100 * $a / $b, 1)).ToString($inv) + '%' } }
function MdEsc([string]$s) { ($s -replace '\|', '/') }

function Parse-Pairs([string]$s, [string]$sep) {
    # "name=mb;name=mb" (sep '=') or "label|kind|mb;..." (sep '|')
    $list = New-Object System.Collections.Generic.List[object]
    if (-not $s) { return ,$list }
    foreach ($item in $s.Split(';')) {
        if (-not $item.Trim()) { continue }
        if ($sep -eq '=') {
            $i = $item.LastIndexOf('=')
            if ($i -lt 1) { continue }
            $list.Add([pscustomobject]@{ name = $item.Substring(0, $i).Trim(); mb = (D $item.Substring($i + 1)) })
        } else {
            $p = $item.Split('|')
            if ($p.Count -lt 3) { continue }
            $list.Add([pscustomobject]@{ label = ($p[0..($p.Count - 3)] -join '|').Trim(); kind = $p[$p.Count - 2].Trim(); mb = (D $p[$p.Count - 1]) })
        }
    }
    return ,$list
}

function Build-Digest([datetime]$day) {
    $dayStr = $day.ToString('yyyy-MM-dd')
    $csv = Join-Path $histDir "$dayStr.csv"
    if (-not (Test-Path $csv)) { Write-Verbose "no history for $dayStr"; return $null }
    $raw = @(Import-Csv -Path $csv -Encoding UTF8)
    $rows = New-Object System.Collections.Generic.List[object]
    foreach ($r in $raw) {
        $t = [datetime]::MinValue
        if (-not [datetime]::TryParse($r.time, $inv, [Globalization.DateTimeStyles]::AssumeLocal, [ref]$t)) { continue }
        $rows.Add([pscustomobject]@{
            t = $t; used = (D $r.used_pct); avail = (D $r.available_mb); commit = (D $r.commit_pct)
            faults = (D $r.hard_faults); paging = [string]$r.paging; level = [string]$r.level
            agents = [int](D $r.agents); agent_mb = (D $r.agent_mb); wsl = (D $r.wsl_mb); reserved = (D $r.reserved_mb)
            top = (Parse-Pairs $r.top '='); ad = (Parse-Pairs $r.agent_detail '|'); w = 1.0
        })
    }
    if ($rows.Count -eq 0) { Write-Verbose "history for $dayStr has no rows"; return $null }
    $rows = @($rows | Sort-Object t)
    # Weight each row by the time until the next one (gaps > 3 min = sleep/tray down -> count 1 min).
    for ($i = 0; $i -lt $rows.Count; $i++) {
        if ($i -lt $rows.Count - 1) {
            $gap = ($rows[$i + 1].t - $rows[$i].t).TotalMinutes
            $rows[$i].w = if ($gap -gt 0 -and $gap -le 3) { $gap } else { 1.0 }
        }
    }
    $total = ($rows | Measure-Object w -Sum).Sum
    $tightMin = ($rows | Where-Object level -eq 'tight' | Measure-Object w -Sum).Sum
    $critMin  = ($rows | Where-Object level -eq 'critical' | Measure-Object w -Sum).Sum
    $heavyRows = @($rows | Where-Object paging -eq 'heavy')
    $heavyMin = ($heavyRows | Measure-Object w -Sum).Sum
    $lightMin = ($rows | Where-Object paging -eq 'light' | Measure-Object w -Sum).Sum
    if (-not $tightMin) { $tightMin = 0 }; if (-not $critMin) { $critMin = 0 }; if (-not $heavyMin) { $heavyMin = 0 }; if (-not $lightMin) { $lightMin = 0 }
    $peak = $rows | Sort-Object @{ e = 'used'; Descending = $true }, @{ e = 'avail'; Descending = $false } | Select-Object -First 1
    $maxAgentsRow = $rows | Sort-Object @{ e = 'agents'; Descending = $true }, @{ e = 'agent_mb'; Descending = $true } | Select-Object -First 1
    $agentRows = @($rows | Where-Object agents -gt 0)
    $perAgent = 0
    if ($agentRows.Count) { $perAgent = ($agentRows | Measure-Object agent_mb -Sum).Sum / [math]::Max(1, ($agentRows | Measure-Object agents -Sum).Sum) }

    # pressure by agent count
    $byCount = @($rows | Group-Object agents | ForEach-Object {
        $g = @($_.Group); $m = ($g | Measure-Object w -Sum).Sum
        $p = ($g | Where-Object { $_.level -ne 'healthy' } | Measure-Object w -Sum).Sum; if (-not $p) { $p = 0 }
        [pscustomobject]@{ n = [int]$_.Name; minutes = $m; pressured = $p; share = $(if ($m) { $p / $m } else { 0 })
            avg_avail = ($g | Measure-Object avail -Average).Average; min_avail = ($g | Measure-Object avail -Minimum).Minimum }
    } | Sort-Object n)
    $becameTight = $byCount | Where-Object { $_.minutes -ge 5 -and $_.share -ge 0.25 } | Select-Object -First 1
    $firstPressure = $null
    for ($i = 1; $i -lt $rows.Count; $i++) { if ($rows[$i].level -ne 'healthy' -and $rows[$i - 1].level -eq 'healthy') { $firstPressure = $rows[$i]; break } }
    if (-not $firstPressure -and $rows[0].level -ne 'healthy') { $firstPressure = $rows[0] }

    # largest consumers (time-weighted average over the whole day; 0 while outside the top 5)
    $groups = @{}
    foreach ($r in $rows) { foreach ($g in $r.top) {
        if (-not $groups.ContainsKey($g.name)) { $groups[$g.name] = @{ sum = 0.0; max = 0.0; min = 0.0 } }
        $e = $groups[$g.name]; $e.sum += $g.mb * $r.w; $e.min += $r.w; if ($g.mb -gt $e.max) { $e.max = $g.mb } } }
    $consumers = @($groups.GetEnumerator() | ForEach-Object { [pscustomobject]@{ name = $_.Key; avg = $_.Value.sum / $total; max = $_.Value.max; share = $_.Value.min / $total } } |
        Sort-Object avg -Descending | Select-Object -First 8)
    $labels = @{}
    foreach ($r in $rows) { foreach ($a in $r.ad) {
        $k = "$($a.label)`t$($a.kind)"
        if (-not $labels.ContainsKey($k)) { $labels[$k] = @{ sum = 0.0; max = 0.0; min = 0.0 } }
        $e = $labels[$k]; $e.sum += $a.mb * $r.w; $e.min += $r.w; if ($a.mb -gt $e.max) { $e.max = $a.mb } } }
    $agentLabels = @($labels.GetEnumerator() | ForEach-Object { $p = $_.Key.Split("`t")
        [pscustomobject]@{ label = $p[0]; kind = $p[1]; avg = $_.Value.sum / $_.Value.min; max = $_.Value.max; minutes = $_.Value.min } } |
        Sort-Object @{ e = { $_.avg * $_.minutes }; Descending = $true } | Select-Object -First 8)

    # docker / wsl
    $wslAvg = ($rows | ForEach-Object { $_.wsl * $_.w } | Measure-Object -Sum).Sum / $total
    $dockerGroup = $consumers | Where-Object { $_.name -match '(?i)docker|wsl|vmmem' } | Select-Object -First 1
    $dockerAvg = [math]::Max($wslAvg, $(if ($dockerGroup) { $dockerGroup.avg } else { 0 }))

    # MCP footprint: not in history; use the latest status.json snapshot if one exists
    $mcpAvg = $null; $mcpShare = $null; $floor = $null
    $statusPath = Join-Path $Dir 'status.json'
    if (Test-Path $statusPath) {
        try {
            $st = Get-Content $statusPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($st.memory.total_mb -gt 0) { $floor = [math]::Ceiling($st.memory.total_mb * 0.08) }
            $ag = @($st.agents | Where-Object { $_.kind -in @('claude', 'codex', 'gemini', 'cursor') -and $_.mb -ge 150 })
            if ($ag.Count) {
                $mcpAvg = ($ag | Measure-Object mcp_mb -Average).Average
                $mcpShare = ($ag | Measure-Object mcp_mb -Sum).Sum / [math]::Max(1, ($ag | Measure-Object mb -Sum).Sum)
            }
        } catch {}
    }

    # ---- suggestions (rule-based, priority order; first 3 kept)
    $sugg = New-Object System.Collections.Generic.List[string]
    $pressMin = $tightMin + $critMin
    if ($pressMin -ge 5 -and $becameTight) {
        $sugg.Add("At $($becameTight.n) agents the machine was tight/critical $(Pct $becameTight.pressured $becameTight.minutes) of the time (avg $(GB $becameTight.avg_avail) available). Check live room before each spawn with ``memwatch budget``.")
    } elseif ($pressMin -ge 5) {
        $sugg.Add("$(Dur $pressMin) tight/critical without a clear agent-count threshold: pressure came from other apps (see largest consumers), not from agent count.")
    } elseif ($maxAgentsRow.agents -gt 0 -and $perAgent -gt 0 -and $null -ne $floor) {
        $minAvailAtMax = ($rows | Where-Object agents -eq $maxAgentsRow.agents | Measure-Object avail -Minimum).Minimum
        $more = [math]::Max(0, [math]::Floor(($minAvailAtMax - $floor) / $perAgent))
        $sugg.Add("No pressure with up to $($maxAgentsRow.agents) concurrent agents (min $(GB $minAvailAtMax) available); there was room for ~$more more at $(GB $perAgent) each.")
    }
    if ($heavyMin -ge 5) {
        $hp = $heavyRows | Sort-Object avail | Select-Object -First 1
        $sugg.Add("$(Dur $heavyMin) of heavy paging (worst at $($hp.t.ToString('HH:mm')), $(GB $hp.avail) available): serialize builds/tests with ``memwatch run <size> --label ... -- <cmd>``.")
    }
    if ($dockerAvg -ge 1024) {
        $sugg.Add("Docker/WSL averaged $(GB $dockerAvg): run ``wsl --shutdown`` or stop idle containers when not needed, or cap it with ``memory=`` in ``%UserProfile%\.wslconfig``.")
    }
    if ($null -ne $mcpAvg -and $mcpAvg -ge 150) {
        $sugg.Add("Each agent carries ~$(GB $mcpAvg) of MCP servers ($(Pct $mcpShare 1) of its footprint, latest snapshot): disable MCP servers a project doesn't use to fit more agents.")
    }
    $bigApp = $consumers | Where-Object { $_.name -notmatch '(?i)docker|wsl|vmmem|agent|claude|codex' } | Select-Object -First 1
    if ($bigApp -and $bigApp.avg -ge 1536) {
        $hint = if ($bigApp.name -match '(?i)chrome|edge|firefox|browser') { 'close or discard idle tabs (memory saver)' } else { 'quit it when not in use' }
        $sugg.Add("$($bigApp.name) averaged $(GB $bigApp.avg) (max $(GB $bigApp.max)): $hint.")
    }
    if ($perAgent -ge 900) { $sugg.Add("Agents averaged $(GB $perAgent) each: restart long-lived agent sessions and check growing ones with ``memwatch agents``.") }
    if ($sugg.Count -lt 3 -and $pressMin -lt 5) { $sugg.Add("No sustained pressure today ($(Dur $pressMin) tight/critical): current limits are fine.") }
    if ($sugg.Count -lt 3) { $sugg.Add("Lowest point: $(GB ($rows | Measure-Object avail -Minimum).Minimum) available; keep 8% of physical RAM free for the OS.") }
    if ($sugg.Count -lt 3) { $sugg.Add("Wrap heavy commands with ``memwatch run`` so reservations show up in the budget before memory is actually used.") }
    $sugg = @($sugg | Select-Object -First 3)

    # ---- markdown
    $sb = New-Object System.Text.StringBuilder
    $L = { param($s) [void]$sb.AppendLine($s) }
    & $L "# MemWatch digest $dayStr"
    & $L ""
    & $L ("_Generated {0} from {1} samples ({2} of data, {3}-{4})._" -f (Get-Date -Format 'yyyy-MM-dd HH:mm'), $rows.Count, (Dur $total), $rows[0].t.ToString('HH:mm'), $rows[-1].t.ToString('HH:mm'))
    & $L ""
    & $L "## Pressure"
    & $L "- Tight: $(Dur $tightMin) ($(Pct $tightMin $total)) $DOT Critical: $(Dur $critMin) ($(Pct $critMin $total))"
    & $L "- Heavy paging: $(Dur $heavyMin) $DOT light paging: $(Dur $lightMin)"
    & $L ("- Peak: {0} - {1}% used, {2} available, level {3}, {4} agents" -f $peak.t.ToString('HH:mm'), $peak.used, (GB $peak.avail), $peak.level, $peak.agents)
    & $L ("  - Top contributors: " + $(if ($peak.top.Count) { ($peak.top | ForEach-Object { "$($_.name) $(GB $_.mb)" }) -join ', ' } else { 'n/a' }))
    & $L ("  - Agents at that minute: " + $(if ($peak.ad.Count) { ($peak.ad | Sort-Object mb -Descending | ForEach-Object { "$($_.label) ($($_.kind)) $(GB $_.mb)" }) -join ', ' } else { 'none' }))
    & $L ""
    & $L "## Agents"
    & $L ("- Max concurrent: {0} at {1} ({2} total, ~{3}/agent)" -f $maxAgentsRow.agents, $maxAgentsRow.t.ToString('HH:mm'), (GB $maxAgentsRow.agent_mb), (GB ($maxAgentsRow.agent_mb / [math]::Max(1, $maxAgentsRow.agents))))
    & $L "- Average memory per agent: $(GB $perAgent)"
    if ($becameTight) { & $L "- Became tight at: **$($becameTight.n) agents** (tight/critical $(Pct $becameTight.pressured $becameTight.minutes) of the time at that count)" }
    else { & $L "- Became tight at: never sustained (no agent count with >=25% tight/critical time)" }
    if ($firstPressure) { & $L ("- First pressure of the day: {0} with {1} agents, {2} available" -f $firstPressure.t.ToString('HH:mm'), $firstPressure.agents, (GB $firstPressure.avail)) }
    & $L ""
    & $L "| Agents | Time | Tight/critical | Avg available | Min available |"
    & $L "|---:|---:|---:|---:|---:|"
    foreach ($b in $byCount) { & $L ("| {0} | {1} | {2} | {3} | {4} |" -f $b.n, (Dur $b.minutes), (Pct $b.pressured $b.minutes), (GB $b.avg_avail), (GB $b.min_avail)) }
    & $L ""
    & $L "## Largest consumers"
    & $L "Time-weighted average over the day (counts 0 while outside the top 5)."
    & $L ""
    & $L "| App | Avg | Max | In top 5 |"
    & $L "|---|---:|---:|---:|"
    foreach ($c in $consumers) { & $L ("| {0} | {1} | {2} | {3} |" -f (MdEsc $c.name), (GB $c.avg), (GB $c.max), (Pct $c.share 1)) }
    if ($agentLabels.Count) {
        & $L ""
        & $L "| Agent | Kind | Avg while running | Max | Running |"
        & $L "|---|---|---:|---:|---:|"
        foreach ($a in $agentLabels) { & $L ("| {0} | {1} | {2} | {3} | {4} |" -f (MdEsc $a.label), $a.kind, (GB $a.avg), (GB $a.max), (Dur $a.minutes)) }
    }
    if ($dockerAvg -gt 0) { & $L ""; & $L "Docker/WSL average: $(GB $dockerAvg)." }
    & $L ""
    & $L "## Suggestions"
    for ($i = 0; $i -lt $sugg.Count; $i++) { & $L "$($i + 1). $($sugg[$i])" }

    $stats = [ordered]@{
        date = $dayStr; hours_of_data = [math]::Round($total / 60, 1)
        tight_min = [math]::Round($tightMin); critical_min = [math]::Round($critMin); heavy_paging_min = [math]::Round($heavyMin)
        peak = [ordered]@{ time = $peak.t.ToString('HH:mm'); used_pct = $peak.used; available_mb = $peak.avail; agents = $peak.agents
            top = @($peak.top | ForEach-Object { "$($_.name)=$([math]::Round($_.mb))" }); agent_labels = @($peak.ad | ForEach-Object { "$($_.label)=$([math]::Round($_.mb))" }) }
        max_concurrent_agents = $maxAgentsRow.agents; avg_mb_per_agent = [math]::Round($perAgent)
        became_tight_at_agents = $(if ($becameTight) { $becameTight.n } else { $null })
        pressure_by_agent_count = @($byCount | ForEach-Object { [ordered]@{ agents = $_.n; minutes = [math]::Round($_.minutes); pressured_pct = [math]::Round(100 * $_.share) } })
        top_consumers_avg_mb = @($consumers | ForEach-Object { "$($_.name)=$([math]::Round($_.avg))" })
        docker_wsl_avg_mb = [math]::Round($dockerAvg); mcp_mb_per_agent = $(if ($null -ne $mcpAvg) { [math]::Round($mcpAvg) } else { $null })
        suggestions = $sugg
    }
    return [pscustomobject]@{ day = $dayStr; md = $sb.ToString(); stats = $stats }
}

function Get-LlmSummary($stats) {
    if (-not $Llm) { return $null }
    $gem = $env:GEMINI_API_KEY; $oai = $env:OPENAI_API_KEY
    if (-not $gem -and -not $oai) { return $null }
    $json = $stats | ConvertTo-Json -Depth 8 -Compress
    $prompt = "You summarize a Windows PC's daily memory report for its owner, who runs many AI coding agents in parallel. " +
        "Write 3-5 plain, concrete sentences: what caused pressure, at what agent count, and the single most useful change. No headings, no fluff. Stats JSON: $json"
    try {
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        if ($gem) {
            $body = @{ contents = @(@{ parts = @(@{ text = $prompt }) }) } | ConvertTo-Json -Depth 6
            $r = Invoke-RestMethod -Method Post -Uri 'https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent' `
                -Headers @{ 'x-goog-api-key' = $gem } -ContentType 'application/json; charset=utf-8' -Body ([Text.Encoding]::UTF8.GetBytes($body)) -TimeoutSec 45
            $text = ($r.candidates[0].content.parts | ForEach-Object { $_.text }) -join ''
        } else {
            $body = @{ model = 'gpt-4.1-mini'; messages = @(@{ role = 'user'; content = $prompt }); max_tokens = 400 } | ConvertTo-Json -Depth 6
            $r = Invoke-RestMethod -Method Post -Uri 'https://api.openai.com/v1/chat/completions' `
                -Headers @{ Authorization = "Bearer $oai" } -ContentType 'application/json; charset=utf-8' -Body ([Text.Encoding]::UTF8.GetBytes($body)) -TimeoutSec 45
            $text = $r.choices[0].message.content
        }
        if ($text -and $text.Trim()) { return $text.Trim() }
    } catch { Write-Verbose "LLM summary skipped: $($_.Exception.Message)" }
    return $null
}

function Write-Digest([datetime]$day) {
    $d = Build-Digest $day
    if (-not $d) { return $null }
    $md = $d.md
    $sum = Get-LlmSummary $d.stats
    if ($sum) { $md += "`r`n## Summary`r`n$sum`r`n" }
    New-Item -ItemType Directory -Force -Path $digestDir | Out-Null
    $outFile = Join-Path $digestDir "$($d.day).md"
    [IO.File]::WriteAllText($outFile, $md, (New-Object Text.UTF8Encoding $false))
    return $outFile
}

try {
    $now = Get-Date
    if ($Auto) {
        $y = $now.Date.AddDays(-1)
        if (-not (Test-Path (Join-Path $digestDir ($y.ToString('yyyy-MM-dd') + '.md')))) { $f = Write-Digest $y; if ($f) { Write-Output $f } }
        if ($now.Hour -ge 21) { $f = Write-Digest $now.Date; if ($f) { Write-Output $f } }
        exit 0
    }
    $day = if ($Date) { [datetime]::ParseExact($Date, 'yyyy-MM-dd', $inv) } elseif ($now.Hour -lt 6) { $now.Date.AddDays(-1) } else { $now.Date }
    $f = Write-Digest $day
    if (-not $f) { Write-Error "No history for $($day.ToString('yyyy-MM-dd')) in $histDir"; exit 1 }
    Write-Output $f
    exit 0
} catch {
    Log "error: $($_.Exception.Message) at $($_.InvocationInfo.ScriptLineNumber)"
    if (-not $Auto) { throw }
    exit 1
}
