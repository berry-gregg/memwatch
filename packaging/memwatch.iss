; Per-user installer. Build: ISCC packaging\memwatch.iss (after build.ps1). Output: dist\MemWatch-Setup.exe
#define Exe "..\MemWatchTray.exe"
#define Version GetStringFileInfo(Exe, "ProductVersion")

[Setup]
AppId={{B0C7C9A6-6B0E-4C57-9C3B-3C1A5D7E42F1}
AppName=MemWatch
AppVersion={#Version}
AppPublisher=berry-gregg
AppPublisherURL=https://github.com/berry-gregg/memwatch
AppSupportURL=https://github.com/berry-gregg/memwatch/issues
DefaultDirName={localappdata}\Programs\MemWatch
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir=..\dist
OutputBaseFilename=MemWatch-Setup
SetupIconFile=memwatch.ico
UninstallDisplayIcon={app}\MemWatchTray.exe
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
CloseApplications=no

[Tasks]
Name: startup; Description: "Start MemWatch when I sign in"
Name: cli; Description: "Add the memwatch command for terminals and agents (needs Node.js 18 or later)"
Name: skill; Description: "Add the MemWatch skill to Claude Code and Codex, if installed"
Name: digest; Description: "Write a daily memory report at 21:00"; Flags: unchecked
Name: watchdog; Description: "Restart MemWatch if it stops"; Flags: unchecked

[Files]
Source: "{#Exe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\digest.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\memwatch.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\install-*.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\cli\*"; DestDir: "{app}\cli"; Flags: ignoreversion
Source: "..\skills\*"; DestDir: "{app}\skills"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{autoprograms}\MemWatch"; Filename: "{app}\MemWatchTray.exe"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "MemWatch Tray"; ValueData: """{app}\MemWatchTray.exe"""; Tasks: startup

[Run]
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\cli\install-cli.ps1"""; Flags: runhidden; Tasks: cli; StatusMsg: "Adding the memwatch command..."
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\install-skill.ps1"""; Flags: runhidden; Tasks: skill; StatusMsg: "Adding the agent skill..."
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\install-digest.ps1"""; Flags: runhidden; Tasks: digest; StatusMsg: "Scheduling the daily report..."
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\install-memwatch.ps1"""; Flags: runhidden; Tasks: watchdog; StatusMsg: "Setting up automatic restart..."
Filename: "{app}\MemWatchTray.exe"; Description: "Open MemWatch"; Flags: nowait postinstall

[UninstallRun]
Filename: "schtasks.exe"; Parameters: "/Delete /TN ""MemWatch"" /F"; Flags: runhidden; Tasks: watchdog; RunOnceId: "watchdog"
Filename: "schtasks.exe"; Parameters: "/Delete /TN ""MemWatch Digest"" /F"; Flags: runhidden; Tasks: digest; RunOnceId: "digest"
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\cli\install-cli.ps1"" -Remove"; Flags: runhidden; RunOnceId: "cli"
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\install-skill.ps1"" -Remove"; Flags: runhidden; RunOnceId: "skill"

[UninstallDelete]
; Runtime data only, by name, so nothing else in the folder can be deleted.
Type: filesandordirs; Name: "{app}\history"
Type: filesandordirs; Name: "{app}\digests"
Type: filesandordirs; Name: "{app}\reservations"
Type: files; Name: "{app}\status.json*"
Type: files; Name: "{app}\state.json"
Type: files; Name: "{app}\tray-state.json"
Type: files; Name: "{app}\tray.heartbeat"
Type: files; Name: "{app}\tray.quit"
Type: files; Name: "{app}\memwatch.csv*"
Type: dirifempty; Name: "{app}"

[Code]
const RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';

{ Stops only the copy in this install folder. }
procedure StopTray;
var
  Path: String;
  Code: Integer;
begin
  Path := ExpandConstant('{app}\MemWatchTray.exe');
  StringChangeEx(Path, '''', '''''', True);
  Exec('powershell.exe', '-NoProfile -ExecutionPolicy Bypass -Command "Get-Process MemWatchTray -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq ''' + Path + ''' } | Stop-Process -Force -PassThru | Wait-Process -Timeout 10"', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

function NodeInstalled: Boolean;
var
  Code: Integer;
begin
  Result := Exec(ExpandConstant('{cmd}'), '/c where node', '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (CurPageID = wpSelectTasks) and WizardIsTaskSelected('cli') and not NodeInstalled then
    SuppressibleMsgBox('The memwatch command and the agent skill need Node.js 18 or later, which was not found.' + #13#10#13#10 + 'The tray app works without it. To use the command, install Node.js from nodejs.org.', mbInformation, MB_OK, IDOK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then StopTray;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Value: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    StopTray;
    if RegQueryStringValue(HKCU, RunKey, 'MemWatch Tray', Value) and (Pos(Lowercase(ExpandConstant('{app}\')), Lowercase(Value)) > 0) then
      RegDeleteValue(HKCU, RunKey, 'MemWatch Tray');
  end;
end;
