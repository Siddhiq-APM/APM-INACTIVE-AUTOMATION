using ApmIa;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

/// <summary>Giving a lead-chosen row range of a category (rows in the oldest-first sheet order).</summary>
static class RangeTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
    static string Imei(int i) => "8600000000" + i.ToString("D5");

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "rng-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        // ten B1 devices, the category of device i started i hours after T0 (so row 1 = device 0)
        await store.UpdateAsync(s => { for (var i = 0; i < 10; i++) { s.Devices.Add(new Device(Imei(i), "TN01AB" + (1000 + i), T0)); s.Categories[Imei(i)] = new() { ["B1"] = new("B1", T0.AddHours(i), "") }; } return 0; }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var sam = U("sam", Role.Support); var sue = U("sue", Role.Support); var lena = U("lena", Role.Lead);
        var now = T0.AddDays(2);

        var b = assign.AssignRows(lena, sam.UserId, "B1", 2, 4, now);
        T.True(b.Imeis.SequenceEqual([Imei(1), Imei(2), Imei(3)]), "rows 2 to 4 are exactly the 2nd to 4th oldest");
        var overlap = false; try { assign.AssignRows(lena, sue.UserId, "B1", 4, 6, now); } catch (ClaimRefused) { overlap = true; }
        T.True(overlap, "a range that includes a device already held is refused");
        T.Equal(0, assign.OpenOf(sue.UserId).Count, "and nothing was given");
        var b2 = assign.AssignRows(lena, sue.UserId, "B1", 5, 6, now);
        T.True(b2.Imeis.SequenceEqual([Imei(4), Imei(5)]), "the next free range works");
        var beyond = false; try { assign.AssignRows(lena, sue.UserId, "B1", 9, 12, now); } catch (ClaimRefused) { beyond = true; }
        T.True(beyond, "rows past the end of the category are refused");
        var bad = false; try { assign.AssignRows(lena, sue.UserId, "B1", 0, 3, now); } catch (ClaimRefused) { bad = true; }
        T.True(bad, "row numbers start at 1");
        var forbidden = false; try { assign.AssignRows(sam, sue.UserId, "B1", 8, 9, now); } catch (ForbiddenException) { forbidden = true; }
        T.True(forbidden, "support cannot assign");
        SqliteConnection.ClearAllPools();
    }
}
