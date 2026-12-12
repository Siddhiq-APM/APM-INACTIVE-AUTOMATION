using ApmIa;

static class ReasonTests
{
    const string Imei = "861329084271502";
    static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-12T06:00:00Z");
    static readonly MonitorSettings S = new();

    internal static string Pvt(string power = "1", string battery = "4.1", string gsm = "25", string ignition = "1",
        string speed = "0.0", string tail = "", DateTimeOffset? dev = null)
    {
        var d = dev ?? T0;
        var f = new string[29];
        Array.Fill(f, "");
        f[0] = "$PVT"; f[1] = "ABC"; f[2] = "V1.0"; f[3] = "NR"; f[4] = "1"; f[5] = "L"; f[6] = Imei; f[7] = "TN01AB1234";
        f[8] = "1"; f[9] = d.ToString("ddMMyyyy"); f[10] = d.ToString("HHmmss");
        f[11] = "12.9716"; f[12] = "N"; f[13] = "77.5946"; f[14] = "E"; f[15] = speed; f[16] = "90";
        f[17] = "9"; f[18] = "900"; f[19] = "1.2"; f[20] = "0.9"; f[21] = "Airtel";
        f[22] = ignition; f[23] = power; f[24] = "12.4"; f[25] = battery; f[26] = "0"; f[27] = "C"; f[28] = gsm;
        return string.Join(",", f) + tail + "*";
    }

    static PacketInfo P(int min, string raw) => Ais140.ToPacket(T0.AddMinutes(min), raw);

    static Evidence Inactive(PacketInfo[] before, Status other = Status.Inactive, Server sv = Server.Tn, PacketInfo[]? after = null)
        => new(new Transition(Imei, sv, Status.Inactive, T0, "tn", T0, T0, null), other, null, before, after ?? [], true);

    static Evidence Active(PacketInfo[] before, PacketInfo[] after, Status other = Status.Inactive,
        DateTimeOffset? otherSince = null, Server sv = Server.Tn)
        => new(new Transition(Imei, sv, Status.Active, T0, "tn", T0, T0, T0.AddHours(-1)), other, otherSince, before, after, true);

    static string Primary(Evidence e) => ReasonEngine.Explain(e, S).Primary;

