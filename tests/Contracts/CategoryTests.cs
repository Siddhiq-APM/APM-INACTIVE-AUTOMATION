using ApmIa;

static class CategoryTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
    static readonly MonitorSettings S = new();

    static ServerState Srv(Status s, DateTimeOffset? last) => ServerState.New() with { Confirmed = s, LastDataAt = last, LastCheckedAt = Now };
    static DeviceState St(Status tn, Status apm, DateTimeOffset? tnLast = null, DateTimeOffset? apmLast = null) =>
        new("861329084271502", Srv(tn, tnLast ?? Now.AddHours(-3)), Srv(apm, apmLast ?? Now.AddHours(-3)));
    static DeviceInfo Info(double? main = 13, double? bat = 4.1, int? csq = 20, int? sats = 12, DateTimeOffset? lowSince = null, DateTimeOffset? ota = null) =>
        new(Now.AddHours(-3), csq, main, bat, "Airtel", "1.6.4", true, sats, lowSince, ota);
    static string Codes(Dictionary<string, string> c) => string.Join(",", c.Keys.OrderBy(k => k, StringComparer.Ordinal));
    static Dictionary<string, string> Eval(DeviceState st, DeviceInfo? i, bool notOnTn = false, int offline = 0, DateTimeOffset? now = null) =>
        Categories.Evaluate(st, i, notOnTn, offline, S, now ?? Now);

    public static void Run()
    {
        // A1: APM live, TN not; never for a device TN does not list
        T.Equal("A1", Codes(Eval(St(Status.Inactive, Status.Active), Info())), "A1");
        T.Equal("A1", Codes(Eval(St(Status.Unknown, Status.Active), Info(), notOnTn: true)), "not on TN is A1");
        T.True(Eval(St(Status.Unknown, Status.Active), Info(), notOnTn: true)["A1"].Contains("not registered on TN"), "A1 says not registered");
        T.Equal("B5", Codes(Eval(St(Status.Unknown, Status.Inactive), Info(), notOnTn: true)), "not on TN + APM stopped is B5");
        T.Equal("", Codes(Eval(St(Status.Active, Status.Active), Info())), "healthy");
        // A3: live on TN, APM unknown or inactive: its own category, never B4 (the owner's rule, 20 Dec)
        T.Equal("A3", Codes(Eval(St(Status.Active, Status.Unknown), null)), "TN live + APM unknown is A3, not B4");
        T.Equal("A3", Codes(Eval(St(Status.Active, Status.Inactive), null)), "TN live + APM inactive with no packets is A3, not B4");
        T.False(Eval(St(Status.Active, Status.Active), null).ContainsKey("B4"), "live on both: never B4 even without a position packet");
        T.Equal("B4", Codes(Eval(St(Status.Inactive, Status.Unknown), null)), "B4 stays for devices live on neither server");
        // A2: 3+ offline events in 48 h (handover), on top of anything else
        T.Equal("A2", Codes(Eval(St(Status.Active, Status.Active), Info(), offline: 3)), "A2"); T.False(Codes(Eval(St(Status.Active, Status.Active), Info(), offline: 2)).Contains("A2"), "two events are not flapping");
        T.Equal("", Codes(Eval(St(Status.Active, Status.Active), Info(), offline: 1)), "one drop is not flapping");
        // B1 counts while still reporting (power cut on battery); B3 needs APM off
        T.Equal("B1", Codes(Eval(St(Status.Inactive, Status.Inactive), Info(main: 9.9))), "B1 below 10 V");
        T.Equal("B1", Codes(Eval(St(Status.Active, Status.Active), Info(main: 0))), "power cut while APM live is B1");
        T.Equal("", Codes(Eval(St(Status.Active, Status.Active, apmLast: Now), Info(main: 0) with { At = Now.AddHours(-7) })), "live device with a 7 h old $PVT is not judged");
        T.Equal("B1", Codes(Eval(St(Status.Inactive, Status.Inactive, apmLast: Now), Info(main: 0) with { At = Now.AddHours(-7) })), "stopped device keeps its last reading");
        T.Equal("", Codes(Eval(St(Status.Active, Status.Active), Info(csq: 5))), "B3 only when APM stopped");
        T.Equal("B3", Codes(Eval(St(Status.Inactive, Status.Inactive), Info(csq: 11))), "B3 weak CSQ");
        T.Equal("B3", Codes(Eval(St(Status.Inactive, Status.Inactive), Info(sats: 6))), "B3 few satellites");
        T.True(Eval(St(Status.Inactive, Status.Inactive), Info(csq: 9, sats: 4))["B3"].Contains("CSQ 9, 4 satellites"), "B3 evidence");
        // B2: main on, battery low for 6 h+
        T.Equal("B2", Codes(Eval(St(Status.Inactive, Status.Inactive), Info(bat: 3.4, lowSince: Now.AddHours(-10)))), "B2 after 6 h");
        T.Equal("A3", Codes(Eval(St(Status.Active, Status.Inactive), Info(bat: 3.4, lowSince: Now.AddHours(-5)))), "B2 not before 6 h");
        T.Equal("B2", Codes(Eval(St(Status.Active, Status.Active), Info(bat: 3.4, lowSince: Now.AddHours(-10)))), "B2 while still reporting");
        T.Equal("A3", Codes(Eval(St(Status.Active, Status.Inactive), null)), "TN live, APM has a time but no packets: A3 (was B4)");
        // B4: checked, never any APM data
        T.Equal("B4", Codes(Eval(new("861329084271502", Srv(Status.Inactive, Now), ServerState.New() with { LastCheckedAt = Now }), null)), "B4");
        // B5: off on both, healthy last packet, no OTA; not when an OTA alert came
        T.Equal("B5", Codes(Eval(St(Status.Inactive, Status.Inactive), Info())), "B5");
        T.Equal("", Codes(Eval(St(Status.Inactive, Status.Inactive), Info(ota: Now.AddHours(-4)))), "OTA explains the stop");
        T.Equal("B1", Codes(Eval(St(Status.Inactive, Status.Inactive), Info(main: 0))), "power cut is B1, not B5");
        // B6: off on both for 10+ days
        var old = Now.AddDays(-11);
        T.Equal("B1,B6", Codes(Eval(St(Status.Inactive, Status.Inactive, old, old), Info(main: 0))), "B6 with B1");

        // Step: start needs two passes, clear needs two passes
        var none = new Dictionary<string, CategoryPeriod>();
        var b1 = new Dictionary<string, string> { ["B1"] = "power 0 V" };
        var empty = new Dictionary<string, string>();
        string Clear(string code) => $"No longer met: {Categories.Rule(code, S)} · now: TN Active, APM Active";
        var (o1, c1) = Categories.Step("x", none, b1, null, Clear, Now);
        T.Equal(0, c1.Count, "first sighting does not start");
        var (o2, c2) = Categories.Step("x", o1, b1, b1, Clear, Now.AddMinutes(1));
        T.Equal("Started:B1", string.Join(",", c2.Select(c => c.Change + ":" + c.Code)), "second sighting starts");
        T.Equal(Now.AddMinutes(1), o2["B1"].Since, "since stored");
        // an open category follows the data: same start, newer evidence, no journal line
        var b1new = new Dictionary<string, string> { ["B1"] = "power 0 V, newer packet" };
        var (o2b, c2b) = Categories.Step("x", o2, b1new, b1, Clear, Now.AddMinutes(2));
        T.Equal(0, c2b.Count, "newer evidence writes no change line");
        T.Equal("power 0 V, newer packet", o2b["B1"].Evidence, "open category shows the newest evidence");
        T.Equal(Now.AddMinutes(1), o2b["B1"].Since, "and keeps its start");
        // B1 is read off the newest packet: it clears on the first pass without it
        var (o4, c4) = Categories.Step("x", o2, empty, b1, Clear, Now.AddMinutes(2));
        T.Equal("Cleared:B1", string.Join(",", c4.Select(c => c.Change + ":" + c.Code)), "a recovered reading clears B1 at once");
        T.Equal(Now.AddMinutes(1), c4[0].Since, "clear keeps the period start");
        T.Equal(0, o4.Count, "nothing open");
        // the others (A1 here) need two clean passes
        var a1 = new Dictionary<string, string> { ["A1"] = "apm live, tn not" };
        var (oa, _) = Categories.Step("x", none, a1, a1, Clear, Now);
        var (oa2, ca2) = Categories.Step("x", oa, empty, a1, Clear, Now.AddMinutes(1));
        T.Equal(0, ca2.Count, "one miss does not clear A1");
        var (oa3, ca3) = Categories.Step("x", oa2, empty, empty, Clear, Now.AddMinutes(2));
        T.Equal("Cleared:A1", string.Join(",", ca3.Select(c => c.Change + ":" + c.Code)), "two misses clear A1");
        T.True(c4[0].Evidence.StartsWith("No longer met: main power below 10 V", StringComparison.Ordinal) && c4[0].Evidence.Contains(" · now: TN "), "cleared says which rule stopped and what is true now");
        T.True(Categories.All.All(c => Categories.Rule(c.Code, new MonitorSettings()).Length > 0), "every category has a rule line");

        // Track: battery low while main on starts the clock; charging resets it; OTA alert is remembered
        var p1 = Categories.Track(null, Info(bat: 3.4) with { At = Now }, false, S);
        T.Equal(Now, p1.BatteryLowSince, "low battery clock starts");
        var p2 = Categories.Track(p1, Info(bat: 3.3) with { At = Now.AddHours(2) }, true, S);
        T.Equal(Now, p2.BatteryLowSince, "clock keeps running");
        T.Equal(Now.AddHours(2), p2.OtaAt, "OTA remembered");
        var p3 = Categories.Track(p2, Info(bat: 4.0) with { At = Now.AddHours(3) }, false, S);
        T.Equal(null, p3.BatteryLowSince, "charging resets");
        T.Equal(Now.AddHours(2), p3.OtaAt, "OTA carried forward");
        var p4 = Categories.Track(p1, Info(main: 0, bat: 3.4) with { At = Now.AddHours(1) }, false, S);
        T.Equal(null, p4.BatteryLowSince, "main power off is not 'not charging'");

        // Satellites parsed from PVT field 17
        var pvt = "$PVT,APMG,1.6.4,NR,02,H,861329081179070,UNKNOWN,1,13122026,014044,0.0,N,0.0,E,0.00,0.0,05,0.00,0.00,0.00,Airtel,1,1,14.2,4.2,0,C,24,00,00";
        T.Equal(5, Ais140.Info(Now, pvt)!.Sats, "satellites");
    }
}
