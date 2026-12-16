using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace ApmIa;

/// <summary>In: usable. Login: login form on screen. Dead: expired or blank, even after loading TN again.
/// Unreachable: Chrome did not let the helper attach. Unknown: the helper itself failed or ran out of time.</summary>
public enum TnPage { In, Login, Dead, Unreachable, Unknown }

public interface ITnRunner
{
    Task<TnRaw> CheckAsync(string imei, int slot, CancellationToken ct);
    Task<TnPage> KeepAliveAsync(int slot, CancellationToken ct);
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

    async Task<(string? LastLine, string? Error)> RunAsync(string script, string[] args, CancellationToken ct)
    {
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
        timeout.CancelAfter(Timeout);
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
                $"Python worker {Path.GetFileName(script)} did not finish within {Timeout.TotalSeconds:0} s and was stopped");
            return (null, "timeout");
        }
    }
}
