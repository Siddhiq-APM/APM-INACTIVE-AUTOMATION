using ApmIa;

static class StatusTests
{
    static TnRaw Raw(string? seen = null, string? popup = null, bool na = false, bool nf = false, bool ok = true, string? err = null)
        => new("861329084271502", ok, na, nf, popup, seen, null, null, err, 1);

    // 15 Dec: live monitor tiles count each server on its own row.
    static void ServerCountsSplit(DateTimeOffset now)
    {
        ServerState St(Status x) => ServerState.New() with { Confirmed = x };
        var states = new List<DeviceState>
        {
            new("1", St(Status.Inactive), St(Status.Unknown)),
            new("2", St(Status.Active), St(Status.Unknown)),
            new("3", St(Status.Unknown), St(Status.Active)),
        };
        MonitorEvent Ev(string imei, Server sv, Status d) => new(imei + sv + d, imei, "", sv, d, now, "tn", now, now, null, null, "", [], "");
        var today = new[] { Ev("1", Server.Tn, Status.Inactive), Ev("1", Server.Tn, Status.Inactive), Ev("1", Server.Apm, Status.Inactive), Ev("2", Server.Tn, Status.Active) };
        T.Equal(new ServerCounts(1, 1, 1, 1, 1), ServerCounts.Of(states, today, Server.Tn), "TN row: one each, repeat event counted once");
        T.Equal(new ServerCounts(1, 0, 2, 1, 0), ServerCounts.Of(states, today, Server.Apm), "APM row: only APM states and events");
        T.Equal(new ServerCounts(0, 0, 0, 0, 0), ServerCounts.Of([], [], Server.Tn), "no devices");

        // Both servers: all nine TN x APM pairs land in exactly one box
        var all = new List<DeviceState>(); var expect = new Dictionary<string, string>();
        foreach (var tn in new[] { Status.Active, Status.Inactive, Status.Unknown })
            foreach (var apm in new[] { Status.Active, Status.Inactive, Status.Unknown })
            {
                var d = new DeviceState($"{tn}{apm}", St(tn), St(apm)); all.Add(d);
                expect[d.Imei] = (tn, apm) switch { (Status.Active, Status.Active) => "both-live", (_, Status.Active) => "apm-only", (Status.Active, _) => "tn-only", (Status.Inactive, Status.Inactive) => "neither", _ => "unclear" };
            }
        T.True(all.All(d => CrossCounts.Box(d) == expect[d.Imei]), "every status pair is in the right box");
        T.Equal(new CrossCounts(1, 2, 2, 1, 3), CrossCounts.Of(all), "nine pairs: 1 both, 2 APM only, 2 TN only, 1 neither, 3 unclear");
        T.Equal(all.Count, CrossCounts.Filters.Sum(f => all.Count(d => CrossCounts.Matches(f, d) == true)), "each device matches exactly one filter");
        T.True(CrossCounts.Matches("tn-active", all[0]) is null, "other filters are not handled here");
        var a1 = all.Count(d => Categories.Evaluate(d, null, false, 0, new MonitorSettings(), now).ContainsKey("A1"));
        T.Equal(1, a1, "category A1 is the APM-only devices whose TN is inactive; the APM-only box also holds the TN-unknown one");
        foreach (var (f, sv, want) in new[] { ("tn-unknown", Server.Tn, Status.Unknown), ("apm-unknown", Server.Apm, Status.Unknown), ("tn-inactive", Server.Tn, Status.Inactive), ("apm-active", Server.Apm, Status.Active) })
            T.Equal(string.Join(",", states.Where(d => (sv == Server.Tn ? d.Tn : d.Apm).Confirmed == want).Select(d => d.Imei)),
                string.Join(",", states.Where(d => ServerCounts.Matches(f, d) == true).Select(d => d.Imei)), "filter " + f + " = the tile's devices");
        T.Null(ServerCounts.Matches("cat-A1", states[0]), "other filters are not server filters");
    }

    public static void Run()
    {
        var now = DateTimeOffset.Parse("2026-12-12T06:30:00Z");
        var s = new MonitorSettings();
        var want = DateTimeOffset.Parse("2026-12-12T05:30:00Z");
        T.Equal(want, StatusRules.ParseTnTime("12-12-26 11:00:00")!.Value.ToUniversalTime(), "parse yy");
        T.Equal(want, StatusRules.ParseTnTime("12-12-2026 11:00:00")!.Value.ToUniversalTime(), "parse yyyy");
        T.Null(StatusRules.ParseTnTime("garbage"), "parse garbage");
        T.Equal(Status.Inactive, StatusRules.ClassifyTn(Raw("12-12-26 09:59:00"), s, now).Status, "tn 2h1m");
        T.Equal(Status.Active, StatusRules.ClassifyTn(Raw("12-12-26 10:01:00"), s, now).Status, "tn active");
        var p = StatusRules.ClassifyTn(Raw(popup: "No Data Received for this vehicle"), s, now);
        T.Equal(Status.Inactive, p.Status, "popup status");
        T.Null(p.LastDataAt, "popup last data");
        T.Equal(Status.Unknown, StatusRules.ClassifyTn(Raw(popup: "No Data Received", na: true), s, now).Status, "not authenticated");
        T.Equal(Status.Unknown, StatusRules.ClassifyTn(Raw(nf: true), s, now).Status, "not found");
        var fut = StatusRules.ClassifyTn(Raw("12-12-26 12:10:00"), s, now);
        T.Equal(Status.Unknown, fut.Status, "future");
        T.Null(fut.LastDataAt, "future last data");
        T.Equal(Status.Active, StatusRules.ClassifyTn(Raw("12-12-26 10:00:00"), s, now).Status, "exactly 2h");
        T.Equal(Status.Active, StatusRules.ClassifyTn(Raw("12-12-26 12:05:00"), s, now).Status, "exactly 5m ahead");
        ServerCountsSplit(now);
        T.Equal(Status.Unknown, StatusRules.ClassifyApm(null, s, now), "apm null is unknown");
        T.Equal(Status.Active, StatusRules.ClassifyApm(now.AddHours(-1), s, now), "apm 1h");
        T.Equal(Status.Inactive, StatusRules.ClassifyApm(now.AddHours(-3), s, now), "apm 3h");
        T.Equal(Status.Unknown, StatusRules.ClassifyApm(now.AddHours(1), s, now), "apm future");
    }
}
