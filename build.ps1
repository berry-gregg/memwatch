# Builds MemWatchTray.exe against the in-box .NET Framework 4.8. Uses Roslyn from Visual Studio / Build Tools
# when present, otherwise the C# compiler that ships with Windows. No NuGet packages, no SDK.
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$fw   = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$csc  = "$fw\csc.exe"; $lang = @()
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (Test-Path $vswhere) {
    $roslyn = & $vswhere -latest -products * -find 'MSBuild\**\Bin\Roslyn\csc.exe' | Select-Object -First 1
    if ($roslyn) { $csc = $roslyn; $lang = @('/langversion:7.3') }
}
$refs = 'System.dll','System.Core.dll','System.Drawing.dll','System.Windows.Forms.dll','System.Management.dll','System.Web.Extensions.dll' | ForEach-Object { "/r:$fw\$_" }
$src  = Get-ChildItem "$here\src\*.cs" | ForEach-Object FullName
$out  = "$here\MemWatchTray.exe"
# Only stop the copy we are about to overwrite, not another install.
$running = @(Get-Process MemWatchTray -ErrorAction SilentlyContinue | Where-Object Path -eq $out)
$running | Stop-Process -Force
& $csc /nologo /target:winexe /optimize+ /platform:x64 /win32icon:"$here\packaging\memwatch.ico" @lang /out:"$out" @refs @src
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
"Built $out with $csc"
if ($running.Count) { Start-Process $out; 'Restarted tray app' }
