using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace ApmIa;

/// <summary>Summary workbook and logs ZIP. All times are shown in IST.</summary>
public static class Reports
{
    static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    static string Time(DateTimeOffset t) => t.ToOffset(Ist).ToString("dd MMM yyyy HH:mm", CultureInfo.InvariantCulture);
    static string Span(TimeSpan d) => $"{(int)d.TotalHours}h {d.Minutes}m";
    static string Day(DateOnly d) => d.ToString("dd MMM yyyy", CultureInfo.InvariantCulture);
    static string N(int n) => n.ToString(CultureInfo.InvariantCulture);
    static string Dir(Status s) => s == Status.Inactive ? "INACTIVE" : "ACTIVE";
    static string Srv(Server s) => s == Server.Tn ? "TN" : "APM";
    // The flagged findings, e.g. "Main power: DISCONNECTED (0 V); Signal: WEAK, CSQ 7 (below 10)".
    static string Issues(MonitorEvent e) => string.Join("; ", (e.Findings ?? []).Where(f => f.Problem).Select(f => $"{f.Item}: {f.Value}"));
    static string Num(double? v) => v is { } x ? x.ToString("0.##", CultureInfo.InvariantCulture) : "";

    public static byte[] Summary(IReadOnlyList<MonitorEvent> rangeEvents, IReadOnlyList<MonitorEvent> history,
        AppState state, DateOnly from, DateOnly to, DateOnly todayIst, IReadOnlyList<CategoryChange>? catChanges = null)
    {
        int Distinct(Server s, Status d) => rangeEvents.Where(e => e.Server == s && e.Direction == d).Select(e => e.Imei).Distinct().Count();
        var vehicles = state.Devices.ToDictionary(d => d.Imei, d => d.Vehicle);
        var ordered = history.OrderBy(e => e.ConfirmedAt).ToList();

        // Currently offline: live state for today, else a replay of history to the end of `to`.
        var offline = new List<(string Imei, string Vehicle, Server Server, DateTimeOffset? Since, string Reason)>();
        string LastInactiveReason(string imei, Server sv) => ordered.LastOrDefault(e => e.Imei == imei && e.Server == sv && e.Direction == Status.Inactive)?.PrimaryReason
            ?? "Already offline when monitoring started";
        if (to == todayIst)
        {
            foreach (var d in state.Devices)
            {
                if (!state.Status.TryGetValue(d.Imei, out var ds)) continue;
                foreach (var (sv, ss) in new[] { (Server.Tn, ds.Tn), (Server.Apm, ds.Apm) })
                    if (ss.Confirmed == Status.Inactive)
                        offline.Add((d.Imei, d.Vehicle, sv, ss.Since ?? ss.LastDataAt, LastInactiveReason(d.Imei, sv)));
            }
        }
        else
        {
            foreach (var g in ordered.Where(e => JournalStore.IstDay(e.ConfirmedAt) <= to).GroupBy(e => (e.Imei, e.Server)))
                if (g.Last() is { Direction: Status.Inactive } last)
                    offline.Add((last.Imei, vehicles.GetValueOrDefault(last.Imei) ?? last.Vehicle, last.Server, last.LastDataAt, last.PrimaryReason));
        }

        var summary = new List<string[]>
        {
            new[] { "Summary", "Value" },
            new[] { "Period", from == to ? Day(from) : $"{Day(from)} to {Day(to)}" },
            new[] { "Devices monitored", N(state.Devices.Count) },
            new[] { "TN went offline", N(Distinct(Server.Tn, Status.Inactive)) },
            new[] { "TN came online", N(Distinct(Server.Tn, Status.Active)) },
            new[] { "APM went offline", N(Distinct(Server.Apm, Status.Inactive)) },
            new[] { "APM came online", N(Distinct(Server.Apm, Status.Active)) },
            new[] { "Still offline at end of period (TN)", N(offline.Count(o => o.Server == Server.Tn)) },
            new[] { "Still offline at end of period (APM)", N(offline.Count(o => o.Server == Server.Apm)) },
        };
        summary.Add(["", ""]);
        summary.Add(["Devices by category (now)", "Count"]);
        summary.AddRange(Categories.All.Select(c => new[] { $"{c.Code} {c.Title}", N(state.Devices.Count(d => state.Categories.GetValueOrDefault(d.Imei)?.ContainsKey(c.Code) == true)) }));
        summary.Add(["", ""]);
        summary.Add(["Top reasons", "Count"]);
        summary.AddRange(rangeEvents.GroupBy(e => e.PrimaryReason).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new[] { g.Key, N(g.Count()) }));

