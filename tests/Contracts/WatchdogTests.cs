using ApmIa;

static class WatchdogTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    static IReadOnlyList<HealthAlert> Eval(bool running = true, int alive = 10, string? tn = null, string? apm = null,
        DateTimeOffset? last = null, bool dims = false, bool net = false, DateTimeOffset? usefulTn = null,
        DateTimeOffset? usefulApm = null, DateTimeOffset? since = null, int devices = 5, bool noUseful = false) =>
        Health.Evaluate(running, alive, 10, tn, apm, last ?? Now.AddMinutes(-1),
            noUseful ? null : usefulTn ?? Now.AddMinutes(-1), noUseful ? null : usefulApm ?? Now.AddMinutes(-1),
            since ?? Now.AddHours(-1), devices, dims, net, Now);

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

        // useful-result stalls: Unknown-only readings keep lastReadingAt fresh but must still alert
        var tnStall = Eval(usefulTn: Now.AddMinutes(-16)).Single();
        T.Equal("tn-stalled", tnStall.Category, "tn stalled"); T.Equal("critical", tnStall.Severity, "tn stalled severity");
        T.Equal("No usable TN results for 16 min — check Chrome workers / TN site", tnStall.Message, "tn stalled text");
        T.Equal("apm-stalled", Eval(usefulApm: Now.AddMinutes(-20)).Single().Category, "apm stalled");
        T.Equal(0, Eval(usefulTn: Now.AddMinutes(-14), usefulApm: Now.AddMinutes(-14)).Count, "within 15 min");
        var never = Eval(noUseful: true, since: Now.AddMinutes(-16));
        T.True(never.Any(a => a.Category == "tn-stalled") && never.Any(a => a.Category == "apm-stalled"), "null after 15 min running");
        T.Equal(0, Eval(noUseful: true, since: Now.AddMinutes(-10)).Count, "null but just started");
        T.Equal(0, Eval(usefulTn: Now.AddHours(-2), since: Now.AddMinutes(-5)).Count, "old value from an earlier run");
        T.Equal(0, Eval(noUseful: true, devices: 0).Count, "no devices, no stall");
        T.Equal("stopped", Eval(running: false, noUseful: true).Single().Category, "stopped never stalls");

        // per-slot session clearing: only broken slots whose own worker entry is true (keys 1-based)
        var status = """{"tn": true, "workers": {"1": false, "2": true, "4": true, "10": true}}""";
        T.Equal("1,9", string.Join(",", WatchdogService.SlotsLoggedInAgain(status, [0, 1, 2, 9])), "slots logged in again");
        T.Equal(0, WatchdogService.SlotsLoggedInAgain("""{"tn": true, "workers": {}}""", [0, 1]).Length, "any-worker tn flag ignored");
        T.Equal(0, WatchdogService.SlotsLoggedInAgain("""{"tn": true}""", [0]).Length, "no workers map");
        // 14 Dec 18:38: workers 6 and 7 froze; the login monitor could not attach and called them logged out, so
        // they sat parked waiting for a CAPTCHA nobody could type. Unknown (null) releases them for a tab reset.
        T.Equal("5,6", string.Join(",", WatchdogService.SlotsLoggedInAgain("""{"workers": {"6": null, "7": null, "3": false}}""", [2, 5, 6])), "unreachable workers released");
        T.Equal(0, WatchdogService.SlotsLoggedInAgain("", [0]).Length, "unreadable file");
        T.Equal(0, WatchdogService.SlotsLoggedInAgain("{\"workers\":{\"1\":tr", [0]).Length, "torn file");

        var trust = new WorkerTrust();
        trust.MarkSuccess(3, Now);
        trust.MarkBroken(3);
        T.False(trust.Trusted(3, Now), "broken revokes trust");
        trust.ClearBroken(3);
        T.False(trust.Trusted(3, Now), "clearing broken does not restore trust");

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

