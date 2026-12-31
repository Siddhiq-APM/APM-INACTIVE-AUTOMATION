using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace ApmIa;

public sealed record HealthAlert(string Category, string Severity, string Message, DateTimeOffset At);

public static class Health
{
    static readonly TimeSpan UsefulStall = TimeSpan.FromMinutes(15);

    /// <summary>lastUsefulTn/Apm: last non-Unknown reading of that server (null: none yet). runningSince: when this
    /// run started, so a value from an earlier run never raises an alert the moment monitoring restarts.</summary>
    public static IReadOnlyList<HealthAlert> Evaluate(bool running, int aliveWorkers, int configuredWorkers,
        string? tnSessionError, string? apmSessionError, DateTimeOffset? lastReadingAt,
        DateTimeOffset? lastUsefulTn, DateTimeOffset? lastUsefulApm, DateTimeOffset? runningSince, int devices,
        bool apmDimsRunning, bool networkDown, DateTimeOffset now)
    {
        if (!running) return [new("stopped", "info", "Monitoring is stopped", now)];
        var a = new List<HealthAlert>();
        if (aliveWorkers <= 0) a.Add(new("chrome", "critical", $"No Chrome workers are reachable (0/{configuredWorkers}).", now));
        else if (aliveWorkers < configuredWorkers) a.Add(new("chrome", "high", $"Only {aliveWorkers}/{configuredWorkers} Chrome workers are reachable.", now));
        if (!string.IsNullOrEmpty(tnSessionError)) a.Add(new("tn-session", "critical", tnSessionError, now));
        if (!string.IsNullOrEmpty(apmSessionError)) a.Add(new("apm-session", "critical", apmSessionError, now));
        if (lastReadingAt is { } t && now - t > TimeSpan.FromMinutes(10))
            a.Add(new("stalled", "critical", $"No reading for {(int)(now - t).TotalMinutes} minutes while monitoring is running.", now));
        if (devices > 0)
        {
            if (Starved(lastUsefulTn, runningSince, now) is { } tnMin)
                a.Add(new("tn-stalled", "critical", $"No usable TN results for {tnMin} min — check Chrome workers / TN site", now));
            if (Starved(lastUsefulApm, runningSince, now) is { } apmMin)
                a.Add(new("apm-stalled", "critical", $"No usable APM results for {apmMin} min — check APM credentials / APM Connect", now));
        }
        if (apmDimsRunning) a.Add(new("apm-dims", "high", "APM-DIMS is running. Close it before monitoring, because both use the same TN login.", now));
        if (networkDown) a.Add(new("network", "critical", "The TN and APM portals are both unreachable. Check the network connection.", now));
        return a;
    }

    /// <summary>TN itself stopped receiving: the newest TN last-seen of every checked device is older than the TN
    /// cutoff while devices are proven alive on APM. Then "TN inactive" means TN, not the devices (14 Dec: all
    /// 1650 stuck at 11:08 IST while 33 sent live APM packets).</summary>
    public static HealthAlert? TnOutage(IReadOnlyList<DateTimeOffset?> tnLastData, IReadOnlyList<DateTimeOffset?> apmLastData,
        double cutoffHours, DateTimeOffset now)
    {
        var cutoff = now.AddHours(-cutoffHours);
        var tn = tnLastData.Where(t => t is not null).Select(t => t!.Value).ToList();
        if (tn.Count < 10 || tn.Max() >= cutoff) return null;
        var apmLive = apmLastData.Count(t => t >= cutoff);
        if (apmLive < 3) return null;
        var since = tn.Max().ToOffset(TimeSpan.FromMinutes(330)).ToString("dd MMM, hh:mm tt", CultureInfo.InvariantCulture);
        return new("tn-outage", "critical", $"TN has received no data from any device since {since} IST ({tn.Count} devices checked), " +
            $"while {apmLive} devices send live data to APM. The TN server is not receiving data; the devices are not offline.", now);
    }

