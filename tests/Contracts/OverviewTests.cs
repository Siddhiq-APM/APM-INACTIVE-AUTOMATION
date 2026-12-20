using ApmIa;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

/// <summary>The follow-up overview (counts per category) and the tracker list (every device, filtered, paged).</summary>
static class OverviewTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
    static string Imei(int i) => "8600000000" + i.ToString("D5");
    static FreshCheckResult Live(DateTimeOffset at) => new(at, Status.Active, Status.Active, [], [], null, null, false, "done");

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "ov-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        await store.UpdateAsync(s => { for (var i = 0; i < 6; i++) { s.Devices.Add(new Device(Imei(i), "TN01AB" + (1000 + i), T0, Franchisee: i < 3 ? "North Dealers" : "South Dealers")); s.Categories[Imei(i)] = new() { ["B4"] = new("B4", T0, "") }; } return 0; }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        var sop = new SopService(db); sop.EnsureSeed();
        var watches = new WatchService(db, alerts, users, assign);
        var svc = new FollowupService(db, assign, sop, alerts, store, watches);
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var a = U("sam", Role.Support); var lead = U("lena", Role.Lead);
        var now = T0.AddDays(2);

        var got = assign.Claim(a, "B4", 2, now).Imeis;                 // a holds two
        var d0 = got[0]; var d1 = got[1];
        svc.Open(a, d1, now); svc.Close(a, svc.Get(d1).Open!.Id, "Solved – Device Live", null, Live(now), now.AddMinutes(1)); // d1 closed live
        svc.Open(a, d0, now);                                          // d0 in progress

        var ov = new OverviewService(db, store, assign).Get(now.AddMinutes(2));
        var b4 = ov.Categories.Single(c => c.Code == "B4");
        T.Equal(6, b4.Devices, "overview: devices in the category");
        T.Equal(1, b4.Held, "held by someone (the closed one is released)");
        T.Equal(1, b4.InProgress, "one follow-up open");
        T.Equal(1, b4.ClosedToday, "one closed today");
        T.Equal(1, b4.MadeLive, "and it was made live");
        T.Equal(4, b4.Free, "free: not held, not watched");
        T.Equal(6, ov.Ages.Single(x => x.Label == "1 to 3 days").Count, "age band by how long the category has been open");
        T.Equal(6, ov.TotalDevices, "total devices");

        T.Equal(0, new OverviewService(db, store, assign).Get(now.AddDays(1)).Categories.Single(c => c.Code == "B4").ClosedToday, "closed yesterday is not closed today");
        await store.UpdateAsync(s => { s.Categories.Remove(d0); return 0; }, false, default); // the held device recovers by itself
        var after = new OverviewService(db, store, assign).Get(now.AddMinutes(2)).Categories.Single(c => c.Code == "B4");
        T.Equal(0, after.Held, "a held device that left the category is not counted as held");
        T.Equal(0, after.InProgress, "nor as in progress");
        T.Equal(5, after.Devices, "devices drop by one");
        await store.UpdateAsync(s => { s.Categories[d0] = new() { ["B4"] = new("B4", T0, "") }; return 0; }, false, default);

        var tr = new TrackerService(db, store, users);
        var all = tr.Get(lead, new TrackerQuery(), now.AddMinutes(2));
        T.Equal(6, all.Total, "tracker: a lead sees every device");
        T.Equal(1, tr.Get(lead, new TrackerQuery { Owner = a.UserId }, now).Total, "filter by owner");
        T.Equal(4, tr.Get(lead, new TrackerQuery { Status = "not taken" }, now).Total, "filter by status: not taken");
        T.Equal(1, tr.Get(lead, new TrackerQuery { Page = int.MaxValue, PageSize = 4 }, now).Rows.Count == 0 ? 1 : 0, "a huge page number gives an empty page, not page 1");
        T.Equal(1, tr.Get(lead, new TrackerQuery { Status = "watching" }, now).Total, "a device closed live is watching");
        T.Equal(1, tr.Get(lead, new TrackerQuery { Status = "in progress" }, now).Total, "in progress");
        T.Equal(3, tr.Get(lead, new TrackerQuery { Q = "South" }, now).Total, "search finds the dealer");
        T.Equal(1, tr.Get(lead, new TrackerQuery { Q = Imei(4)[^5..] }, now).Total, "search by the end of the IMEI");
        T.Equal(0, tr.Get(lead, new TrackerQuery { Category = "A1" }, now).Total, "filter by category");
        var p1 = tr.Get(lead, new TrackerQuery { PageSize = 4 }, now); var p2 = tr.Get(lead, new TrackerQuery { PageSize = 4, Page = 2 }, now);
        T.Equal(4, p1.Rows.Count, "page 1 is full"); T.Equal(2, p2.Rows.Count, "page 2 has the rest");
        T.False(p1.Rows.Select(r => r.Imei).Intersect(p2.Rows.Select(r => r.Imei)).Any(), "pages do not overlap");
        T.True(all.Rows.Select(r => r.Row).SequenceEqual(Enumerable.Range(1, 6)), "row numbers run 1..N in the category's oldest-first order");
        var one = tr.Get(lead, new TrackerQuery { Owner = a.UserId }, now).Rows[0];
        T.Equal(all.Rows.Single(r => r.Imei == one.Imei).Row, one.Row, "a filter does not renumber the rows");
        var mine = tr.Get(a, new TrackerQuery(), now);
        T.Equal(all.Rows.Single(r => r.Imei == mine.Rows[0].Imei).Row, mine.Rows[0].Row, "support sees the same row number for their own device");
        T.Equal(1, mine.Total, "support sees only what they hold");
        T.Equal("sam", mine.Rows[0].Owner, "with the owner's team name");
        var xlsx = FollowupReport.BuildTracker(all.Rows);
        T.True(xlsx.Length > 100 && xlsx[0] == 'P', "the export is a workbook");
        SqliteConnection.ClearAllPools();
    }
}
