#Requires -Version 5.1
<#
.SYNOPSIS
  Installs the APM IA remote viewer relay on a Windows server so it starts with Windows and restarts if it stops.
.DESCRIPTION
  Run as Administrator, from the folder that holds apm-ia-relay.exe:
      powershell -ExecutionPolicy Bypass -File .\Install-RelayTask.ps1
  It asks for the relay key (typed hidden, twice), then:
    - copies apm-ia-relay.exe to C:\Program Files\APM IA Relay
    - saves the key to C:\ProgramData\APM IA Relay\relay.key, readable by SYSTEM, Administrators and the relay (LOCAL SERVICE) only
    - opens TCP port 50201 in Windows Firewall
    - registers the scheduled task "APM IA relay" (at startup, as LOCAL SERVICE, restarts every minute if it stops) and starts it
  The key is never put in this script, a command line or a machine-wide environment variable.
  Output goes to C:\ProgramData\APM IA Relay\relay.log (renamed to relay.log.old at 10 MB).

  HTTPS with no domain (internal use): add  -HostIp <this server's IP>, for example
      powershell -ExecutionPolicy Bypass -File .\Install-RelayTask.ps1 -HostIp 78.46.190.117
  The relay then makes its own certificate for that IP, serves https on the port, and prints the certificate's SHA-256 fingerprint
  (also in relay.log). Put that fingerprint in the monitoring PC's Settings > Remote viewer. Staff install
  C:\ProgramData\APM IA Relay\relay-cert.cer once (or download it from https://<ip>:<port>/relay-certificate.cer).

  Change the key:  run this script again.
  Remove:          powershell -ExecutionPolicy Bypass -File .\Install-RelayTask.ps1 -Uninstall
#>
param(
    [switch]$Uninstall,
    [int]$Port = 50201,
    [string]$HostIp = ''
)
$ErrorActionPreference = 'Stop'
$TaskName = 'APM IA relay'
$InstallDir = Join-Path $env:ProgramFiles 'APM IA Relay'
$DataDir = Join-Path $env:ProgramData 'APM IA Relay'
$KeyFile = Join-Path $DataDir 'relay.key'
$Runner = Join-Path $InstallDir 'Run-Relay.ps1'
$FirewallRule = 'APM IA relay'

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { Write-Host 'Run this script as Administrator (right-click PowerShell > Run as administrator).' -ForegroundColor Red; exit 1 }

function Stop-RelayTask {
    if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) {
        Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
    }
    # The task stops PowerShell; the relay it started may outlive it.
    Get-Process -Name 'apm-ia-relay' -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$InstallDir*" } | Stop-Process -Force
}

if ($Uninstall) {
    Stop-RelayTask
    Get-NetFirewallRule -DisplayName $FirewallRule -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    if (Test-Path $InstallDir) { Remove-Item $InstallDir -Recurse -Force }
    if (Test-Path $DataDir) { Remove-Item $DataDir -Recurse -Force }
    Write-Host 'APM IA relay removed (task, firewall rule, program and key).' -ForegroundColor Green
    exit 0
}

$exe = Join-Path $PSScriptRoot 'apm-ia-relay.exe'
if (-not (Test-Path $exe)) { Write-Host "apm-ia-relay.exe not found next to this script ($PSScriptRoot)." -ForegroundColor Red; exit 1 }

# Key: typed hidden, twice, at least 16 characters.
function Read-Plain([string]$prompt) {
    $secure = Read-Host -Prompt $prompt -AsSecureString
    $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try { return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr) } finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr) }
}
$keepKey = $false
if (Test-Path $KeyFile) {
    $answer = Read-Host 'A relay key is already saved. Keep it? (Y/n)'
    $keepKey = ($answer -eq '' -or $answer -match '^[Yy]')
}
if (-not $keepKey) {
    while ($true) {
        $key = Read-Plain 'Relay key (at least 16 characters, same as on the monitoring PC)'
        if ($key.Length -lt 16) { Write-Host 'The key must be at least 16 characters.' -ForegroundColor Yellow; continue }
        if ($key -match '\s') { Write-Host 'The key cannot contain spaces.' -ForegroundColor Yellow; continue }
        if ((Read-Plain 'Type the key again') -ne $key) { Write-Host 'The two keys differ. Try again.' -ForegroundColor Yellow; continue }
        break
    }
}

