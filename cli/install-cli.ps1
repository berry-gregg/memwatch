# Adds this folder (MemWatch\cli) to the USER Path (HKCU\Environment) if absent.
# Preserves the value's registry type (REG_EXPAND_SZ stays REG_EXPAND_SZ) and unexpanded %VARS%.
# Never touches the machine Path. Idempotent. Use -Remove to undo.
[CmdletBinding()]
param([switch]$Remove)
$ErrorActionPreference = 'Stop'

$cliDir = (Resolve-Path $PSScriptRoot).Path.TrimEnd('\')
$key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Environment', $true)
try {
    $raw  = $key.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
    $kind = if ($key.GetValueNames() -contains 'Path') { $key.GetValueKind('Path') } else { [Microsoft.Win32.RegistryValueKind]::ExpandString }
    if ($kind -ne [Microsoft.Win32.RegistryValueKind]::String -and $kind -ne [Microsoft.Win32.RegistryValueKind]::ExpandString) {
        throw "HKCU\Environment\Path has unexpected type $kind; not modifying."
    }
    $parts = @($raw -split ';' | Where-Object { $_ -ne '' })
    $norm  = { param($p) [Environment]::ExpandEnvironmentVariables($p).Trim().TrimEnd('\').ToLowerInvariant() }
    $target = & $norm $cliDir
    $present = @($parts | Where-Object { (& $norm $_) -eq $target }).Count -gt 0

    if ($Remove) {
        if (-not $present) { Write-Output "Not in user Path: $cliDir"; return }
        $new = ($parts | Where-Object { (& $norm $_) -ne $target }) -join ';'
    } else {
        if ($present) { Write-Output "Already in user Path: $cliDir"; return }
        $new = (@($parts) + $cliDir) -join ';'
    }
    $key.SetValue('Path', $new, $kind)
    Write-Output ("{0} user Path ({1}): {2}" -f $(if ($Remove) { 'Removed from' } else { 'Added to' }), $kind, $cliDir)
} finally { $key.Close() }

# Tell Explorer & new shells that the environment changed (WM_SETTINGCHANGE "Environment").
if (-not ('MemWatch.EnvNotify' -as [type])) {
    Add-Type -Namespace MemWatch -Name EnvNotify -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Auto)]
public static extern System.IntPtr SendMessageTimeout(System.IntPtr hWnd, uint Msg, System.UIntPtr wParam, string lParam, uint fuFlags, uint uTimeout, out System.UIntPtr lpdwResult);
'@
}
$res = [UIntPtr]::Zero
[void][MemWatch.EnvNotify]::SendMessageTimeout([IntPtr]0xffff, 0x1A, [UIntPtr]::Zero, 'Environment', 2, 5000, [ref]$res)
Write-Output 'New terminals will see the change (restart already-open shells/agents).'
