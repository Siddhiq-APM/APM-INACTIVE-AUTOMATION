using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace ApmIa;

/// <summary>In: usable. Login: login form on screen. Dead: expired or blank, even after loading TN again.
/// Unreachable: Chrome did not let the helper attach. Unknown: the helper itself failed or ran out of time.</summary>
public enum TnPage { In, Login, Dead, Unreachable, Unknown }

/// <summary>One page of TN's Vehicle List (1,000 devices) as a walking Chrome has it open.</summary>
public sealed record TnPageRows(int Page, int Pages, IReadOnlyList<string> Imeis);

/// <summary>One helper process walking the Vehicle List in a worker's Chrome. At most one call at a time; every call has a
/// 120 s limit, after which the helper is stopped and the call fails. Dispose it before anything else uses that Chrome.</summary>
public interface ITnWalk : IAsyncDisposable
{
    /// <summary>Lists the given page (rows move between loads); null when TN could not be read.</summary>
    Task<TnPageRows?> OpenAsync(int page, CancellationToken ct);
    /// <summary>Checks one device on the open page. Never throws: a failure is a TnRaw with Ok false.</summary>
    Task<TnRaw> CheckAsync(string imei, CancellationToken ct);
}

/// <summary>The walk of a runner that cannot walk: every call fails, so the slot goes back to searching.</summary>
sealed class NoWalk : ITnWalk
{
    public static readonly NoWalk Instance = new();
    public Task<TnPageRows?> OpenAsync(int page, CancellationToken ct) => Task.FromResult<TnPageRows?>(null);
    public Task<TnRaw> CheckAsync(string imei, CancellationToken ct) => Task.FromResult(new TnRaw(imei, false, false, false, null, null, null, null, "walking is not supported", 0));
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public interface ITnRunner
{
    Task<ITnWalk> OpenWalkAsync(int slot, CancellationToken ct) => Task.FromResult<ITnWalk>(NoWalk.Instance);
    Task<TnRaw> CheckAsync(string imei, int slot, CancellationToken ct);
    Task<TnPage> KeepAliveAsync(int slot, CancellationToken ct);
    /// <summary>Reads TN's "vehicles" list. Never throws: a failure is a table with Ok false.</summary>
    Task<TnTable> ReadTableAsync(int slot, string what, CancellationToken ct) =>
        Task.FromResult(new TnTable(false, false, "not supported", 0, null, []));
}

/// <summary>Runs the Python TN workers (0-based slot). Worker failures never throw; they come back as ok:false.</summary>
public sealed class TnRunner(IOptions<MonitorOptions> options, IWebHostEnvironment env) : ITnRunner
{
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);
    string CheckScript => Path.GetFullPath(options.Value.TnWorkerScript, env.ContentRootPath);

    public async Task<TnRaw> CheckAsync(string imei, int slot, CancellationToken ct)
    {
        TnRaw Fail(string error) => new(imei, false, false, false, null, null, null, null, error, 0);
        var (line, error) = await RunAsync(CheckScript, [imei, slot.ToString(CultureInfo.InvariantCulture)], ct);
        if (line is null) return Fail(error!);
        try
        {
            var raw = JsonSerializer.Deserialize<TnRaw>(line, Web);
            return raw is not null && raw.Imei == imei ? raw : Fail("malformed worker output");
        }
        catch (JsonException) { return Fail("malformed worker output"); }
    }

