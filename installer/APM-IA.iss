#ifndef PayloadDir
  #error PayloadDir must point to the prepared installation payload.
#endif
#ifndef OutputDir
  #error OutputDir must point to the installer output folder.
#endif

[Setup]
AppId={{9C66D39C-AAEA-4E6C-BD69-B1FC65576B64}
AppName=APM Inactive Automation
AppVersion=1.0.0
AppPublisher=APM
DefaultDirName={autopf}\APM Inactive Automation
DefaultGroupName=APM Inactive Automation
; Program Files needs elevation; the data folder is made user-writable in [Dirs].
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=APM-Inactive-Automation-Setup
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\APM-IA.exe
SetupIconFile=APM-IA.ico
CloseApplications=no
ChangesAssociations=no
UsedUserAreasWarning=no

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"
Name: "startup"; Description: "Start automatically at login"; GroupDescription: "Startup:"

[Dirs]
Name: "{app}\data"; Permissions: users-modify

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
; The desktop shell starts Start-Supervisor.ps1 hidden when no server answers, so one shortcut does both.
Name: "{group}\APM Inactive Automation"; Filename: "{app}\APM-IA.exe"; WorkingDir: "{app}"; IconFilename: "{app}\APM-IA.exe"
Name: "{autodesktop}\APM Inactive Automation"; Filename: "{app}\APM-IA.exe"; WorkingDir: "{app}"; IconFilename: "{app}\APM-IA.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\APM-IA.exe"; Description: "Launch APM Inactive Automation"; Flags: nowait postinstall skipifsilent unchecked

[UninstallRun]
; Stop this install's supervisor and server (matched by install path only) before files are removed. Chrome workers are left alone.
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command ""$a='{app}'; Get-CimInstance Win32_Process | Where-Object {{ $_.CommandLine -like ('*'+$a+'\Start-Supervisor.ps1*') }} | ForEach-Object {{ Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }}; Get-CimInstance Win32_Process | Where-Object {{ $_.ExecutablePath -like ($a+'\server\*') -or $_.ExecutablePath -like ($a+'\runtime\*') -or $_.ExecutablePath -eq ($a+'\APM-IA.exe') }} | ForEach-Object {{ Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }}"""; Flags: runhidden; RunOnceId: "StopApmIa"

[Code]
// Same file the app's own "start with Windows" setting writes (AutoStart.cs), so the toggle and installer agree.
function StartupCmd: String;
begin
  Result := ExpandConstant('{userstartup}\APM Inactive Automation.cmd');
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('startup') then
    SaveStringToFile(StartupCmd, 'start "" "' + ExpandConstant('{app}\Start.cmd') + '"' + #13#10, False);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then DeleteFile(StartupCmd);
end;