        var offRows = new List<string[]> { new[] { "Time detected (IST)", "IMEI", "Vehicle", "Server", "Last data at (IST)", "Last data is estimated", "Likely reason", "Issues found", "Supporting reasons", "Stayed offline for" } };
        foreach (var e in rangeEvents.Where(e => e.Direction == Status.Inactive).OrderBy(e => e.DetectedAt))
        {
            var next = ordered.FirstOrDefault(a => a.Imei == e.Imei && a.Server == e.Server && a.Direction == Status.Active && a.ConfirmedAt > e.ConfirmedAt);
            offRows.Add([Time(e.DetectedAt), e.Imei, e.Vehicle, Srv(e.Server), Time(e.LastDataAt),
                string.Equals(e.LastDataSource, Srv(e.Server), StringComparison.OrdinalIgnoreCase) ? "No" : "Yes",
                e.PrimaryReason, Issues(e), string.Join("; ", e.SupportingReasons),
                // The data gap: last data before going offline to the first data after coming back.
                next is null ? "Still offline" : Span(next.LastDataAt - e.LastDataAt)]);
        }

        var onRows = new List<string[]> { new[] { "Time detected (IST)", "IMEI", "Vehicle", "Server", "Was offline for", "Offline since (IST)", "Likely reason", "Issues found" } };
        foreach (var e in rangeEvents.Where(e => e.Direction == Status.Active).OrderBy(e => e.DetectedAt))
        {
            var was = e.DurationOfPreviousState;
            if (was is null && ordered.LastOrDefault(p => p.Imei == e.Imei && p.Server == e.Server && p.Direction == Status.Inactive && p.ConfirmedAt < e.ConfirmedAt) is { } prev)
                was = e.DetectedAt - prev.DetectedAt;
            onRows.Add([Time(e.DetectedAt), e.Imei, e.Vehicle, Srv(e.Server), was is { } w ? Span(w) : "",
                e.PreviousStatusSince is { } ps ? Time(ps) : "", e.PrimaryReason, Issues(e)]);
        }

        var curRows = new List<string[]> { new[] { "IMEI", "Vehicle", "Server", "Offline since (IST)", "Likely reason",
            "Other server", "APM packet at (IST)", "CSQ", "Main power (V)", "Internal battery (V)", "SIM", "Firmware", "Categories now" } };
        curRows.AddRange(offline.OrderBy(o => o.Imei, StringComparer.Ordinal).ThenBy(o => o.Server).Select(o =>
        {
            var ds = state.Status.GetValueOrDefault(o.Imei);
            var other = ds is null ? "" : o.Server == Server.Tn ? $"APM {ds.Apm.Confirmed}" : $"TN {ds.Tn.Confirmed}";
            var i = state.Info.GetValueOrDefault(o.Imei);
            return new[] { o.Imei, o.Vehicle, Srv(o.Server), o.Since is { } s ? Time(s) : "", o.Reason, other,
                i is null ? "" : Time(i.At), i?.Csq is { } c ? N(c) : "", Num(i?.MainVolts), Num(i?.BatteryVolts), i?.Sim ?? "", i?.Firmware ?? "", CatsNow(state, o.Imei) };
        }));

        // Every category start/clear in the period, oldest first; a start still open says "ongoing".
        var catRows = new List<string[]> { new[] { "Time (IST)", "IMEI", "Vehicle", "Code", "Category", "Change", "Period started (IST)", "Lasted", "Evidence" } };
        foreach (var c in (catChanges ?? []).OrderBy(c => c.At))
        {
            var open = c.Change == "Started" && state.Categories.GetValueOrDefault(c.Imei)?.GetValueOrDefault(c.Code)?.Since == c.Since;
            catRows.Add([Time(c.At), c.Imei, vehicles.GetValueOrDefault(c.Imei) ?? "", c.Code, Categories.Title(c.Code), c.Change, Time(c.Since),
                c.Change == "Cleared" ? Span(c.At - c.Since) : open ? "ongoing" : "", c.Evidence]);
        }