Stop-RelayTask
New-Item -ItemType Directory -Force -Path $InstallDir, $DataDir | Out-Null
Copy-Item $exe (Join-Path $InstallDir 'apm-ia-relay.exe') -Force

if (-not $keepKey) {
    Set-Content -Path $KeyFile -Value $key -NoNewline -Encoding ASCII
    $key = $null
}
# Data folder: SYSTEM and Administrators full, the relay (LOCAL SERVICE) may write its log; nothing inherited.
# Key file: the relay may only read it.
& icacls.exe $DataDir /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-19:(OI)(CI)M' | Out-Null
& icacls.exe $KeyFile /inheritance:r /grant:r '*S-1-5-18:F' '*S-1-5-32-544:F' '*S-1-5-19:R' | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Host 'Could not lock down the key file.' -ForegroundColor Red; exit 1 }

$runnerEnv = if ($HostIp) {
@"
`$env:APM_IA_RELAY_TLS = 'selfsigned'
`$env:APM_IA_RELAY_HOST = '$HostIp'
`$env:APM_IA_RELAY_CERT_DIR = '$DataDir'
`$env:APM_IA_RELAY_URLS = 'https://0.0.0.0:$Port'
"@ } else { "`$env:APM_IA_RELAY_URLS = 'http://0.0.0.0:$Port'" }

# Runner: reads the key into this process's environment only, then runs the relay with output to the log.
@"
`$ErrorActionPreference = 'Stop'
`$log = '$DataDir\relay.log'
if ((Test-Path `$log) -and (Get-Item `$log).Length -gt 10MB) { Move-Item `$log "`$log.old" -Force }
`$env:APM_IA_RELAY_KEY = (Get-Content -Raw -LiteralPath '$KeyFile').Trim()
$runnerEnv
& '$InstallDir\apm-ia-relay.exe' *>> `$log
exit `$LASTEXITCODE
"@ | Set-Content -Path $Runner -Encoding UTF8

if (-not (Get-NetFirewallRule -DisplayName $FirewallRule -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule -DisplayName $FirewallRule -Direction Inbound -Protocol TCP -LocalPort $Port -Action Allow | Out-Null
}

$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$Runner`""
$trigger = New-ScheduledTaskTrigger -AtStartup
# Internet-facing, so the least-privileged built-in account, not SYSTEM.
$principal = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\LOCAL SERVICE' -LogonType ServiceAccount
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
    -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew
Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings `
    -Description 'APM Inactive Automation remote viewer relay (read-only pages on port 50201).' | Out-Null
Start-ScheduledTask -TaskName $TaskName

# Confirm it answers on the port.
$ok = $false
for ($i = 0; $i -lt 20 -and -not $ok; $i++) {
    Start-Sleep -Seconds 1
    try {
        if ($HostIp) {
            [Net.ServicePointManager]::ServerCertificateValidationCallback = { $true } # this check is to itself; the certificate is its own
            Invoke-WebRequest -UseBasicParsing -Uri "https://127.0.0.1:$Port/relay-certificate.cer" -TimeoutSec 3 | Out-Null
        } else { Invoke-WebRequest -UseBasicParsing -Uri "http://127.0.0.1:$Port/" -TimeoutSec 3 | Out-Null }
        $ok = $true
    }
    catch { if ($_.Exception.Response) { $ok = $true } } # 503 "monitoring PC is offline" still means it runs
}
if ($ok) {
    Write-Host "APM IA relay installed and running on port $Port. It starts with Windows and restarts if it stops." -ForegroundColor Green
    if ($HostIp) {
        $line = Select-String -Path (Join-Path $DataDir 'relay.log') -Pattern 'SHA-256 fingerprint' | Select-Object -Last 1
        if ($line) { Write-Host $line.Line -ForegroundColor Cyan }
        Write-Host "Monitoring PC: Settings > Remote viewer, address wss://${HostIp}:$Port/relay/connect, same key, paste the fingerprint above, tick Allow sign-in, Save and connect."
        Write-Host "Staff: install $DataDir\relay-cert.cer once (or open https://${HostIp}:$Port/relay-certificate.cer)."
    } else {
        Write-Host "Now connect the monitoring PC: Settings > Remote viewer, same key, Save and connect."
    }
} else {
    Write-Host "The task is registered but the relay is not answering on port $Port yet. See $DataDir\relay.log." -ForegroundColor Yellow
    exit 1
}
