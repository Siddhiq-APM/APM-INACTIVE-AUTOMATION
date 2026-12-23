using System.Globalization;
using System.Text.Json;

namespace ApmIa;

public sealed record TnReportRow(string Imei, string Vehicle, DateTimeOffset? LastDataAt, double Hours, string Franchisee);
/// <summary>TN's "Manufacturer-Offline VLT Report" as read at one refresh. RefreshedAt is TN's own "Last Refreshed" (India time); the list is only
/// as new as that. CheckedAt is when this app last looked.</summary>
public sealed record TnReportData(DateTimeOffset RefreshedAt, DateTimeOffset CheckedAt, double? DurationHours, int Total, List<TnReportRow> Rows);
public sealed record TnReportView(bool Has, DateTimeOffset? RefreshedAt, DateTimeOffset? CheckedAt, double? DurationHours, int Inactive, int BackLive, int StillInactive,
    int NotInReport, bool Stale, string? Message, bool Reading, CrossCounts? Boxes = null);

public static class TnReportMath
{
    static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    static readonly string[] Formats = ["dd/MM/yyyy HH:mm:ss", "dd/MM/yyyy hh:mm:ss tt", "d/M/yyyy H:mm:ss", "d/M/yyyy h:mm:ss tt"];

    /// <summary>TN writes India time: "17/12/2026 13:16:12" or "17/12/2026 05:08:00 PM".</summary>
    public static DateTimeOffset? ParseIst(string? text) =>
        DateTime.TryParseExact((text ?? "").Trim(), Formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? new DateTimeOffset(t, Ist) : null;

    public static TnReportData? From(TnTable t, DateTimeOffset checkedAt)
    {
        if (ParseIst(t.RefreshedText) is not { } at) return null;
        var rows = t.Rows.Select(r => new TnReportRow(r.Imei, r.Vehicle, ParseIst(r.LastDataText), r.Hours, r.Franchisee)).ToList();
        return new(at, checkedAt, t.DurationHours, t.Total, rows);
    }

    /// <summary>The report against the app's own TN readings. A device is "back live" when the app read TN after TN's refresh and found it active;
    /// the rest of the report stays inactive. "Not in report": the app has TN inactive but TN's list does not name it (it went quiet after the refresh, or the report's cutoff is longer).</summary>
    public static TnReportView Cross(TnReportData? d, AppState s, DateTimeOffset now, string? message, bool reading)
    {
        if (d is null) return new(false, null, null, null, 0, 0, 0, 0, false, message, reading);
        var listed = d.Rows.Select(r => r.Imei).ToHashSet();
        var back = d.Rows.Count(r => s.Status.GetValueOrDefault(r.Imei)?.Tn is { } tn && tn.LastCheckedAt > d.RefreshedAt && tn.LastReading == Status.Active);
        var boxes = CrossCounts.Of(d.Rows.Where(r => s.Devices.Any(x => x.Imei == r.Imei)).Select(r => s.Status.GetValueOrDefault(r.Imei) ?? DeviceState.New(r.Imei)));
        var notIn = s.Devices.Count(x => !listed.Contains(x.Imei) && s.Status.GetValueOrDefault(x.Imei)?.Tn.Confirmed == Status.Inactive);
        return new(true, d.RefreshedAt, d.CheckedAt, d.DurationHours, d.Rows.Count, back, d.Rows.Count - back, notIn, now - d.RefreshedAt > TimeSpan.FromHours(24), message, reading, boxes);
    }
}

public static class StatusNow
{
    static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    static string At(DateTimeOffset? t) => t is { } x ? x.ToOffset(Ist).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "";
    static string N(int n) => n.ToString(CultureInfo.InvariantCulture);

