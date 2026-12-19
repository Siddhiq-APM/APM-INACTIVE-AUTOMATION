using System.Text.RegularExpressions;
using ApmIa;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

/// <summary>A device's whole follow-up history, readable by everyone, changeable by no one (rule 10).</summary>
static class HistoryTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
    const string D = "860000000000001";

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "hs-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        await store.UpdateAsync(s => { s.Devices.Add(new Device(D, "V", T0)); s.Categories[D] = new() { ["B4"] = new("B4", T0, "") }; return 0; }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        var sop = new SopService(db); sop.EnsureSeed();
        var svc = new FollowupService(db, assign, sop, alerts, store);
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var a = U("sam", Role.Support); var b = U("sid", Role.Support); var lead = U("lena", Role.Lead);
        assign.Claim(a, "B4", 1, T0);
        var f = svc.Open(a, D, T0);
        svc.Tick(a, f.Id, "B4.1", true, null, null, T0.AddMinutes(1));
        svc.AddEntry(a, f.Id, new("C1", "V3", null, null, null, "spoke to dealer", null), T0.AddMinutes(2));
        svc.Leave(a, f.Id, "dealer busy", T0.AddMinutes(30), T0.AddMinutes(3));
        assign.HandOver(a, D, b.UserId, "end of shift", T0.AddMinutes(4));
        svc.Open(lead, D, T0.AddMinutes(5)); // lead takes it over
        svc.Close(lead, f.Id, "Vehicle Sold", null, null, T0.AddMinutes(6));

        var h = svc.History(D);
        T.True(h.Count >= 7, "history_has_every_action_with_user_and_time: rows " + h.Count);
        T.True(h[0].At >= h[^1].At, "newest first");
        foreach (var action in new[] { "followup.open", "followup.tick", "followup.entry", "followup.leave", "assignment.handover", "followup.takeover", "followup.close" })
            T.True(h.Any(x => x.Action == action && x.ByName is not null && x.At > default(DateTimeOffset)), "has " + action);
        T.True(h.First(x => x.Action == "followup.entry").Detail!.Contains("spoke to dealer"), "an entry shows what was written");
        T.True(h.First(x => x.Action == "assignment.handover").Detail!.Contains("end of shift"), "a hand-over shows the reason");
        T.Equal(0, svc.History("860000000000099").Count, "another device has none");

        // the device leaves the app: its history stays
        await store.UpdateAsync(s => { s.Devices.RemoveAll(x => x.Imei == D); s.Categories.Remove(D); return 0; }, false, default);
        assign.ReleaseMissing(T0.AddHours(1));
        T.True(svc.History(D).Count >= h.Count, "history_survives_device_removal");
        T.True(svc.Get(D).History.Count == 1, "and so do the closed follow-ups");

        // nothing can change it: no PUT, PATCH or DELETE under /api/followup, and the database refuses edits
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var risky = Directory.GetFiles(root, "*.cs").SelectMany(f2 => Regex.Matches(File.ReadAllText(f2), "Map(Put|Patch|Delete)\\(\"(/api/followup[^\"]*)\"").Select(m => m.Value)).ToList();
        T.Equal(0, risky.Count, "no_edit_or_delete_routes_exist: " + string.Join(",", risky));
        using (var c = db.Open())
            foreach (var sql in new[] { "UPDATE audit SET detail = 'x'", "DELETE FROM audit", "UPDATE followup_entries SET remarks = 'x'" })
            {
                using var q = c.CreateCommand(); q.CommandText = sql; var blocked = false;
                try { q.ExecuteNonQuery(); } catch (SqliteException) { blocked = true; }
                T.True(blocked, "the database refuses: " + sql);
            }
        SqliteConnection.ClearAllPools();
    }
}