    /// <summary>The failure patterns seen in the live trial: TN/APM check error rates, frozen Chrome tabs,
    /// server memory growth, category flip-flopping and TN helpers left behind by a dead server.</summary>
    public static IReadOnlyList<HealthAlert> Usage(int tnTotal, int tnErrors, int apmTotal, int apmErrors, int tabResets15,
        int memoryMb, int churnPairs, int orphans, DateTimeOffset now, bool tnAlerting = false, bool apmAlerting = false)
    {
        var a = new List<HealthAlert>();
        // Raised above 20%, held until 10%: at the threshold the alert flipped on and off every minute.
        static bool High(int errors, int total, bool alerting) => alerting ? errors * 10 > total : errors * 5 > total;
        if (tnTotal >= 20 && High(tnErrors, tnTotal, tnAlerting))
            a.Add(new("tn-errors", "high", $"{tnErrors} of {tnTotal} TN checks failed in the last 5 minutes. Check the TN site and the Chrome workers.", now));
        if (apmTotal >= 5 && High(apmErrors, apmTotal, apmAlerting))
            a.Add(new("apm-errors", "high", $"{apmErrors} of {apmTotal} APM checks failed in the last 12 minutes. Check APM Connect and the APM login.", now));
        if (tabResets15 >= 3)
            a.Add(new("tab-resets", "high", $"Chrome tabs froze {tabResets15} times in 15 minutes and were reset.", now));
        if (memoryMb > 700)
            a.Add(new("memory", "high", $"The server is using {memoryMb} MB of memory. Restart the app if it keeps growing.", now));
        if (churnPairs > 0)
            a.Add(new("category-churn", "warning", $"{churnPairs} device categories started or cleared 5 or more times in 2 hours.", now));
        if (orphans > 0)
            a.Add(new("orphans", "warning", $"{orphans} TN helper process(es) are still running without the server.", now));
        return a;
    }

    /// <summary>Minutes without a usable result, or null while within the 15-minute allowance.</summary>
    static int? Starved(DateTimeOffset? lastUseful, DateTimeOffset? runningSince, DateTimeOffset now)
    {
        var since = lastUseful is { } u && (runningSince is not { } r || u > r) ? u : runningSince;
        return since is { } t && now - t > UsefulStall ? (int)(now - t).TotalMinutes : null;
    }
}

/// <summary>Rolling 30-minute record of check outcomes and frozen-tab resets, for the watchdog's error-rate alerts.</summary>
public sealed class ReadingStats
{
    public static readonly ReadingStats Shared = new();
    readonly object gate = new();
    readonly Queue<(DateTimeOffset At, Server Server, string? Error)> readings = new();
    readonly Queue<DateTimeOffset> resets = new();

    public void Add(DateTimeOffset at, Server server, string? error)
    {
        // First line only, numbers folded (IMEIs, timeouts) so the same failure groups together.
        if (string.IsNullOrWhiteSpace(error)) error = null;
        else error = System.Text.RegularExpressions.Regex.Replace(error.Split('\n')[0].Trim(), @"(?<!HTTP \d*)\d+", "#") is var e && e.Length > 120 ? e[..120] : e;
        lock (gate) { readings.Enqueue((at, server, error)); while (readings.Count > 0 && at - readings.Peek().At > TimeSpan.FromMinutes(30)) readings.Dequeue(); }
    }

    public void AddTabReset(DateTimeOffset at)
    {
        lock (gate) { resets.Enqueue(at); while (resets.Count > 0 && at - resets.Peek() > TimeSpan.FromMinutes(30)) resets.Dequeue(); }
    }

    public (int Total, int Errors) Counts(Server server, DateTimeOffset since)
    {
        lock (gate)
        {
            var r = readings.Where(x => x.Server == server && x.At >= since).ToList();
            return (r.Count, r.Count(x => x.Error is not null));
        }
    }

    /// <summary>The most common failure reasons since <paramref name="since"/>, as "N× reason", commonest first.</summary>
    public IReadOnlyList<string> TopErrors(Server server, DateTimeOffset since, int max = 5)
    {
        lock (gate)
            return readings.Where(x => x.Server == server && x.At >= since && x.Error is not null)
                .GroupBy(x => x.Error!).OrderByDescending(g => g.Count()).Take(max).Select(g => $"{g.Count()}× {g.Key}").ToList();
    }

    public DateTimeOffset? First(Server server, DateTimeOffset since)
    {
        lock (gate) return readings.Where(x => x.Server == server && x.At >= since).Select(x => (DateTimeOffset?)x.At).FirstOrDefault();
    }

    public int TabResets(DateTimeOffset since) { lock (gate) return resets.Count(t => t >= since); }
}