    /// <summary>One workbook of where every server stands right now: counts with how old each reading is, a row per device, and TN's own inactive report
    /// set against the app's later readings. No owner, address or mobile.</summary>
    public static byte[] Workbook(AppState s, TnReportData? report, DateTimeOffset now, IReadOnlyList<CategoryLoop>? loops = null, IReadOnlyList<CategoryChange>? changes = null)
    {
        var states = s.Devices.ToDictionary(d => d.Imei, d => s.Status.GetValueOrDefault(d.Imei) ?? DeviceState.New(d.Imei));
        string[] Counts(string name, Func<DeviceState, ServerState> pick)
        {
            var l = states.Values.Select(pick).ToList();
            var oldest = l.Where(x => x.LastCheckedAt is not null).Select(x => x.LastCheckedAt).Min();
            return [name, N(l.Count(x => x.Confirmed == Status.Inactive)), N(l.Count(x => x.Confirmed == Status.Active)), N(l.Count(x => x.Confirmed == Status.Unknown)), At(oldest)];
        }
        var cross = CrossCounts.Of(states.Values); var view = TnReportMath.Cross(report, s, now, null, false);
        var summary = new List<string[]>
        {
            new[] { "APM Inactive Automation – status now", "" }, new[] { "Generated (IST)", At(now) + " IST" }, new[] { "Devices", N(states.Count) }, new[] { "", "" },
            new[] { "Server", "Inactive", "Active", "Unknown / not checked", "Oldest reading (IST)" }, Counts("TN", x => x.Tn), Counts("APM", x => x.Apm), new[] { "", "" },
            new[] { "Both servers", "Devices" }, new[] { "Live on both", N(cross.Both) }, new[] { "Live on APM only", N(cross.ApmOnly) }, new[] { "Live on TN only", N(cross.TnOnly) },
            new[] { "Not live on either", N(cross.Neither) }, new[] { "One side unknown", N(cross.Unclear) }, new[] { "", "" },
            new[] { "TN's own inactive report", report is null ? "not read yet" : "" },
        };
        if (report is not null)
            summary.AddRange([new[] { "TN refreshed it (IST)", At(report.RefreshedAt) }, new[] { "We last checked (IST)", At(report.CheckedAt) },
                new[] { "Silent for at least (hours)", report.DurationHours?.ToString(CultureInfo.InvariantCulture) ?? "" }, new[] { "Inactive in TN's report", N(view.Inactive) },
                new[] { "Back live since TN's refresh", N(view.BackLive) }, new[] { "Still inactive", N(view.StillInactive) }, new[] { "Inactive in the app, not in TN's report", N(view.NotInReport) },
                new[] { "Note", view.Stale ? "TN's report is over 24 hours old: compare only." : "" }]);
        // Of the devices in TN's report: where each stands today on both servers, by the category it started in and the one it is in now
        var inReport = report?.Rows.Select(r => r.Imei).Where(i => states.ContainsKey(i)).ToList() ?? [];
        static string Main(IEnumerable<string>? codes) => codes?.Order(StringComparer.Ordinal).FirstOrDefault() ?? "None";
        string StartOf(string imei) => loops is { Count: > 0 } ? Main(loops[0].Open.GetValueOrDefault(imei)?.Keys) : Main(s.Categories.GetValueOrDefault(imei)?.Keys);
        string FinalOf(string imei) => Main(s.Categories.GetValueOrDefault(imei)?.Keys);
        string[] boxNames = CrossCounts.Filters;
        string[] boxHead = ["Live on both", "Live on APM only", "Live on TN only", "Not live on either", "Not checked yet"];
        if (report is not null)
        {
            summary.AddRange([new[] { "", "" }, new[] { "Of TN's report, where each device stands today", "Devices" }]);
            for (var i = 0; i < boxNames.Length; i++) summary.Add([boxHead[i], N(inReport.Count(x => CrossCounts.Box(states[x]) == boxNames[i]))]);
            summary.Add(["Went quiet after TN's refresh (inactive in the app, not in TN's report)", N(view.NotInReport)]);
            foreach (var (title, pick) in new (string, Func<string, string>)[] { ("By the category it started in", StartOf), ("By the category it is in now", FinalOf) })
            {
                summary.AddRange([new[] { "", "" }, [title, .. boxHead, "Total"]]);
                foreach (var cat in inReport.Select(pick).Distinct().Order(StringComparer.Ordinal))
                {
                    var of = inReport.Where(x => pick(x) == cat).ToList();
                    summary.Add([cat == "None" ? "None" : $"{cat} {ApmIa.Categories.Title(cat)}", .. boxNames.Select(b => N(of.Count(x => CrossCounts.Box(states[x]) == b))), N(of.Count)]);
                }
            }
            summary.Add(["Note", view.Stale ? "TN's report is over 24 hours old: its list is as of its refresh, the boxes are today's readings." : ""]);
        }
        var devices = new List<string[]> { new[] { "IMEI", "Vehicle", "TN", "TN last data (IST)", "TN read at (IST)", "APM", "APM last data (IST)", "Both servers", "Category" } };
        foreach (var d in s.Devices)
        {
            var st = states[d.Imei];
            devices.Add([d.Imei, d.Vehicle, st.Tn.Confirmed.ToString(), At(st.Tn.LastDataAt), At(st.Tn.LastCheckedAt), st.Apm.Confirmed.ToString(), At(st.Apm.LastDataAt), CrossCounts.Box(st),
                s.Categories.TryGetValue(d.Imei, out var open) ? ApmIa.Categories.MainCategory(open.Keys) ?? "" : ""]);
        }
        var sheets = new List<(string, IReadOnlyList<string[]>)> { ("Summary", summary), ("Devices", devices) };
        if (report is not null)
        {
            var rows = new List<string[]> { new[] { "IMEI", "Vehicle number", "Last data in TN's report (IST)", "Hours not received", "Franchisee", "App's TN status now", "App read TN at (IST)", "Result", "APM now", "APM last data (IST)", "Box today", "Starting category", "Category now" } };
            foreach (var r in report.Rows)
            {
                var tn = s.Status.GetValueOrDefault(r.Imei)?.Tn;
                var known = s.Devices.Any(x => x.Imei == r.Imei);
                var result = !known ? "Not in the app" : tn?.LastCheckedAt > report.RefreshedAt && tn.LastReading == Status.Active ? "Back live" : "Still inactive";
                var apm = s.Status.GetValueOrDefault(r.Imei)?.Apm;
                rows.Add([r.Imei, r.Vehicle, At(r.LastDataAt), r.Hours.ToString("0.##", CultureInfo.InvariantCulture), r.Franchisee, tn?.Confirmed.ToString() ?? "", At(tn?.LastCheckedAt), result,
                    apm?.Confirmed.ToString() ?? "", At(apm?.LastDataAt), known ? CrossCounts.Box(states[r.Imei]) : "", known ? StartOf(r.Imei) : "", known ? FinalOf(r.Imei) : ""]);
            }
            sheets.Add(("TN report cross-check", rows));
            if (loops is not null && changes is not null) sheets.Add(("TN report timeline", Reports.TimelineRows(s, changes.ToLookup(c => c.Imei), loops, inReport.ToHashSet().Contains)));
        }
        return Xlsx.Build(sheets);
    }
}

/// <summary>Reads TN's inactive report at 09:00 and 21:00 India time (and on the button): first only its "Last Refreshed" time, and only when that
/// changed the whole list, set to the app's own cutoff. Read-only on TN, one idle Chrome. The list is kept in data/tn-report.json.</summary>
public sealed class TnReportService(StateStore store, MonitorService monitor, TnScheduler scheduler, ITnRunner runner, TnQueue queue, string dataDir, ILogger<TnReportService> log) : BackgroundService
{
    static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    static readonly TimeSpan[] Slots = [TimeSpan.FromHours(9), TimeSpan.FromHours(21)];
    readonly SemaphoreSlim one = new(1, 1);
    readonly string file = Path.Combine(dataDir, "tn-report.json");
    DateTimeOffset lastTry;
    public bool Reading => one.CurrentCount == 0;
    public string? Message { get; private set; }
    public TnReportData? Data { get; private set; } = Load(Path.Combine(dataDir, "tn-report.json"));

