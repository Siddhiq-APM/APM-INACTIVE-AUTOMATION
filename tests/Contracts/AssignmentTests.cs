using ApmIa;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

/// <summary>Rules 2, 5 and the Review Focus items on parallel claims and removed devices.</summary>
static class AssignmentTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 20, 6, 0, 0, TimeSpan.Zero);
    static string Imei(int i) => "8600000000" + i.ToString("D5");

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        T.Equal("A1", Categories.MainCategory(["B4", "A1", "B1"]), "main_category_order: A1 first");
        T.Equal("B4", Categories.MainCategory(["B1", "B4", "B5"]), "B4 before B1");
        T.Equal("B1", Categories.MainCategory(["B5", "B6", "B3", "B1"]), "B1 before B3, B6, B5");
        T.Equal("B6", Categories.MainCategory(["B5", "B6"]), "B6 before B5");
        T.Null(Categories.MainCategory([]), "no category, no main");

        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "assign-" + Guid.NewGuid().ToString("N")));
        var db = new FollowupDb(Options.Create(new MonitorOptions { DataDirectory = dir }), new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(Options.Create(new MonitorOptions { DataDirectory = dir }), new TestEnv(dir));
        await store.InitializeAsync(default);
        await store.UpdateAsync(s =>
        {
            for (var i = 0; i < 130; i++)
            {
                s.Devices.Add(new Device(Imei(i), "V", T0));
                // first 100: B4 only; 100..109: A1 and B4 (main is A1); 110..119: B1; 120..129: none
                var cats = new Dictionary<string, CategoryPeriod>();
                if (i < 110) cats["B4"] = new("B4", T0.AddMinutes(i), "");
                if (i is >= 100 and < 110) cats["A1"] = new("A1", T0.AddMinutes(i), "");
                if (i is >= 110 and < 120) cats["B1"] = new("B1", T0.AddMinutes(i), "");
                if (cats.Count > 0) s.Categories[Imei(i)] = cats;
            }
            return 0;
        }, false, default);

        var users = new UserService(db); var alerts = new AlertService(db);
        var svc = new AssignmentService(db, store, alerts);
        Session S(string name, Role r) { var u = users.Create(name, name, r, "Alpha-Bravo-1234"); users.ChangePassword(u.Id, "Alpha-Bravo-1234"); return new Session(u.Id, name, name, r, false); }
        var lead = S("lena", Role.Lead); var admin = S("ann", Role.Admin); var sup = S("sam", Role.Support); var sup2 = S("sid", Role.Support);

        // unassigned: main category decides the pile, oldest first
        var b4 = svc.Unassigned("B4", 1000);
        T.Equal(100, b4.Count, "B4 pile holds only devices whose main category is B4 (A1 ones are not in it)");
        T.Equal(Imei(0), b4[0], "oldest category start first");
        T.Equal(10, svc.Unassigned("A1", 1000).Count, "A1 pile");
        T.Equal(3, svc.Unassigned("B4", 3).Count, "take limits");

        // claim: from unassigned only, in order, alerts the lead and the admin
        var c1 = svc.Claim(sup, "B4", 30, T0);
        T.Equal(30, c1.Imeis.Count, "claim takes N"); T.Equal(Imei(0), c1.Imeis[0], "starting with the oldest"); T.Equal("claimed", c1.Mode, "mode claimed");
        var c2 = svc.Claim(sup2, "B4", 30, T0);
        T.False(c2.Imeis.Intersect(c1.Imeis).Any(), "claim_takes_only_unassigned: nothing of the first batch again");
        T.Equal(40, svc.Unassigned("B4", 1000).Count, "60 are now taken");
        T.True(alerts.For(lead.UserId, true).Any(a => a.Kind == AlertKind.Claim && a.Subject.Contains("30") && a.Subject.Contains("B4")), "claim_alerts_lead");
        T.True(alerts.For(admin.UserId, true).Any(a => a.Kind == AlertKind.Claim), "and the admin");
        T.False(alerts.For(sup.UserId, true).Any(a => a.Kind == AlertKind.Claim), "not the person who claimed");

        // limit: default 100 open per person
        var over = false; try { svc.Claim(sup, "B4", 80, T0); } catch (ClaimRefused) { over = true; }
        T.True(over, "claim_refused_over_limit: 30 open + 80 > 100");
        T.Equal(40, svc.Unassigned("B4", 1000).Count, "a refused claim takes nothing");
        db.SetSetting("ClaimLimit", "35");
        var over2 = false; try { svc.Claim(sup, "B4", 10, T0); } catch (ClaimRefused) { over2 = true; }
        T.True(over2, "the limit is a setting: 30 + 10 > 35");
        T.Equal(5, svc.Claim(sup, "B4", 5, T0).Imeis.Count, "up to the limit is fine");
        db.SetSetting("ClaimLimit", "100");

        // assigning: lead and admin only
        var denied = false; try { svc.Assign(sup, sup2.UserId, "B4", 10, T0); } catch (ForbiddenException) { denied = true; }
        T.True(denied, "support_cannot_assign");
        var a50 = svc.Assign(lead, sup2.UserId, "B4", 10, T0);
        T.Equal(10, a50.Imeis.Count, "lead_and_admin_can_assign_next_50: lead assigns"); T.Equal("assigned", a50.Mode, "mode assigned");
        T.True(alerts.For(sup2.UserId, true).Any(a => a.Kind == AlertKind.Assigned), "the assignee is told");
        T.Equal(10, svc.Assign(admin, sup.UserId, "A1", 50, T0).Imeis.Count, "admin assigns, short of 50 gives what exists");
        var gone = false; try { svc.Assign(lead, 9999, "B4", 1, T0); } catch (ClaimRefused) { gone = true; }
        T.True(gone, "an unknown assignee is refused");
        users.Deactivate(sup2.UserId);
        var inactive = false; try { svc.Assign(lead, sup2.UserId, "B4", 1, T0); } catch (ClaimRefused) { inactive = true; }
        T.True(inactive, "an inactive user cannot be given work");

        // one device by hand: moves an open assignment
        var one = Imei(110); // B1 main
        svc.AssignDevice(lead, one, sup.UserId, T0);
        svc.AssignDevice(admin, one, lead.UserId, T0);
        T.False(svc.Unassigned("B1", 100).Contains(one), "an assigned device leaves the pile");
        T.Equal(lead.UserId, svc.OpenFor(one)!.AssigneeId, "assign_device moves it to the new person");
        var supOne = false; try { svc.AssignDevice(sup, Imei(111), sup.UserId, T0); } catch (ForbiddenException) { supOne = true; }
        T.True(supOne, "support cannot assign a device either");

        // hold: an open assignment on hold still keeps the device out of the pile
        svc.SetHold(one, T0.AddDays(3));
        T.False(svc.Unassigned("B1", 100).Contains(one), "unassigned_excludes_devices_with_an_open_assignment_even_on_hold");

        // a device removed from the app releases its assignment
        await store.UpdateAsync(s => { s.Devices.RemoveAll(d => d.Imei == one); s.Categories.Remove(one); return 0; }, false, default);
        svc.ReleaseMissing(T0);
        T.Null(svc.OpenFor(one), "device_removed_from_app_releases_assignment");

        // parallel claims never hand out the same device (Review Focus 2)
        var pool = svc.Unassigned("B4", 1000).Count;
        var many = Enumerable.Range(0, 20).Select(i => S("p" + i, Role.Support)).ToList();
        var got = await Task.WhenAll(many.Select(u => Task.Run(() => svc.Claim(u, "B4", 10, T0))));
        var all = got.SelectMany(b => b.Imeis).ToList();
        T.Equal(all.Count, all.Distinct().Count(), "two_parallel_claims_get_different_devices: no device twice");
        T.Equal(Math.Min(pool, 200), all.Count, "and the pile is used up exactly (" + pool + " were free)");
        SqliteConnection.ClearAllPools();
    }
}
