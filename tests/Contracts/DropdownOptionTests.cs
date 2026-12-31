using ApmIa;
using Microsoft.Extensions.Options;

/// <summary>Added dropdown options: who may add, approval, and what is refused.</summary>
static class DropdownOptionTests
{
    public static void Run()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "opt-" + Guid.NewGuid().ToString("N")));
        var db = new FollowupDb(Options.Create(new MonitorOptions { DataDirectory = dir }), new TestEnv(dir)); db.Migrate();
        var users = new UserService(db); var store = new DropdownOptions(db, new Audit(db)); var now = DateTimeOffset.UtcNow;
        Session S(string n, Role r) => new(users.Create(n, n, r, "Alpha-Bravo-1234").Id, n, n, r, false);
        var sup = S("sue", Role.Support); var lead = S("lena", Role.Lead);
        void Refused(Action a, string what) { var no = false; try { a(); } catch (Exception e) when (e is ClaimRefused or ForbiddenException) { no = true; } T.True(no, what); }
        string[] Live(string list, params string[] scope) => [.. DropdownOptions.Approved(db, list, scope)];

        T.True(FollowupCodes.FinalStatus.Contains("Device Untagged"), "Device Untagged is a built-in final status");
        T.False(store.Add(sup, "finalStatus", " Device Stolen ", null, now), "a Support person's option waits");
        T.Equal(0, Live("finalStatus").Length, "and is not offered before approval");
        var id = store.All().Single().Id;
        Refused(() => store.Decide(sup, id, true), "Support cannot approve");
        Refused(() => store.Add(sup, "finalStatus", "device stolen", null, now), "no duplicate while waiting");
        store.Decide(lead, id, true);
        T.Equal("Device Stolen", Live("finalStatus").Single(), "approved and trimmed");
        store.Decide(lead, id, false);
        T.Equal(0, Live("finalStatus").Length, "a removed option is no longer offered");
        T.True(store.Add(lead, "finalStatus", "Device Stolen", null, now), "a lead's is live at once, also after removal");
        foreach (var bad in new[] { "Solved - by phone", "vehicle sold", "", new string('a', 81) }) Refused(() => store.Add(lead, "finalStatus", bad, null, now), "refused: " + bad);
        Refused(() => store.Add(lead, "role", "Boss", null, now), "only the follow-up lists");
        Refused(() => store.Add(lead, "subCategory", "X", null, now), "a sub-category needs a device category");
        store.Add(lead, "subCategory", "Tracker under seat", "B1", now);
        T.True(Live("subCategory", "B1").Length == 1 && Live("subCategory", "B2").Length == 0, "a sub-category stays in its category");
    }
}