    static TnReportData? Load(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<TnReportData>(File.ReadAllText(path)) : null; } catch (Exception e) when (e is IOException or JsonException) { return null; }
    }

    void Save()
    {
        Directory.CreateDirectory(dataDir);
        var temp = $"{file}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(Data)); File.Move(temp, file, true);
    }

    /// <summary>Asks the TN rotation to read the report's devices again, ahead of the normal rotation but behind confirmations and follow-ups; devices read
    /// in the last 30 minutes are skipped. APM already reads every device on its own interval. Returns how many were queued.</summary>
    public int Recheck(AppState s, DateTimeOffset now)
    {
        var n = 0;
        foreach (var r in Data?.Rows ?? [])
        {
            if (!s.Devices.Any(d => d.Imei == r.Imei)) continue;
            if (s.Status.GetValueOrDefault(r.Imei)?.Tn.LastCheckedAt is { } at && now - at < TimeSpan.FromMinutes(30)) continue;
            queue.Request(r.Imei, TnPriority.OnReport, now); n++;
        }
        return n;
    }

    public TnReportView View(AppState s, DateTimeOffset now) => TnReportMath.Cross(Data, s, now, Message, Reading);

    /// <summary>The latest 09:00 or 21:00 India time that has already passed.</summary>
    public static DateTimeOffset LastSlot(DateTimeOffset now)
    {
        var i = now.ToOffset(Ist); var day = new DateTimeOffset(i.Date, Ist);
        return Slots.Select(x => day + x).Concat(Slots.Select(x => day.AddDays(-1) + x)).Where(x => x <= i).Max();
    }

