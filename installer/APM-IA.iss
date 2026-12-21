#ifndef PayloadDir
  #error PayloadDir must point to the prepared installation payload.
#endif
#ifndef OutputDir
  #error OutputDir must point to the installer output folder.
#endif
#ifndef ChromeMsi
  #error ChromeMsi must point to Google's signed Chrome Enterprise MSI (build.ps1 checks the signature).
#endif
#ifndef WebView2Exe
  #error WebView2Exe must point to Microsoft's signed WebView2 standalone installer (build.ps1 checks the signature).
#endif

[Setup]
AppId={{9C66D39C-AAEA-4E6C-BD69-B1FC65576B64}
AppName=APM Inactive Automation
AppVersion=2.15.10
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
Name: "keepawake"; Description: "Keep this PC awake for 24/7 monitoring (no sleep; closing the lid does nothing while plugged in)"; GroupDescription: "Power:"

[Dirs]
Name: "{app}\data"; Permissions: users-modify

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; Prerequisites: never copied to {app}; extracted to {tmp} only if the PC lacks them (see InstallPrereqs).
Source: "{#ChromeMsi}"; DestName: "chrome-enterprise.msi"; Flags: dontcopy
Source: "{#WebView2Exe}"; DestName: "webview2-setup.exe"; Flags: dontcopy

[Icons]
; The desktop shell starts Start-Supervisor.ps1 hidden when no server answers, so one shortcut does both.
Name: "{group}\APM Inactive Automation"; Filename: "{app}\APM-IA.exe"; WorkingDir: "{app}"; IconFilename: "{app}\APM-IA.exe"
Name: "{autodesktop}\APM Inactive Automation"; Filename: "{app}\APM-IA.exe"; WorkingDir: "{app}"; IconFilename: "{app}\APM-IA.exe"; Tasks: desktopicon

[Run]
; Lid close on battery keeps its own setting: a running laptop in a bag overheats. Not undone by uninstall (see README).
Filename: "{sys}\powercfg.exe"; Parameters: "/change standby-timeout-ac 0"; Flags: runhidden; Tasks: keepawake
Filename: "{sys}\powercfg.exe"; Parameters: "/change standby-timeout-dc 0"; Flags: runhidden; Tasks: keepawake
Filename: "{sys}\powercfg.exe"; Parameters: "/change hibernate-timeout-ac 0"; Flags: runhidden; Tasks: keepawake
Filename: "{sys}\powercfg.exe"; Parameters: "/setacvalueindex SCHEME_CURRENT SUB_BUTTONS LIDACTION 0"; Flags: runhidden; Tasks: keepawake
Filename: "{sys}\powercfg.exe"; Parameters: "/setactive SCHEME_CURRENT"; Flags: runhidden; Tasks: keepawake
Filename: "{app}\APM-IA.exe"; Description: "Launch APM Inactive Automation"; Flags: nowait postinstall skipifsilent unchecked

[UninstallRun]
; Stop this install's supervisor and server (matched by install path only) before files are removed. Chrome workers are left alone.
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command ""$a='{app}'; Get-CimInstance Win32_Process | Where-Object {{ $_.CommandLine -like ('*'+$a+'\Start-Supervisor.ps1*') } | ForEach-Object {{ Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }; Get-CimInstance Win32_Process | Where-Object {{ $_.ExecutablePath -like ($a+'\server\*') -or $_.ExecutablePath -like ($a+'\runtime\*') -or $_.ExecutablePath -eq ($a+'\APM-IA.exe') } | ForEach-Object {{ Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }"""; Flags: runhidden; RunOnceId: "StopApmIa"

[Code]
// Same file the app's own "start with Windows" setting writes (AutoStart.cs), so the toggle and installer agree.
function StartupCmd: String;
begin
  Result := ExpandConstant('{userstartup}\APM Inactive Automation.cmd');
end;

// Same three places workers/launch_login_browser.py looks for chrome.exe.
function ChromeInstalled: Boolean;
begin
  Result := FileExists(ExpandConstant('{commonpf64}\Google\Chrome\Application\chrome.exe'))
    or FileExists(ExpandConstant('{commonpf32}\Google\Chrome\Application\chrome.exe'))
    or FileExists(ExpandConstant('{localappdata}\Google\Chrome\Application\chrome.exe'));
end;

// WebView2 registers a version ("pv") under EdgeUpdate; an uninstall can leave pv = 0.0.0.0 behind.
function WebView2Version(Root: Integer; const Key: String): Boolean;
var V: String;
begin
  Result := RegQueryStringValue(Root, Key, 'pv', V) and (V <> '') and (V <> '0.0.0.0');
end;

function WebView2Installed: Boolean;
var Key: String;
begin
  Key := 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';
  Result := WebView2Version(HKLM32, Key) or WebView2Version(HKLM64, Key) or WebView2Version(HKCU, Key);
end;

// Installs what is missing. A failure never aborts setup: one message says what failed; the app itself
// reports "Google Chrome was not found" if Chrome is still missing.
procedure InstallPrereqs;
var ResultCode: Integer; Failed: String;
begin
  Failed := '';
  if not ChromeInstalled then
  begin
    WizardForm.StatusLabel.Caption := 'Installing Google Chrome...';
    ExtractTemporaryFile('chrome-enterprise.msi');
    if not Exec(ExpandConstant('{sys}\msiexec.exe'), '/i "' + ExpandConstant('{tmp}\chrome-enterprise.msi') + '" /qn /norestart',
                '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or ((ResultCode <> 0) and (ResultCode <> 3010)) then
      Failed := Failed + #13#10 + 'Google Chrome (code ' + IntToStr(ResultCode) + ')';
  end;
  if not WebView2Installed then
  begin
    WizardForm.StatusLabel.Caption := 'Installing Microsoft WebView2...';
    ExtractTemporaryFile('webview2-setup.exe');
    if not Exec(ExpandConstant('{tmp}\webview2-setup.exe'), '/silent /install', '', SW_HIDE, ewWaitUntilTerminated, ResultCode)
       or (ResultCode <> 0) then
      Failed := Failed + #13#10 + 'Microsoft WebView2 (code ' + IntToStr(ResultCode) + ')';
  end;
  if (Failed <> '') and not WizardSilent then
    MsgBox('These required programs could not be installed:' + Failed + #13#10#13#10 +
      'APM Inactive Automation is installed, but needs them. Install them manually (Google Chrome from google.com/chrome, ' +
      'WebView2 from Microsoft), or run this setup again.', mbError, MB_OK);
end;

// An upgrade over a running copy: stop this install's supervisor, server and window first (matched by install path only), or Windows
// refuses to replace ApmIa.dll ("Access is denied"). Chrome workers are left alone. Monitoring restarts when the app is launched again.
function PrepareToInstall(var NeedsRestart: Boolean): String;
var ResultCode: Integer; Cmd: String;
begin
  Cmd := '-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command "$a=''' + RemoveBackslash(WizardDirValue) + '''; ' +
    'Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -like (''*''+$a+''\Start-Supervisor.ps1*'') } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }; ' +
    'Get-CimInstance Win32_Process | Where-Object { $_.ExecutablePath -like ($a+''\server\*'') -or $_.ExecutablePath -like ($a+''\runtime\*'') -or $_.ExecutablePath -eq ($a+''\APM-IA.exe'') } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }; Start-Sleep -Seconds 2"';
  Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Cmd, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then InstallPrereqs;
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('startup') then
    SaveStringToFile(StartupCmd, 'start "" "' + ExpandConstant('{app}\Start.cmd') + '"' + #13#10, False);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then DeleteFile(StartupCmd);
end;