static class UsageTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
    static IReadOnlyList<HealthAlert> U(int tnT = 100, int tnE = 0, int apmT = 50, int apmE = 0, int resets = 0, int mem = 200, int churn = 0, int orphans = 0) =>
        Health.Usage(tnT, tnE, apmT, apmE, resets, mem, churn, orphans, Now);

    public static void Run()
    {
        T.Equal(0, U().Count, "healthy usage");
        T.Equal(0, U(tnT: 100, tnE: 20).Count, "exactly 20% TN errors is fine");
        T.Equal("tn-errors", U(tnT: 100, tnE: 21).Single().Category, "21% TN errors");
        T.Equal(0, U(tnT: 19, tnE: 19).Count, "under 20 TN checks not judged");
        T.Equal("apm-errors", U(apmT: 5, apmE: 2).Single().Category, "40% APM errors");
        T.Equal(0, U(apmT: 4, apmE: 4).Count, "under 5 APM checks not judged");
        T.Equal(0, U(resets: 2).Count, "2 tab resets fine");
        T.Equal("tab-resets", U(resets: 3).Single().Category, "3 tab resets");
        T.Equal(0, U(mem: 700).Count, "700 MB fine");
        T.Equal("memory", U(mem: 701).Single().Category, "701 MB");
        T.Equal("category-churn", U(churn: 1).Single().Category, "churn");
        T.Equal("orphans", U(orphans: 2).Single().Category, "orphans");

        // Once raised, an error-rate alert stays until the rate falls to 10% (it flipped every minute at 20-21%).
        T.Equal("tn-errors", Health.Usage(100, 15, 50, 0, 0, 200, 0, 0, Now, tnAlerting: true).Single().Category, "TN alert held at 15%");
        T.Equal(0, Health.Usage(100, 10, 50, 0, 0, 200, 0, 0, Now, tnAlerting: true).Count, "TN alert cleared at 10%");
        T.Equal("apm-errors", Health.Usage(100, 0, 50, 6, 0, 200, 0, 0, Now, apmAlerting: true).Single().Category, "APM alert held at 12%");

        // 14 Dec: TN's newest last-seen across all 1650 devices stuck at 11:08 IST while 33 were live on APM.
        // That is TN not receiving, not 1638 devices going offline: one critical alert says so.
        var tnStuck = Enumerable.Repeat<DateTimeOffset?>(Now.AddHours(-6), 50).Append(Now.AddHours(-5.9)).Append(null).ToList();
        var apmLive = Enumerable.Repeat<DateTimeOffset?>(Now.AddMinutes(-3), 33).Append(Now.AddDays(-60)).ToList();
        var outage = Health.TnOutage(tnStuck, apmLive, 2, Now);
        T.Equal("tn-outage", outage?.Category, "TN-wide outage raised");
        T.Equal("critical", outage?.Severity, "outage is critical");
        T.True(outage!.Message.Contains("51 devices") && outage.Message.Contains("33 devices") && outage.Message.Contains("14 Dec"), outage.Message);
        T.True(Health.TnOutage(tnStuck.Append(Now.AddMinutes(-30)).ToList(), apmLive, 2, Now) is null, "one device fresh on TN: no outage");
        T.True(Health.TnOutage(tnStuck, [Now.AddMinutes(-3), Now.AddDays(-1)], 2, Now) is null, "devices not proven alive on APM: no alert");
        T.True(Health.TnOutage(tnStuck.Take(5).ToList(), apmLive, 2, Now) is null, "too few TN results to judge");

        var s = new ReadingStats();
        s.Add(Now.AddMinutes(-6), Server.Tn, "old");
        s.Add(Now.AddMinutes(-4), Server.Tn, "Timeout 30000ms exceeded waiting for IMEI 861329083048075\n  at line 3");
        s.Add(Now.AddMinutes(-1), Server.Tn, null);
        s.Add(Now.AddMinutes(-1), Server.Apm, "boom");
        T.Equal((2, 1), s.Counts(Server.Tn, Now.AddMinutes(-5)), "TN window");
        T.Equal((1, 1), s.Counts(Server.Apm, Now.AddMinutes(-12)), "APM window");
        s.AddTabReset(Now.AddMinutes(-20)); s.AddTabReset(Now.AddMinutes(-10)); s.AddTabReset(Now);
        T.Equal(2, s.TabResets(Now.AddMinutes(-15)), "tab resets in 15 min");
        // The reasons travel with the alert: the laptop's 15:31 diagnostics said "100 of 214 failed" but not why.
        s.Add(Now, Server.Tn, "Timeout 30000ms exceeded waiting for IMEI 861850061674566");
        T.Equal("2× Timeout #ms exceeded waiting for IMEI #", s.TopErrors(Server.Tn, Now.AddMinutes(-5)).Single(), "grouped TN reasons");
        T.Equal(0, s.TopErrors(Server.Tn, Now.AddMinutes(-0.5)).Count - 1, "window respected");
    }
}