    public Task<ITnWalk> OpenWalkAsync(int slot, CancellationToken ct)
    {
        var script = Path.Combine(Path.GetDirectoryName(CheckScript)!, "tn_walk.py");
        var psi = new ProcessStartInfo(options.Value.PythonExecutable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false), WorkingDirectory = Path.GetDirectoryName(script)!
        };
        foreach (var a in (string[])["-B", "-u", script, slot.ToString(CultureInfo.InvariantCulture)]) psi.ArgumentList.Add(a);
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        try { return Task.FromResult<ITnWalk>(new TnWalk(Process.Start(psi) ?? throw new InvalidOperationException("no process"))); }
        catch (Exception e)
        {
            IssueLog.Current?.Write("worker/tn_walk", "warning", $"Python worker tn_walk.py could not start: {e.GetType().Name}");
            return Task.FromResult<ITnWalk>(NoWalk.Instance);
        }
    }

    public async Task<TnTable> ReadTableAsync(int slot, string what, CancellationToken ct)
    {
        TnTable Fail(string error) => new(false, false, error, 0, null, []);
        var script = Path.Combine(Path.GetDirectoryName(CheckScript)!, "tn_list.py");
        // One Chrome reads the whole list by IMEI prefix in about 45 minutes (18 Dec trial); the report takes a minute.
        var (line, error) = await RunAsync(script, [slot.ToString(CultureInfo.InvariantCulture), what], ct,
            what == "vehicles" ? TimeSpan.FromMinutes(120) : TimeSpan.FromMinutes(5));
        if (line is null) return Fail(error!);
        try { return JsonSerializer.Deserialize<TnTable>(line, Web) ?? Fail("malformed worker output"); }
        catch (JsonException) { return Fail("malformed worker output"); }
    }

    public async Task<TnPage> KeepAliveAsync(int slot, CancellationToken ct)
    {
        var script = Path.Combine(Path.GetDirectoryName(CheckScript)!, "tn_keepalive.py");
        var (line, _) = await RunAsync(script, [slot.ToString(CultureInfo.InvariantCulture)], ct);
        if (line is null) return TnPage.Unknown;
        try
        {
            using var doc = JsonDocument.Parse(line);
            bool Is(string name) => doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !Is("attached")) return TnPage.Unreachable;
            return Is("ok") ? TnPage.In : Is("notAuthenticated") ? TnPage.Login : TnPage.Dead;
        }
        catch (JsonException) { return TnPage.Unknown; }
    }

    async Task<(string? LastLine, string? Error)> RunAsync(string script, string[] args, CancellationToken ct, TimeSpan? limit = null)
    {
        var allowed = limit ?? Timeout;
        var psi = new ProcessStartInfo(options.Value.PythonExecutable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = Path.GetDirectoryName(script)!
        };
        foreach (var a in (string[])["-B", "-u", script, .. args]) psi.ArgumentList.Add(a);
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        using var p = new Process { StartInfo = psi };
        try { p.Start(); }
        catch (Exception e) { return (null, $"worker start failed: {e.GetType().Name}"); }
        var stdout = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = p.StandardError.ReadToEndAsync(CancellationToken.None); // drained so the worker never blocks on a full pipe
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(allowed);
        try
        {
            await p.WaitForExitAsync(timeout.Token);
            var last = (await stdout.WaitAsync(timeout.Token)).Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
            if (last is null || p.ExitCode != 0)
                IssueLog.Current?.Write("worker/" + Path.GetFileNameWithoutExtension(script), "warning",
                    $"Python worker {Path.GetFileName(script)} {(last is null ? "produced no output" : "exited with an error")} (exit code {p.ExitCode})",
                    IssueLog.Tail(await stderr.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)));
            return last is null ? (null, "worker produced no output") : (last, null);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch (Exception) { }
            ct.ThrowIfCancellationRequested();
            IssueLog.Current?.Write("worker/" + Path.GetFileNameWithoutExtension(script), "warning",
                $"Python worker {Path.GetFileName(script)} did not finish within {allowed.TotalSeconds:0} s and was stopped");
            return (null, "timeout");
        }
    }
}

/// <summary>The JSON-lines conversation with tn_walk.py. A helper that does not answer in time is killed, and every later
/// call fails fast: the scheduler then closes this walk and, if it keeps failing, goes back to searching.</summary>
sealed class TnWalk : ITnWalk
{
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(120);
    readonly Process p;
    readonly Task<string> stderr;
    bool dead;

    public TnWalk(Process process) { p = process; stderr = p.StandardError.ReadToEndAsync(); } // drained: a full pipe would block the helper

    async Task<string?> AskAsync(string line, CancellationToken ct)
    {
        if (dead) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit);
        try
        {
            await p.StandardInput.WriteLineAsync(line.AsMemory(), limit.Token);
            await p.StandardInput.FlushAsync(limit.Token);
            var answer = await p.StandardOutput.ReadLineAsync(limit.Token);
            if (answer is null) Stop("exited");
            return answer;
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException)
        {
            Stop(ct.IsCancellationRequested ? "cancelled" : "gave no answer in " + Limit.TotalSeconds + " s");
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    void Stop(string why)
    {
        if (dead) return;
        dead = true;
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (Exception) { }
        if (why != "cancelled") IssueLog.Current?.Write("worker/tn_walk", "warning", $"Python worker tn_walk.py {why} and was stopped");
    }

    public async Task<TnPageRows?> OpenAsync(int page, CancellationToken ct)
    {
        var answer = await AskAsync(JsonSerializer.Serialize(new { open = page }), ct);
        if (answer is null) return null;
        try
        {
            var r = JsonSerializer.Deserialize<WalkPage>(answer, Web);
            return r is { Imeis.Count: > 0 } ? new TnPageRows(r.Page, r.Pages, r.Imeis) : null;
        }
        catch (JsonException) { return null; }
    }

    sealed record WalkPage(int Page, int Pages, List<string> Imeis);

    public async Task<TnRaw> CheckAsync(string imei, CancellationToken ct)
    {
        TnRaw Fail(string error) => new(imei, false, false, false, null, null, null, null, error, 0);
        var answer = await AskAsync(JsonSerializer.Serialize(new { check = imei }), ct);
        if (answer is null) return Fail(dead ? "walk helper stopped" : "no answer");
        try
        {
            var raw = JsonSerializer.Deserialize<TnRaw>(answer, Web);
            return raw is not null && raw.Imei == imei ? raw : Fail("malformed worker output");
        }
        catch (JsonException) { return Fail("malformed worker output"); }
    }

    public async ValueTask DisposeAsync()
    {
        try { p.StandardInput.Close(); } catch (Exception) { } // end of input = the helper leaves its Chrome tab and exits
        try { await p.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token); }
        catch (OperationCanceledException) { Stop("did not exit"); }
        p.Dispose();
    }
}
