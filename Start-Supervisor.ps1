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
# Hang check: the server can stay alive but stop answering, which an exit check never sees.
$probeSeconds = 30; if ($env:APM_IA_PROBE_SECONDS) { $probeSeconds = [int]$env:APM_IA_PROBE_SECONDS }
$maxMisses = 4          # this many failed checks in a row (about 3 minutes) means hung
$startGraceSeconds = 300  # a server that has not answered yet is given this long first

function Start-Server {
    # Hidden (a stray console window was easy to close by mistake) and logged in every layout, installed PCs included,
    # so an unexpected exit can be explained. Only the newest 30 runs' logs are kept.
    $logs = Join-Path $root 'data\logs\server'; New-Item -ItemType Directory -Force $logs | Out-Null
    Get-ChildItem $logs -Filter 'server-*.out.log' | Sort-Object Name -Descending | Select-Object -Skip 29 |
        ForEach-Object { Remove-Item $_.FullName, ($_.FullName -replace '\.out\.log$', '.err.log') -ErrorAction SilentlyContinue }
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $out = Join-Path $logs "server-$stamp.out.log"; $err = Join-Path $logs "server-$stamp.err.log"
    if (Test-Path $packaged) { $p = Start-Process $packaged -ArgumentList @('--urls', $url) -WorkingDirectory $root -WindowStyle Hidden -PassThru -RedirectStandardOutput $out -RedirectStandardError $err }
    else { $p = Start-Process dotnet -ArgumentList @($dll, '--urls', $url) -WorkingDirectory $root -WindowStyle Hidden -PassThru -RedirectStandardOutput $out -RedirectStandardError $err }
    $null = $p.Handle  # keeps the handle so ExitCode is readable after exit
    $p
}

# Same format as the server's issue log (data\logs\issues\yyyy-MM-dd.jsonl, IST day), so a crash the server could not
# record itself still shows in Settings > Health and in the diagnostics ZIP.
function Write-Issue([string]$severity, [string]$message) {
    try {
        $dir = Join-Path $root 'data\logs\issues'; New-Item -ItemType Directory -Force $dir | Out-Null
        $now = [DateTimeOffset]::UtcNow
        $day = $now.ToOffset([TimeSpan]::FromMinutes(330)).ToString('yyyy-MM-dd')
        $line = @{ at = $now.ToString('o'); source = 'supervisor'; severity = $severity; message = $message } | ConvertTo-Json -Compress
        [IO.File]::AppendAllText((Join-Path $dir "$day.jsonl"), $line + "`n", [Text.UTF8Encoding]::new($false))
    } catch { }
}

try {
    Remove-Item $flag -ErrorAction SilentlyContinue
    # Only one supervisor runs, so an installed server already running here has no owner (and may be hung on the port).
    Get-Process ApmIa -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $packaged } | Stop-Process -Force -ErrorAction SilentlyContinue
    $server = Start-Server
    $watched = $null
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
            Write-Issue 'critical' "The server closed unexpectedly (exit code $($server.ExitCode)); restarted automatically. Its output is in data\logs\server."
            Start-Sleep -Seconds 5
            $server = Start-Server
            continue
        }
        if ($watched -ne $server.Id) { $watched = $server.Id; $answered = $false; $misses = 0; $since = Get-Date; $next = $since }
        if ((Get-Date) -ge $next) {
            try { Invoke-WebRequest -UseBasicParsing -TimeoutSec 10 "$url/api/health" | Out-Null; $answered = $true; $misses = 0 }
            catch { if ($answered -or ((Get-Date) - $since).TotalSeconds -gt $startGraceSeconds) { $misses++ } }
            $next = (Get-Date).AddSeconds($probeSeconds)
            if ($misses -ge $maxMisses -and -not $server.HasExited) {
                # What the process looked like while stuck, noted before it is lost.
                $seen = ''
                try { $server.Refresh(); $seen = " (threads $($server.Threads.Count), memory $([int]($server.WorkingSet64 / 1MB)) MB, CPU $([int]$server.TotalProcessorTime.TotalSeconds) s)" } catch { }
                Write-Host "$(Get-Date -Format 'HH:mm:ss') Server stopped answering; restarting it."
                Write-Issue 'critical' "The server stopped answering and was restarted automatically$seen."
                Stop-Process -Id $server.Id -Force -ErrorAction SilentlyContinue
                $null = $server.WaitForExit(15000)
                if ($server.HasExited) { $server = Start-Server }
                continue
            }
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
