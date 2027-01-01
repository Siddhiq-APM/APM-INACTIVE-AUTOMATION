using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace ApmIa;

/// <summary>Summary workbook and logs ZIP. All times are shown in IST.</summary>
public sealed record ReportData(IReadOnlyList<(string Name, IReadOnlyList<string[]> Rows)> Sheets, string Title);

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
        AppState state, DateOnly from, DateOnly to, DateOnly todayIst, IReadOnlyList<CategoryChange>? catChanges = null) =>
        Xlsx.Build(SummaryData(rangeEvents, history, state, from, to, todayIst, catChanges).Sheets);

    /// <summary>Every sheet of the summary report, IMEI-keyed sheets grouped by IMEI then time; the "_" sheets feed the charts.</summary>
    public static ReportData SummaryData(IReadOnlyList<MonitorEvent> rangeEvents, IReadOnlyList<MonitorEvent> history,
        AppState state, DateOnly from, DateOnly to, DateOnly todayIst, IReadOnlyList<CategoryChange>? catChanges = null, DateTimeOffset? now = null, IReadOnlyList<CategoryLoop>? loops = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        var periodStart = new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), Ist);
        var boundary = new DateTimeOffset(to.AddDays(1).ToDateTime(TimeOnly.MinValue), Ist);
        var periodEnd = boundary > at ? at : boundary;
        // catChanges may run past the period (to today): later clears tell which categories were still open at its end.
        var all = (catChanges ?? []).OrderBy(c => c.Imei, StringComparer.Ordinal).ThenBy(c => c.At).ToList();
        var changes = all.Where(c => c.At < boundary).ToList();
        var changesBy = changes.ToLookup(c => c.Imei);
        var laterClears = all.Where(c => c.At >= boundary && c.Change == "Cleared" && c.Since < periodStart).ToLookup(c => c.Imei);
        int Distinct(Server s, Status d) => rangeEvents.Where(e => e.Server == s && e.Direction == d).Select(e => e.Imei).Distinct().Count();
        var vehicles = state.Devices.ToDictionary(d => d.Imei, d => d.Vehicle);
        var ordered = history.OrderBy(e => e.ConfirmedAt).ToList();
        var byKey = ordered.ToLookup(e => (e.Imei, e.Server)); // per device+server, oldest first
        var rangeBy = rangeEvents.ToLookup(e => e.Imei);

        // Currently offline: live state for today, else a replay of history to the end of `to`.
        var offline = new List<(string Imei, string Vehicle, Server Server, DateTimeOffset? Since, string Reason)>();
        string LastInactiveReason(string imei, Server sv) => byKey[(imei, sv)].LastOrDefault(e => e.Direction == Status.Inactive)?.PrimaryReason
            ?? "Already offline when monitoring started";
        if (to == todayIst)
        {
            foreach (var d in state.Devices)
            {
                var ds = state.StateOf(d);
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

        // TN and APM side by side, never merged: each column adds up to the devices uploaded (14 Dec request).
        var st = state.Devices.Where(d => !d.Untagged).Select(state.StateOf).ToList(); // untagged devices show only under their category
        var onTn = state.Devices.Where(d => !d.OffTn && !d.Untagged).Select(state.StateOf).ToList(); // the TN column counts what TN still lists, as the live monitor does
        int Count(Func<DeviceState, ServerState> sv, Status x) => st.Count(d => sv(d).Confirmed == x);
        int TnCount(Status x) => onTn.Count(d => d.Tn.Confirmed == x);
        string Newest(Func<DeviceState, ServerState> sv) => st.Select(d => sv(d).LastDataAt).Max() is { } t ? Time(t) : "";
        var loopsIn = (loops ?? []).Where(l => l.At >= periodStart && l.At < boundary).OrderBy(l => l.At).ToList();
        var summary = new List<string[]>
        {
            new[] { "Summary", "TN server", "APM server" },
            new[] { "Active now", N(TnCount(Status.Active)), N(Count(d => d.Apm, Status.Active)) },
            new[] { "Inactive now", N(TnCount(Status.Inactive)), N(Count(d => d.Apm, Status.Inactive)) },
            new[] { "Unknown now", N(TnCount(Status.Unknown)), N(Count(d => d.Apm, Status.Unknown)) },
            new[] { "Total devices", N(onTn.Count), N(st.Count) },
            new[] { "Went offline in period", N(Distinct(Server.Tn, Status.Inactive)), N(Distinct(Server.Apm, Status.Inactive)) },
            new[] { "Came online in period", N(Distinct(Server.Tn, Status.Active)), N(Distinct(Server.Apm, Status.Active)) },
            new[] { "Newest data received (IST)", Newest(d => d.Tn), Newest(d => d.Apm) },
            new[] { "", "", "" },
            new[] { "Report", "", "" },
            new[] { "Period", from == to ? Day(from) : $"{Day(from)} to {Day(to)}", "" },
            new[] { "Devices uploaded", N(state.Devices.Count), "" },
            new[] { "Full TN passes (loops) in period", N(loopsIn.Count), "" },
            new[] { "Report taken at (IST)", Time(at), "" },
            new[] { "", "", "" },
            new[] { "Category now (counted once, main category)", "Devices", "" },
        };
        var mainNow = state.Devices.Select(d => MainCode(state.Categories.GetValueOrDefault(d.Imei)?.Keys)).ToList();
        summary.AddRange(Categories.All.Select(c => new[] { $"{c.Code} {c.Title}", N(mainNow.Count(m => m == c.Code)), "" }));
        summary.Add(["No category", N(mainNow.Count(m => m is null)), ""]);
        summary.Add(["Total", N(mainNow.Count), ""]);
        summary.Add(["", "", ""]);
        summary.Add(["Cause now (as on the dashboard)", "Devices", ""]);
        var causes = state.Devices.Select(d => CauseLabel(state, d.Imei)).ToList();
        summary.AddRange(CauseLabels.Select(c => new[] { c, N(causes.Count(x => x == c)), "" }));
        summary.Add(["Total", N(causes.Count), ""]);
        summary.Add(["", "", ""]);
        summary.Add(["Top reasons", "Count", ""]);
        summary.AddRange(rangeEvents.GroupBy(e => e.PrimaryReason).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new[] { g.Key, N(g.Count()), "" }));

        var offRows = new List<string[]> { new[] { "Time detected (IST)", "IMEI", "Vehicle", "Server", "Last data at (IST)", "Last data is estimated", "Likely reason", "Issues found", "Supporting reasons", "Stayed offline for" } };
        foreach (var e in rangeEvents.Where(e => e.Direction == Status.Inactive).OrderBy(e => e.Imei, StringComparer.Ordinal).ThenBy(e => e.DetectedAt))
        {
            var next = byKey[(e.Imei, e.Server)].FirstOrDefault(a => a.Direction == Status.Active && a.ConfirmedAt > e.ConfirmedAt);
            offRows.Add([Time(e.DetectedAt), e.Imei, e.Vehicle, Srv(e.Server), Time(e.LastDataAt),
                string.Equals(e.LastDataSource, Srv(e.Server), StringComparison.OrdinalIgnoreCase) ? "No" : "Yes",
                e.PrimaryReason, Issues(e), string.Join("; ", e.SupportingReasons),
                // The data gap: last data before going offline to the first data after coming back.
                next is null ? "Still offline" : Span(next.LastDataAt - e.LastDataAt)]);
        }

        var onRows = new List<string[]> { new[] { "Time detected (IST)", "IMEI", "Vehicle", "Server", "Was offline for", "Offline since (IST)", "Likely reason", "Issues found" } };
        foreach (var e in rangeEvents.Where(e => e.Direction == Status.Active).OrderBy(e => e.Imei, StringComparer.Ordinal).ThenBy(e => e.DetectedAt))
        {
            var was = e.DurationOfPreviousState;
            if (was is null && byKey[(e.Imei, e.Server)].LastOrDefault(p => p.Direction == Status.Inactive && p.ConfirmedAt < e.ConfirmedAt) is { } prev)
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
            var i = state.Latest(o.Imei);
            return new[] { o.Imei, o.Vehicle, Srv(o.Server), o.Since is { } s ? Time(s) : "", o.Reason, other,
                i is null ? "" : Time(i.At), i?.Csq is { } c ? N(c) : "", Num(i?.MainVolts), Num(i?.BatteryVolts), i?.Sim ?? "", i?.Firmware ?? "", CatsNow(state, o.Imei) };
        }));

        // Every category start/clear, grouped by IMEI then time, with the device's full set straight after each change.
        // The replay starts from what was open when the period began: codes whose first change in it is a clear, codes
        // open now since before it, and codes cleared after it that had started before it.
        SortedSet<string> OpenAtStart(string imei)
        {
            var mine = changesBy[imei].ToList();
            bool Untouched(string code) => mine.All(c => c.Code != code);
            return new(mine.GroupBy(c => c.Code).Where(x => x.First().Change == "Cleared").Select(x => x.Key)
                .Concat((state.Categories.GetValueOrDefault(imei)?.Values ?? Enumerable.Empty<CategoryPeriod>()).Where(p => p.Since < periodStart && Untouched(p.Code)).Select(p => p.Code))
                .Concat(laterClears[imei].Where(c => Untouched(c.Code)).Select(c => c.Code)), StringComparer.Ordinal);
        }
        var finalSets = new Dictionary<string, SortedSet<string>>();
        string Names(IEnumerable<string> codes) => codes.Any() ? string.Join("\n", codes.Select(c => $"{c} {Categories.Title(c)}")) : "None";
        // Clears stored before 13 Dec 23:10 carry only the status line; give them the rule too.
        string Why(CategoryChange c) => $"{c.Code}: " + (c.Change == "Cleared" && !c.Evidence.StartsWith("No longer met:", StringComparison.Ordinal)
            ? $"No longer met: {Categories.Rule(c.Code, state.Settings)} · now: {c.Evidence}" : c.Evidence);
        var catRows = new List<string[]> { new[] { "Date & time (IST)", "IMEI", "Vehicle", "Category before", "What changed", "Category after", "Why it changed" } };
        foreach (var imei in state.Devices.Select(d => d.Imei).Concat(changes.Select(c => c.Imei)).Distinct().Order(StringComparer.Ordinal))
        {
            var set = finalSets[imei] = OpenAtStart(imei);
            foreach (var pass in changesBy[imei].GroupBy(c => c.At)) // one category pass changes several codes at the same instant
            {
                var before = Names(set);
                foreach (var c in pass) { if (c.Change == "Started") set.Add(c.Code); else set.Remove(c.Code); }
                var each = pass.OrderBy(c => c.Code, StringComparer.Ordinal).ToList();
                catRows.Add([Time(pass.Key), imei, vehicles.GetValueOrDefault(imei) ?? "", before,
                    string.Join("\n", each.Select(c => $"{c.Change} {c.Code} {Categories.Title(c.Code)}" + (c.Change == "Cleared" ? $" (lasted {Span(c.At - c.Since)})" : ""))),
                    Names(set), string.Join("\n", each.Select(Why))]);
            }
        }

        // One row per device.
        var devRows = new List<string[]> { new[] { "IMEI", "Vehicle", "TN now", "TN last data date", "TN last data time (IST)", "APM now", "APM last data date", "APM last data time (IST)", "Times offline TN", "Times offline APM", "Offline time in period", "Latest reason", "Final categories", "Category changes" } };
        foreach (var d in state.Devices.OrderBy(d => d.Imei, StringComparer.Ordinal))
        {
            var mine = rangeBy[d.Imei].ToList();
            // Each offline spell (first Inactive of a run, until the next Active's data), clipped to the period, so a device
            // already offline when the period began counts too. ponytail: history reaches back 30 days; older spells count from then.
            var offTime = TimeSpan.Zero;
            foreach (var sv in new[] { Server.Tn, Server.Apm })
            {
                var evs = byKey[(d.Imei, sv)].ToList();
                for (var k = 0; k < evs.Count; k++)
                {
                    if (evs[k].Direction != Status.Inactive || (k > 0 && evs[k - 1].Direction == Status.Inactive)) continue;
                    var back = evs.Skip(k + 1).FirstOrDefault(x => x.Direction == Status.Active);
                    var start = evs[k].LastDataAt < periodStart ? periodStart : evs[k].LastDataAt;
                    var end = back is null || back.LastDataAt > periodEnd ? periodEnd : back.LastDataAt;
                    if (end > start) offTime += end - start;
                }
            }
            var ds = state.Status.GetValueOrDefault(d.Imei);
            // Date and time in separate columns, IST to the second, so a row can be matched against TN's pop-up.
            static string Part(DateTimeOffset? t, string f) => t is { } v ? v.ToOffset(Ist).ToString(f, CultureInfo.InvariantCulture) : "";
            devRows.Add([d.Imei, d.Vehicle, ds?.Tn.Confirmed.ToString() ?? "", Part(ds?.Tn.LastDataAt, "dd-MM-yyyy"), Part(ds?.Tn.LastDataAt, "HH:mm:ss"),
                ds?.Apm.Confirmed.ToString() ?? "", Part(ds?.Apm.LastDataAt, "dd-MM-yyyy"), Part(ds?.Apm.LastDataAt, "HH:mm:ss"),
                N(mine.Count(e => e.Server == Server.Tn && e.Direction == Status.Inactive)), N(mine.Count(e => e.Server == Server.Apm && e.Direction == Status.Inactive)),
                offTime > TimeSpan.Zero ? Span(offTime) : "", mine.OrderBy(e => e.DetectedAt).LastOrDefault()?.PrimaryReason ?? "",
                string.Join("; ", finalSets[d.Imei].Select(c => $"{c} {Categories.Title(c)}")), N(changesBy[d.Imei].Count())]);
        }

        // One row per category.
        var sumRows = new List<string[]> { new[] { "Code", "Category", "Rule", "Devices now", "Started in period", "Cleared in period", "Median duration", "Longest duration", "IMEIs now" } };
        foreach (var (code, title) in Categories.All)
        {
            var nowImeis = state.Devices.Where(d => state.Categories.GetValueOrDefault(d.Imei)?.ContainsKey(code) == true).Select(d => d.Imei).Order(StringComparer.Ordinal).ToList();
            var spans = changes.Where(c => c.Code == code && c.Change == "Cleared").Select(c => c.At - c.Since)
                .Concat(nowImeis.Select(i => at - state.Categories[i][code].Since)).Order().ToList();
            sumRows.Add([code, title, Categories.Rule(code, state.Settings), N(nowImeis.Count),
                N(changes.Count(c => c.Code == code && c.Change == "Started")), N(changes.Count(c => c.Code == code && c.Change == "Cleared")),
                spans.Count > 0 ? Span(spans[spans.Count / 2]) : "", spans.Count > 0 ? Span(spans[^1]) : "", string.Join(", ", nowImeis)]);
        }

        // Chart data: hours for a one-day report, days otherwise (IST).
        var hourly = from == to;
        var buckets = hourly ? Enumerable.Range(0, 24).Select(h => $"{h:00}:00").ToList()
            : Enumerable.Range(0, to.DayNumber - from.DayNumber + 1).Select(i => from.AddDays(i).ToString("dd MMM", CultureInfo.InvariantCulture)).ToList();
        string Bucket(DateTimeOffset t) { var l = t.ToOffset(Ist); return hourly ? $"{l.Hour:00}:00" : l.ToString("dd MMM", CultureInfo.InvariantCulture); }
        var evCount = rangeEvents.CountBy(e => (Bucket(e.DetectedAt), e.Server, e.Direction)).ToDictionary();
        var timeRows = new List<string[]> { new[] { "Time", "TN offline", "APM offline", "TN online", "APM online" } };
        timeRows.AddRange(buckets.Select(b => new[] { b }.Concat(new[] { (Server.Tn, Status.Inactive), (Server.Apm, Status.Inactive), (Server.Tn, Status.Active), (Server.Apm, Status.Active) }
            .Select(k => N(evCount.GetValueOrDefault((b, k.Item1, k.Item2))))).ToArray()));
        var startCount = changes.Where(x => x.Change == "Started").CountBy(x => (Bucket(x.At), x.Code)).ToDictionary();
        var startRows = new List<string[]> { new[] { "Time" }.Concat(Categories.All.Select(c => c.Code)).ToArray() };
        startRows.AddRange(buckets.Select(b => new[] { b }.Concat(Categories.All.Select(c => N(startCount.GetValueOrDefault((b, c.Code))))).ToArray()));
        var nowRows = new List<string[]> { new[] { "Code", "Devices" } };
        nowRows.AddRange(sumRows.Skip(1).Select(r => new[] { r[0], r[3] }));
        var reasonRows = new List<string[]> { new[] { "Reason", "Count" } };
        reasonRows.AddRange(rangeEvents.GroupBy(e => e.PrimaryReason).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Take(10)
            .Select(g => new[] { g.Key, N(g.Count()) }));

        var reportTitle = $"APM Inactive Automation report, {(from == to ? Day(from) : $"{Day(from)} to {Day(to)}")}";
        return new([("Summary", summary), ("Device timeline", TimelineRows(state, changesBy, loopsIn)), ("Devices", devRows), ("Category summary", sumRows), ("Category changes", catRows),
            ("Offline events", offRows), ("Online events", onRows), ("Currently offline", curRows),
            ("_events_by_time", timeRows), ("_categories_now", nowRows), ("_category_starts", startRows), ("_top_reasons", reasonRows)], reportTitle);
    }

    static readonly string[] CauseLabels = ["TN not receiving", "APM not receiving", "Power cut", "Weak signal", "No GPS", "Battery low", "No data anywhere", "No issue now", "Untagged"];

    /// <summary>The dashboard's cause label for a device now.</summary>
    static string CauseLabel(AppState state, string imei) =>
        state.Categories.GetValueOrDefault(imei)?.ContainsKey(Categories.Untagged) == true ? "Untagged" : Api.Cause(state.StateOf(imei, state.Devices.Count > 0 && offTn.GetValue(state, x => x.Devices.Where(d => d.OffTn).Select(d => d.Imei).ToHashSet()).Contains(imei)), state.Latest(imei), state.Settings)?.Key switch
        {
            null => "No issue now", "tn-server" => "TN not receiving", "apm-server" => "APM not receiving", "power" => "Power cut",
            "signal" => "Weak signal", "gps" => "No GPS", "battery" => "Battery low", _ => "No data anywhere",
        };

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AppState, HashSet<string>> offTn = [];
    /// <summary>A device counts once, under its main category: the same handover order the follow-up pages use.</summary>
    static string? MainCode(IEnumerable<string>? codes) => codes is null ? null : Categories.MainCategory(codes);
    static string CodeList(IEnumerable<string>? codes) => codes?.Order(StringComparer.Ordinal).ToList() is { Count: > 0 } l ? string.Join(" + ", l) : "None";

    /// <summary>One row per device: cause, TN/APM status with separate date and time, starting category and why, then one cell
    /// per full TN pass (Start / Retained / Updated, with why on Start and Updated), final category, status and APM packet.</summary>
    internal static List<string[]> TimelineRows(AppState state, ILookup<string, CategoryChange> changesBy, IReadOnlyList<CategoryLoop> loops, Func<string, bool>? only = null)
    {
        static string Part(DateTimeOffset? t, string f) => t is { } v ? v.ToOffset(Ist).ToString(f, CultureInfo.InvariantCulture) : "";
        static string Name(string? code) => code is null ? "None" : $"{code} {Categories.Title(code)}";
        var header = new List<string> { "IMEI", "Vehicle", "Cause (now)", "TN status", "TN last data (IST)",
            "APM status", "APM last data (IST)", "Starting category", "Starting since (IST)", "Why" };
        header.AddRange(loops.Select((l, i) => $"Loop {i + 1}\n{Part(l.At, "dd-MM-yyyy HH:mm")}"));
        header.AddRange(["Final category", "Final status", "Last APM packet"]);
        var rows = new List<(string? Main, string[] Row)>();
        foreach (var d in state.Devices.Where(d => only is null || only(d.Imei)))
        {
            var st = state.StateOf(d);
            var info = state.Latest(d.Imei);
            var open = state.Categories.GetValueOrDefault(d.Imei) ?? [];
            var perLoop = loops.Select(l => l.Open.GetValueOrDefault(d.Imei) ?? []).ToList();
            // Start: what the first loop saw, else what is open now.
            var start = perLoop.Count > 0 ? perLoop[0] : open.ToDictionary(kv => kv.Key, kv => kv.Value.Evidence);
            var startCode = MainCode(start.Keys);
            var started = startCode is null ? null : changesBy[d.Imei].Where(c => c.Code == startCode && c.Change == "Started").Select(c => (DateTimeOffset?)c.At).LastOrDefault(t => loops.Count == 0 || t <= loops[0].At);
            var since = startCode is null ? "" : Time(started ?? (loops.Count > 0 ? loops[0].At : open[startCode].Since));
            var row = new List<string> { d.Imei, d.Vehicle, CauseLabel(state, d.Imei),
                st.Tn.Confirmed.ToString(), Part(st.Tn.LastDataAt, "dd-MM-yyyy HH:mm:ss"),
                st.Apm.Confirmed.ToString(), Part(st.Apm.LastDataAt, "dd-MM-yyyy HH:mm:ss"),
                startCode is null ? "None" : string.Join("\n", start.Keys.Order(StringComparer.Ordinal).Select(Name)), since,
                startCode is null ? "" : start[startCode] };
            for (var i = 0; i < perLoop.Count; i++)
            {
                var codes = CodeList(perLoop[i].Keys);
                if (i == 0) { row.Add($"{codes} · Start"); continue; }
                if (codes == CodeList(perLoop[i - 1].Keys)) { row.Add($"{codes} · Retained"); continue; }
                var main = MainCode(perLoop[i].Keys);
                row.Add($"{codes} · Updated\n{(main is null ? "Category cleared" : perLoop[i][main])}");
            }
            var packet = info is null ? "No APM packet yet" : string.Join(" · ", new[]
            {
                Part(info.At, "dd-MM-yyyy HH:mm:ss"),
                info.MainVolts is { } mv ? $"Power {Num(mv)} V" : null, info.Csq is { } c ? $"CSQ {N(c)}" : null,
                info.GpsFix is { } g ? (g ? "GPS fixed" : "No GPS fix") : null, info.BatteryVolts is { } bv ? $"Battery {Num(bv)} V" : null,
            }.Where(x => x is not null));
            row.AddRange([open.Count > 0 ? string.Join("\n", open.Keys.Order(StringComparer.Ordinal).Select(Name)) : "None",
                $"TN {st.Tn.Confirmed} · APM {st.Apm.Confirmed}", packet]);
            rows.Add((MainCode(open.Keys), [.. row]));
        }
        return [[.. header], .. rows.OrderBy(r => r.Main is null).ThenBy(r => r.Main, StringComparer.Ordinal).ThenBy(r => r.Row[0], StringComparer.Ordinal).Select(r => r.Row)];
    }

    /// <summary>Adds the Device details sheet and puts APM's GSM and MCU version beside each IMEI on the device timeline.</summary>
    public static ReportData WithDeviceDetails(ReportData data, IReadOnlyList<string[]> details)
    {
        int gsm = Array.IndexOf(details[0], "Firmware"), mcu = Array.IndexOf(details[0], "MCU");
        var versions = details.Skip(1).ToDictionary(r => r[0], r => (Gsm: r[gsm], Mcu: r[mcu]));
        IReadOnlyList<string[]> Beside(IReadOnlyList<string[]> rows) => [.. rows.Select((r, i) =>
        {
            var v = i == 0 ? (Gsm: "GSM version (APM)", Mcu: "MCU version (APM)") : versions.GetValueOrDefault(r[0], (Gsm: "", Mcu: ""));
            return (string[])[r[0], r[1], v.Gsm, v.Mcu, .. r[2..]];
        })];
        return data with { Sheets = [.. data.Sheets.Select(s => s.Name == "Device timeline" ? (s.Name, Beside(s.Rows)) : s), ("Device details", details)] };
    }

    /// <summary>What APM knows about each device, one row each. The owner's name and mobile are left out on purpose: reports get shared.</summary>
    public static IReadOnlyList<string[]> DetailRows(AppState state, Func<string, ApmDetails.Saved?> read)
    {
        var rows = new List<string[]> { new[] { "IMEI", "Plate", "Chassis", "Serial", "RTO", "Firmware", "Firmware last seen (IST)", "MCU", "MCU last seen (IST)",
            "SIM 1 number", "SIM 1 ICCID", "SIM 1 operator", "SIM 2 number", "SIM 2 ICCID", "SIM 2 operator", "SIM 3 number", "SIM 3 ICCID", "SIM 3 operator",
            "Distributor", "Sub-distributor", "Dealer", "Purchased on", "Added to app (IST)", "Details read at (IST)" } };
        foreach (var d in state.Devices.OrderBy(d => d.Imei, StringComparer.Ordinal))
        {
            var saved = read(d.Imei);
            string At(params object[] path)
            {
                if (saved is null) return "";
                var e = saved.Device;
                foreach (var p in path)
                    if (p is string name ? e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out e)
                        : e.ValueKind != JsonValueKind.Array || (int)p >= e.GetArrayLength() || (e = e[(int)p]).ValueKind == JsonValueKind.Undefined) return "";
                return e.ValueKind switch { JsonValueKind.String => e.GetString()!, JsonValueKind.Number => e.GetRawText(), _ => "" };
            }
            // APM's times without an offset are UTC; year 1 means "not set".
            DateTimeOffset? When(string name) => At("device", name) is { Length: > 0 } v && !v.StartsWith("0001-", StringComparison.Ordinal)
                && DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
            string Stamp(string name) => When(name) is { } t ? Time(t) : "";
            var row = new List<string> { d.Imei, At("device", "plateNo") is { Length: > 0 } plate ? plate : d.Vehicle, At("device", "chassis"), At("device", "serial"), At("device", "rtoName"),
                At("device", "firmwareVersion"), Stamp("firmwareLastSeenAt"), At("device", "mcuVersion"), Stamp("mcuLastSeenAt") };
            for (var i = 0; i < 3; i++) row.AddRange([At("deviceInfo", "sims", i, "number"), At("deviceInfo", "sims", i, "iccid"), At("deviceInfo", "sims", i, "vendor")]);
            row.AddRange([At("device", "distributorName"), At("device", "subDistributorName"), At("device", "dealerName"),
                When("dateofUserPurchase") is { } bought ? bought.ToOffset(Ist).ToString("dd-MM-yyyy", CultureInfo.InvariantCulture) : "",
                Time(d.AddedAt), saved is null ? "Not read yet" : Time(saved.At)]);
            rows.Add([.. row]);
        }
        return rows;
    }

    /// <summary>Sheets left out of the downloads (15 Dec request); still built, since the category overview counts from them.</summary>
    static readonly string[] NotDownloaded = ["Devices", "Category summary", "Category changes", "Currently offline"];

    public static ReportData ForDownload(ReportData d) => d with { Sheets = [.. d.Sheets.Where(x => !NotDownloaded.Contains(x.Name))] };

    /// <summary>The separate category report: the category sheets of the summary, with an overview of categories only.</summary>
    public static ReportData CategoryData(ReportData summary)
    {
        IReadOnlyList<string[]> Rows(string name) => summary.Sheets.First(x => x.Name == name).Rows;
        var ov = Rows("Summary");
        var devices = Rows("Devices");
        var finalCol = Array.IndexOf(devices[0], "Final categories");
        var byCategory = ov.SkipWhile(r => !r[0].StartsWith("Category now", StringComparison.Ordinal)).TakeWhile(r => r[0] != "").ToList();
        var overview = new List<string[]>
        {
            new[] { "Summary", "Value", "" },
            ov.First(r => r[0] == "Period"),
            ov.First(r => r[0] == "Devices uploaded"),
            ov.First(r => r[0] == "Full TN passes (loops) in period"),
            ov.First(r => r[0] == "Report taken at (IST)"),
            new[] { "Devices in any category at end of period", N(devices.Skip(1).Count(r => r[finalCol] != "")), "" },
            new[] { "Category changes in period", N(Rows("Category changes").Count - 1), "" },
            new[] { "", "", "" },
        };
        overview.AddRange(byCategory);
        string[] keep = ["Device timeline", "Category summary", "Category changes", "Devices", "_categories_now", "_category_starts"];
        return new([("Summary", overview), .. keep.Select(k => (k, Rows(k)))],
            summary.Title.Replace("APM Inactive Automation report", "APM Inactive Automation category report", StringComparison.Ordinal));
    }

    /// <summary>Styled workbook with charts from workers/report_xlsx.py. If Python is missing, fails or takes over 120 s,
    /// the plain workbook is returned with a Note row on the Overview, so the download always works.</summary>
    public static async Task<byte[]> RenderAsync(ReportData data, string python, string root, CancellationToken ct)
    {
        string why;
        try
        {
            var start = new ProcessStartInfo(python) { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in (string[])["-B", Path.Combine(root, "workers", "report_xlsx.py")]) start.ArgumentList.Add(a);
            using var p = Process.Start(start) ?? throw new InvalidOperationException("process did not start");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(120)); // a 31-day, 4,000-device report takes ~20 s here
            try
            {
                var output = new MemoryStream();
                var copy = p.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
                var error = p.StandardError.ReadToEndAsync(timeout.Token);
                await JsonSerializer.SerializeAsync(p.StandardInput.BaseStream,
                    new { title = data.Title, sheets = data.Sheets.Select(s => new { name = s.Name, rows = s.Rows }) }, cancellationToken: timeout.Token);
                p.StandardInput.Close();
                await copy;
                var err = await error;
                if (err.Length > 0) IssueLog.Current?.Write("worker/report_xlsx", "warning", "Excel report writer reported an error", IssueLog.Tail(err));
                await p.WaitForExitAsync(timeout.Token);
                if (p.ExitCode == 0 && output.Length > 0) return output.ToArray();
                why = err.Split('\n', 2)[0].Trim() is { Length: > 0 } line ? line : $"exit code {p.ExitCode}";
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                p.Kill(true);
                why = "took longer than 120 s";
            }
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            why = e.GetType().Name;
        }
        IssueLog.Current?.Write("worker/report_xlsx", "warning", $"Excel report charts unavailable: {why}");
        var sheets = data.Sheets.Select(s => s.Name == "Summary" ? (s.Name, (IReadOnlyList<string[]>)[.. s.Rows, ["", ""], ["Note", $"Charts unavailable: {why}"]]) : s).ToList();
        return Xlsx.Build(sheets);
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
