using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace ApmIa;

public sealed record ApmLogRow(DateTimeOffset LogAt, string Data);
public sealed record ApmResult(bool Ok, int? HttpStatus, string? Error, DateTimeOffset? LatestDataAt, IReadOnlyList<ApmLogRow> Logs,
    DeviceInfo? Live = null, string? Json = null);

public sealed class ApmClient(HttpClient http, CredentialVault vault, IOptions<MonitorOptions> options) : IApmEvidenceSource
{
    const int MaxBytes = 32 * 1024 * 1024;
    static ApmResult Fail(string error, int? status = null) => new(false, status, error, null, []);

    /// <summary>The error for an IMEI that a several-IMEI answer does not mention.</summary>
    public const string LeftOut = "APM left this IMEI out of its answer.";

    public async Task<ApmResult> GetAsync(string imei, DateTimeOffset from, DateTimeOffset to, bool includeLogs, CancellationToken ct) =>
        (await SendAsync([imei], from, to, includeLogs, false, ct))[imei];

    /// <summary>One request for several IMEIs, one result each. An IMEI the answer leaves out, and every IMEI of a
    /// refused request (one bad IMEI may have caused it), is asked for once on its own.</summary>
    public async Task<IReadOnlyDictionary<string, ApmResult>> GetManyAsync(IReadOnlyList<string> imeis, DateTimeOffset from, DateTimeOffset to, bool includeLogs, bool details, CancellationToken ct)
    {
        var all = new Dictionary<string, ApmResult>(await SendAsync(imeis, from, to, includeLogs, details, ct));
        if (imeis.Count > 1)
            foreach (var imei in imeis)
                if (all[imei] is { Ok: false } r && (r.Error == LeftOut || r.HttpStatus is 400 or 404 or 413 or 422))
                    all[imei] = (await SendAsync([imei], from, to, includeLogs, details, ct))[imei];
        return all;
    }

    async Task<IReadOnlyDictionary<string, ApmResult>> SendAsync(IReadOnlyList<string> imeis, DateTimeOffset from, DateTimeOffset to, bool includeLogs, bool details, CancellationToken ct)
    {
        try
        {
            var creds = await vault.ReadAsync(ct);
            if (!creds.TryGetValue("apmconnect", out var c) || string.IsNullOrEmpty(c.Username) || string.IsNullOrEmpty(c.Password))
                return All(imeis, Fail("APM credentials not saved"));
            if (from > to) from = to.AddHours(-1);
            // APM compares the window against its India wall-clock log times digit by digit, so the window is sent as IST digits.
            static string Z(DateTimeOffset t) => t.ToOffset(IstOffset).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            var body = JsonSerializer.Serialize(new { username = c.Username, password = c.Password, imeis, imei = imeis[0], isLogNeeded = includeLogs,
                isFirmwareNeeded = details, isMCUNeeded = details, fromDate = Z(from), toDate = Z(to) });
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
            return ParseMany((int)resp.StatusCode, Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length), imeis, details);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        // Only the exception type is reported: messages could echo request details.
        catch (Exception e) { return All(imeis, Fail($"APM details API request failed: {e.GetType().Name}.")); }
    }

    static IReadOnlyDictionary<string, ApmResult> All(IReadOnlyList<string> imeis, ApmResult r) => imeis.ToDictionary(i => i, _ => r);

    public static ApmResult Parse(int httpStatus, string body) => ParseMany(httpStatus, body, [""])[""];

