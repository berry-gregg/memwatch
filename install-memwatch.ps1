# Registers the MemWatch scheduled task for the current user (no admin needed).
# Triggers: every 2 minutes after logon + immediately on Windows low-memory events (System log, event 2004).
# Uninstall: Unregister-ScheduledTask -TaskName MemWatch -Confirm:$false
$dir  = Split-Path -Parent $MyInvocation.MyCommand.Path
$user = "$env:USERDOMAIN\$env:USERNAME"
$script = Join-Path $dir 'memwatch.ps1'
$xml = @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo><Description>Stateless memory watchdog (alerts only). See $dir</Description></RegistrationInfo>
  <Triggers>
    <TimeTrigger><StartBoundary>$((Get-Date).AddMinutes(1).ToString('s'))</StartBoundary><Repetition><Interval>PT2M</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition></TimeTrigger>
    <LogonTrigger><UserId>$user</UserId><Repetition><Interval>PT2M</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition></LogonTrigger>
    <EventTrigger><Subscription>&lt;QueryList&gt;&lt;Query Id="0" Path="System"&gt;&lt;Select Path="System"&gt;*[System[Provider[@Name='Microsoft-Windows-Resource-Exhaustion-Detector'] and EventID=2004]]&lt;/Select&gt;&lt;/Query&gt;&lt;/QueryList&gt;</Subscription></EventTrigger>
  </Triggers>
  <Principals><Principal id="Author"><UserId>$user</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <ExecutionTimeLimit>PT1M</ExecutionTimeLimit>
    <Priority>7</Priority>
    <StartWhenAvailable>true</StartWhenAvailable>
  </Settings>
  <Actions Context="Author">
    <Exec><Command>conhost.exe</Command><Arguments>--headless powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "$script"</Arguments></Exec>
  </Actions>
</Task>
"@
Register-ScheduledTask -TaskName 'MemWatch' -Xml $xml -Force | Out-Null
Start-ScheduledTask -TaskName 'MemWatch'
"MemWatch registered and started."
