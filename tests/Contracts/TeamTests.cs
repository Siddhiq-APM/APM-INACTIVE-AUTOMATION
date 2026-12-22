using ApmIa;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

/// <summary>The team page and the follow-up report: leads and admins see everyone, support sees only themselves.</summary>
static class TeamTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
    static string Imei(int i) => "8600000000" + i.ToString("D5");

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "tm-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        await store.UpdateAsync(s => { for (var i = 0; i < 8; i++) { s.Devices.Add(new Device(Imei(i), "V", T0)); s.Categories[Imei(i)] = new() { ["B4"] = new("B4", T0, "") }; } return 0; }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        var sop = new SopService(db); sop.EnsureSeed();
        var svc = new FollowupService(db, assign, sop, alerts, store);
        var esc = new EscalationService(db, alerts, svc);
        var team = new TeamService(db, assign, svc, esc, users);
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var a = U("sam", Role.Support); var b = U("sid", Role.Support); var lead = U("lena", Role.Lead); var admin = U("ann", Role.Admin);
        var ba = assign.Claim(a, "B4", 3, T0); assign.Claim(b, "B4", 2, T0);
        var d0 = ba.Imeis[0]; var d1 = ba.Imeis[1];
        var f = svc.Open(a, d0, T0); svc.Tick(a, f.Id, "B4.1", true, null, null, T0.AddMinutes(5));
        svc.Leave(a, f.Id, "dealer busy", T0.AddMinutes(30), T0.AddMinutes(6));
        var g = svc.Open(a, d1, T0.AddMinutes(7)); svc.Close(a, g.Id, "Vehicle Sold", null, null, T0.AddMinutes(8));
        var now = T0.AddHours(1);

        var v = team.Get(lead, now);
        T.Equal(4, v.Rows.Count, "lead_sees_all: everyone with an account");
        var sam = v.Rows.First(r => r.Name == "sam"); var sid = v.Rows.First(r => r.Name == "sid");
        T.True(sam.Open == 2 && sam.InProgress == 1 && sam.Done == 1, "counts_match_assignments: sam open 2, in progress 1, done 1");
        T.Equal(33.0, sam.Percent, "average percent of the follow-ups in progress"); T.Equal(1, sam.Overdue, "one reminder is past due");
        T.True(sam.LastActivity >= T0.AddMinutes(8), "last activity");
        T.True(sid.Open == 2 && sid.InProgress == 0 && sid.Done == 0 && sid.Percent == 0 && sid.Overdue == 0, "sid: two devices, nothing started");
        T.Equal(4, v.Unassigned["B4"], "four B4 devices nobody holds (8 - 4 held)");
        T.Equal(0, v.OpenEscalations, "no escalations yet");
        new EscalationService(db, alerts, svc).Raise(a, d0, lead.UserId, "technical", "help", now);
        T.Equal(1, team.Get(admin, now).OpenEscalations, "open escalations counted");

        var own = team.Get(a, now);
        T.True(own.Rows.Count == 1 && own.Rows[0].Name == "sam", "support_sees_only_own_row");
        T.True(own.Unassigned.Count == 0, "and no pool numbers");

        // the report: leads and admins only, no personal data, a real workbook
        T.Equal(Access.Lead, Permissions.For("GET", "/api/followup/report.xlsx"), "report_roles: lead and admin only");
        T.Equal(Access.Support, Permissions.For("GET", "/api/followup/team"), "the team page is open to everyone (support sees one row)");
        var bytes = FollowupReport.Build(team.Get(lead, now));
        T.True(bytes.Length > 500 && bytes[0] == 'P' && bytes[1] == 'K', "an xlsx file");
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(bytes));
        var text = string.Concat(zip.Entries.Where(e => e.FullName.EndsWith(".xml")).Select(e => { using var r = new StreamReader(e.Open()); return r.ReadToEnd(); }));
        T.False(text.Contains(d0), "no IMEI in the report");
        SqliteConnection.ClearAllPools();
    }
}
