using ApmIa;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

/// <summary>"Where you stopped": work left from an earlier day, shown and announced once per IST day (rule 9).</summary>
static class StoppedTests
{
    static readonly DateTimeOffset Day1 = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero); // 11:30 IST on the 21st
    static string Imei(int i) => "8600000000" + i.ToString("D5");

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "st-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        await store.UpdateAsync(s => { for (var i = 0; i < 6; i++) { s.Devices.Add(new Device(Imei(i), "V", Day1)); s.Categories[Imei(i)] = new() { ["B4"] = new("B4", Day1, "") }; } return 0; }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        var sop = new SopService(db); sop.EnsureSeed();
        var svc = new FollowupService(db, assign, sop, alerts, store);
        var stopped = new StoppedService(db, assign, svc, alerts);
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var a = U("sam", Role.Support); var b = U("sid", Role.Support);

        assign.Claim(a, "B4", 3, Day1);
        T.Equal(0, stopped.Get(a.UserId, Day1.AddHours(2)).Items.Count, "nothing is 'left over' on the same day");
        var f = svc.Open(a, Imei(0), Day1);
        svc.Tick(a, f.Id, "B4.1", true, null, null, Day1.AddMinutes(5));
        svc.Leave(a, f.Id, "dealer busy", Day1.AddMinutes(30), Day1.AddMinutes(10));

        // "Continue where you left": opened and not closed, with the last time it was touched; taken but never opened is not in it
        var mine = svc.InProgress(a.UserId);
        T.True(mine.Count == 1 && mine.ContainsKey(Imei(0)), "only the opened device is in progress");
        T.Equal(Day1.AddMinutes(5), mine[Imei(0)], "last touched by the tick");
        T.Equal(0, svc.InProgress(b.UserId).Count, "someone else has none");

        var day2 = Day1.AddDays(1);
        var v = stopped.Get(a.UserId, day2);
        T.Equal(3, v.Items.Count, "stopped_lists_unfinished_from_earlier_days");
        T.Equal(1, v.Batches.Count, "one batch"); T.True(v.Batches[0].Size == 3 && v.Batches[0].Open == 3, "of 3, all still open");
        T.Equal(2, v.Pending, "two devices were never started");
        var item = v.Items.First(x => x.Imei == Imei(0));
        T.True(item.Started && item.Percent == 33, "stopped_shows_step_and_last_reason: started, 33%");
        T.True(item.StepReached!.Contains("B4.1"), "the step reached"); T.Equal("dealer busy", item.LastReason, "the last reason");
        T.Equal(0, stopped.Get(b.UserId, day2).Items.Count, "someone else sees nothing of it");

        // one announcement per person per IST day
        T.True(stopped.RaiseDaily(a.UserId, day2), "first look of the day raises it");
        T.False(stopped.RaiseDaily(a.UserId, day2.AddHours(3)), "one_yesterday_alert_per_day: not twice the same day");
        T.Equal(1, alerts.For(a.UserId, false).Count(x => x.Kind == AlertKind.Stopped), "one alert");
        T.False(stopped.RaiseDaily(b.UserId, day2), "nothing left, nothing raised");
        T.True(stopped.RaiseDaily(a.UserId, day2.AddDays(1)), "the next day, still left, again");
        T.True(alerts.For(a.UserId, false).First(x => x.Kind == AlertKind.Stopped).Subject.Contains("3"), "says how many");

        // night shift: work touched after midnight IST is today's work, untouched work claimed before midnight is left over
        var night = new DateTimeOffset(2026, 12, 21, 19, 0, 0, TimeSpan.Zero); // 00:30 IST on the 22nd
        var f1 = svc.Open(a, Imei(1), night.AddHours(-3));
        svc.Leave(a, f0(svc, a, Imei(0)), "x", night.AddHours(-2), night.AddHours(-3).AddMinutes(1)); // frees device 0 for the rule
        svc.Tick(a, f1.Id, "B4.1", true, null, null, night); // touched after midnight IST
        var after = stopped.Get(a.UserId, night.AddMinutes(30)).Items.Select(x => x.Imei).ToList();
        T.True(!after.Contains(Imei(1)), "night_shift_across_midnight: a device ticked at 00:30 IST is not left over");
        T.True(after.Contains(Imei(2)), "but a claimed device never touched is");
        SqliteConnection.ClearAllPools();
    }

    static long f0(FollowupService svc, Session by, string imei) => svc.Get(imei).Open!.Id;
}
