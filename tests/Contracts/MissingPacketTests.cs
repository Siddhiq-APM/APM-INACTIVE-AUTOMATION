using ApmIa;

/// <summary>The 92-devices case: APM has data but no readable position packet. The log window widens in steps, what APM
/// returned is summarised for the issue log, event evidence windows are bounded, and B4 says which case it is.</summary>
static class MissingPacketTests
{
    sealed class Spy : IApmEvidenceSource
    {
        public DateTimeOffset From, To;
        public Task<ApmResult> GetAsync(string imei, DateTimeOffset from, DateTimeOffset to, bool includeLogs, CancellationToken ct)
        { From = from; To = to; return Task.FromResult(new ApmResult(true, 200, null, null, [])); }
    }

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        // window steps: 3 h, then 24 h, then 72 h, and no further
        T.Equal(3.0, ApmLogWindow.For(0).TotalHours, "first look 3 h");
        T.Equal(24.0, ApmLogWindow.For(1).TotalHours, "second look 24 h");
        T.Equal(72.0, ApmLogWindow.For(2).TotalHours, "third look 72 h");
        T.Equal(72.0, ApmLogWindow.For(9).TotalHours, "never wider than 72 h");
        T.Equal(2, ApmLogWindow.Next(2), "the top step stays the top step");
        T.Equal(1, ApmLogWindow.Next(0), "one step up");

        // summary: counts by packet type, no payload, and says when PVT packets were too short to read
        var t = DateTimeOffset.Parse("2026-12-19T10:00:00Z");
        var logs = new List<ApmLogRow> { new(t, "$HBT,1,2,3*"), new(t, "$HBT,1,2,3*"), new(t, "$PVT,EVT,x"), new(t, "garbage"), new(t, "$PVT,a,b,c,d,e,f,g,h,i,j,k,l,m,n,o,p,q,r,s,t,u,v,w,x,y,z,aa,bb,cc*") };
        var sum = ApmLogWindow.Summary(logs);
        T.True(sum.StartsWith("5 logs: ", StringComparison.Ordinal), "count first: " + sum);
        T.True(sum.Contains("HBT x2") && sum.Contains("PVT x2") && sum.Contains("other x1"), "types counted: " + sum);
        T.True(sum.Contains("PVT unreadable x1") || sum.Contains("PVT unreadable x2"), "short PVT named: " + sum);
        T.False(sum.Contains("garbage") || sum.Contains("1,2,3"), "payload never copied: " + sum);
        T.Equal("no logs", ApmLogWindow.Summary([]), "empty answer said plainly");

        // evidence windows stay bounded
        var now = DateTimeOffset.Parse("2026-12-19T10:00:00Z");
        var spy = new Spy();
        var ec = new EvidenceCollector(spy);
        var st = DeviceState.New("861329084271502");
        // back online after 30 days offline: do not ask for 30 days of logs
        await ec.CollectAsync(new Transition("861329084271502", Server.Tn, Status.Active, now.AddMinutes(-2), "tn", now, now, now.AddDays(-30)), st, now, default);
        T.True(spy.From >= now.AddHours(-24), "an Active event asks for at most the last 24 h: " + spy.From);
        // went offline long before it was noticed: not days of logs after the stop
        await ec.CollectAsync(new Transition("861329084271502", Server.Tn, Status.Inactive, now.AddDays(-5), "tn", now, now, null), st, now, default);
        T.True(spy.To <= now.AddDays(-5).AddHours(24), "an Inactive event asks for logs up to 24 h after the last data: " + spy.To);
        T.True(spy.From == now.AddDays(-5).AddHours(-2), "and still starts 2 h before it");
        // recent events keep the old window
        await ec.CollectAsync(new Transition("861329084271502", Server.Tn, Status.Inactive, now.AddHours(-3), "tn", now, now, null), st, now, default);
        T.True(spy.To == now, "a recent stop still reads up to now");

        // B4 wording: recent APM data without a readable packet is not "APM has no logs"
        var s = new MonitorSettings();
        DeviceState Dev(DateTimeOffset? last) => DeviceState.New("861329084271502") with { Apm = ServerState.New() with { Confirmed = Status.Inactive, LastDataAt = last, LastCheckedAt = now } };
        var recent = Categories.Evaluate(Dev(now.AddHours(-1)), null, false, 0, s, now)["B4"];
        T.True(recent.Contains("no readable position packet"), "recent: " + recent);
        var old = Categories.Evaluate(Dev(now.AddDays(-9)), null, false, 0, s, now)["B4"];
        T.True(old.Contains("has no packets or logs"), "old keeps the old wording: " + old);
        T.True(Categories.Evaluate(Dev(null), null, false, 0, s, now)["B4"].Contains("no data, packets or logs"), "never keeps the old wording");
    }
}
