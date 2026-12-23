using ApmIa;

/// <summary>TN's inactive report: India-time parsing, the 09:00 / 21:00 slots, the cross-check against the app's own readings, and the status workbook.</summary>
static class TnReportTests
{
    static string Imei(int n) => "86132908" + n.ToString("D7");

    public static void Run()
    {
        var ist = TimeSpan.FromHours(5.5);
        T.Equal(new DateTimeOffset(2026, 12, 17, 13, 16, 12, ist), TnReportMath.ParseIst("17/12/2026 13:16:12")!.Value, "Last Refreshed is India time");
        T.Equal(new DateTimeOffset(2026, 12, 17, 17, 8, 0, ist), TnReportMath.ParseIst("17/12/2026 05:08:00 PM")!.Value, "a device's last data is India time, 12-hour clock");
        T.True(TnReportMath.ParseIst("not a date") is null && TnReportMath.ParseIst(null) is null, "unreadable text is not a time");

        // the latest 09:00 or 21:00 India time that has passed
        T.Equal(new DateTimeOffset(2026, 12, 22, 9, 0, 0, ist), TnReportService.LastSlot(new DateTimeOffset(2026, 12, 22, 12, 0, 0, ist)), "noon: this morning's slot");
        T.Equal(new DateTimeOffset(2026, 12, 21, 21, 0, 0, ist), TnReportService.LastSlot(new DateTimeOffset(2026, 12, 22, 8, 0, 0, ist)), "early morning: last night's slot");
        T.Equal(new DateTimeOffset(2026, 12, 22, 21, 0, 0, ist), TnReportService.LastSlot(new DateTimeOffset(2026, 12, 22, 21, 0, 1, ist)), "just after 21:00: tonight's slot");

        // cross-check: A back live (read after the refresh, live), B still inactive (read, still inactive), C never read since, D not in the report but inactive
        var refreshed = new DateTimeOffset(2026, 12, 22, 6, 0, 0, ist); var now = refreshed.AddHours(5);
        var s = new AppState();
        foreach (var i in new[] { 1, 2, 3, 4 }) s.Devices.Add(new Device(Imei(i), "TN00AA000" + i, now));
        ServerState Tn(Status confirmed, Status last, DateTimeOffset? checkedAt) => ServerState.New() with { Confirmed = confirmed, LastReading = last, LastCheckedAt = checkedAt };
        s.Status[Imei(1)] = new(Imei(1), Tn(Status.Active, Status.Active, refreshed.AddHours(2)), ServerState.New() with { Confirmed = Status.Active });
        s.Status[Imei(2)] = new(Imei(2), Tn(Status.Inactive, Status.Inactive, refreshed.AddHours(2)), ServerState.New() with { Confirmed = Status.Active });
        s.Status[Imei(3)] = new(Imei(3), Tn(Status.Inactive, Status.Inactive, refreshed.AddHours(-9)), ServerState.New() with { Confirmed = Status.Inactive });
        s.Categories[Imei(1)] = new() { ["A1"] = new("A1", refreshed.AddDays(-1), "x") }; s.Categories[Imei(3)] = new() { ["B4"] = new("B4", refreshed.AddDays(-1), "x") };
        s.Status[Imei(4)] = new(Imei(4), Tn(Status.Inactive, Status.Inactive, refreshed.AddHours(1)), ServerState.New());
        var data = new TnReportData(refreshed, now, 2, 3, [new(Imei(1), "V1", refreshed.AddHours(-3), 3, "F"), new(Imei(2), "V2", refreshed.AddHours(-4), 4, "F"), new(Imei(3), "V3", null, 9, "F")]);
        var v = TnReportMath.Cross(data, s, now, null, false);
        T.True(v.Has && v.Inactive == 3 && v.BackLive == 1 && v.StillInactive == 2 && v.NotInReport == 1, "3 in the report, 1 back live, 2 still inactive, 1 inactive device not in the report");
        T.True(v.Boxes == new CrossCounts(1, 1, 0, 1, 0), "the report's devices today: 1 live on both, 1 on APM only, 1 on neither");
        T.False(v.Stale, "five hours old is not stale");
        T.True(TnReportMath.Cross(data, s, refreshed.AddHours(25), null, false).Stale, "over 24 hours old is stale");
        T.False(TnReportMath.Cross(null, s, now, "x", false).Has, "no report read yet");

        // the status workbook is the report only: summary, one row per report device, and the timeline (no sheet of every device)
        var loops = new List<CategoryLoop> { new(refreshed.AddHours(1), new() { [Imei(3)] = new() { ["B4"] = "no data" } }), new(refreshed.AddHours(3), new() { [Imei(1)] = new() { ["A1"] = "apm only" } }) };
        var wb = StatusNow.Workbook(s, data, now, loops, []);
        List<string[]> Sh(int n) { using var z = new System.IO.Compression.ZipArchive(new MemoryStream(wb)); using var st = z.GetEntry($"xl/worksheets/sheet{n}.xml")!.Open();
            System.Xml.Linq.XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main"; return [.. System.Xml.Linq.XDocument.Load(st).Descendants(ns + "row").Select(r => r.Descendants(ns + "t").Select(x => x.Value).ToArray())]; }
        var sum = Sh(1); var rep = Sh(2); var line = Sh(3);
        T.True(sum.Any(r => r[0] == "Back live since TN's refresh" && r[1] == "1") && sum.Any(r => r[0] == "Inactive in TN's report" && r[1] == "3"), "summary holds the report numbers");
        T.True(sum.Any(r => r[0] == "Live on both" && r[1] == "1" && sum.IndexOf(r) > 8) && sum.Any(r => r[0] == "Not live on either" && r[1] == "1" && sum.IndexOf(r) > 8), "summary: the report's devices by box today");
        var byStart = sum.SkipWhile(r => r[0] != "By the category it started in").Skip(1).TakeWhile(r => r.Length > 1 && r[0] != "").ToList();
        T.True(byStart.Any(r => r[0] == "B4 No data / logs on APM" && r[^1] == "1") && byStart.Any(r => r[0].StartsWith("None")), "by starting category: device 3 started in B4 (first loop), the others in none");
        T.Equal(4, line.Count, "the timeline sheet lists the three report devices and a header");
        T.True(rep[1].Length == 13 && rep[1][9] == "Live on both" && rep[1][10] == "None" && rep[1][11] == "A1", "device row: box, starting category, category now");
        T.Equal(4, rep.Count, "a header and the three devices TN reports (device 4 is not in TN's report)");
        T.Equal("Back live", rep[1][12], "device 1 is back live"); T.Equal("Still inactive", rep[2][12], "device 2 still inactive"); T.Equal("Still inactive", rep[3][12], "device 3 not read since: still inactive");
        T.False(string.Join("|", rep.SelectMany(x => x)).Contains("owner", StringComparison.OrdinalIgnoreCase), "no owner details in the workbook");
        T.False(sum.Concat(rep).Concat(line).Any(r => r.Contains(Imei(4))), "the all-devices list is gone: a device not in TN's report is not listed");
        var book = StatusNow.Build(s, data, now, loops, []);
        T.Equal(3, book.Plain.Count, "three sheets: Summary, TN inactive devices, TN report timeline");
        T.Equal(1, StatusNow.Build(s, null, now).Plain.Count, "before TN's report is read the workbook only says so");
    }
}
