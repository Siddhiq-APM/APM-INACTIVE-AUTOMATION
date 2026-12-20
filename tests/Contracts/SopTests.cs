using ApmIa;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

/// <summary>Checklist steps are versioned: republishing never changes what a follow-up already started with.</summary>
static class SopTests
{
    static SopStep S(string cat, string code, string text, int sort, string kind = "tick", bool optional = false, string? choices = null) => new(cat, code, text, sort, kind, optional, choices);

    public static void Run()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "sop-" + Guid.NewGuid().ToString("N")));
        var db = new FollowupDb(Options.Create(new MonitorOptions { DataDirectory = dir }), new TestEnv(dir)); db.Migrate();
        var users = new UserService(db); var sop = new SopService(db);
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var admin = U("ann", Role.Admin); var lead = U("lena", Role.Lead);

        T.Equal(0, sop.Current(), "an empty database has no version");
        T.True(sop.EnsureSeed() == 1 && sop.Current() == 1, "the SOP's steps are seeded as version 1");
        T.Equal(0, sop.EnsureSeed() == 1 ? 0 : 1, "seeding twice changes nothing");
        foreach (var (cat, n) in new[] { ("A1", 5), ("A2", 4), ("A3", 3), ("B1", 5), ("B2", 1), ("B3", 3), ("B4", 4), ("B5", 3), ("B6", 4) })
            T.Equal(n, sop.Steps(cat, 1).Count, "seeded steps for " + cat);
        T.True(sop.Steps("B1", 1).First(s => s.Code == "B1.5").Kind == "choice" && sop.Steps("B1", 1).First(s => s.Code == "B1.5").Choices!.Contains("Vehicle battery"), "B1.5 is a choice");
        T.True(sop.Steps("B1", 1).First(s => s.Code == "B1.3").Optional, "B1.3 is optional");
        T.True(sop.Steps("A1", 1).Select(s => s.Sort).SequenceEqual(sop.Steps("A1", 1).Select(s => s.Sort).OrderBy(x => x)), "steps come in order");

        var v1 = sop.Steps("B1", 1).ToList();
        var v2 = sop.Publish(admin, [S("B1", "B1.a", "First invented step", 1), S("B1", "B1.b", "Second invented step", 2, optional: true), S("B2", "B2.a", "Another", 1)], "test edit");
        T.Equal(2, v2, "publish_creates_new_version_keeps_old");
        T.Equal(2, sop.Current(), "the new version is current");
        T.Equal(2, sop.Steps("B1", 2).Count, "new steps");
        T.True(sop.Steps("B1", 1).SequenceEqual(v1), "follow_up_keeps_its_version_after_republish: version 1 is untouched");
        T.Equal(0, sop.Steps("A1", 2).Count, "a version holds exactly what was published");

        var denied = false; try { sop.Publish(lead, [S("B1", "B1.a", "x", 1)], "n"); } catch (ForbiddenException) { denied = true; }
        T.True(denied, "only_admin_publishes");
        foreach (var bad in new[] { new SopStep[0], [S("ZZ", "Z.1", "x", 1)], [S("B1", "B1.a", "x", 1), S("B1", "B1.a", "dup", 2)], [S("B1", "B1.a", "", 1)],
                     [S("B1", "B1.a", new string('x', 400), 1)], [S("B1", "B1.a", "x", 1, "choice")], [S("B1", "B1.a", "x", 1, "weird")] })
        {
            var refused = false; try { sop.Publish(admin, bad, "n"); } catch (ClaimRefused) { refused = true; }
            T.True(refused, "bad steps are refused");
        }
        T.Equal(2, sop.Current(), "refused publishes change nothing");

        T.Equal(0.0, SopService.Percent(0, 0), "percent_rounds_and_handles_zero: no steps is 0");
        T.Equal(33.0, SopService.Percent(1, 3), "one third rounds to 33");
        T.Equal(67.0, SopService.Percent(2, 3), "two thirds rounds to 67");
        T.Equal(100.0, SopService.Percent(5, 5), "all done");
        SqliteConnection.ClearAllPools();
    }
}