    public async Task<string> CheckNowAsync(CancellationToken ct)
    {
        if (!await one.WaitAsync(0, CancellationToken.None)) return "A check is already running.";
        try
        {
            lastTry = DateTimeOffset.UtcNow;
            var seen = await scheduler.OnIdleSlotAsync(slot => runner.ReadTableAsync(slot, "refreshed", ct), ct);
            if (seen is null) return Message = "Every Chrome is busy or not logged in to TN. It will try again.";
            if (seen.NotAuthenticated) return Message = "TN asks for a login: type the CAPTCHA in a worker Chrome.";
            if (!seen.Ok || TnReportMath.ParseIst(seen.RefreshedText) is not { } refreshed) return Message = seen.Error ?? "TN's report shows no Last Refreshed time.";
            var now = DateTimeOffset.UtcNow;
            var cutoff = store.Read().Settings.TnCutoffHours;
            if (Data is { } d && d.RefreshedAt == refreshed && d.DurationHours == cutoff)
            {
                Data = d with { CheckedAt = now }; Save();
                return Message = $"TN has not refreshed its report since {refreshed:dd MMM yyyy HH:mm}.";
            }
            var table = await scheduler.OnIdleSlotAsync(slot => runner.ReadTableAsync(slot, "report:" + cutoff.ToString(CultureInfo.InvariantCulture), ct), ct);
            if (table is null) return Message = "Every Chrome is busy or not logged in to TN. It will try again.";
            if (!table.Ok || TnReportMath.From(table, now) is not { } fresh) return Message = table.Error ?? "TN's report could not be read.";
            Data = fresh; Save();
            return Message = $"Read TN's report: {fresh.Rows.Count:N0} devices, refreshed {fresh.RefreshedAt:dd MMM yyyy HH:mm}.";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        finally { one.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                var now = DateTimeOffset.UtcNow;
                if (monitor.Running && now - lastTry >= TimeSpan.FromMinutes(10) && (Data?.CheckedAt ?? DateTimeOffset.MinValue) < LastSlot(now)) await CheckNowAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception e) { log.LogError(e, "TN report check failed; will retry."); }
        }
    }
}
