using System.Globalization;
using System.Diagnostics;
using System.Text.Json;

namespace ApmIa;

public sealed record TnReportRow(string Imei, string Vehicle, DateTimeOffset? LastDataAt, double Hours, string Franchisee);
/// <summary>TN's "Manufacturer-Offline VLT Report" as read at one refresh. RefreshedAt is TN's own "Last Refreshed" (India time); the list is only
/// as new as that. CheckedAt is when this app last looked.</summary>
public sealed record TnReportData(DateTimeOffset RefreshedAt, DateTimeOffset CheckedAt, double? DurationHours, int Total, List<TnReportRow> Rows);
public sealed record TnReportView(bool Has, DateTimeOffset? RefreshedAt, DateTimeOffset? CheckedAt, double? DurationHours, int Inactive, int BackLive, int StillInactive,
    int NotInReport, bool Stale, string? Message, bool Reading, CrossCounts? Boxes = null,
    DateTimeOffset? TnReadFrom = null, DateTimeOffset? TnReadTo = null, DateTimeOffset? ApmReadFrom = null, DateTimeOffset? ApmReadTo = null);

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
        // When the readings behind the five boxes were taken: the oldest and newest reading of the report's devices, per server.
        var mine = d.Rows.Select(r => s.Status.GetValueOrDefault(r.Imei)).Where(x => x is not null).ToList();
        var tnAt = mine.Select(x => x!.Tn.LastCheckedAt).Where(x => x is not null).ToList(); var apmAt = mine.Select(x => x!.Apm.LastCheckedAt).Where(x => x is not null).ToList();
        var notIn = s.Devices.Count(x => !listed.Contains(x.Imei) && s.Status.GetValueOrDefault(x.Imei)?.Tn.Confirmed == Status.Inactive);
        return new(true, d.RefreshedAt, d.CheckedAt, d.DurationHours, d.Rows.Count, back, d.Rows.Count - back, notIn, now - d.RefreshedAt > TimeSpan.FromHours(24), message, reading, boxes, tnAt.Min(), tnAt.Max(), apmAt.Min(), apmAt.Max());
    }
}

/// <summary>What the Status now workbook holds: the JSON the Excel writer styles, and a plain version of the same sheets used if the writer is unavailable.</summary>
public sealed record StatusBook(object Json, IReadOnlyList<(string Name, IReadOnlyList<string[]> Rows)> Plain);

public static class StatusNow
{
    static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    static string At(DateTimeOffset? t) => t is { } x ? x.ToOffset(Ist).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "";
    static string N(int n) => n.ToString(CultureInfo.InvariantCulture);
    static readonly string[] BoxHead = ["Live on both", "Live on APM only", "Live on TN only", "Not live on either", "Not checked yet"];
    static readonly string[] BoxTone = ["green", "amber", "amber", "red", "grey"];

    /// <summary>Plain workbook of the same sheets (used by tests and as the fallback).</summary>
    public static byte[] Workbook(AppState s, TnReportData? report, DateTimeOffset now, IReadOnlyList<CategoryLoop>? loops = null, IReadOnlyList<CategoryChange>? changes = null) =>
        Xlsx.Build(Build(s, report, now, loops, changes).Plain);

