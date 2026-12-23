# Regenerates docs\images and packaging\memwatch.ico from the real UI with sample data.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$fw   = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$exe  = Join-Path ([IO.Path]::GetTempPath()) 'memwatch-demo.exe'
$refs = 'System.dll','System.Core.dll','System.Drawing.dll','System.Windows.Forms.dll','System.Management.dll','System.Web.Extensions.dll' | ForEach-Object { "/r:$fw\$_" }
& "$fw\csc.exe" /nologo /target:winexe /platform:x64 /main:MemWatch.Demo /out:"$exe" @refs (Get-ChildItem "$root\src\*.cs").FullName "$PSScriptRoot\Demo.cs"
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
$p = Start-Process $exe -ArgumentList "`"$PSScriptRoot\images`" `"$root\packaging\memwatch.ico`"" -Wait -PassThru
Remove-Item $exe
if ($p.ExitCode -ne 0) { throw "Render failed ($($p.ExitCode))" }
Get-ChildItem "$PSScriptRoot\images\*.png" | Select-Object Name, Length