        return Xlsx.Build([("Summary", summary), ("Offline events", offRows), ("Online events", onRows), ("Currently offline", curRows), ("Category changes", catRows)]);
    }

    static string CatsNow(AppState state, string imei) => string.Join("; ", (state.Categories.GetValueOrDefault(imei)?.Values ?? Enumerable.Empty<CategoryPeriod>())
        .OrderBy(p => p.Code, StringComparer.Ordinal).Select(p => $"{p.Code} since {Time(p.Since)}"));

    // Same CSV-injection prefix as APM-DIMS Imports.Export.
    static string Csv(string v) => "\"" + (v.Length > 0 && "=+-@\t\r".Contains(v[0]) ? "'" : "") + v.Replace("\"", "\"\"") + "\"";

    public static async Task WriteLogsZipAsync(Stream output, IReadOnlyList<MonitorEvent> rangeEvents, JournalStore journal, CancellationToken ct)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        var index = new List<string> { "time_ist,imei,vehicle,server,direction,last_data_ist,reason,issues,file" };
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in rangeEvents.OrderBy(e => e.ConfirmedAt))
        {
            if (!Imports.IsImei(e.Imei)) continue; // never build a path from an unvalidated IMEI
            var stem = $"{e.Imei}/{e.ConfirmedAt.ToOffset(Ist).ToString("yyyy-MM-dd_HHmm", CultureInfo.InvariantCulture)}_{Srv(e.Server)}_{Dir(e.Direction)}";
            var name = stem;
            for (var n = 2; !used.Add(name); n++) name = $"{stem}_{n}"; // same-minute duplicates
            JsonDocument? doc = null;
            try { doc = e.EvidenceFile.Length == 0 ? null : await journal.ReadEvidenceAsync(e.EvidenceFile, ct); }
            catch (Exception x) when (x is JsonException or IOException or UnauthorizedAccessException) { }
            using (doc)
            {
                if (doc is not null) await WriteEntry(zip, name + ".json", doc.RootElement.GetRawText(), ct);
                await WriteEntry(zip, name + ".txt", doc is null ? Header(e) : EvidenceText(doc), ct);
            }
            index.Add(string.Join(",", new[] { Time(e.ConfirmedAt), e.Imei, e.Vehicle, Srv(e.Server), e.Direction.ToString(), Time(e.LastDataAt), e.PrimaryReason, Issues(e), doc is null ? "" : name + ".json" }.Select(Csv)));
        }
        await WriteEntry(zip, "index.csv", "\uFEFF" + string.Join("\r\n", index) + "\r\n", ct);
    }

    static async Task WriteEntry(ZipArchive zip, string name, string text, CancellationToken ct)
    {
        await using var s = zip.CreateEntry(name).Open();
        await s.WriteAsync(new UTF8Encoding(false).GetBytes(text), ct);
    }

    static string Header(MonitorEvent e) => HeaderLines(e.Imei, Srv(e.Server), e.Direction.ToString(), Time(e.LastDataAt), Time(e.DetectedAt), Time(e.ConfirmedAt), e.PrimaryReason, e.SupportingReasons);

    static string HeaderLines(string imei, string server, string direction, string lastData, string detected, string confirmed, string reason, IEnumerable<string> supporting) =>
        $"IMEI: {imei}\r\nServer: {server}\r\nDirection: {direction}\r\nLast data: {lastData}\r\nDetected: {detected}\r\nConfirmed: {confirmed}\r\nLikely reason: {reason}\r\nSupporting reasons: {string.Join("; ", supporting)}\r\n";

    static JsonElement Obj(JsonElement o, string prop) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(prop, out var v) ? v : default;
    static string Str(JsonElement o, string prop) => Obj(o, prop) is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } v
        ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()) : "";
    static string Ts(JsonElement o, string prop) => DateTimeOffset.TryParse(Str(o, prop), CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? Time(t) : "";

    public static string EvidenceText(JsonDocument evidence)
    {
        var root = evidence.RootElement;
        var ev = Obj(root, "event");
        var reason = Obj(root, "reason");
        var supporting = Obj(reason, "supporting") is { ValueKind: JsonValueKind.Array } sup ? sup.EnumerateArray().Select(x => x.ToString()) : [];
        var sb = new StringBuilder(HeaderLines(Str(ev, "imei"), Str(ev, "server").ToUpperInvariant(), Str(ev, "direction"), Ts(ev, "lastDataAt"), Ts(ev, "detectedAt"), Ts(ev, "confirmedAt"),
            Str(reason, "primary").Length > 0 ? Str(reason, "primary") : Str(ev, "primaryReason"), supporting));
        sb.Append("\r\nlog at (IST) | power | battery V | GSM | ignition | alerts | raw\r\n");
        static string Or(string v) => v.Length == 0 ? "-" : v;
        if (Obj(root, "packets") is { ValueKind: JsonValueKind.Array } packets)
            foreach (var p in packets.EnumerateArray())
            {
                var pvt = Obj(p, "pvt");
                var power = Str(pvt, "mainPowerConnected") switch { "True" => "Main power on", "False" => "Main power off", _ => "-" };
                var ign = Str(pvt, "ignition") switch { "True" => "on", "False" => "off", _ => "-" };
                var alerts = Obj(p, "alertIds") is { ValueKind: JsonValueKind.Array } a ? string.Join(",", a.EnumerateArray().Select(x => x.ToString())) : "";
                var raw = Str(p, "raw").Replace("\r", " ").Replace("\n", " ");
                sb.Append($"{Or(Ts(p, "logAt"))} | {power} | {Or(Str(pvt, "batteryVoltage"))} | {Or(Str(pvt, "gsm"))} | {ign} | {Or(alerts)} | {raw}\r\n");
            }
        return sb.ToString();
    }
}