    /// <summary>One result per asked IMEI, matched by IMEI and never by position. Reads the devices[] answer (17 Dec)
    /// and the older one that is a single device.</summary>
    public static IReadOnlyDictionary<string, ApmResult> ParseMany(int httpStatus, string body, IReadOnlyList<string> imeis, bool keepJson = false)
    {
        if (httpStatus is < 200 or > 299) return All(imeis, Fail($"APM details API returned HTTP {httpStatus}.", httpStatus));
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return All(imeis, Fail("APM details API returned invalid JSON.", httpStatus));
            if (root.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.False)
            {
                var msg = Text(root, "message");
                if (msg?.Length > 200) msg = msg[..200];
                return All(imeis, Fail("APM details API reported failure." + (string.IsNullOrWhiteSpace(msg) ? "" : " " + msg), httpStatus));
            }
            var found = new Dictionary<string, ApmResult>();
            if (root.TryGetProperty("devices", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in list.EnumerateArray())
                    if (Text(d, "imei") is { } imei)
                        found[imei] = d.TryGetProperty("found", out var f) && f.ValueKind == JsonValueKind.False
                            ? new(true, httpStatus, null, null, []) : ParseDevice(d, httpStatus, keepJson); // unknown IMEI: no data, not a failed check
            }
            else if (!Shape.Any(k => root.TryGetProperty(k, out _)))
                return All(imeis, Fail("APM details API returned an unrecognised response.", httpStatus));
            else if ((imeis.Count == 1 ? imeis[0] : Text(root, "device", "imei") ?? Text(root, "item1", "imei")) is { } only)
                found[only] = ParseDevice(root, httpStatus, keepJson);
            return imeis.ToDictionary(i => i, i => found.GetValueOrDefault(i) ?? Fail(LeftOut, httpStatus));
        }
        catch (JsonException) { return All(imeis, Fail("APM details API returned invalid JSON.", httpStatus)); }
    }

    static readonly string[] Shape = ["device", "item1", "item2", "logs"];

    /// <summary>keepJson only for a details read: the text holds the owner's data and, with logs, can be many MB.</summary>
    static ApmResult ParseDevice(JsonElement e, int httpStatus, bool keepJson)
    {
        var logs = new List<ApmLogRow>();
        if (e.TryGetProperty("logs", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var row in arr.EnumerateArray())
                if (Time(row, "logAt") is { } t) logs.Add(new(t, Text(row, "data") ?? ""));
        logs.Sort((a, b) => b.LogAt.CompareTo(a.LogAt));
        var times = logs.Select(l => (DateTimeOffset?)l.LogAt).ToList();
        times.Add(Time(e, "device", "lastData"));
        times.Add(Time(e, "item1", "deviceTime"));
        // deviceDate is only a day (midnight): it must never beat a real time, or an old device looks live after midnight.
        return new(true, httpStatus, null, times.Max() ?? Day(e), logs, LiveOf(e), keepJson ? e.GetRawText() : null);
    }

    /// <summary>deviceDate names only the day of the last data. Used once that day is over by more than the longest cut-off
    /// (24 h), when the device is surely offline; before that nobody can tell, so there is no time (Unknown).</summary>
    static DateTimeOffset? Day(JsonElement e) => Time(e, "item2", "deviceDate") is { } d && d.AddDays(2) < DateTimeOffset.UtcNow ? d : null;

    /// <summary>item1: the values APM shows for the device now. Its satellite count is 0 even with a GPS fix, so it is left out.</summary>
    static DeviceInfo? LiveOf(JsonElement e)
    {
        if (Time(e, "item1", "deviceTime") is not { } at) return null;
        double? Num(string name) => At(e, "item1", name) is { ValueKind: JsonValueKind.Number } v && double.IsFinite(v.GetDouble()) ? v.GetDouble() : null;
        double? main = Num("mainPowerStatus"), battery = Num("internalBatteryVoltage");
        if (main == 0 && battery == 0) main = battery = null; // a device with neither could not report: not filled in
        bool? Flag(string name) => At(e, "item1", name)?.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
        var fix = Flag("isGPSFixed");
        return new(at, (int?)Num("gsmSignalStrength"), main, battery, null, null, fix,
            Ignition: Flag("ignitionStatus"), Speed: Num("speed"), VehicleStatus: Text(e, "item1", "vehicleStatusString"));
    }

    static JsonElement? At(JsonElement e, params string[] path)
    {
        foreach (var p in path)
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e)) return null;
        return e;
    }

    static string? Text(JsonElement e, params string[] path) => At(e, path) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    static DateTimeOffset? Time(JsonElement e, params string[] path)
    {
        var s = Text(e, path);
        // APM writes India wall-clock digits (confirmed 22 Dec 2026 against the packet's own UTC time and the portal), whatever label follows them.
        // So the digits are taken as IST and the label is ignored.
        return string.IsNullOrEmpty(s) || s.StartsWith("0001-") ||
            !DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? null : new DateTimeOffset(t.DateTime, IstOffset).ToUniversalTime();
    }

    static readonly TimeSpan IstOffset = TimeSpan.FromMinutes(330);
}

public static class ApmSchedule
{
    /// <summary>The devices due now: those in <paramref name="first"/> (new ones) in front, then the longest unchecked, at most
    /// <paramref name="max"/>, so a round of 12,289 devices is a steady stream and not one enormous tick.</summary>
    public static IReadOnlyList<string> Due(IReadOnlyList<string> imeis, IReadOnlyDictionary<string, DateTimeOffset?> lastChecked,
        DateTimeOffset now, DateTimeOffset startedAt, TimeSpan interval, IReadOnlySet<string>? first = null, int max = 400)
    {
        var due = new List<(string Imei, DateTimeOffset Since, int Index)>();
        for (var i = 0; i < imeis.Count; i++)
        {
            var seen = lastChecked.TryGetValue(imeis[i], out var last) && last is not null;
            var at = seen ? last!.Value + interval : startedAt + interval * i / imeis.Count;
            if (at <= now) due.Add((imeis[i], seen ? last!.Value : DateTimeOffset.MinValue, i));
        }
        return [.. due.OrderBy(d => first?.Contains(d.Imei) == true ? 0 : 1).ThenBy(d => d.Since).ThenBy(d => d.Index).Take(max).Select(d => d.Imei)];
    }
}