/// <summary>16 Dec: "Read page error" hung five tabs; the workers were parked as logged out and never came back.</summary>
static class TabRepairTests
{
    /// <summary>Loopback WebSocket server: answers the first message, or accepts and stays silent like a hung tab.</summary>
    static async Task<bool> Probe(bool answer)
    {
        var port = FreePort();
        using var listener = new System.Net.HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/"); listener.Start();
        var serve = Task.Run(async () =>
        {
            var ws = (await (await listener.GetContextAsync()).AcceptWebSocketAsync(null)).WebSocket;
            var buffer = new byte[1024];
            await ws.ReceiveAsync(buffer, CancellationToken.None);
            if (answer) await ws.SendAsync("{\"id\":1,\"result\":{}}"u8.ToArray(), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
            try { await ws.ReceiveAsync(buffer, CancellationToken.None); } catch (Exception) { }
        });
        return await TnScheduler.TabAnswersAsync($"ws://127.0.0.1:{port}/", TimeSpan.FromSeconds(1), CancellationToken.None);
    }

    static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); l.Start();
        var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return port;
    }

    public static void Run()
    {
        T.True(Probe(true).GetAwaiter().GetResult(), "a tab that answers is alive");
        T.False(Probe(false).GetAwaiter().GetResult(), "a silent tab is hung");
        T.False(TnScheduler.TabAnswersAsync($"ws://127.0.0.1:{FreePort()}/", TimeSpan.FromSeconds(1), CancellationToken.None).GetAwaiter().GetResult(), "refused connection");

        var t = new WorkerTrust();
        t.RepairFailed(2); t.RepairFailed(2);
        T.Equal(2, t.FailedRepairs(2), "failed repairs counted per worker"); T.Equal(0, t.FailedRepairs(1), "other workers unaffected");
        t.RepairOk(2);
        T.Equal(0, t.FailedRepairs(2), "an attach resets the count");

        // Restarting Chrome can cost a CAPTCHA: only after 3 failed repairs, never while TN is down, at most every 30 min.
        var now = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
        T.True(WatchdogService.RestartDue(3, true, null, now), "3 failed repairs");
        T.False(WatchdogService.RestartDue(2, true, null, now), "2 is not enough");
        T.False(WatchdogService.RestartDue(3, false, null, now), "TN down: keep the session");
        T.False(WatchdogService.RestartDue(3, true, now.AddMinutes(-29), now), "at most one per 30 min");
        T.True(WatchdogService.RestartDue(3, true, now.AddMinutes(-30), now), "30 min later");

        // 16 Dec: 44 min of silence at 17:15 because the laptop slept.
        T.Null(WatchdogService.SleptFor(now.AddSeconds(-60), now), "a slow minute is not sleep");
        T.Equal(TimeSpan.FromMinutes(44), WatchdogService.SleptFor(now.AddMinutes(-44), now), "44 min asleep");
    }
}