/// <summary>Every 15 s: probes workers and the network, relaunches dead workers, keeps the TN login monitor alive,
/// clears session errors once the login is good again, and journals state changes.</summary>
public sealed class WatchdogService(MonitorService monitor, StateStore store, WorkerTrust trust, JournalStore journal, CredentialVault vault,
    IOptions<MonitorOptions> options, IWebHostEnvironment env, ILogger<WatchdogService> log) : BackgroundService
{
    const int Slots = Workers.Max;
    readonly HttpClient http = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(8) };
    readonly int[] misses = new int[Slots];
    readonly bool[] seen = new bool[Slots];
    readonly DateTimeOffset[] retryAfter = new DateTimeOffset[Slots];
    readonly Task?[] recoveries = new Task?[Slots];
    volatile IReadOnlyList<HealthAlert> current = [];
    Process? loginMonitor;
    Func<string>? loginErrors;
    bool killedLoginMonitor;
    readonly IssueLog? issues = IssueLog.Current;
    DateTimeOffset nextSlowCheck;
    int churnPairs, orphans;
    DateTimeOffset nextLoginStart, runningSince;
    readonly DateTimeOffset?[] lastRestart = new DateTimeOffset?[Slots];
    bool woke;
    int passesDone;
    string lastSignature = "";

    public IReadOnlyList<HealthAlert> Current => current;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        DateTimeOffset? lastTick = null;
        while (!ct.IsCancellationRequested)
        {
            if (lastTick is { } t && SleptFor(t, DateTimeOffset.UtcNow) is { } slept)
            {
                woke = true;
                string Ist(DateTimeOffset at) => at.ToOffset(TimeSpan.FromMinutes(330)).ToString("HH:mm", CultureInfo.InvariantCulture);
                issues?.Write("watchdog/sleep", "high", $"The PC was asleep from {Ist(t)} to {Ist(DateTimeOffset.UtcNow)} ({(int)slept.TotalMinutes} min); checking every Chrome worker");
            }
            lastTick = DateTimeOffset.UtcNow; // start to start: sleep can begin mid-tick, and a slow tick stays under 2 min
            try { await TickAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogWarning(ex, "Watchdog tick failed."); }
            try { await Task.Delay(TimeSpan.FromSeconds(15), ct); } catch (OperationCanceledException) { break; }
        }
        try { if (loginMonitor is { HasExited: false }) loginMonitor.Kill(); } catch { } // Chrome children survive by design
    }

    /// <summary>The login monitor is about to open Chromes: give it 3 minutes before relaunching any it has not opened yet,
    /// or both open the same worker.</summary>
    void ForgetChromes() { Array.Clear(seen); Array.Clear(misses); }

    /// <summary>How long the PC was suspended between two ticks, or null.</summary>
    public static TimeSpan? SleptFor(DateTimeOffset lastTick, DateTimeOffset now) =>
        now - lastTick > TimeSpan.FromMinutes(2) ? now - lastTick : null;

    /// <summary>Chrome answers but its tabs stay hung after repeated repairs. A restart can lose the TN login, so it
    /// waits for TN to be reachable and runs at most once per 30 minutes per worker.</summary>
    public static bool RestartDue(int failedRepairs, bool tnReachable, DateTimeOffset? lastRestart, DateTimeOffset now) =>
        failedRepairs >= 3 && tnReachable && (lastRestart is not { } at || now - at >= TimeSpan.FromMinutes(30));

    async Task TickAsync(CancellationToken ct)
    {
        var o = options.Value;
        var now = DateTimeOffset.UtcNow;
        var running = monitor.Running;
        if (!running) runningSince = default; else if (runningSince == default) { runningSince = now; ForgetChromes(); }
        if (running && store.Read() is { } st) // keeps counting TN passes while no dashboard is open
        {
            var (done, _) = monitor.Passes.Update(st.RunningSince ?? now, [.. st.Devices.Where(d => !d.OffTn && !d.Untagged).Select(d => st.Status.GetValueOrDefault(d.Imei)?.Tn.LastCheckedAt)], now);
            // A full TN pass just finished: one loop for the report's device timeline.
            if (done > passesDone && done > 0) await journal.AppendLoopAsync(CategoryLoop.Of(st, now), ct);
            passesDone = done;
        }
        var count = Workers.Count(store.Read().Settings);
        var alive = count;
        var network = false;
        if (o.RequireChromeWorkers)
        {
            var up = await Task.WhenAll(Enumerable.Range(0, count).Select(s => Reachable($"http://127.0.0.1:{9323 + s}/json/version", ct, true)));
            alive = up.Count(x => x);
            for (var s = 0; s < count; s++)
            {
                if (up[s]) { seen[s] = true; misses[s] = 0; continue; }
                // Never seen yet: the login monitor may still be opening it, so wait 3 minutes instead of 45 s.
                if (!running || ++misses[s] < (seen[s] ? 3 : 12) || now < retryAfter[s] || recoveries[s] is { IsCompleted: false }) continue;
                retryAfter[s] = now.AddMinutes(2);
                recoveries[s] = RecoverAsync(s, false, ct);
            }
            var net = await Task.WhenAll(new[] { "https://stavlts.tn.gov.in/", ApmBase(o.ApmApiUrl) }.Select(u => Reachable(u, ct, false)));
            network = net.All(x => !x);
            for (var s = 0; s < count; s++)
            {
                // Failures while TN is down, or from a Chrome that is gone, are not this Chrome's fault.
                if (!net[0] || !up[s]) trust.RepairOk(s);
                if (!running || !up[s] || recoveries[s] is { IsCompleted: false } || !RestartDue(trust.FailedRepairs(s), net[0], lastRestart[s], now)) continue;
                lastRestart[s] = now;
                trust.RepairOk(s);
                recoveries[s] = RecoverAsync(s, true, ct);
                break; // one at a time, so a mistake costs one CAPTCHA and not fifteen
            }
            if (woke && !network) // after a wake Wi-Fi can take a while; repairs before that would only fail
            {
                woke = false;
                RestartLoginMonitor();
                trust.ProbeAll();
            }
            // Chrome opens only once monitoring is started (or via Settings > Open Chrome login), never on app startup.
            // Chromes already open (monitoring stopped) still get their login forms filled.
            if (running || alive > 0) await EnsureLoginMonitorAsync(now, ct);
            await ClearSessionIfLoggedInAsync(count, ct);
        }
        var dims = await Reachable("http://127.0.0.1:5187/api/health", ct, true);
        var last = monitor.LastReadingAt ?? (runningSince == default ? null : runningSince);
        DateTimeOffset? since = runningSince == default ? null : runningSince;
        var alerts = Health.Evaluate(running, alive, count, monitor.TnSessionError, monitor.ApmSessionError, last,
            monitor.LastUsefulTnAt, monitor.LastUsefulApmAt, since, monitor.DeviceCount, dims, network, now).ToList();
        if (running)
        {
            if (SleepGuard.OnBattery)
                alerts.Add(new("battery", "critical", "The laptop is running on battery. Connect the charger, or Windows may put it to sleep.", now));
            if (now >= nextSlowCheck) { nextSlowCheck = now.AddMinutes(5); (churnPairs, orphans) = (await ChurnPairsAsync(now, ct), await OrphansAsync(ct)); }
            var stats = ReadingStats.Shared;
            var (tnT, tnE) = stats.Counts(Server.Tn, now.AddMinutes(-5));
            var (apmT, apmE) = stats.Counts(Server.Apm, now.AddMinutes(-12));
            using var me = Process.GetCurrentProcess();
            var mem = (int)(me.WorkingSet64 / (1024 * 1024));
            var snap = store.Read();
            var states = snap.Devices.Select(d => snap.Status.GetValueOrDefault(d.Imei)).Where(d => d is not null).ToList();
            if (Health.TnOutage([.. states.Select(d => d!.Tn.LastDataAt)], [.. states.Select(d => d!.Apm.LastDataAt)], snap.Settings.TnCutoffHours, now) is { } outage)
                alerts.Add(outage);
            alerts.AddRange(Health.Usage(tnT, tnE, apmT, apmE, stats.TabResets(now.AddMinutes(-15)), mem, churnPairs, orphans, now,
                current.Any(c => c.Category == "tn-errors"), current.Any(c => c.Category == "apm-errors")));
        }
        var before = current;
        current = alerts;
        foreach (var a in alerts.Where(a => a.Category != "stopped" && !before.Any(b => b.Category == a.Category)))
            issues?.Write("watchdog/" + a.Category, a.Severity, a.Message, a.Category switch
            {
                "tn-errors" => string.Join('\n', ReadingStats.Shared.TopErrors(Server.Tn, DateTimeOffset.UtcNow.AddMinutes(-5))),
                "apm-errors" => string.Join('\n', ReadingStats.Shared.TopErrors(Server.Apm, DateTimeOffset.UtcNow.AddMinutes(-10))),
                _ => null,
            });
        foreach (var b in before.Where(b => b.Category != "stopped" && !alerts.Any(a => a.Category == b.Category)))
            issues?.Write("watchdog/" + b.Category, "info", "Cleared: " + b.Message);
        var sig = string.Join('|', current.Select(a => a.Category + ":" + a.Severity));
        if (sig != lastSignature)
        {
            lastSignature = sig;
            await journal.AppendWatchdogAsync(new { at = now, kind = "alerts", alive, alerts = current.Select(a => new { a.Category, a.Severity, a.Message }) }, ct);
        }
    }

    /// <summary>Device/category pairs that started or cleared 5+ times in the last 2 hours (flip-flopping).</summary>
    async Task<int> ChurnPairsAsync(DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            var today = JournalStore.IstDay(now);
            var changes = await journal.ReadCategoryChangesAsync(today.AddDays(-1), today, ct);
            return changes.Where(c => c.At >= now.AddHours(-2)).GroupBy(c => (c.Imei, c.Code)).Count(g => g.Count() >= 5);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>TN helper processes (tn_check / tn_keepalive) whose parent server is gone.</summary>
    async Task<int> OrphansAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return 0;
        var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in (string[])["-NoProfile", "-NonInteractive", "-Command",
            "$w=[regex]::Escape((Join-Path $env:APM_IA_ROOT 'workers'));@(Get-CimInstance Win32_Process -Filter \"Name='python.exe'\" | ?{ $_.CommandLine -match ($w+'\\(tn_check|tn_keepalive)') -and -not (Get-Process -Id $_.ParentProcessId -ErrorAction SilentlyContinue) }).Count"])
            psi.ArgumentList.Add(a);
        psi.Environment["APM_IA_ROOT"] = env.ContentRootPath;
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return 0;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var text = await p.StandardOutput.ReadToEndAsync(timeout.Token);
            await p.WaitForExitAsync(timeout.Token);
            return int.TryParse(text.Trim(), out var n) ? n : 0;
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is not OutOfMemoryException) { return 0; }
    }

    static string ApmBase(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Authority) + "/" : url;

    /// <summary>strictOk: need a 2xx. Otherwise any HTTP answer below 500 proves the network path (login pages redirect or 401).</summary>
    async Task<bool> Reachable(string url, CancellationToken ct, bool strictOk)
    {
        try { using var r = await http.GetAsync(url, ct); return strictOk ? r.IsSuccessStatusCode : (int)r.StatusCode < 500; }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    ProcessStartInfo Python(params string[] args)
    {
        var p = new ProcessStartInfo(options.Value.PythonExecutable)
        {
            WorkingDirectory = env.ContentRootPath, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in args) p.ArgumentList.Add(a);
        return p;
    }

    /// <summary>Reads both pipes so the child never blocks; returns the last 2,000 characters of its error output.</summary>
    static Func<string> Drain(Process p)
    {
        var tail = new System.Text.StringBuilder();
        p.OutputDataReceived += (_, _) => { };
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (tail) { tail.AppendLine(e.Data); if (tail.Length > 4000) tail.Remove(0, tail.Length - 2000); }
        };
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        try { p.StandardInput.Close(); } catch { }
        return () => { lock (tail) return IssueLog.Tail(tail.ToString()); };
    }

    async Task RecoverAsync(int slot, bool force, CancellationToken ct)
    {
        try
        {
            using var p = Process.Start(Python([Path.Combine(env.ContentRootPath, "workers", "worker_recovery.py"),
                "--slot", (slot + 1).ToString(CultureInfo.InvariantCulture), "--portal", "tn-suraksha", .. force ? (string[])["--force"] : []])) ?? throw new InvalidOperationException("Could not start worker recovery.");
            var errors = Drain(p);
            await p.WaitForExitAsync(ct);
            await journal.AppendWatchdogAsync(new { at = DateTimeOffset.UtcNow, kind = "worker-recovery", slot, force, exitCode = p.ExitCode }, ct);
            issues?.Write("worker/recovery", p.ExitCode == 0 ? "info" : "high",
                $"Chrome worker {slot + 1} {(force ? "kept hanging" : "stopped responding")}; recovery {(p.ExitCode == 0 ? "relaunched it" : $"failed (exit code {p.ExitCode})")}", p.ExitCode == 0 ? null : errors());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { log.LogWarning(ex, "Chrome worker {Slot} recovery failed.", slot + 1); }
    }

    /// <summary>Applies a new Chrome worker count: the login monitor restarts (and opens any missing worker);
    /// workers beyond the new count are closed. Runs in the background so the settings save returns at once.</summary>
    public void WorkerCountChanged(int before, int after)
    {
        ForgetChromes();
        RestartLoginMonitor();
        for (var slot = after + 1; slot <= before; slot++)
        {
            var n = slot;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var p = Process.Start(Python(Path.Combine(env.ContentRootPath, "workers", "stop_worker_browsers.py"), "--slot", n.ToString(CultureInfo.InvariantCulture)));
                    if (p is null) return;
                    Drain(p); await p.WaitForExitAsync();
                }
                catch (Exception ex) { log.LogWarning(ex, "Could not close Chrome worker {Slot}.", n); }
            });
        }
    }

    /// <summary>Clear data: close every worker Chrome. The login monitor goes first, since it would reopen them;
    /// it restarts with the workers when monitoring is started again.</summary>
    public async Task CloseWorkersAsync(CancellationToken ct)
    {
        RestartLoginMonitor();
        nextLoginStart = DateTimeOffset.UtcNow.AddSeconds(30); // a tick already past its Running check must not respawn it
        if (!options.Value.RequireChromeWorkers) return;
        try
        {
            using var p = Process.Start(Python(Path.Combine(env.ContentRootPath, "workers", "stop_worker_browsers.py")));
            if (p is null) return;
            Drain(p);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(60));
            await p.WaitForExitAsync(limit.Token);
            if (p.ExitCode != 0) issues?.Write("worker/stop", "warning", $"Closing the Chrome workers after Stop failed (exit code {p.ExitCode})");
        }
        catch (Exception ex) { log.LogWarning(ex, "Could not close the Chrome workers after Stop."); }
    }

    /// <summary>Stops the login monitor so the next tick respawns it with freshly saved credentials.</summary>
    public void RestartLoginMonitor()
    {
        nextLoginStart = default;
        killedLoginMonitor = true;
        try { if (loginMonitor is { HasExited: false } p) p.Kill(); } catch { } // Chrome children survive by design
    }

    async Task EnsureLoginMonitorAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (loginMonitor is { HasExited: false } || now < nextLoginStart) return;
        if (loginMonitor is { } old && !killedLoginMonitor)
            issues?.Write("worker/login-monitor", "high", $"The TN login monitor stopped unexpectedly (exit code {old.ExitCode}); restarting it", loginErrors?.Invoke());
        killedLoginMonitor = false;
        loginMonitor?.Dispose(); loginMonitor = null;
        nextLoginStart = now.AddMinutes(1); // a script that dies at once must not respawn every tick
        var start = Python("-u", Path.Combine(env.ContentRootPath, "workers", "launch_login_browser.py"), "tn-suraksha", "both", "--monitor");
        try
        {
            // Credentials go only through the child's environment, never argv or logs.
            foreach (var (key, c) in await vault.ReadAsync(ct))
            {
                var name = key.Replace("-", "_", StringComparison.Ordinal).ToUpperInvariant();
                if (name == "TNSURAKSHA") name = "TN_SURAKSHA";
                start.Environment[$"APM_IA_{name}_USERNAME"] = c.Username;
                start.Environment[$"APM_IA_{name}_PASSWORD"] = c.Password;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogWarning(ex, "Credential read failed; login monitor starts without autofill."); }
        start.Environment["APM_IA_PORTAL_WORKERS"] = Workers.Count(store.Read().Settings).ToString(CultureInfo.InvariantCulture);
        try
        {
            var p = Process.Start(start);
            if (p is null) return;
            // The helper says why it could not fill a login form; those lines (never a password) go to the issue log.
            p.OutputDataReceived += (_, e) => { if (e.Data?.StartsWith("AUTOFILL: ", StringComparison.Ordinal) == true) issues?.Write("worker/autofill", "warning", e.Data[10..]); };
            loginErrors = Drain(p); loginMonitor = p;
            await journal.AppendWatchdogAsync(new { at = now, kind = "login-monitor-started" }, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogWarning(ex, "Could not start the TN login monitor."); }
    }

    async Task ClearSessionIfLoggedInAsync(int count, CancellationToken ct)
    {
        string json;
        try { json = await File.ReadAllTextAsync(Path.Combine(env.ContentRootPath, "data", "profiles", "unified_profile", "login_status.json"), ct); }
        catch (IOException) { json = ""; }
        catch (UnauthorizedAccessException) { json = ""; }
        // A broken slot beyond the configured count is no longer in use: it must not hold the session error.
        foreach (var s in Enumerable.Range(count, Slots - count).Where(trust.Broken)) trust.ClearBroken(s);
        var clear = SlotsLoggedInAgain(json, Enumerable.Range(0, count).Where(trust.Broken));
        foreach (var s in clear) trust.ClearBroken(s);
        // The session error stays until every broken slot is individually logged in again. The error is read
        // before the slots, and cleared only if unchanged, so a slot that breaks meanwhile keeps its new error.
        var error = monitor.TnSessionError;
        var clearError = error is not null && !Enumerable.Range(0, count).Any(trust.Broken)
            && ReferenceEquals(monitor.TnSessionError, error);
        if (clearError) monitor.TnSessionError = null;
        else if (clear.Length > 0 && error is not null && ReferenceEquals(monitor.TnSessionError, error))
            monitor.TnSessionError = TnScheduler.SessionMessage(Enumerable.Range(0, count).Where(trust.Broken)); // still-broken ones only
        if (clear.Length > 0 || clearError)
            await journal.AppendWatchdogAsync(new { at = DateTimeOffset.UtcNow, kind = "tn-session-cleared", slots = clear, errorCleared = clearError }, ct);
    }

    /// <summary>The broken 0-based slots whose own worker is logged in again, per login_status.json's
    /// "workers" map (keys are 1-based worker numbers: {"1": true, ...}). The any-worker "tn" flag is ignored.</summary>
    public static int[] SlotsLoggedInAgain(string loginStatusJson, IEnumerable<int> brokenSlots)
    {
        try
        {
            using var doc = JsonDocument.Parse(loginStatusJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("workers", out var w) || w.ValueKind != JsonValueKind.Object) return [];
            // Only a proven login releases. null (the monitor could not attach) does not: the worker's own repair,
            // every 30 s, replaces a hung tab and releases it.
            return [.. brokenSlots.Where(s => w.TryGetProperty((s + 1).ToString(CultureInfo.InvariantCulture), out var v)
                && v.ValueKind == JsonValueKind.True)];
        }
        catch (JsonException) { return []; }
    }
}

