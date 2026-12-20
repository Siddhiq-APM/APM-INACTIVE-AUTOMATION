using System.Text.Json;
using ApmIa;
using Microsoft.Extensions.Options;

/// <summary>Each person's own follow-up report; Lead and Admin see everyone's, one person's on request.</summary>
static class MyReportTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
    static string Imei(int i) => "8600000000" + i.ToString("D5");
    static JsonElement J(object o) => JsonSerializer.SerializeToElement(o);
    static FollowupEntry E(string outcome) => new(outcome, "V3", "Inactive", "Pending – Dealer", null, "spoke", null);
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "myr-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        await store.UpdateAsync(s => { for (var i = 0; i < 6; i++) { s.Devices.Add(new Device(Imei(i), "V", T0)); s.Categories[Imei(i)] = new() { ["B4"] = new("B4", T0.AddMinutes(i), "") }; } return 0; }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        var sop = new SopService(db); sop.EnsureSeed(); var svc = new FollowupService(db, assign, sop, alerts, store);
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var a = U("sam", Role.Support); var b = U("sue", Role.Support); var lead = U("lena", Role.Lead);
        assign.Claim(a, "B4", 3, T0); assign.Claim(b, "B4", 2, T0);
        var fa = svc.Open(a, Imei(0), T0); svc.AddEntry(a, fa.Id, E("C1"), T0.AddMinutes(1)); svc.AddEntry(a, fa.Id, E("C2"), T0.AddMinutes(2));
        svc.AddEntry(a, fa.Id, E("C1"), T0.AddMinutes(3));
        var fb = svc.Open(b, Imei(3), T0); svc.AddEntry(b, fb.Id, E("C5"), T0.AddMinutes(4));
        var rep = new MyReports(db);
        var day = JournalStore.IstDay(T0);

        var mine = J(rep.Build(a, day, day, null));
        T.Equal(3, mine.GetProperty("notes").GetInt32(), "Sam's three notes");
        T.Equal(1, mine.GetProperty("devices").GetInt32(), "on one device");
        T.Equal(2, mine.GetProperty("byOutcome").EnumerateArray().First(x => x.GetProperty("code").GetString() == "C1").GetProperty("count").GetInt32(), "two C1");
        T.False(mine.GetRawText().Contains("sue") || mine.GetRawText().Contains(Imei(3)), "nothing of Sue's in Sam's report");
        var other = false; try { rep.Build(a, day, day, b.UserId); } catch (ForbiddenException) { other = true; }
        T.True(other, "support cannot ask for another person's report");
        T.Equal(3, J(rep.Build(a, day, day, a.UserId)).GetProperty("notes").GetInt32(), "asking for oneself is fine");
        T.Equal(4, J(rep.Build(lead, day, day, null)).GetProperty("notes").GetInt32(), "a lead sees everyone's notes");
        T.Equal(1, J(rep.Build(lead, day, day, b.UserId)).GetProperty("notes").GetInt32(), "or one person's");
        T.Equal(2, J(rep.Build(lead, day, day, null)).GetProperty("people").GetArrayLength(), "with a line per person");
        T.Equal(0, J(rep.Build(a, day.AddDays(-5), day.AddDays(-2), null)).GetProperty("notes").GetInt32(), "outside the window nothing");
        var raw = J(rep.Build(lead, day, day, null)).GetRawText();
        T.False(raw.Contains("spoke") || raw.Contains("owner", StringComparison.OrdinalIgnoreCase) || raw.Contains("mobile", StringComparison.OrdinalIgnoreCase), "no remarks, owner or mobile in a report");
    }
}
