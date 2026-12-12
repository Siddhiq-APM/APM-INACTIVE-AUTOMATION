using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace ApmIa;

public sealed record ApmLogRow(DateTimeOffset LogAt, string Data);
public sealed record ApmResult(bool Ok, int? HttpStatus, string? Error, DateTimeOffset? LatestDataAt, IReadOnlyList<ApmLogRow> Logs);

public sealed class ApmClient(HttpClient http, CredentialVault vault, IOptions<MonitorOptions> options) : IApmEvidenceSource
{
    const int MaxBytes = 32 * 1024 * 1024;
    static ApmResult Fail(string error, int? status = null) => new(false, status, error, null, []);

    public async Task<ApmResult> GetAsync(string imei, DateTimeOffset from, DateTimeOffset to, bool includeLogs, CancellationToken ct)
    {
        try
        {
            var creds = await vault.ReadAsync(ct);
            if (!creds.TryGetValue("apmconnect", out var c) || string.IsNullOrEmpty(c.Username) || string.IsNullOrEmpty(c.Password))
                return Fail("APM credentials not saved");
            if (from > to) from = to.AddHours(-1);
            static string Z(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            var body = JsonSerializer.Serialize(new { username = c.Username, password = c.Password, imei, isLogNeeded = includeLogs, fromDate = Z(from), toDate = Z(to) });
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            using var req = new HttpRequestMessage(HttpMethod.Post, options.Value.ApmApiUrl) { Content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue("application/json")) };
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            await using var stream = await resp.Content.ReadAsStreamAsync(timeout.Token);
            using var ms = new MemoryStream();
            var buf = new byte[81920];
            int n;
            while (ms.Length < MaxBytes && (n = await stream.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, MaxBytes - ms.Length)), timeout.Token)) > 0)
                ms.Write(buf, 0, n);
            return Parse((int)resp.StatusCode, Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        // Only the exception type is reported: messages could echo request details.
        catch (Exception e) { return Fail($"APM details API request failed: {e.GetType().Name}."); }
    }

    public static ApmResult Parse(int httpStatus, string body)
    {
        if (httpStatus is < 200 or > 299) return Fail($"APM details API returned HTTP {httpStatus}.", httpStatus);
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Fail("APM details API returned invalid JSON.", httpStatus);
            if (root.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.False)
            {
                var msg = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                if (msg?.Length > 200) msg = msg[..200];
                return Fail("APM details API reported failure." + (string.IsNullOrWhiteSpace(msg) ? "" : " " + msg), httpStatus);
            }
            if (!new[] { "device", "item1", "item2", "logs" }.Any(k => root.TryGetProperty(k, out _)))
                return Fail("APM details API returned an unrecognised response.", httpStatus);
            var logs = new List<ApmLogRow>();
            if (root.TryGetProperty("logs", out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var row in arr.EnumerateArray())
                    if (Time(row, "logAt") is { } t)
                        logs.Add(new(t, row.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString()! : ""));
            logs.Sort((a, b) => b.LogAt.CompareTo(a.LogAt));
            var times = logs.Select(l => (DateTimeOffset?)l.LogAt).ToList();
            times.Add(Time(root, "device", "lastData"));
            times.Add(Time(root, "item1", "deviceTime"));
            times.Add(Time(root, "item2", "deviceDate"));
            return new(true, httpStatus, null, times.Max(), logs);
        }
        catch (JsonException) { return Fail("APM details API returned invalid JSON.", httpStatus); }
    }

    static DateTimeOffset? Time(JsonElement e, params string[] path)
    {
        foreach (var p in path)
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e)) return null;
        if (e.ValueKind != JsonValueKind.String) return null;
        var s = e.GetString();
        // Offset-less timestamps are treated as UTC (live check deferred to Task 14).
        return string.IsNullOrEmpty(s) || s.StartsWith("0001-") ||
            !DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? null : t;
    }
}

public static class ApmSchedule
{
    public static IReadOnlyList<string> Due(IReadOnlyList<string> imeis, IReadOnlyDictionary<string, DateTimeOffset?> lastChecked,
        DateTimeOffset now, DateTimeOffset startedAt, TimeSpan interval)
    {
        var due = new List<string>();
        for (var i = 0; i < imeis.Count; i++)
        {
            var at = lastChecked.TryGetValue(imeis[i], out var last) && last is not null
                ? last.Value + interval
                : startedAt + interval * i / imeis.Count;
            if (at <= now) due.Add(imeis[i]);
        }
        return due;
    }
}
