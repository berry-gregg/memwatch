# Adds the MemWatch skill for Claude Code and Codex, if they are set up for this user. Use -Remove to undo.
# A "memwatch" skill that this script did not install is never changed or removed.
param([switch]$Remove, [string]$UserHome = $env:USERPROFILE)
$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'skills\memwatch\SKILL.md'
$agents = @(
    @{ Name = 'Claude Code'; Present = "$UserHome\.claude"; Skill = "$UserHome\.claude\skills\memwatch" },
    @{ Name = 'Codex';       Present = "$UserHome\.codex";  Skill = "$UserHome\.agents\skills\memwatch" }
)
foreach ($a in $agents) {
    $marker = Join-Path $a.Skill '.installed-by-memwatch'
    $exists = Test-Path $a.Skill
    $ours   = Test-Path $marker
    if ($Remove) {
        if ($ours) { Remove-Item (Join-Path $a.Skill 'SKILL.md'), $marker -Force -ErrorAction SilentlyContinue
            if (-not (Get-ChildItem $a.Skill -Force)) { Remove-Item $a.Skill -Force }
            "Removed from $($a.Name)" }
        continue
    }
    if (-not (Test-Path $a.Present)) { "$($a.Name): not found, skipped"; continue }
    if ($exists -and -not $ours) { "$($a.Name): you already have a memwatch skill, left unchanged"; continue }
    New-Item -ItemType Directory -Force $a.Skill | Out-Null
    Copy-Item $source (Join-Path $a.Skill 'SKILL.md') -Force
    New-Item -ItemType File -Force $marker | Out-Null
    "$($a.Name): skill installed"
}
