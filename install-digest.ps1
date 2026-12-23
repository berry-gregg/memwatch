# Registers the per-user scheduled task "MemWatch Digest": daily at 21:00 and at logon, hidden via conhost --headless.
# The action runs digest.ps1 -Auto: writes yesterday's digest if it is missing, and today's when run at/after 21:00.
# Re-running replaces the task. -Remove unregisters it.
[CmdletBinding()]
param([switch]$Remove)
$ErrorActionPreference = 'Stop'
$name = 'MemWatch Digest'
$script = Join-Path $PSScriptRoot 'digest.ps1'
$user = [Security.Principal.WindowsIdentity]::GetCurrent().Name

if ($Remove) {
    Unregister-ScheduledTask -TaskName $name -Confirm:$false -ErrorAction SilentlyContinue
    Write-Output "Removed task '$name'"; return
}
if (-not (Test-Path $script)) { throw "digest.ps1 not found next to this script ($script)" }

$action = New-ScheduledTaskAction -Execute "$env:SystemRoot\System32\conhost.exe" `
    -Argument "--headless powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$script`" -Auto" `
    -WorkingDirectory $PSScriptRoot
$triggers = @(
    (New-ScheduledTaskTrigger -Daily -At '21:00'),
    (New-ScheduledTaskTrigger -AtLogOn -User $user)
)
$triggers[1].Delay = 'PT2M'   # let the desktop settle after logon
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit (New-TimeSpan -Minutes 10) -MultipleInstances IgnoreNew
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited

Register-ScheduledTask -TaskName $name -Action $action -Trigger $triggers -Settings $settings -Principal $principal `
    -Description 'MemWatch daily memory digest (digest.ps1 -Auto) -> digests\YYYY-MM-DD.md' -Force | Out-Null
$t = Get-ScheduledTask -TaskName $name
Write-Output ("Registered '{0}' ({1}): {2} {3}" -f $name, $t.State, $action.Execute, $action.Arguments)
