using ApmIa;

static class TnPassTests
{
    public static void Run()
    {
        var t0 = new DateTimeOffset(2026, 12, 14, 11, 53, 0, TimeSpan.Zero);
        var p = new TnPasses();
        // Fresh device set: nothing checked since the start, so pass 1 has 0 of 3 done.
        T.Equal((0, 0), p.Update(t0, [null, t0.AddHours(-1), null], t0.AddMinutes(1)), "nothing checked yet");
        T.Equal((0, 2), p.Update(t0, [t0.AddMinutes(2), t0.AddMinutes(3), null], t0.AddMinutes(4)), "2 of 3 in pass 1");
        T.Equal((1, 0), p.Update(t0, [t0.AddMinutes(2), t0.AddMinutes(3), t0.AddMinutes(5)], t0.AddMinutes(6)), "pass 1 complete");
        T.Equal((1, 1), p.Update(t0, [t0.AddMinutes(7), t0.AddMinutes(3), t0.AddMinutes(5)], t0.AddMinutes(8)), "pass 2 counts only checks after pass 1 ended");
        // A new Start (new running-since) begins again at zero.
        var t1 = t0.AddHours(2);
        T.Equal((0, 0), p.Update(t1, [t0.AddMinutes(7), t0.AddMinutes(3), t0.AddMinutes(5)], t1.AddMinutes(1)), "restart resets");
        T.Equal((0, 0), p.Update(t1, [], t1.AddMinutes(2)), "no devices: no pass");

        // Time left for the pass comes from the real check rate: 213 checks in 12 min on 1650 devices was shown as "~7 min".
        T.Equal(84, TnPasses.MinutesLeft(1650 - 150, 270, 15), "remaining devices / checks per minute");
        T.Equal(0, TnPasses.MinutesLeft(100, 0, 15), "no checks yet: unknown");
        // Just after a restart only 4 minutes of checks exist: dividing by 15 showed 403 min instead of ~108.
        var st = new ReadingStats();
        for (var i = 0; i < 48; i++) st.Add(t0.AddSeconds(5 * i), Server.Tn, null);
        T.Equal(5, TnPasses.MinutesLeft(st, 1260 - 1200, t0.AddMinutes(4)), "rate over the real span");
        T.Equal(0, TnPasses.MinutesLeft(new ReadingStats(), 10, t0), "no readings: unknown");
    }
}