    public static void Run()
    {
        // findings: exact values, problems first
        var st = new MonitorSettings();
        var before = new[] { P(0, Pvt(power: "0", battery: "3.2", gsm: "7")) };
        var after = new[] { P(30, Pvt()) };
        var fs = ReasonEngine.Findings(Server.Tn, Status.Inactive, before, after, st);
        T.True(fs[0].Problem && fs[0].Item == "Server" && fs[0].Value.Contains("APM is live"), "server issue first");
        T.True(fs.Any(f => f.Item == "Main power" && f.Problem && f.Value.StartsWith("DISCONNECTED")), "power finding");
        T.True(fs.Any(f => f.Item == "Signal" && f.Problem && f.Value.Contains("CSQ 7")), "csq finding");
        T.True(fs.Any(f => f.Item == "Internal battery" && f.Problem), "battery finding");
        T.True(fs.Any(f => f.Item == "GPS" && !f.Problem), "gps fixed");
        var nogps = ReasonEngine.Findings(Server.Apm, Status.Inactive, [P(0, Pvt().Replace(",1,12", ",0,12"))], [], st);
        T.True(nogps.Any(f => f.Item == "GPS" && f.Problem), "gps not fixed");
        T.True(ReasonEngine.Findings(Server.Tn, Status.Inactive, [], [], st)[0].Problem, "no logs is a problem");
        // coming back after a sleep pattern: bursts with long gaps during the TN outage
        var bursts = new[] { P(0, Pvt()), P(60, Pvt()), P(61, Pvt()), P(120, Pvt()), P(180, Pvt()) };
        var back = ReasonEngine.Findings(Server.Tn, Status.Active, [bursts[0]], bursts[1..], st, T0, T0.AddMinutes(180));
        T.True(back[0].Item == "APM during outage" && back[0].Value.Contains("bursts"), "sleep bursts explained");
        var dark = ReasonEngine.Findings(Server.Tn, Status.Active, [bursts[0]], [bursts[4]], st, T0, T0.AddMinutes(180));
        T.True(dark[0].Value.Contains("APM either"), "no APM data during outage");

        // parsing
        var pvt = Ais140.ParsePvt(Pvt(power: "0", battery: "3.2", gsm: "7", ignition: "0", speed: "1.5"));
        T.NotNull(pvt, "pvt parsed");
        T.Equal(false, pvt!.MainPowerConnected, "power");
        T.Equal(3.2, pvt.BatteryVoltage, "battery");
        T.Equal(7, pvt.Gsm, "gsm");
        T.Equal(false, pvt.Ignition, "ignition");
        T.Equal(DateTimeOffset.Parse("2026-12-12T06:00:00Z"), pvt.DeviceTime, "device time");
        T.Null(Ais140.ParsePvt("$HEL,a,b"), "non-pvt");
        T.Equal("03", string.Join(",", Ais140.AlertIds("$ALT,x,BD:03,y")), "alert BD:03");
        T.Equal(0, Ais140.AlertIds(Pvt()).Length, "coordinates are not alerts");
        T.Equal(0, Ais140.AlertIds("$ALT,TA:09").Length, "TA code alone is ambiguous");
        T.Equal("09", string.Join(",", Ais140.AlertIds("alert id 9 TA:09")), "explicit 09");

        // inactive 1-8
        T.Equal(Reasons.ForwardingToTn, Primary(Inactive([P(0, Pvt())], Status.Active, after: [P(1, Pvt())])), "i1");
        T.Equal(Reasons.MainPowerOff, Primary(Inactive([P(0, Pvt(power: "0"))], Status.Active)), "i1 lagging APM, no after");
        T.Equal(Reasons.ForwardingToTn, Primary(Inactive([P(0, Pvt(power: "0"))], Status.Active, after: [P(1, Pvt())])), "i1 after wins");
        T.Equal(Reasons.MainPowerOff, Primary(Inactive([P(0, Pvt(power: "0"))])), "i2");
        T.Equal(Reasons.MainPowerOff, Primary(Inactive([P(0, "$ALT,BD:03")])), "i2 alert");
        T.Equal(Reasons.Tamper, Primary(Inactive([P(0, "$ALT,alert id 16")])), "i3");
        var r4 = ReasonEngine.Explain(Inactive([P(0, Pvt(power: "0", battery: "3.0"))]), S);
        T.True(r4.Supporting.Contains(Reasons.BatteryDrained), "i4 supporting");
        T.Equal(Reasons.WeakNetwork, Primary(Inactive([P(0, Pvt(gsm: "4"))])), "i5");
        T.Equal(Reasons.Parked, Primary(Inactive([P(0, Pvt(ignition: "0"))])), "i6");
        T.Equal(Reasons.StoppedNoClue, Primary(Inactive([P(0, Pvt())])), "i7");
        T.Equal(Reasons.NoLogs, Primary(Inactive([])), "i8");

        // multiple matches
        var m = ReasonEngine.Explain(Inactive([P(0, Pvt(power: "0", gsm: "3"))]), S);
        T.Equal(Reasons.MainPowerOff, m.Primary, "multi primary");
        T.True(m.Supporting.Contains(Reasons.WeakNetwork), "multi supporting");
        T.True(m.EvidenceLines.Length > 0, "evidence lines");
        // APM transition never blames forwarding
        T.Equal(Reasons.StoppedNoClue, Primary(Inactive([P(0, Pvt())], Status.Active, Server.Apm)), "apm no rule 1");

        // active 1-7
        var b = P(-5, Pvt());
        T.Equal(Reasons.ForwardingResumed, Primary(Active([b], [P(1, Pvt())], Status.Active, T0.AddHours(-2))), "a1");
        T.Equal(Reasons.ResumedNoClue, Primary(Active([b], [P(1, Pvt())], Status.Active, T0.AddHours(-2), Server.Apm)), "apm no a1");
        T.Equal(Reasons.Restarted, Primary(Active([b], [P(1, "$LGN,1,2,3")])), "a2");
        T.Equal(Reasons.PowerRestored, Primary(Active([b], [P(1, "$ALT,BR:06")])), "a3 alert");
        T.Equal(Reasons.PowerRestored, Primary(Active([P(-5, Pvt(power: "0"))], [P(1, Pvt())])), "a3 pvt");
        var old = Enumerable.Range(1, 10).Select(i => P(i, Pvt(dev: T0.AddMinutes(i - 30)))).ToArray();
        T.Equal(Reasons.Backlog, Primary(Active([b], old)), "a4");
        T.Equal(Reasons.Started, Primary(Active([b], [P(1, "$ALT,IN:07")])), "a5 alert");
        T.Equal(Reasons.Started, Primary(Active([P(-5, Pvt(ignition: "0"))], [P(1, Pvt())])), "a5 pvt");
        T.Equal(Reasons.NetworkRecovered, Primary(Active([P(-5, Pvt(gsm: "3"))], [P(1, Pvt(gsm: "20"))])), "a6");
        T.Equal(Reasons.ResumedNoClue, Primary(Active([b], [P(1, Pvt())])), "a7");
    }
}
