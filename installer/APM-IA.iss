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

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"
Name: "startup"; Description: "Start APM Inactive Automation when I sign in to Windows"; GroupDescription: "Startup:"

[Dirs]
Name: "{app}\data"; Permissions: users-modify

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
; The desktop shell starts Start-Supervisor.ps1 hidden when no server answers, so one shortcut does both.
Name: "{group}\APM Inactive Automation"; Filename: "{app}\APM-IA.exe"; WorkingDir: "{app}"; IconFilename: "{app}\APM-IA.exe"
Name: "{autodesktop}\APM Inactive Automation"; Filename: "{app}\APM-IA.exe"; WorkingDir: "{app}"; IconFilename: "{app}\APM-IA.exe"; Tasks: desktopicon
; Startup: supervisor only (hidden, no window); open the dashboard from a shortcut when needed.
Name: "{commonstartup}\APM Inactive Automation"; Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""{app}\Start-Supervisor.ps1"" -NoBrowser"; WorkingDir: "{app}"; IconFilename: "{app}\APM-IA.exe"; Flags: runminimized; Tasks: startup

[Run]
Filename: "{app}\APM-IA.exe"; Description: "Launch APM Inactive Automation"; Flags: nowait postinstall skipifsilent unchecked
