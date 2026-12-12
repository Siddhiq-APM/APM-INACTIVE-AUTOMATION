using ApmIa;

static class WatchdogTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    static IReadOnlyList<HealthAlert> Eval(bool running = true, int alive = 10, string? tn = null, string? apm = null,
        DateTimeOffset? last = null, bool dims = false, bool net = false) =>
        Health.Evaluate(running, alive, 10, tn, apm, last ?? Now.AddMinutes(-1), dims, net, Now);

    public static void Run()
    {
        T.Equal(0, Eval().Count, "healthy");
        var zero = Eval(alive: 0);
        T.Equal(1, zero.Count, "0 workers count");
        T.Equal("chrome", zero[0].Category, "0 workers category"); T.Equal("critical", zero[0].Severity, "0 workers severity");
        var some = Eval(alive: 4);
        T.Equal("high", some.Single(a => a.Category == "chrome").Severity, "partial workers");
        T.Equal("stalled", Eval(last: Now.AddMinutes(-11)).Single().Category, "stalled");
        T.Equal(0, Eval(last: Now.AddMinutes(-9)).Count, "not yet stalled");
        var stopped = Eval(running: false, alive: 0, tn: "x", last: Now.AddHours(-3), dims: true, net: true);
        T.Equal("stopped", stopped.Single().Category, "stopped only"); T.Equal("info", stopped.Single().Severity, "stopped severity");
        T.Equal("APM-DIMS is running. Close it before monitoring, because both use the same TN login.",
            Eval(dims: true).Single(a => a.Category == "apm-dims").Message, "apm-dims text");
        T.Equal("critical", Eval(tn: "e").Single(a => a.Category == "tn-session").Severity, "tn");
        T.Equal("critical", Eval(apm: "e").Single(a => a.Category == "apm-session").Severity, "apm");
        T.Equal("critical", Eval(net: true).Single(a => a.Category == "network").Severity, "network");

        var dir = Path.Combine(Path.GetTempPath(), "apmia-autostart-" + Guid.NewGuid().ToString("N"));
        try
        {
            T.False(AutoStart.IsSet(dir), "unset before");
            AutoStart.Set(true, "x", dir);
            T.True(AutoStart.IsSet(dir), "set");
            T.True(File.ReadAllText(Directory.GetFiles(dir)[0]).Contains("start \"\" x"), "cmd content");
            AutoStart.Set(false, "x", dir);
            T.False(AutoStart.IsSet(dir), "cleared");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
