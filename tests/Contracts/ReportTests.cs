using System.IO.Compression;
using System.Xml.Linq;
using ApmIa;
using Microsoft.Extensions.Options;

static class ReportTests
{
    static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    static DateTimeOffset At(int d, int h, int m) => new DateTimeOffset(2026, 12, d, h, m, 0, Ist);
    static MonitorEvent Ev(string id, string imei, Server s, Status dir, DateTimeOffset t, TimeSpan? was = null, string file = "") =>
        new(id, imei, "TN01", s, dir, t.AddHours(-3), s == Server.Tn ? "tn" : "apm", t, t, null, was, "No data", ["Weak GSM"], file);

    static List<string[]> Sheet(byte[] xlsx, int n)
    {
        using var zip = new ZipArchive(new MemoryStream(xlsx));
        using var s = zip.GetEntry($"xl/worksheets/sheet{n}.xml")!.Open();
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        return [.. XDocument.Load(s).Descendants(ns + "row").Select(r => r.Descendants(ns + "t").Select(t => t.Value).ToArray())];
    }
    static string Cell(byte[] xlsx, int sheet, string label) => Sheet(xlsx, sheet).First(r => r[0] == label)[1];
    static AppState State() => new() { Devices = [new Device("861329084271502", "TN01", default)] };

    sealed record Rows(IReadOnlyList<string[]> All) { public string[] Header => All[0]; public List<string[]> Data => [.. All.Skip(1)]; }

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        // Xlsx: both sheets named, formula text stays inline text.
        var x = Xlsx.Build([("A", [new[] { "h" }, new[] { "=HYPERLINK(\"x\")" }]), ("B", [new[] { "a&b" }])]);
        using (var zip = new ZipArchive(new MemoryStream(x)))
        {
            string Read(string n) { using var r = new StreamReader(zip.GetEntry(n)!.Open()); return r.ReadToEnd(); }
            var wb = Read("xl/workbook.xml");
            T.True(wb.Contains("name=\"A\"") && wb.Contains("name=\"B\""), "sheet names");
            var s1 = Read("xl/worksheets/sheet1.xml");
            T.True(s1.Contains("=HYPERLINK(\"x\")") || s1.Contains("=HYPERLINK(&quot;x&quot;)"), "formula text kept as text");
            T.True(s1.Contains("t=\"inlineStr\""), "inline string");
            T.True(zip.Entries.All(e => !Read(e.FullName).Contains("<f>") && !Read(e.FullName).Contains("<f ")), "no formula elements");
            T.True(Read("xl/worksheets/sheet2.xml").Contains("a&amp;b"), "xml escaped");
        }

