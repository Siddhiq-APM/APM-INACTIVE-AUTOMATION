using ApmIa;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

/// <summary>Sub-category and solution on the note; team filters; dealers.</summary>
static class ParityTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
    static string Imei(int i) => "8600000000" + i.ToString("D5");
    static FreshCheckResult Live(DateTimeOffset at) => new(at, Status.Active, Status.Active, [], [], null, null, false, "done");

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "par-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        await store.UpdateAsync(s => { for (var i = 0; i < 4; i++) { s.Devices.Add(new Device(Imei(i), "TN01AB" + (1000 + i), T0, Franchisee: i < 3 ? "North Dealers" : "South Dealers")); s.Categories[Imei(i)] = new() { ["B4"] = new("B4", T0, "") }; } return 0; }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        var sop = new SopService(db); sop.EnsureSeed();
        var watches = new WatchService(db, alerts, users, assign);
        var svc = new FollowupService(db, assign, sop, alerts, store, watches);
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var a = U("sam", Role.Support); var b = U("sue", Role.Support); var lead = U("lena", Role.Lead);
        var now = T0.AddDays(2);

        // ---- sub-category and solution ----
        var mine = assign.Claim(a, "B4", 2, now).Imeis;
        var f2 = svc.Open(a, mine[1], now);
        svc.Close(a, f2.Id, "Solved – Device Live", null, Live(now), now.AddMinutes(1));
        var f = svc.Open(a, mine[0], now);
        var id = svc.AddEntry(a, f.Id, new(null, null, null, null, null, "called", null, "B4.b SIM inactive / not activated / expired", "SIM status checked / activated"), now);
        var e = svc.Entries(f.Id).Single(x => x.Id == id).Entry;
        T.Equal("B4.b SIM inactive / not activated / expired", e.SubCategory, "sub-category is stored on the note");
        T.Equal("SIM status checked / activated", e.Solution, "solution is stored on the note");
        var bad1 = false; try { svc.AddEntry(a, f.Id, new(null, null, null, null, null, null, null, "B1.a Main power 0V – wire disconnected / removed", null), now); } catch (ClaimRefused) { bad1 = true; }
        T.True(bad1, "a sub-category of another category is refused");
        var bad2 = false; try { svc.AddEntry(a, f.Id, new(null, null, null, null, null, null, null, null, "Letter to Person issued"), now); } catch (ClaimRefused) { bad2 = true; }
        T.True(bad2, "a solution of another category is refused");
        T.True(FollowupLists.Subs.Keys.OrderBy(k => k).SequenceEqual(Categories.All.Select(k => k.Code).Where(k => k != Categories.Untagged).Concat(["C", "Z"]).OrderBy(k => k)), "lists exist for every followed-up category, and for C and Z");

        // ---- team: date window, category filter, daily summary, made live by person and category ----
        var team = new TeamService(db, assign, svc, new EscalationService(db, alerts, svc), users);
        var day = JournalStore.IstDay(now);
        var rep = team.Performance(lead, day, day, null, now.AddMinutes(2));
        T.Equal(1, rep.MadeLive, "made live in the window");
        T.Equal(1, rep.ByPerson.Single(p => p.Name == "sam").MadeLive, "made live by person");
        T.Equal(1, rep.ByCategory.Single(c => c.Category == "B4" && c.Name == "sam").MadeLive, "made live by person and category");
        T.Equal(1, rep.Daily.Single(d => d.Day == day).MadeLive, "daily summary");
        T.Equal(0, team.Performance(lead, day.AddDays(1), day.AddDays(2), null, now).MadeLive, "outside the window nothing counts");
        T.Equal(0, team.Performance(lead, day, day, "A1", now).MadeLive, "category filter");
        T.Equal(1, team.Performance(a, day, day, null, now).ByPerson.Count, "support sees only their own row");
        T.True(team.Performance(b, day, day, null, now).ByPerson.All(p => p.Name == "sue"), "another support person does not see sam");
        T.True(team.MeetingText(lead, day, now).Contains("sam"), "meeting text names the person");

        // ---- dealers ----
        var dealers = new DealerService(db, new TrackerService(db, store, users)).List(now.AddMinutes(2));
        var north = dealers.Single(d => d.Name == "North Dealers");
        T.Equal(3, north.Devices, "dealer: devices needing follow-up");
        T.Equal(1, north.MadeLive, "dealer: closed live");
        T.Equal(1, dealers.Single(d => d.Name == "South Dealers").Devices, "second dealer");
        var detail = new DealerService(db, new TrackerService(db, store, users)).Detail("North Dealers", now);
        T.Equal(3, detail.Count, "dealer detail lists its devices");
        T.True(detail.All(r => r.Imei.StartsWith("8600")), "detail rows carry IMEI");
        SqliteConnection.ClearAllPools();
    }
}
