using ApmIa;

/// <summary>One number, one rule: the live monitor boxes, the category buttons, the lists and the reports must agree.</summary>
static class CountTests
{
    public static void Run()
    {
        var now = DateTimeOffset.Parse("2026-12-25T06:30:00Z");
        var set = new MonitorSettings();
        var s = new AppState { Settings = set };
        var n = 0;
        foreach (var tn in new[] { Status.Active, Status.Inactive, Status.Unknown })
            foreach (var apm in new[] { Status.Active, Status.Inactive, Status.Unknown })
                foreach (var checkedApm in new[] { true, false })
                    foreach (var notOnTn in new[] { true, false })
                        foreach (var offTn in new[] { true, false })
                        {
                            var imei = (860000000000000 + n++).ToString();
                            s.Devices.Add(new Device(imei, "", now, TnMissed: offTn ? 2 : 0));
                            s.Status[imei] = new(imei, ServerState.New() with { Confirmed = tn }, ServerState.New() with { Confirmed = apm, LastCheckedAt = checkedApm ? now : null });
                            if (notOnTn) s.NotOnTn[imei] = now;
                        }
        foreach (var d in s.Devices)
        {
            var st = s.StateOf(d);
            var box = CrossCounts.Box(st);
            var cats = Categories.Evaluate(st, null, s.NotOnTn.ContainsKey(d.Imei), 0, set, now);
            var what = $"TN {s.Status[d.Imei].Tn.Confirmed}, APM {st.Apm.Confirmed}, checked {st.Apm.LastCheckedAt is not null}, notOnTn {s.NotOnTn.ContainsKey(d.Imei)}, offTn {d.OffTn}";
            T.Equal(box == "apm-only", cats.ContainsKey("A1"), "A1 is exactly the APM-only box: " + what);
            T.Equal(box == "tn-only", cats.ContainsKey("A3"), "A3 is exactly the TN-only box: " + what);
            if (d.OffTn || s.NotOnTn.ContainsKey(d.Imei)) T.Equal(Status.Unknown, st.Tn.Confirmed, "a device TN does not have carries no TN status: " + what);
            T.Equal(s.Status[d.Imei].Tn.LastCheckedAt, st.Tn.LastCheckedAt, "but when TN was last asked is kept, or TN passes would never complete: " + what);
        }

        // A1 and A3 follow the (already confirmed) server statuses: they start and clear on the same pass the boxes change.
        var none = new Dictionary<string, CategoryPeriod>();
        var empty = new Dictionary<string, string>();
        foreach (var code in new[] { "A1", "A3" })
        {
            var seen = new Dictionary<string, string> { [code] = "x" };
            var (open, started) = Categories.Step("x", none, seen, null, c => c, now);
            T.Equal(1, started.Count, code + " starts at once");
            var (left, cleared) = Categories.Step("x", open, empty, seen, c => c, now.AddMinutes(1));
            T.True(cleared.Count == 1 && left.Count == 0, code + " clears at once");
        }

        // Every page counts a device once under the same main category (B4 outranks B1 in the handover order).
        var one = new AppState();
        one.Devices.Add(new Device("860000000000001", "", now));
        one.Devices.Add(new Device("860000000000002", "", now, TnMissed: 2));
        one.Status["860000000000002"] = new("860000000000002", ServerState.New() with { Confirmed = Status.Inactive }, ServerState.New());
        one.Categories["860000000000001"] = new() { ["B1"] = new("B1", now, ""), ["B4"] = new("B4", now, "") };
        var day = JournalStore.IstDay(now);
        var summary = Reports.SummaryData([], [], one, day, day, day, []).Sheets[0].Rows.ToList();
        string[] Line(string label) => summary.First(r => r[0] == label);
        T.Equal("1|0", Line("B4 No data / logs on APM")[1] + "|" + Line("B1 Main power disconnected")[1], "the report uses the same main category as the follow-up pages");
        T.Equal("0|1", Line("Inactive now")[1] + "|" + Line("Total devices")[1], "the report's TN column leaves out a device TN no longer lists, as the live monitor does");
    }
}
