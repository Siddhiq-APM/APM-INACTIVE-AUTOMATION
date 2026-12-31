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
        // size: the summary of 12,289 devices over 7 days builds within 60 s
        {
            var s = new AppState();
            var many = new List<MonitorEvent>();
            for (var i = 0; i < 12289; i++)
            {
                var imei = (860000000000000 + i).ToString();
                s.Devices.Add(new Device(imei, "TN00XX" + i, default, "CH" + i, "RTO, Test", "Goods Carrier", "VAHAN Uploaded", "TEST DEALER"));
                var on = i % 3 == 0 ? Status.Inactive : Status.Active;
                s.Status[imei] = DeviceState.New(imei) with { Tn = ServerState.New() with { Confirmed = on, Since = At(15, 8, 0), LastDataAt = At(15, 7, 0) }, Apm = ServerState.New() with { Confirmed = Status.Active } };
                if (i % 4 == 0) { many.Add(Ev("a" + i, imei, Server.Tn, Status.Inactive, At(10 + i % 7, 9, i % 60))); many.Add(Ev("b" + i, imei, Server.Tn, Status.Active, At(10 + i % 7, 12, i % 60))); }
            }
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var data = Reports.SummaryData(many, many, s, new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 16), new DateOnly(2026, 12, 16), now: At(16, 20, 0));
            clock.Stop();
            Console.WriteLine($"     12,289 devices, {many.Count} events over 7 days: summary built in {clock.Elapsed.TotalSeconds:0.0} s");
            T.True(clock.Elapsed < TimeSpan.FromSeconds(60), "the summary of 12,289 devices builds within 60 s");
            T.True(data.Sheets.Any(x => x.Name == "Devices" && x.Rows.Count > 12000), "every device has its row");
            // the styled workbook (Python + charts) must finish inside its 120 s limit with this many devices
            var root = AppContext.BaseDirectory; while (root is not null && !File.Exists(Path.Combine(root, "ApmIa.csproj"))) root = Path.GetDirectoryName(root);
            clock.Restart();
            var xlsx = await Reports.RenderAsync(data, "python", root!, default);
            Console.WriteLine($"     styled workbook for 12,289 devices: {clock.Elapsed.TotalSeconds:0.0} s, {xlsx.Length / 1048576.0:0.0} MB");
            using (var z = new ZipArchive(new MemoryStream(xlsx))) T.True(z.Entries.Any(e => e.FullName.StartsWith("xl/charts/")) , "the styled report has its charts, so it did not fall back to the plain one");
        }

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
        T.Equal("2", Cell(wbk, 1, "Went offline in period"), "TN offline count");
        T.Equal("1", Cell(wbk, 1, "Came online in period"), "TN online count");
        T.Equal("12 Dec 2026", Cell(wbk, 1, "Period"), "period");
        var same = new List<MonitorEvent> { Ev("1", a, Server.Tn, Status.Inactive, At(12, 10, 0)), Ev("2", a, Server.Tn, Status.Inactive, At(12, 11, 0)) };
        T.Equal("1", Cell(Reports.Summary(same, same, State(), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13)), 1, "Went offline in period"), "same IMEI counts once");

        // Stayed offline for.
        var off = Sheet(wbk, 6);
        T.Equal("3h 12m", off.First(r => r[1] == a)[^1], "stayed offline");
        T.Equal("Still offline", off.First(r => r[1] == b)[^1], "still offline");

        // Review Focus 4: duration comes from history when the range holds only the active event.
        var inactive = Ev("1", a, Server.Tn, Status.Inactive, At(11, 22, 0));
        var active = Ev("2", a, Server.Tn, Status.Active, At(12, 1, 30));
        var r4 = Reports.Summary([active], [inactive, active], State(), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13));
        T.Equal("3h 30m", Sheet(r4, 7)[1][4], "was offline from history");

        // Currently offline replays history for a past period.
        var past = Reports.Summary(evs, evs, State(), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13));
        var cur = Sheet(past, 8);
        T.Equal(2, cur.Count, "one device still offline at end of past day");
        T.Equal(b, cur[1][0], "still offline is b");

        // Grouped by IMEI, then time (operators lost track when one IMEI was spread across the sheet).
        var mixed = new List<MonitorEvent> { Ev("1", a, Server.Tn, Status.Inactive, At(12, 10, 0)), Ev("2", b, Server.Tn, Status.Inactive, At(12, 11, 0)), Ev("3", a, Server.Apm, Status.Inactive, At(12, 13, 0)) };
        var g = Reports.SummaryData(mixed, mixed, State(), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13), now: At(12, 20, 0));
        T.Equal("Summary,Device timeline,Devices,Category summary,Category changes,Offline events,Online events,Currently offline,_events_by_time,_categories_now,_category_starts,_top_reasons",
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

        // 14 Dec redesign: Summary with TN and APM in separate columns, and the device timeline (one column per full TN pass).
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
        na.Categories["861850061510000"] = new() { ["B4"] = new("B4", At(14, 17, 0), "x"), ["B6"] = new("B6", At(14, 17, 0), "y") };
        var naChanges = new List<CategoryChange>
        {
            new("861850061719585", "B4", "Started", At(14, 17, 26), At(14, 17, 26), "no APM packets yet"),
            new("861850061719585", "B4", "Cleared", At(14, 17, 40), At(14, 17, 26), "No longer met"),
            new("861850061719585", "A1", "Started", At(14, 17, 40), At(14, 17, 40), "APM live"),
            new("861329084271502", "B1", "Started", At(14, 9, 0), At(14, 9, 0), "Main 0 V"),
        };
        Dictionary<string, Dictionary<string, string>> Open(params (string Imei, string Code, string Why)[] x) =>
            x.GroupBy(v => v.Imei).ToDictionary(g => g.Key, g => g.ToDictionary(v => v.Code, v => v.Why));
        var loops = new List<CategoryLoop>
        {
            new(At(14, 17, 30), Open(("861850061719585", "B4", "no APM packets yet"), ("861329084271502", "B1", "Main 0 V"), ("861850061510000", "B6", "y"), ("861850061510000", "B4", "x"))),
            new(At(14, 18, 10), Open(("861850061719585", "A1", "APM live"), ("861850061510000", "B4", "x"), ("861850061510000", "B6", "y"))),
            new(At(14, 18, 50), Open(("861850061719585", "A1", "APM live"), ("861850061510000", "B4", "x"), ("861850061510000", "B6", "y"))),
        };
        var nad = Reports.SummaryData([], [], na, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 14), naChanges, At(14, 19, 5), loops);

        var sm = R(nad, "Summary").All;
        string[] Line(string label) => sm.First(r => r[0] == label);
        T.Equal("Summary,TN server,APM server", string.Join(",", sm[0]), "TN and APM in separate columns");
        T.Equal("1|1", Line("Active now")[1] + "|" + Line("Active now")[2], "active now");
        T.Equal("2|0", Line("Inactive now")[1] + "|" + Line("Inactive now")[2], "inactive now");
        T.Equal("0|2", Line("Unknown now")[1] + "|" + Line("Unknown now")[2], "unknown now");
        T.Equal("3|3", Line("Total devices")[1] + "|" + Line("Total devices")[2], "each column adds up to the devices uploaded");
        T.Equal("14 Dec 2026 19:00|14 Dec 2026 19:02", Line("Newest data received (IST)")[1] + "|" + Line("Newest data received (IST)")[2], "newest data per server");
        T.Equal("3", Line("Devices uploaded")[1], "devices uploaded");
        T.Equal("3", Line("Full TN passes (loops) in period")[1], "loops");
        T.Equal("1|1|0|1|3", Line("A1 APM live, TN not live")[1] + "|" + Line("B4 No data / logs on APM")[1] + "|" + Line("B6 Long-term offline")[1] + "|" + Line("No category")[1] + "|" + sm.SkipWhile(r => !r[0].StartsWith("Category now", StringComparison.Ordinal)).First(r => r[0] == "Total")[1],
            "a device in B4 and B6 counts once, under B4; total = devices uploaded");
        T.Equal("1|1|1", Line("TN not receiving")[1] + "|" + Line("No data anywhere")[1] + "|" + Line("No issue now")[1], "cause now as on the dashboard");

        var tl = R(nad, "Device timeline");
        T.Equal("IMEI,Vehicle,Cause (now),TN status,TN last data (IST),APM status,APM last data (IST),Starting category,Starting since (IST),Why,Loop 1\n14-12-2026 17:30,Loop 2\n14-12-2026 18:10,Loop 3\n14-12-2026 18:50,Final category,Final status,Last APM packet",
            string.Join(",", tl.Header), "timeline columns, loop time in the header");
        T.Equal("861850061719585|861850061510000|861329084271502", string.Join("|", tl.Data.Select(r => r[0])), "every device, grouped by final main category, none last");
        var t0 = tl.Data[0];
        T.Equal("TN not receiving|Inactive|14-12-2026 11:08:00|Active|14-12-2026 19:02:15", string.Join("|", t0[2..7]), "cause and TN/APM status, date and time together");
        T.Equal("B4 No data / logs on APM|14 Dec 2026 17:26|no APM packets yet", string.Join("|", t0[7..10]), "starting category, since and why");
        T.Equal("B4 · Start|A1 · Updated\nAPM live|A1 · Retained", string.Join("|", t0[10..13]), "loop cells");
        T.Equal("A1 APM live, TN not live|TN Inactive · APM Active|14-12-2026 19:02:15 · Power 12.6 V · CSQ 27 · GPS fixed · Battery 0 V", string.Join("|", t0[13..16]), "final category, status, last packet");
        var t1 = tl.Data[1];
        T.Equal("B4 + B6 · Start|B4 + B6 · Retained|14 Dec 2026 17:30", t1[10] + "|" + t1[11] + "|" + t1[8], "several categories; no start change: since loop 1");
        T.Equal("TN Inactive · APM Unknown|No APM packet yet", t1[14] + "|" + t1[15], "no packet");
        var t2 = tl.Data[2];
        T.Equal("No issue now|B1 Main power disconnected|14 Dec 2026 09:00|B1 · Start|None · Updated\nCategory cleared|None · Retained|None", t2[2] + "|" + t2[7] + "|" + t2[8] + "|" + t2[10] + "|" + t2[11] + "|" + t2[12] + "|" + t2[13], "cleared category");

        var noLoops = R(Reports.SummaryData([], [], na, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 14), naChanges, At(14, 19, 5)), "Device timeline");
        T.Equal("Starting category,Starting since (IST),Why,Final category", string.Join(",", noLoops.Header[7..11]), "no loop yet: no loop columns");
        T.Equal("A1 APM live, TN not live|14 Dec 2026 17:40|APM live", string.Join("|", noLoops.Data[0][7..10]), "no loop yet: starts from what is open now");
        T.True(Reports.CategoryData(nad).Sheets[1].Name == "Device timeline", "category report: timeline second");
        // 15 Dec: the downloads leave out Devices, Category summary, Category changes and Currently offline.
        T.Equal("Summary,Device timeline,Offline events,Online events,_events_by_time,_categories_now,_category_starts,_top_reasons",
            string.Join(",", Reports.ForDownload(nad).Sheets.Select(x => x.Name)), "summary report sheets");
        T.Equal("Summary,Device timeline,_categories_now,_category_starts", string.Join(",", Reports.ForDownload(Reports.CategoryData(nad)).Sheets.Select(x => x.Name)), "category report sheets");

        // Category summary: A1-B6.
        var cs = R(gc, "Category summary");
        T.Equal("Code,Category,Rule,Devices now,Started in period,Cleared in period,Median duration,Longest duration,IMEIs now", string.Join(",", cs.Header), "summary columns");
        T.Equal("A1,A2,A3,B1,B2,B3,B4,B5,B6,C1", string.Join(",", cs.Data.Select(r => r[0])), "all categories");
        T.Equal("1", cs.Data.First(r => r[0] == "B1")[5], "B1 cleared once");
        T.Equal("27h 0m", cs.Data.First(r => r[0] == "B1")[7], "B1 longest = cleared period");

        // Chart data: hourly for one day, daily for longer.
        var ebt = R(g, "_events_by_time");
        T.Equal("Time,TN offline,APM offline,TN online,APM online", string.Join(",", ebt.Header), "chart columns");
        T.Equal(24, ebt.Data.Count, "24 hours");
        T.Equal("10:00,1,0,0,0", string.Join(",", ebt.Data[10]), "TN offline at 10:00");
        var g3 = Reports.SummaryData(mixed, mixed, State(), new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13), now: At(12, 20, 0));
        T.Equal("10 Dec,11 Dec,12 Dec", string.Join(",", R(g3, "_events_by_time").Data.Select(r => r[0])), "days");
        T.Equal("Time,A1,A2,A3,B1,B2,B3,B4,B5,B6,C1", string.Join(",", R(gc, "_category_starts").Header), "starts columns");
        T.Equal(1, R(gc, "_category_starts").Data.Sum(r => int.Parse(r[6])), "one B3 start");
        T.Equal(10, R(g, "_categories_now").Data.Count, "categories now");
        T.Equal("No data,3", string.Join(",", R(g, "_top_reasons").Data[0]), "top reason");

        // Separate category report: only the category sheets, with a category overview.
        var cr = Reports.CategoryData(gc);
        T.Equal("Summary,Device timeline,Category summary,Category changes,Devices,_categories_now,_category_starts", string.Join(",", cr.Sheets.Select(x => x.Name)), "category report sheets");
        T.True(cr.Title.StartsWith("APM Inactive Automation category report", StringComparison.Ordinal), "category report title");
        var co = R(cr, "Summary").All;
        T.Equal("3", co.First(r => r[0] == "Category changes in period")[1], "changes counted");
        T.Equal("1", co.First(r => r[0] == "Devices in any category at end of period")[1], "devices with a final category");
        T.True(co.Any(r => r[0] == "B3 Weak signal / low GPS") && !co.Any(r => r[0] == "Went offline in period"), "category rows only");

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
        T.Equal("1", Cell(fb, 1, "Devices uploaded"), "fallback keeps the data");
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
