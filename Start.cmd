@echo off
cd /d "%~dp0"
set "APP_URL=http://127.0.0.1:5188"
set "ASPNETCORE_URLS=%APP_URL%"
echo Starting APM Inactive Automation with the latest Release build on %APP_URL%
set "APM_IA_WORKER_NO_SANDBOX=1"

rem Preserve authenticated Chrome worker sessions across an app deploy; closing them would lose the TN login.
if not exist "data\profiles\unified_profile" mkdir "data\profiles\unified_profile"
echo Validating worker scripts before deployment...
python -m py_compile workers\ia_config.py workers\launch_login_browser.py workers\launch_worker_browsers.py workers\stop_worker_browsers.py workers\worker_recovery.py workers\tn_check.py workers\tn_keepalive.py
if errorlevel 1 (
    echo Worker validation failed. The application was not restarted.
    pause
    exit /b 1
)

rem Do not reuse an old server process: Start.cmd must always load the current build.
echo Stopping prior supervisors...
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "$root=[regex]::Escape((Resolve-Path '.\').Path); Get-CimInstance Win32_Process -Filter \"Name = 'powershell.exe'\" | Where-Object { $_.CommandLine -match ($root+'\\Start-Supervisor\\.ps1') } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }" >nul 2>&1
for /f "tokens=5" %%P in ('netstat -ano -p tcp ^| findstr "LISTENING" ^| findstr ":5188"') do (
    echo Stopping the previous server process %%P...
    rem Stop only the server; Chrome workers must survive.
    taskkill /PID %%P /F >nul 2>&1
)
rem Give the terminated process time to release the output DLL before the build.
powershell.exe -NoProfile -Command "Start-Sleep -Seconds 2" >nul 2>&1
for /f "tokens=5" %%P in ('netstat -ano -p tcp ^| findstr "LISTENING" ^| findstr ":5188"') do (
    echo Previous server process %%P is still running. The application was not started.
    exit /b 1
)

echo Keep this window open. Press Ctrl+C to stop.
dotnet restore ApmIa.csproj --verbosity minimal
if errorlevel 1 (
    echo Restore failed. The application was not started.
    pause
    exit /b 1
)
dotnet build ApmIa.csproj --configuration Release --no-restore -t:Rebuild -p:UseAppHost=false --verbosity minimal
if errorlevel 1 (
    echo Build failed. The application was not started.
    pause
    exit /b 1
)
echo Starting the freshly built server under the supervisor...
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Start-Supervisor.ps1"
exit /b %errorlevel%