public sealed record ApmHealth(string State, int PerMinute, int RoundMinutes, int Total, int Errors, string? Error)
{
    /// <summary>The APM API over the last 5 minutes: does it answer, and how long is one round of all devices at this rate.
    /// State: waiting, ok, some (some checks failed), failing, unreachable (no answer) or login.</summary>
    public static ApmHealth Of(ReadingStats stats, int devices, DateTimeOffset now)
    {
        var since = now.AddMinutes(-5);
        var (total, errors) = stats.Counts(Server.Apm, since);
        if (total == 0 || stats.First(Server.Apm, since) is not { } first) return new("waiting", 0, 0, 0, 0, null);
        var rate = total / Math.Max(1, (now - first).TotalMinutes);
        var top = stats.TopErrors(Server.Apm, since, 1).FirstOrDefault();
        var error = top?[(top.IndexOf(' ') + 1)..];
        var state = errors * 5 < total ? "ok"
            : error is not null && (error.Contains("HTTP 401") || error.Contains("HTTP 403") || error.Contains("credentials not saved")) ? "login"
            : errors * 10 < total * 9 ? "some"
            : stats.TopErrors(Server.Apm, since, int.MaxValue).All(e => e.Contains("request failed")) ? "unreachable" : "failing";
        return new(state, (int)Math.Round(rate), (int)Math.Ceiling(devices / rate), total, errors, error);
    }
}
