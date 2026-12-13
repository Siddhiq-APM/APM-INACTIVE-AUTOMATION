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

    /// <summary>Minutes without a usable result, or null while within the 15-minute allowance.</summary>
    static int? Starved(DateTimeOffset? lastUseful, DateTimeOffset? runningSince, DateTimeOffset now)
    {
        var since = lastUseful is { } u && (runningSince is not { } r || u > r) ? u : runningSince;
        return since is { } t && now - t > UsefulStall ? (int)(now - t).TotalMinutes : null;
    }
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
    DateTimeOffset nextLoginStart, runningSince;
    string lastSignature = "";

    public IReadOnlyList<HealthAlert> Current => current;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await TickAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogWarning(ex, "Watchdog tick failed."); }
            try { await Task.Delay(TimeSpan.FromSeconds(15), ct); } catch (OperationCanceledException) { break; }
        }
        try { if (loginMonitor is { HasExited: false }) loginMonitor.Kill(); } catch { } // Chrome children survive by design
    }

    async Task TickAsync(CancellationToken ct)
    {
        var o = options.Value;
        var now = DateTimeOffset.UtcNow;
        var running = monitor.Running;
        if (!running) runningSince = default; else if (runningSince == default) runningSince = now;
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
                if (!running || !seen[s] || ++misses[s] < 3 || now < retryAfter[s] || recoveries[s] is { IsCompleted: false }) continue;
                retryAfter[s] = now.AddMinutes(2);
                recoveries[s] = RecoverAsync(s, ct);
            }
            var net = await Task.WhenAll(new[] { "https://stavlts.tn.gov.in/", ApmBase(o.ApmApiUrl) }.Select(u => Reachable(u, ct, false)));
            network = net.All(x => !x);
            // Chrome opens only once monitoring is started (or via Settings > Open Chrome login), never on app startup.
            if (running) await EnsureLoginMonitorAsync(now, ct);
            await ClearSessionIfLoggedInAsync(count, ct);
        }
        var dims = await Reachable("http://127.0.0.1:5187/api/health", ct, true);
        var last = monitor.LastReadingAt ?? (runningSince == default ? null : runningSince);
        DateTimeOffset? since = runningSince == default ? null : runningSince;
        current = Health.Evaluate(running, alive, count, monitor.TnSessionError, monitor.ApmSessionError, last,
            monitor.LastUsefulTnAt, monitor.LastUsefulApmAt, since, monitor.DeviceCount, dims, network, now);
        var sig = string.Join('|', current.Select(a => a.Category + ":" + a.Severity));
        if (sig != lastSignature)
        {
            lastSignature = sig;
            await journal.AppendWatchdogAsync(new { at = now, kind = "alerts", alive, alerts = current.Select(a => new { a.Category, a.Severity, a.Message }) }, ct);
        }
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

    static void Drain(Process p)
    {
        p.OutputDataReceived += (_, _) => { }; p.ErrorDataReceived += (_, _) => { };
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        try { p.StandardInput.Close(); } catch { }
    }

    async Task RecoverAsync(int slot, CancellationToken ct)
    {
        try
        {
            using var p = Process.Start(Python(Path.Combine(env.ContentRootPath, "workers", "worker_recovery.py"),
                "--slot", (slot + 1).ToString(), "--portal", "tn-suraksha")) ?? throw new InvalidOperationException("Could not start worker recovery.");
            Drain(p);
            await p.WaitForExitAsync(ct);
            await journal.AppendWatchdogAsync(new { at = DateTimeOffset.UtcNow, kind = "worker-recovery", slot, exitCode = p.ExitCode }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { log.LogWarning(ex, "Chrome worker {Slot} recovery failed.", slot + 1); }
    }

    /// <summary>Applies a new Chrome worker count: the login monitor restarts (and opens any missing worker);
    /// workers beyond the new count are closed. Runs in the background so the settings save returns at once.</summary>
    public void WorkerCountChanged(int before, int after)
    {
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

    /// <summary>Stops the login monitor so the next tick respawns it with freshly saved credentials.</summary>
    public void RestartLoginMonitor()
    {
        nextLoginStart = default;
        try { if (loginMonitor is { HasExited: false } p) p.Kill(); } catch { } // Chrome children survive by design
    }

    async Task EnsureLoginMonitorAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (loginMonitor is { HasExited: false } || now < nextLoginStart) return;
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
            Drain(p); loginMonitor = p;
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
            return [.. brokenSlots.Where(s => w.TryGetProperty((s + 1).ToString(CultureInfo.InvariantCulture), out var v) && v.ValueKind == JsonValueKind.True)];
        }
        catch (JsonException) { return []; }
    }
}
