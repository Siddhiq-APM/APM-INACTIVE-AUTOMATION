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
        s.Status[Imei(1)] = new(Imei(1), Tn(Status.Active, Status.Active, refreshed.AddHours(2)), ServerState.New());
        s.Status[Imei(2)] = new(Imei(2), Tn(Status.Inactive, Status.Inactive, refreshed.AddHours(2)), ServerState.New());
        s.Status[Imei(3)] = new(Imei(3), Tn(Status.Inactive, Status.Inactive, refreshed.AddHours(-9)), ServerState.New());
        s.Status[Imei(4)] = new(Imei(4), Tn(Status.Inactive, Status.Inactive, refreshed.AddHours(1)), ServerState.New());
        var data = new TnReportData(refreshed, now, 2, 3, [new(Imei(1), "V1", refreshed.AddHours(-3), 3, "F"), new(Imei(2), "V2", refreshed.AddHours(-4), 4, "F"), new(Imei(3), "V3", null, 9, "F")]);
        var v = TnReportMath.Cross(data, s, now, null, false);
        T.True(v.Has && v.Inactive == 3 && v.BackLive == 1 && v.StillInactive == 2 && v.NotInReport == 1, "3 in the report, 1 back live, 2 still inactive, 1 inactive device not in the report");
        T.False(v.Stale, "five hours old is not stale");
        T.True(TnReportMath.Cross(data, s, refreshed.AddHours(25), null, false).Stale, "over 24 hours old is stale");
        T.False(TnReportMath.Cross(null, s, now, "x", false).Has, "no report read yet");

        // the status workbook has the summary, every device, and the cross-check sheet with one result per report row
        var wb = StatusNow.Workbook(s, data, now);
        List<string[]> Sh(int n) { using var z = new System.IO.Compression.ZipArchive(new MemoryStream(wb)); using var st = z.GetEntry($"xl/worksheets/sheet{n}.xml")!.Open();
            System.Xml.Linq.XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main"; return [.. System.Xml.Linq.XDocument.Load(st).Descendants(ns + "row").Select(r => r.Descendants(ns + "t").Select(x => x.Value).ToArray())]; }
        var sum = Sh(1); var dev = Sh(2); var rep = Sh(3);
        T.True(sum.Any(r => r[0] == "Back live since TN's refresh" && r[1] == "1") && sum.Any(r => r[0] == "Inactive in TN's report" && r[1] == "3"), "summary holds the report numbers");
        T.Equal(5, dev.Count, "a header and four devices");
        T.Equal("Back live", rep[1][7], "device 1 is back live"); T.Equal("Still inactive", rep[2][7], "device 2 still inactive"); T.Equal("Still inactive", rep[3][7], "device 3 not read since: still inactive");
        T.False(string.Join("|", rep.SelectMany(x => x)).Contains("owner", StringComparison.OrdinalIgnoreCase), "no owner details in the workbook");
    }
}
