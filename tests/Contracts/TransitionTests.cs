using ApmIa;

static class TransitionTests
{
    const string Imei = "861329084271502";
    static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-12T06:00:00Z");

    static Reading R(Server sv, Status st, int min, int? slot, DateTimeOffset? last = null, bool popup = false)
        => new(Imei, sv, st, last, T0.AddMinutes(min), slot, popup, null, null);

    static DetectorResult Step(DeviceState s, Reading r) => TransitionDetector.Apply(s, r, r.CheckedAt);

    public static void Run()
    {
        // Main TN sequence
        var a = Step(DeviceState.New(Imei), R(Server.Tn, Status.Active, 0, 0));
        T.Null(a.Transition, "baseline transition");
        T.Equal(Status.Active, a.Next.Tn.Confirmed, "baseline confirmed");
        T.False(a.NeedsConfirm, "baseline needs confirm");

        var b = Step(a.Next, R(Server.Tn, Status.Inactive, 10, 0, T0.AddMinutes(-130)));
        T.Null(b.Transition, "first inactive transition");
        T.True(b.NeedsConfirm, "first inactive needs confirm");
        T.True(b.Next.Tn.Suspected, "first inactive suspected");
        T.Equal<int?>(0, b.Next.Tn.SuspectSlot, "first inactive slot");

        var c = Step(b.Next, R(Server.Tn, Status.Inactive, 12, 0, T0.AddMinutes(-130)));
        T.Null(c.Transition, "same slot transition");
        T.True(c.NeedsConfirm, "same slot needs confirm");

        var d = Step(c.Next, R(Server.Tn, Status.Inactive, 13, 3, T0.AddMinutes(-130)));
        T.NotNull(d.Transition, "slot 3 transition");
        T.Equal(Status.Inactive, d.Transition!.To, "slot 3 to");
        T.Equal(T0.AddMinutes(-130), d.Transition.LastDataAt, "slot 3 last data");
        T.Equal("tn", d.Transition.LastDataSource, "slot 3 source");
        T.Equal(T0.AddMinutes(10), d.Transition.DetectedAt, "slot 3 detected");
        T.Equal(T0.AddMinutes(13), d.Transition.ConfirmedAt, "slot 3 confirmed");
        T.False(d.Next.Tn.Suspected, "slot 3 suspected");
        T.False(d.NeedsConfirm, "slot 3 needs confirm");

        var e = Step(d.Next, R(Server.Tn, Status.Unknown, 20, 1));
        T.Null(e.Transition, "unknown transition");
        T.False(e.NeedsConfirm, "unknown needs confirm");
        T.Equal(Status.Inactive, e.Next.Tn.Confirmed, "unknown confirmed");
        T.Equal(Status.Unknown, e.Next.Tn.LastReading, "unknown last reading");
        T.Equal<DateTimeOffset?>(T0.AddMinutes(20), e.Next.Tn.LastCheckedAt, "unknown checked");

        var f = Step(e.Next, R(Server.Tn, Status.Active, 25, 2, T0.AddMinutes(24)));
        T.NotNull(f.Transition, "active transition");
        T.Equal(Status.Active, f.Transition!.To, "active to");
        T.Equal<DateTimeOffset?>(T0.AddMinutes(-130), f.Transition.PreviousSince, "active previous since");
        T.Equal(T0.AddMinutes(24), f.Transition.LastDataAt, "active last data");
        T.Equal<DateTimeOffset?>(T0.AddMinutes(25), f.Next.Tn.Since, "active since");
        T.Equal(Status.Unknown, f.Next.Apm.Confirmed, "apm untouched");

        // Active clears suspicion
        var g = Step(DeviceState.New(Imei), R(Server.Tn, Status.Active, 0, 0));
        g = Step(g.Next, R(Server.Tn, Status.Inactive, 10, 0, T0.AddMinutes(-130)));
        g = Step(g.Next, R(Server.Tn, Status.Active, 11, 0, T0.AddMinutes(10)));
        T.Null(g.Transition, "clear transition");
        T.False(g.Next.Tn.Suspected, "clear suspected");
        T.Null(g.Next.Tn.SuspectSlot, "clear slot");
        T.Null(g.Next.Tn.SuspectedAt, "clear at");
        T.False(g.NeedsConfirm, "clear needs confirm");

        // Popup fallback to previous TN time
        var h = Step(DeviceState.New(Imei), R(Server.Tn, Status.Active, 0, 0, T0.AddMinutes(-5)));
        h = Step(h.Next, R(Server.Tn, Status.Inactive, 10, 0, popup: true));
        h = Step(h.Next, R(Server.Tn, Status.Inactive, 13, 1, popup: true));
        T.Equal(T0.AddMinutes(-5), h.Transition!.LastDataAt, "popup last data");
        T.Equal("tn", h.Transition.LastDataSource, "popup source");

        // Fallback to APM time
        var tnActive = ServerState.New() with { Confirmed = Status.Active, Since = T0 };
        var withApm = new DeviceState(Imei, tnActive, ServerState.New() with { Confirmed = Status.Active, LastDataAt = T0.AddHours(-3) });
        var i = Step(withApm, R(Server.Tn, Status.Inactive, 10, 0, popup: true));
        i = Step(i.Next, R(Server.Tn, Status.Inactive, 13, 1, popup: true));
        T.Equal("apm", i.Transition!.LastDataSource, "apm fallback source");
        T.Equal(T0.AddHours(-3), i.Transition.LastDataAt, "apm fallback last data");
        T.Equal<DateTimeOffset?>(T0.AddHours(-3), i.Next.Tn.Since, "apm fallback since");

        // Fallback to detection time
        var noData = new DeviceState(Imei, tnActive, ServerState.New());
        var j = Step(noData, R(Server.Tn, Status.Inactive, 10, 0, popup: true));
        var jr = R(Server.Tn, Status.Inactive, 13, 1, popup: true);
        var now = T0.AddMinutes(14);
        j = TransitionDetector.Apply(j.Next, jr, now);
        T.Equal("detected", j.Transition!.LastDataSource, "detected source");
        T.Equal(now, j.Transition.LastDataAt, "detected last data");

        // APM: any second inactive confirms
        var k = Step(DeviceState.New(Imei), R(Server.Apm, Status.Active, 0, null, T0.AddMinutes(-1)));
        k = Step(k.Next, R(Server.Apm, Status.Inactive, 5, null, T0.AddMinutes(-125)));
        T.Null(k.Transition, "apm first inactive transition");
        T.True(k.NeedsConfirm, "apm first inactive needs confirm");
        T.True(k.Next.Apm.Suspected, "apm suspected");
        k = Step(k.Next, R(Server.Apm, Status.Inactive, 7, null, T0.AddMinutes(-125)));
        T.NotNull(k.Transition, "apm transition");
        T.Equal(Status.Inactive, k.Transition!.To, "apm to");
        T.Equal("apm", k.Transition.LastDataSource, "apm source");
        T.Equal(Server.Apm, k.Transition.Server, "apm server");
        T.Equal(Status.Unknown, k.Next.Tn.Confirmed, "tn untouched");

        // Null slot confirms TN
        var m = Step(DeviceState.New(Imei), R(Server.Tn, Status.Active, 0, 0));
        m = Step(m.Next, R(Server.Tn, Status.Inactive, 10, 0, T0.AddMinutes(-130)));
        m = Step(m.Next, R(Server.Tn, Status.Inactive, 12, null, T0.AddMinutes(-130)));
        T.NotNull(m.Transition, "null slot transition");
        T.Equal(Status.Inactive, m.Transition!.To, "null slot to");
    }
}
