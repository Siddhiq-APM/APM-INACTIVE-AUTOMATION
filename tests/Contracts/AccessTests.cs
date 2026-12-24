using ApmIa;
using Microsoft.Extensions.Options;

/// <summary>The Access page: an admin gives a Support person extra pages; the grant is stored, validated and shown to the session.</summary>
static class AccessTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 23, 6, 0, 0, TimeSpan.Zero);

    public static void Run()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "access-" + Guid.NewGuid().ToString("N")));
        var db = new FollowupDb(Options.Create(new MonitorOptions { DataDirectory = dir }), new TestEnv(dir)); db.Migrate();
        var users = new UserService(db); var sessions = new SessionService(db); var audit = new Audit(db);
        var flow = new AuthFlow(users, sessions, audit);
        var admin = users.Create("ada", "Ada", Role.Admin, "Alpha-Bravo-1234"); var sam = users.Create("sam", "Sam", Role.Support, "Alpha-Bravo-1234"); var lena = users.Create("lena", "Lena", Role.Lead, "Alpha-Bravo-1234");
        var me = new Session(admin.Id, "ada", "Ada", Role.Admin, false);

        T.Equal("", users.Get(sam.Id)!.Grants, "a new person has no extra pages");
        flow.SetAccess(me, sam.Id, ["reports", "dealers", "nonsense", "reports"]);
        T.Equal("dealers,reports", string.Join(',', users.Get(sam.Id)!.Grants.Split(',').Order()), "only known pages are kept, once each");
        var token = sessions.Start(sam.Id, T0);
        T.True(sessions.Find(token, T0)!.Has("reports"), "the session carries the grant");
        flow.SetAccess(me, sam.Id, null);
        T.Equal("", users.Get(sam.Id)!.Grants, "clearing every tick removes the access");
        T.Equal(400, flow.SetAccess(me, lena.Id, ["reports"]).Status, "a lead already opens everything: nothing to give");
        T.Equal(404, flow.SetAccess(me, 9999, ["reports"]).Status, "no such person");
        flow.SetAccess(me, sam.Id, ["devices"]);
        using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = "SELECT COUNT(*) FROM audit WHERE action = 'user.access_by'";
        T.True((long)q.ExecuteScalar()! >= 3, "each change is audited");
    
        // customer category: one answer per device (the latest C/Z), open or closed in the last 7 days unless solved
        using (var w = db.Open())
        {
            void Fu(string imei, string? closed, string? final, params string[] subs)
            {
                using var f = w.CreateCommand();
                f.CommandText = "INSERT INTO followups(imei, assignee_id, category, categories, sop_version, opened_by, opened_at, closed_at, final_status) VALUES($i, $u, 'B4', 'B4', 1, $u, $t, $c, $f) RETURNING id";
                f.Parameters.AddWithValue("$i", imei); f.Parameters.AddWithValue("$u", sam.Id); f.Parameters.AddWithValue("$t", FollowupDb.Stamp(T0.AddDays(-3)));
                f.Parameters.AddWithValue("$c", (object?)closed ?? DBNull.Value); f.Parameters.AddWithValue("$f", (object?)final ?? DBNull.Value);
                var id = (long)f.ExecuteScalar()!;
                foreach (var s in subs) { using var e = w.CreateCommand(); e.CommandText = "INSERT INTO followup_entries(followup_id, at, by_id, sub_category) VALUES($f, $t, $u, $s)"; e.Parameters.AddWithValue("$f", id); e.Parameters.AddWithValue("$t", FollowupDb.Stamp(T0)); e.Parameters.AddWithValue("$u", sam.Id); e.Parameters.AddWithValue("$s", s); e.ExecuteNonQuery(); }
            }
            Fu("100000000000001", null, null, "C.1 Vehicle in workshop", "C.3 Customer away");           // open: latest answer wins
            Fu("100000000000002", FollowupDb.Stamp(T0.AddDays(-1)), "Pending", "Z.1 Waiting");            // closed 1 day ago, not solved: counts
            Fu("100000000000003", FollowupDb.Stamp(T0.AddDays(-1)), "Solved – Device Live", "C.1 Vehicle in workshop"); // solved: does not count
            Fu("100000000000004", FollowupDb.Stamp(T0.AddDays(-20)), "Pending", "C.1 Vehicle in workshop");  // closed long ago: does not count
        }
        var said = OverviewService.LatestCustomer(db, T0);
        T.Equal(2, said.Count, "customer category: open and recently closed (not solved) devices only");
        T.Equal("C.3 Customer away", said["100000000000001"], "the latest answer of a device is the one that counts");
        T.Equal("Z.1 Waiting", said["100000000000002"], "a pending device that was closed for now still counts");
    }
}