    /// <summary>The report-only status workbook: TN's own inactive report set against the app's later readings. Sheets: Summary, TN inactive devices, TN report timeline.
    /// No owner, address or mobile, and no list of every device.</summary>
    public static StatusBook Build(AppState s, TnReportData? report, DateTimeOffset now, IReadOnlyList<CategoryLoop>? loops = null, IReadOnlyList<CategoryChange>? changes = null)
    {
        const string Title = "TN inactive report: status now";
        var generated = At(now) + " IST";
        if (report is null)
        {
            var msg = "TN's inactive report has not been read yet. It is read at 9:00 and 21:00, or press Check TN report now on the Live monitor.";
            return new(new { title = Title, generated, report = (object?)null, message = msg },
                [("Summary", [[Title, ""], ["Generated (IST)", generated], ["Note", msg]])]);
        }
        var states = s.Devices.ToDictionary(d => d.Imei, d => s.Status.GetValueOrDefault(d.Imei) ?? DeviceState.New(d.Imei));
        var view = TnReportMath.Cross(report, s, now, null, false);
        var inReport = report.Rows.Select(r => r.Imei).Where(i => states.ContainsKey(i)).ToList();
        static string Main(IEnumerable<string>? codes) => codes?.Order(StringComparer.Ordinal).FirstOrDefault() ?? "None";
        string StartOf(string imei) => loops is { Count: > 0 } ? Main(loops[0].Open.GetValueOrDefault(imei)?.Keys) : Main(s.Categories.GetValueOrDefault(imei)?.Keys);
        string FinalOf(string imei) => Main(s.Categories.GetValueOrDefault(imei)?.Keys);
        var boxNames = CrossCounts.Filters;
        string BoxLabel(DeviceState d) => BoxHead[Math.Max(0, Array.IndexOf(boxNames, CrossCounts.Box(d)))];
        var boxes = boxNames.Select((b, i) => (Name: BoxHead[i], Tone: BoxTone[i], Count: inReport.Count(x => CrossCounts.Box(states[x]) == b))).ToList();
        var note = view.Stale ? "TN's report is over 24 hours old: its list is as of its refresh, the boxes are today's readings." : "";
        var cards = new[] { ("Inactive in TN's report", N(view.Inactive), "red"), ("Back live since TN's refresh", N(view.BackLive), "green"),
            ("Still inactive", N(view.StillInactive), "red"), ("Went quiet after TN's refresh", N(view.NotInReport), "amber") };
        var matrices = new List<(string Title, List<string[]> Rows)>();
        foreach (var (title, pick) in new (string, Func<string, string>)[] { ("By the category it started in", StartOf), ("By the category it is in now", FinalOf) })
        {
            var rows = new List<string[]>();
            foreach (var cat in inReport.Select(pick).Distinct().Order(StringComparer.Ordinal))
            {
                var of = inReport.Where(x => pick(x) == cat).ToList();
                rows.Add([cat == "None" ? "None" : $"{cat} {ApmIa.Categories.Title(cat)}", .. boxNames.Select(b => N(of.Count(x => CrossCounts.Box(states[x]) == b))), N(of.Count)]);
            }
            matrices.Add((title, rows));
        }
        var head = new[] { "IMEI", "Vehicle number", "Franchisee", "Last data in TN's report (IST)", "Hours not received", "TN now", "TN read at (IST)", "APM now", "APM last data (IST)",
            "Both servers today", "Started in", "In now", "Result" };
        var devices = new List<string[]> { head };
        foreach (var r in report.Rows)
        {
            var known = states.TryGetValue(r.Imei, out var st);
            var tn = st?.Tn; var apm = st?.Apm;
            var result = !known ? "Not in the app" : tn!.LastCheckedAt > report.RefreshedAt && tn.LastReading == Status.Active ? "Back live" : "Still inactive";
            devices.Add([r.Imei, r.Vehicle, r.Franchisee, At(r.LastDataAt), r.Hours.ToString("0.##", CultureInfo.InvariantCulture), tn?.Confirmed.ToString() ?? "", At(tn?.LastCheckedAt),
                apm?.Confirmed.ToString() ?? "", At(apm?.LastDataAt), known ? BoxLabel(st!) : "", known ? StartOf(r.Imei) : "", known ? FinalOf(r.Imei) : "", result]);
        }
        var timeline = loops is not null && changes is not null ? Reports.TimelineRows(s, changes.ToLookup(c => c.Imei), loops, inReport.ToHashSet().Contains) : [];
        var info = new[] { ("TN refreshed it (IST)", At(report.RefreshedAt)), ("We last checked (IST)", At(report.CheckedAt)), ("Silent for at least (hours)", report.DurationHours?.ToString(CultureInfo.InvariantCulture) ?? "") };
        var json = new
        {
            title = Title, generated, message = (string?)null,
            report = new { refreshed = At(report.RefreshedAt), checked_ = At(report.CheckedAt), hours = report.DurationHours?.ToString(CultureInfo.InvariantCulture) ?? "", stale = view.Stale, note },
            cards = cards.Select(c => new[] { c.Item1, c.Item2, c.Item3 }),
            boxes = boxes.Select(b => new object[] { b.Name, b.Count, b.Tone }),
            boxHead = BoxHead, boxTone = BoxTone,
            matrices = matrices.Select(m => new { title = m.Title, rows = m.Rows }),
            devices, timeline,
        };
        var summary = new List<string[]> { new[] { Title, "" }, new[] { "Generated (IST)", generated } };
        summary.AddRange(info.Select(i => new[] { i.Item1, i.Item2 }));
        summary.AddRange(cards.Select(c => new[] { c.Item1, c.Item2 }));
        summary.AddRange([new[] { "", "" }, new[] { "Of TN's report, where each device stands today", "Devices" }]);
        summary.AddRange(boxes.Select(b => new[] { b.Name, N(b.Count) }));
        foreach (var (title, rows) in matrices) summary.AddRange([new[] { "", "" }, [title, .. BoxHead, "Total"], .. rows]);
        if (note.Length > 0) summary.Add(["Note", note]);
        var sheets = new List<(string, IReadOnlyList<string[]>)> { ("Summary", summary), ("TN inactive devices", devices) };
        if (timeline.Count > 0) sheets.Add(("TN report timeline", timeline));
        return new(json, sheets);
    }

    /// <summary>Styled workbook with colours and charts from workers/status_xlsx.py; if Python is missing, fails or takes over 120 s the plain workbook is returned.</summary>
    public static async Task<byte[]> RenderAsync(StatusBook book, string python, string root, CancellationToken ct)
    {
        string why;
        try
        {
            var start = new ProcessStartInfo(python) { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in (string[])["-B", Path.Combine(root, "workers", "status_xlsx.py")]) start.ArgumentList.Add(a);
            using var p = Process.Start(start) ?? throw new InvalidOperationException("process did not start");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(120));
            try
            {
                var output = new MemoryStream();
                var copy = p.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
                var error = p.StandardError.ReadToEndAsync(timeout.Token);
                await JsonSerializer.SerializeAsync(p.StandardInput.BaseStream, book.Json, cancellationToken: timeout.Token);
                p.StandardInput.Close();
                await copy; var err = await error;
                await p.WaitForExitAsync(timeout.Token);
                if (p.ExitCode == 0 && output.Length > 0) return output.ToArray();
                why = err.Split('\n', 2)[0].Trim() is { Length: > 0 } line ? line : $"exit code {p.ExitCode}";
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { p.Kill(true); why = "took longer than 120 s"; }
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { why = e.GetType().Name; }
        IssueLog.Current?.Write("worker/status_xlsx", "warning", $"Status now charts unavailable: {why}");
        return Xlsx.Build(book.Plain);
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
