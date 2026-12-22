using ApmIa;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

/// <summary>Recovered devices are watched; going offline again alerts the owner and the leads (rule 12).</summary>
static class WatchTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
    static string Imei(int i) => "8600000000" + i.ToString("D5");
    static MonitorEvent Ev(string imei, Status dir, DateTimeOffset at, Server s = Server.Tn) => new("e" + at.Ticks, imei, "V", s, dir, at, "x", at, at, null, null, "No data", [], "");
    static FreshCheckResult Live(DateTimeOffset at) => new(at, Status.Active, Status.Active, [], [], null, null, false, "done");

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "wt-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        await store.UpdateAsync(s => { for (var i = 0; i < 6; i++) { s.Devices.Add(new Device(Imei(i), "V", T0)); s.Categories[Imei(i)] = new() { ["B4"] = new("B4", T0, "") }; } return 0; }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        var sop = new SopService(db); sop.EnsureSeed();
        var watches = new WatchService(db, alerts, users, assign);
        var svc = new FollowupService(db, assign, sop, alerts, store, watches);
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var a = U("sam", Role.Support); var b = U("sid", Role.Support); var lead = U("lena", Role.Lead); var other = U("omar", Role.Support);
        assign.Claim(a, "B4", 2, T0);
        assign.Claim(b, "B4", 1, T0);
        string Mine(Session s, int n) => assign.OpenOf(s.UserId).Select(x => x.Imei).OrderBy(x => x).ElementAt(n);
        var d0 = Mine(a, 0); var d1 = Mine(a, 1); var db1 = Mine(b, 0);

        // a follow-up closed live starts the watch; not closing live does not
        var f0 = svc.Open(a, d0, T0);
        svc.Close(a, f0.Id, "Solved – Device Live", null, Live(T0), T0.AddMinutes(1));
        T.True(watches.IsWatched(d0, T0.AddHours(1)), "a live close starts a watch");
        T.Equal(null, assign.OpenFor(d0)?.Imei, "and releases the device");
        var f1 = svc.Open(a, d1, T0.AddMinutes(2));
        svc.Close(a, f1.Id, "Vehicle Sold", null, null, T0.AddMinutes(3));
        T.False(watches.IsWatched(d1, T0.AddHours(1)), "any other ending does not");

        // offline again: owner and lead alerted, device back in the owner's list as relapsed
        watches.OnEvent(Ev(d0, Status.Active, T0.AddDays(1)), T0.AddDays(1));
        T.Equal(0, alerts.For(a.UserId, false).Count(x => x.Kind == AlertKind.Relapse), "coming back online is not a relapse");
        watches.OnEvent(Ev(d0, Status.Inactive, T0.AddDays(2)), T0.AddDays(2));
        T.True(alerts.For(a.UserId, false).Any(x => x.Kind == AlertKind.Relapse && x.Imei == d0), "online_again_then_offline_alerts_owner_and_lead: owner");
        T.True(alerts.For(lead.UserId, false).Any(x => x.Kind == AlertKind.Relapse && x.Imei == d0), "lead");
        T.False(alerts.For(other.UserId, false).Any(x => x.Kind == AlertKind.Relapse), "nobody else");
        var back = assign.OpenFor(d0);
        T.True(back is not null && back.AssigneeId == a.UserId && back.Mode == "relapsed", "relapse_reopens_in_owner_list");
        watches.OnEvent(Ev(d0, Status.Inactive, T0.AddDays(2).AddMinutes(5), Server.Apm), T0.AddDays(2).AddMinutes(5));
        T.Equal(1, alerts.For(a.UserId, false).Count(x => x.Kind == AlertKind.Relapse && x.Imei == d0), "one relapse, one alert (the watch ends)");

        // unwatched device and expiry
        watches.OnEvent(Ev(d1, Status.Inactive, T0.AddDays(2)), T0.AddDays(2));
        watches.OnEvent(Ev(Imei(9), Status.Inactive, T0.AddDays(2)), T0.AddDays(2));
        T.Equal(0, alerts.For(a.UserId, false).Count(x => x.Imei == d1 && x.Kind == AlertKind.Relapse), "unwatched_device_raises_nothing");
        var g = svc.Open(b, db1, T0.AddMinutes(10)); svc.Close(b, g.Id, "Solved – Device Live", null, Live(T0.AddMinutes(10)), T0.AddMinutes(11));
        watches.OnEvent(Ev(db1, Status.Inactive, T0.AddDays(8)), T0.AddDays(8));
        T.Equal(0, alerts.For(b.UserId, false).Count(x => x.Kind == AlertKind.Relapse), "watch_expires_after_days: 8 days later nothing");

        // any category on a watched device counts too; the owner's account is gone -> leads only
        var h = svc.Open(a, d0, T0.AddDays(3)); svc.Close(a, h.Id, "Solved – Device Live", null, Live(T0.AddDays(3)), T0.AddDays(3).AddMinutes(1));
        users.Deactivate(a.UserId);
        watches.OnCategory(d0, "B1", T0.AddDays(4));
        T.Equal(null, assign.OpenFor(d0)?.Imei, "deactivated_owner_alert_goes_to_leads: nobody to give it back to");
        T.Equal(2, alerts.For(lead.UserId, false).Count(x => x.Kind == AlertKind.Relapse && x.Imei == d0), "the lead is told");

        // a next follow-up date arrives: the device returns to its owner's list with an alert
        var d3 = assign.Claim(b, "B4", 1, T0.AddDays(5)).Imeis[0];
        var k = svc.Open(b, d3, T0.AddDays(5)); svc.Close(b, k.Id, "Follow-up in Progress", new DateOnly(2026, 12, 28), null, T0.AddDays(5).AddMinutes(1));
        var rem = new ReminderService(db, alerts, users);
        await rem.TickAsync(new DateTimeOffset(2026, 12, 27, 18, 29, 59, TimeSpan.Zero));
        T.True(assign.OpenFor(d3)!.HoldUntil is not null, "still waiting the second before 00:00 IST");
        await rem.TickAsync(new DateTimeOffset(2026, 12, 27, 18, 30, 0, TimeSpan.Zero));
        T.True(assign.OpenFor(d3)!.HoldUntil is null, "next_followup_date_returns_device: back in the list");
        T.Equal(1, alerts.For(b.UserId, false).Count(x => x.Imei == d3 && x.Kind == AlertKind.Reminder), "with an alert");
        await rem.TickAsync(new DateTimeOffset(2026, 12, 28, 6, 0, 0, TimeSpan.Zero));
        T.Equal(1, alerts.For(b.UserId, false).Count(x => x.Imei == d3 && x.Kind == AlertKind.Reminder), "once");
        SqliteConnection.ClearAllPools();
    }
}
