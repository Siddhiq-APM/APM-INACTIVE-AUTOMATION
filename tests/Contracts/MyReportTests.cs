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

        // Excel: sign-in, sign-out and the notes
        var audit = new Audit(db);
        audit.Write(a.UserId, "login", null, null, T0.AddMinutes(-30)); audit.Write(a.UserId, "logout", null, null, T0.AddHours(2));
        var (wb, who) = rep.Workbook(a, day, day, null);
        List<string[]> Sh(int n) { using var z = new System.IO.Compression.ZipArchive(new MemoryStream(wb)); using var s = z.GetEntry($"xl/worksheets/sheet{n}.xml")!.Open();
            System.Xml.Linq.XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main"; return [.. System.Xml.Linq.XDocument.Load(s).Descendants(ns + "row").Select(r => r.Descendants(ns + "t").Select(x => x.Value).ToArray())]; }
        var cover = Sh(1); var days = Sh(3); var notes = Sh(5); var devs = Sh(4); var per = Sh(2);
        T.True(cover[1][1] == who && who == a.DisplayName && cover.Any(r => r[0] == "Notes written" && r[1] == "3"), "the report opens with the person's name and the totals");
        T.Equal(2, days.Count, "a header and one day for Sam");
        var ist = TimeSpan.FromHours(5.5);
        T.Equal(T0.AddMinutes(-30).ToOffset(ist).ToString("HH:mm"), days[1][2], "first sign-in");
        T.Equal(T0.AddHours(2).ToOffset(ist).ToString("HH:mm"), days[1][3], "sign-out");
        T.True(days[1][4] == "signed out" && days[1][6] == "3", "ended by sign-out, three notes");
        T.Equal(4, notes.Count, "a header and Sam's three notes");
        T.False(string.Join("|", notes.SelectMany(x => x)).Contains(Imei(3)), "nothing of Sue's in Sam's workbook");
        var denied = false; try { rep.Workbook(a, day, day, b.UserId); } catch (ForbiddenException) { denied = true; }
        T.True(denied, "support cannot download another person's workbook");

        // the versions APM gave sit beside each IMEI on the Devices sheet
        var apm = new ApmDetails(dir);
        apm.Save(Imei(0), "{\"device\":{\"firmwareVersion\":\"1.6.4\",\"mcuVersion\":\"V0.1.5\"}}", T0);
        wb = new MyReports(db, apm).Workbook(a, day, day, null).Bytes;
        devs = Sh(4);
        T.Equal("Person,IMEI,GSM version (APM),MCU version (APM),Category", string.Join(",", devs[0].Take(5)), "version columns beside the IMEI");
        T.Equal($"{Imei(0)},1.6.4,V0.1.5", string.Join(",", devs[1].Skip(1).Take(3)), "APM's versions");

        // a sign-out from an earlier session, then signed in again and still working: what the app wrote by itself does not count
        foreach (var (action, minute) in new[] { ("logout", 5), ("login", 20), ("followup.entry", 40), ("sms.result", 300), ("command.auto", 310) })
            audit.Write(b.UserId, action, null, null, T0.AddMinutes(minute));
        wb = rep.Workbook(lead, day, day, b.UserId).Bytes;
        var sue = Sh(3)[1];
        T.Equal(T0.ToOffset(ist).ToString("HH:mm"), sue[2], "first activity, before the earlier sign-out");
        T.Equal(T0.AddMinutes(40).ToOffset(ist).ToString("HH:mm"), sue[3], "last thing the person did");
        T.True(sue[4].StartsWith("last activity") && sue[5] == "0:40", "not signed out: " + sue[4] + " " + sue[5]);
    }
}
