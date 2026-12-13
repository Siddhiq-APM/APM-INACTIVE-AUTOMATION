param([switch]$NoBrowser)
$ErrorActionPreference = 'Stop'
# Single instance: held for the life of this script (before any exit-requested cleanup).
$mutex = [Threading.Mutex]::new($false, 'Global\ApmIaSupervisor')
try { $got = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $got = $true }
if (-not $got) { exit 0 }
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$url = 'http://127.0.0.1:5188'
$dll = Join-Path $root 'bin\Release\net10.0\ApmIa.dll'
$packaged = Join-Path $root 'server\ApmIa.exe'          # installed layout (self-contained publish)
$python = Join-Path $root 'runtime\python\python.exe'  # bundled Python when installed
if (-not (Test-Path $python)) { $python = 'python' }
$flag = Join-Path $root 'data\exit-requested'
$interactiveInput = -not [Console]::IsInputRedirected
$stopWorkers = $false
$server = $null

function Start-Server {
    if (Test-Path $packaged) { Start-Process $packaged -ArgumentList @('--urls', $url) -WorkingDirectory $root -WindowStyle Hidden -PassThru }
    else {
        # Hidden (a stray console window was easy to close by mistake) and logged, so an unexpected exit can be explained.
        $logs = Join-Path $root 'data\logs\server'; New-Item -ItemType Directory -Force $logs | Out-Null
        $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
        $p = Start-Process dotnet -ArgumentList @($dll, '--urls', $url) -WorkingDirectory $root -WindowStyle Hidden -PassThru `
            -RedirectStandardOutput (Join-Path $logs "server-$stamp.out.log") -RedirectStandardError (Join-Path $logs "server-$stamp.err.log")
        $null = $p.Handle  # keeps the handle so ExitCode is readable after exit
        $p
    }
}

try {
    Remove-Item $flag -ErrorAction SilentlyContinue
    $server = Start-Server
    $opened = $false
    Write-Host 'APM Inactive Automation supervisor running. Press Y to stop the server and its worker Chrome windows. Ctrl+C preserves workers.'
    while ($true) {
        if (-not $opened -and -not $NoBrowser) {
            try { Invoke-WebRequest -UseBasicParsing -TimeoutSec 2 "$url/api/health" | Out-Null; Start-Process $url | Out-Null; $opened = $true } catch { }
        }
        if ($interactiveInput -and [Console]::KeyAvailable) {
            if ([Console]::ReadKey($true).Key -eq [ConsoleKey]::Y) { $stopWorkers = $true; break }
        }
        if ($server.HasExited) {
            if (Test-Path $flag) { Remove-Item $flag -ErrorAction SilentlyContinue; break }  # deliberate exit: stop for good
            Write-Host "$(Get-Date -Format 'HH:mm:ss') Server exited unexpectedly (exit code $($server.ExitCode)); restarting in 5 s. Output: data\logs\server"
            Start-Sleep -Seconds 5
            $server = Start-Server
            continue
        }
        Start-Sleep -Milliseconds 200
    }
} catch {
    Write-Host $_.Exception.Message
} finally {
    if ($server -and -not $server.HasExited) { Stop-Process -Id $server.Id -Force -ErrorAction SilentlyContinue }
    if ($stopWorkers) { & $python (Join-Path $root 'workers\stop_worker_browsers.py'); Write-Host 'APM Inactive Automation and its worker Chrome trees have been stopped.' }
    else { Write-Host 'APM Inactive Automation stopped; Chrome worker sessions were preserved.' }
}
