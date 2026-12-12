using ApmIa;

static class StatusTests
{
    static TnRaw Raw(string? seen = null, string? popup = null, bool na = false, bool nf = false, bool ok = true, string? err = null)
        => new("861329084271502", ok, na, nf, popup, seen, null, null, err, 1);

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
        T.Equal(Status.Unknown, StatusRules.ClassifyApm(null, s, now), "apm null is unknown");
        T.Equal(Status.Active, StatusRules.ClassifyApm(now.AddHours(-1), s, now), "apm 1h");
        T.Equal(Status.Inactive, StatusRules.ClassifyApm(now.AddHours(-3), s, now), "apm 3h");
        T.Equal(Status.Unknown, StatusRules.ClassifyApm(now.AddHours(1), s, now), "apm future");
    }
}
