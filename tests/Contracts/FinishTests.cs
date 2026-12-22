using ApmIa;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

/// <summary>The smaller review findings: who is told, what a removed device leaves behind, the claim pool, midnight.</summary>
static class FinishTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
    static string Imei(int i) => "8600000000" + i.ToString("D5");
    static FreshCheckResult Live(DateTimeOffset at) => new(at, Status.Active, Status.Active, [], [], null, null, false, "done");

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "fn-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        await store.UpdateAsync(s => { for (var i = 0; i < 6; i++) { s.Devices.Add(new Device(Imei(i), "V", T0)); s.Categories[Imei(i)] = new() { ["B4"] = new("B4", T0, "") }; } return 0; }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        var sop = new SopService(db); sop.EnsureSeed();
        var watches = new WatchService(db, alerts, users, assign);
        var svc = new FollowupService(db, assign, sop, alerts, store, watches);
        var esc = new EscalationService(db, alerts, svc);
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var a = U("sam", Role.Support); var b = U("sid", Role.Support); var lead = U("lena", Role.Lead); var lead2 = U("lou", Role.Lead); var admin = U("ann", Role.Admin);

        // reassigning one device tells the old owner and the other leads, not only the receiver
        var d0 = assign.Claim(a, "B4", 1, T0).Imeis[0];
        assign.AssignDevice(lead, d0, b.UserId, T0.AddMinutes(1));
        T.True(alerts.For(a.UserId, true).Any(x => x.Imei == d0 && x.Subject.Contains("reassigned")), "the old owner is told");
        T.True(alerts.For(lead2.UserId, true).Any(x => x.Imei == d0 && x.Subject.Contains("reassigned")), "other leads are told");
        T.True(alerts.For(b.UserId, true).Any(x => x.Imei == d0 && x.Subject.Contains("assigned you")), "and the receiver");
        T.False(alerts.For(lead.UserId, true).Any(x => x.Imei == d0), "not the person who did it");

        // a removed device leaves no live reminder behind
        var f = svc.Open(b, d0, T0.AddMinutes(2));
        svc.Leave(b, f.Id, "waiting", T0.AddMinutes(30), T0.AddMinutes(3));
        await store.UpdateAsync(s => { s.Devices.RemoveAll(x => x.Imei == d0); s.Categories.Remove(d0); return 0; }, false, default);
        assign.ReleaseMissing(T0.AddMinutes(10));
        await new ReminderService(db, alerts, users).TickAsync(T0.AddHours(1));
        T.Equal(0, alerts.For(b.UserId, false).Count(x => x.Kind == AlertKind.Reminder), "a removed device's reminder does not fire");

        // a device just closed live is not in the pool while it is watched
        var d1 = assign.Claim(a, "B4", 1, T0.AddHours(2)).Imeis[0];
        var g = svc.Open(a, d1, T0.AddHours(2));
        svc.Close(a, g.Id, "Solved – Device Live", null, Live(T0.AddHours(2)), T0.AddHours(2).AddMinutes(1));
        T.False(assign.Unassigned("B4", 100).Contains(d1), "a watched device cannot be claimed");

        // deactivating a person moves the help requests asked of them
        var d2 = assign.Claim(a, "B4", 1, T0.AddHours(3)).Imeis[0];
        var h = svc.Open(a, d2, T0.AddHours(3));
        var id = esc.Raise(a, d2, b.UserId, "technical", "help", T0.AddHours(3));
        assign.MoveOpenWork(admin, b.UserId, a.UserId, T0.AddHours(4));
        T.Equal(1, esc.Open(a).Count(e => e.ToUserId == a.UserId), "an open request asked of a deactivated person moves to the person who gets their work");
        _ = id; _ = h;
        SqliteConnection.ClearAllPools();
    }
}