        // Summary counts distinct devices.
        var a = "861329084271502"; var b = "861329084271503";
        var evs = new List<MonitorEvent>
        {
            Ev("1", a, Server.Tn, Status.Inactive, At(12, 10, 0)), Ev("2", b, Server.Tn, Status.Inactive, At(12, 11, 0)),
            Ev("3", a, Server.Tn, Status.Active, At(12, 13, 12))
        };
        var wbk = Reports.Summary(evs, evs, State(), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13));
        T.Equal("2", Cell(wbk, 1, "TN went offline"), "TN offline count");
        T.Equal("1", Cell(wbk, 1, "TN came online"), "TN online count");
        T.Equal("12 Dec 2026", Cell(wbk, 1, "Period"), "period");
        var same = new List<MonitorEvent> { Ev("1", a, Server.Tn, Status.Inactive, At(12, 10, 0)), Ev("2", a, Server.Tn, Status.Inactive, At(12, 11, 0)) };
        T.Equal("1", Cell(Reports.Summary(same, same, State(), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13)), 1, "TN went offline"), "same IMEI counts once");

        // Stayed offline for.
        var off = Sheet(wbk, 5);
        T.Equal("3h 12m", off.First(r => r[1] == a)[^1], "stayed offline");
        T.Equal("Still offline", off.First(r => r[1] == b)[^1], "still offline");

        // Review Focus 4: duration comes from history when the range holds only the active event.
        var inactive = Ev("1", a, Server.Tn, Status.Inactive, At(11, 22, 0));
        var active = Ev("2", a, Server.Tn, Status.Active, At(12, 1, 30));
        var r4 = Reports.Summary([active], [inactive, active], State(), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13));
        T.Equal("3h 30m", Sheet(r4, 6)[1][4], "was offline from history");

        // Currently offline replays history for a past period.
        var past = Reports.Summary(evs, evs, State(), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13));
        var cur = Sheet(past, 7);
        T.Equal(2, cur.Count, "one device still offline at end of past day");
        T.Equal(b, cur[1][0], "still offline is b");

        // Grouped by IMEI, then time (operators lost track when one IMEI was spread across the sheet).
        var mixed = new List<MonitorEvent> { Ev("1", a, Server.Tn, Status.Inactive, At(12, 10, 0)), Ev("2", b, Server.Tn, Status.Inactive, At(12, 11, 0)), Ev("3", a, Server.Apm, Status.Inactive, At(12, 13, 0)) };
        var g = Reports.SummaryData(mixed, mixed, State(), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13), now: At(12, 20, 0));
        T.Equal("Overview,Devices,Category summary,Category changes,Offline events,Online events,Currently offline,_events_by_time,_categories_now,_category_starts,_top_reasons",
            string.Join(",", g.Sheets.Select(x => x.Name)), "sheet order");
        Rows R(ReportData d, string name) => new(d.Sheets.First(x => x.Name == name).Rows);
        T.Equal($"{a},{a},{b}", string.Join(",", R(g, "Offline events").Data.Select(r => r[1])), "offline events grouped by IMEI");

        // Category changes: grouped by IMEI; "categories after" starts from what was open before the period.
        var cc = new List<CategoryChange>
        {
            new(a, "B1", "Cleared", At(12, 12, 0), At(11, 9, 0), "No longer met: x"),
            new(b, "B3", "Started", At(12, 12, 1), At(12, 12, 1), "CSQ 7"),
            new(b, "A2", "Started", At(12, 12, 1), At(12, 12, 1), "Went offline 2 times"),
            new(a, "A1", "Started", At(12, 12, 5), At(12, 12, 5), "APM live"),
        };
        var gc = Reports.SummaryData(mixed, mixed, State(), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13), cc, At(12, 20, 0));
        var ch = R(gc, "Category changes");
        // One row per IMEI per change time: before -> what changed -> after, and why (operator's wording, 13 Dec).
        T.Equal("Date & time (IST),IMEI,Vehicle,Category before,What changed,Category after,Why it changed", string.Join(",", ch.Header), "change columns");
        T.Equal($"{a},{a},{b}", string.Join(",", ch.Data.Select(r => r[1])), "changes grouped by IMEI, same-time changes in one row");
        T.Equal("B1 Main power disconnected", ch.Data[0][3], "before");
        T.Equal("Cleared B1 Main power disconnected (lasted 27h 0m)", ch.Data[0][4], "what changed");
        T.Equal("None|A1 APM live, TN not live|A2 Intermittent flapping\nB3 Weak signal / low GPS", string.Join("|", ch.Data.Select(r => r[5])), "after each change");
        T.Equal("Started A2 Intermittent flapping\nStarted B3 Weak signal / low GPS", ch.Data[2][4], "combined change");
        T.Equal("B1: No longer met: x", ch.Data[0][6], "why");
        T.Equal("A2: Went offline 2 times\nB3: CSQ 7", ch.Data[2][6], "why per code");

        // Devices: one row per device.
        var dv = R(g, "Devices");
        T.Equal("IMEI,Vehicle,TN now,TN last data date,TN last data time (IST),APM now,APM last data date,APM last data time (IST),Times offline TN,Times offline APM,Offline time in period,Latest reason,Final categories,Category changes", string.Join(",", dv.Header), "device columns");
        T.Equal(1, dv.Data.Count, "one row per device");
        T.Equal("1", dv.Data[0][8], "times offline TN");
        T.Equal("1", dv.Data[0][9], "times offline APM");
        T.Equal("", dv.Data[0][3], "no TN data yet");
        // Last data on both servers, the TN one exactly as TN's pop-up prints it ("Date & Time : 12-10-26 12:24:32").
        var seen = State();
        seen.Status["861329084271502"] = DeviceState.New("861329084271502") with
        {
            Tn = ServerState.New() with { Confirmed = Status.Inactive, LastDataAt = new DateTimeOffset(2026, 10, 12, 12, 24, 32, Ist) },
            Apm = ServerState.New() with { Confirmed = Status.Active, LastDataAt = new DateTimeOffset(2026, 12, 14, 18, 30, 5, Ist) },
        };
        var sd = R(Reports.SummaryData(mixed, mixed, seen, new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13), now: At(12, 20, 0)), "Devices").Data[0];
        T.Equal("12-10-2026|12:24:32", sd[3] + "|" + sd[4], "TN date and time, separate (TN pop-up: 12-10-26 12:24:32)");
        T.Equal("14-12-2026|18:30:05", sd[6] + "|" + sd[7], "APM date and time, separate");

        // Categorized devices (category report): the dashboard table as reference, one row per device that has or had a
        // category, with its starting category, every change and the category it has now (14 Dec request).
        var na = new AppState { Devices = [new Device("861850061719585", "TN09", default), new Device("861850061510000", "", default), new Device("861329084271502", "", default)] };
        na.Status["861850061719585"] = DeviceState.New("861850061719585") with
        {
            Tn = ServerState.New() with { Confirmed = Status.Inactive, LastDataAt = At(14, 11, 8) },
            Apm = ServerState.New() with { Confirmed = Status.Active, LastDataAt = new DateTimeOffset(2026, 12, 14, 19, 2, 15, Ist) },
        };
        na.Status["861850061510000"] = DeviceState.New("861850061510000") with { Tn = ServerState.New() with { Confirmed = Status.Inactive, LastDataAt = At(14, 11, 7) } };
        na.Status["861329084271502"] = DeviceState.New("861329084271502") with { Tn = ServerState.New() with { Confirmed = Status.Active, LastDataAt = At(14, 19, 0) } };
        na.Info["861850061719585"] = new DeviceInfo(new DateTimeOffset(2026, 12, 14, 19, 2, 15, Ist), 27, 12.6, 0, null, null, GpsFix: true);
        na.Categories["861850061719585"] = new() { ["A1"] = new("A1", At(14, 17, 40), "APM live") };
        var naChanges = new List<CategoryChange>
        {
            new("861850061719585", "B4", "Started", At(14, 17, 26), At(14, 17, 26), "no APM packets yet"),
            new("861850061719585", "B4", "Cleared", At(14, 17, 40), At(14, 17, 26), "No longer met"),
            new("861850061719585", "A1", "Started", At(14, 17, 40), At(14, 17, 40), "APM live"),
            new("861329084271502", "B1", "Started", At(14, 9, 0), At(14, 9, 0), "Main 0 V"),
            new("861329084271502", "B1", "Cleared", At(14, 10, 30), At(14, 9, 0), "No longer met"),
        };
        var nad = Reports.SummaryData([], [], na, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 14), naChanges, At(14, 19, 5));
        var nt = R(Reports.CategoryData(nad), "Categorized devices");
        T.Equal("IMEI,Vehicle,Category now,Category now since (IST),Starting category,Starting category since (IST),Category changes,Category history,Cause,Down since (IST),Down for,TN status,TN last data date,TN last data time (IST),APM status,APM last data date,APM last data time (IST),Main power (V),CSQ,GPS,Internal battery (V)",
            string.Join(",", nt.Header), "categorized device columns");
        T.Equal("861850061719585|861329084271502", string.Join("|", nt.Data.Select(r => r[0])), "devices with a category now first, then cleared ones; never-categorized left out");
        var r0 = nt.Data[0];
        T.Equal("A1 APM live, TN not live|14 Dec 2026 17:40", r0[2] + "|" + r0[3], "category now");
        T.Equal("B4 No data / logs on APM|14 Dec 2026 17:26|3", r0[4] + "|" + r0[5] + "|" + r0[6], "starting category and number of changes");
        T.Equal("14 Dec 17:26  Started B4 No data / logs on APM (no APM packets yet)\n14 Dec 17:40  Cleared B4 No data / logs on APM (No longer met)\n14 Dec 17:40  Started A1 APM live, TN not live (APM live)", r0[7], "history, oldest first, with why");
        T.Equal("TN not receiving|14 Dec 2026 11:08|7h 57m", r0[8] + "|" + r0[9] + "|" + r0[10], "dashboard cause and down time");
        T.Equal("Inactive|14-12-2026|11:08:00|Active|14-12-2026|19:02:15", string.Join("|", r0[11..17]), "TN and APM status with separate date and time");
        T.Equal("12.6|27|Fixed|0", string.Join("|", r0[17..21]), "latest APM packet");
        var r1 = nt.Data[1];
        T.Equal("None (cleared)|B1 Main power disconnected|2|Online||", r1[2] + "|" + r1[4] + "|" + r1[6] + "|" + r1[8] + "|" + r1[9] + "|" + r1[10], "cleared device: nothing now, online, not down");
        T.False(nad.Sheets.Any(x => x.Name == "Categorized devices"), "category report only");
        T.False(Reports.CategoryData(Reports.SummaryData([], [], na, new DateOnly(2026, 12, 13), new DateOnly(2026, 12, 13), new DateOnly(2026, 12, 14), naChanges, At(14, 19, 5))).Sheets.Any(x => x.Name == "Categorized devices"),
            "live columns: only in a report that ends today");

        // Category summary: A1-B6.
        var cs = R(gc, "Category summary");
        T.Equal("Code,Category,Rule,Devices now,Started in period,Cleared in period,Median duration,Longest duration,IMEIs now", string.Join(",", cs.Header), "summary columns");
        T.Equal("A1,A2,B1,B2,B3,B4,B5,B6", string.Join(",", cs.Data.Select(r => r[0])), "all categories");
        T.Equal("1", cs.Data.First(r => r[0] == "B1")[5], "B1 cleared once");
        T.Equal("27h 0m", cs.Data.First(r => r[0] == "B1")[7], "B1 longest = cleared period");

        // Chart data: hourly for one day, daily for longer.
        var ebt = R(g, "_events_by_time");
        T.Equal("Time,TN offline,APM offline,TN online,APM online", string.Join(",", ebt.Header), "chart columns");
        T.Equal(24, ebt.Data.Count, "24 hours");
        T.Equal("10:00,1,0,0,0", string.Join(",", ebt.Data[10]), "TN offline at 10:00");
        var g3 = Reports.SummaryData(mixed, mixed, State(), new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13), now: At(12, 20, 0));
        T.Equal("10 Dec,11 Dec,12 Dec", string.Join(",", R(g3, "_events_by_time").Data.Select(r => r[0])), "days");
        T.Equal("Time,A1,A2,B1,B2,B3,B4,B5,B6", string.Join(",", R(gc, "_category_starts").Header), "starts columns");
        T.Equal(1, R(gc, "_category_starts").Data.Sum(r => int.Parse(r[5])), "one B3 start");
        T.Equal(8, R(g, "_categories_now").Data.Count, "categories now");
        T.Equal("No data,3", string.Join(",", R(g, "_top_reasons").Data[0]), "top reason");

        // Separate category report: only the category sheets, with a category overview.
        var cr = Reports.CategoryData(gc);
        T.Equal("Overview,Category summary,Category changes,Devices,_categories_now,_category_starts", string.Join(",", cr.Sheets.Select(x => x.Name)), "category report sheets");
        T.True(cr.Title.StartsWith("APM Inactive Automation category report", StringComparison.Ordinal), "category report title");
        var co = R(cr, "Overview").All;
        T.Equal("3", co.First(r => r[0] == "Category changes in period")[1], "changes counted");
        T.Equal("1", co.First(r => r[0] == "Devices in any category at end of period")[1], "devices with a final category");
        T.True(co.Any(r => r[0] == "B3 Weak signal / low GPS") && !co.Any(r => r[0] == "TN went offline"), "category rows only");

        // Review: categories open since before the period with no change in it still count in "after" and "final".
        var withB6 = State();
        withB6.Categories[a] = new() { ["B6"] = new("B6", At(1, 9, 0), "old") };
        var pre = Reports.SummaryData(mixed, mixed, withB6, new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13),
            [new(a, "B1", "Cleared", At(12, 12, 0), At(11, 9, 0), "x")], At(12, 20, 0));
        T.Equal("B6 Long-term offline", R(pre, "Category changes").Data[0][5], "open-before-period category kept");
        T.True(R(pre, "Category changes").Data[0][6].StartsWith("B1: No longer met: main power below 10 V", StringComparison.Ordinal), "older clears get the rule too");
        // Past period: B6 cleared after the period was still open at its end.
        var past2 = Reports.SummaryData(mixed, mixed, State(), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 14),
            [new(a, "B1", "Cleared", At(12, 12, 0), At(11, 9, 0), "x"), new(a, "B6", "Cleared", At(13, 8, 0), At(1, 9, 0), "y")], At(14, 10, 0));
        var pc = R(past2, "Category changes");
        T.Equal(1, pc.Data.Count, "changes after the period are not listed");
        T.Equal("B6 Long-term offline", pc.Data[0][5], "category cleared after the period was open in it");
        T.Equal("B6 Long-term offline", R(past2, "Devices").Data[0][12], "final categories at the end of the period");

        // Review: offline time is clipped to the period and counts devices already offline when it began.
        var longAgo = Ev("9", a, Server.Tn, Status.Inactive, At(11, 22, 0));
        var clip = Reports.SummaryData([], [longAgo], State(), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13), now: At(13, 10, 0));
        T.Equal("24h 0m", R(clip, "Devices").Data[0][10], "already offline: whole day, not since last data");

        // Review: 31 days x 4,000 devices must not be quadratic (was billions of comparisons).
        var big = new AppState { Devices = [.. Enumerable.Range(0, 4000).Select(i => new Device($"8613290{i:D8}", "", default))] };
        var bigEvents = big.Devices.SelectMany((d, i) => Enumerable.Range(0, 10).SelectMany(k => new[] {
            Ev($"{i}-{k}-o", d.Imei, Server.Tn, Status.Inactive, At(1 + k * 3 % 28, k, 0)), Ev($"{i}-{k}-a", d.Imei, Server.Tn, Status.Active, At(1 + k * 3 % 28, k, 30)) })).ToList();
        var bigChanges = big.Devices.SelectMany(d => new CategoryChange[] { new(d.Imei, "B1", "Started", At(5, 1, 0), At(5, 1, 0), "x"), new(d.Imei, "B1", "Cleared", At(6, 1, 0), At(5, 1, 0), "y") }).ToList();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var bigData = Reports.SummaryData(bigEvents, bigEvents, big, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31), new DateOnly(2026, 12, 31), bigChanges, At(31, 23, 0));
        T.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"80k events, 4,000 devices in {sw.Elapsed.TotalSeconds:0.0} s");
        Console.WriteLine($"report data at scale: {sw.Elapsed.TotalSeconds:0.0} s, {bigData.Sheets.Sum(x => x.Rows.Count)} rows");

        // Python missing or failing: the plain workbook still downloads, with a note on the Overview.
        var fb = await Reports.RenderAsync(g, "no-such-python.exe", AppContext.BaseDirectory, default);
        T.True(Sheet(fb, 1).Any(r => r.Length > 1 && r[0] == "Note" && r[1].StartsWith("Charts unavailable:", StringComparison.Ordinal)), "fallback note");
        T.Equal("1", Cell(fb, 1, "Devices monitored"), "fallback keeps the data");
        var repo = AppContext.BaseDirectory;
        while (repo is not null && !File.Exists(Path.Combine(repo, "workers", "report_xlsx.py"))) repo = Path.GetDirectoryName(repo);
        var styled = await Reports.RenderAsync(g, "python", repo!, default);
        using (var sz = new ZipArchive(new MemoryStream(styled)))
            T.True(sz.Entries.Count(e => e.FullName.StartsWith("xl/charts/chart", StringComparison.Ordinal)) == 4, "styled report has 4 charts");

        // ZIP.
        var dir = Path.Combine(Path.GetTempPath(), "apmia-rep-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var store = new StateStore(Options.Create(new MonitorOptions { DataDirectory = dir }), new TestEnv(dir));
            await store.InitializeAsync(default);
            var j = new JournalStore(store);
            var e1 = Ev("e1", a, Server.Tn, Status.Inactive, At(12, 11, 30));
            var e2 = Ev("e2", a, Server.Apm, Status.Active, At(12, 12, 0));
            var e3 = Ev("e3", b, Server.Tn, Status.Inactive, At(12, 12, 30)); // no evidence file
            var f1 = await j.WriteEvidenceAsync(e1, new { @event = e1, packets = new[] { new { logAt = At(12, 11, 0), raw = "=raw\nline", pvt = new { batteryVoltage = 3.9, gsm = 12, ignition = true, mainPowerConnected = false }, alertIds = new[] { "x" } } }, reason = new { primary = "No data", supporting = new[] { "Weak GSM" } } }, default);
            var f2 = await j.WriteEvidenceAsync(e2, new { ok = true }, default);
            using var ms = new MemoryStream();
            await Reports.WriteLogsZipAsync(ms, [e1 with { EvidenceFile = f1 }, e2 with { EvidenceFile = f2 }, e3, e1 with { Imei = "../x" }], j, default);
            using var zip = new ZipArchive(new MemoryStream(ms.ToArray()));
            var names = zip.Entries.Select(e => e.FullName).ToList();
            T.True(names.Contains($"{a}/2026-12-12_1130_TN_INACTIVE.json"), "json entry");
            T.True(names.Contains($"{a}/2026-12-12_1130_TN_INACTIVE.txt"), "txt entry");
            T.True(names.Contains($"{b}/2026-12-12_1230_TN_INACTIVE.txt") && !names.Contains($"{b}/2026-12-12_1230_TN_INACTIVE.json"), "missing evidence: header-only txt");
            T.False(names.Any(n => n.Contains("profiles") || n.Contains("credentials") || n.Contains("..")), "no sensitive or traversal paths");
            string Read(string n) { using var r = new StreamReader(zip.GetEntry(n)!.Open()); return r.ReadToEnd(); }
            var lines = Read("index.csv").Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            T.Equal(4, lines.Length, "index header plus 3 events");
            T.True(lines[^1].EndsWith(",\"\""), "empty file column when evidence missing");
            var txt = Read($"{a}/2026-12-12_1130_TN_INACTIVE.txt");
            T.True(txt.Contains($"IMEI: {a}") && txt.Contains("12 Dec 2026 11:00 | Main power off | 3.9 | 12 | on | x | =raw line"), "evidence text");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
