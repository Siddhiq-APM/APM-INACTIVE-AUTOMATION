using ApmIa;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

/// <summary>Before-and-after packets: saved when a device is closed as live, when it goes offline again and when it comes back; kept 30 days; and the
/// lead's report that counts what each person did.</summary>
static class SnapshotTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
    static string Imei(int i) => "8600000000" + i.ToString("D5");
    static string Pvt(int sec, double main) => $"$PVT,APMG,1.6.4,NR,02,H,{Imei(1)},UNKNOWN,1,21122026,1100{sec:D2},0.0,N,0.0,E,0.00,0.0,05,0.00,0.00,0.00,Airtel,1,1,{main.ToString(System.Globalization.CultureInfo.InvariantCulture)},4.2,0,C,24,00,00";

    sealed class FakeApm(Func<DateTimeOffset, DateTimeOffset, IReadOnlyList<ApmLogRow>> logs) : IApmEvidenceSource
    {
        public Task<ApmResult> GetAsync(string imei, DateTimeOffset from, DateTimeOffset to, bool includeLogs, CancellationToken ct) => Task.FromResult(new ApmResult(true, 200, null, to, logs(from, to)));
    }

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "sn-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        await store.UpdateAsync(s => { for (var i = 0; i < 3; i++) { s.Devices.Add(new Device(Imei(i), "V", T0)); s.Categories[Imei(i)] = new() { ["B4"] = new("B4", T0, "") }; } return 0; }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        var sop = new SopService(db); sop.EnsureSeed();
        var watches = new WatchService(db, alerts, users, assign);
        var logs = Enumerable.Range(0, 14).Select(i => new ApmLogRow(T0.AddMinutes(-i), Pvt(i, 12 + i / 10.0))).ToList();
        var snaps = new SnapshotService(db, store, new FakeApm((f, t) => [.. logs.Where(l => l.LogAt >= f && l.LogAt <= t)]), assign, watches, alerts);
        var svc = new FollowupService(db, assign, sop, alerts, store, watches, snaps);
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var a = U("sam", Role.Support); var lead = U("lena", Role.Lead);

        // the 10 newest packets of a check are kept, in time order newest first
        var take = SnapshotService.Take(logs, true);
        T.True(take.Count == 10 && take[0].At == T0 && take[0].Main == 12.0, "the ten newest packets, with their power");

        // closing as live saves them; the owner sees them, in the order newest first
        var d = assign.Claim(a, "B4", 1, T0).Imeis[0];
        var f1 = svc.Open(a, d, T0);
        var check = new FreshCheckResult(T0.AddMinutes(1), Status.Active, Status.Active, [], [], null, null, false, "done", Packets: take);
        svc.Close(a, f1.Id, FollowupCodes.SolvedLive, null, check, T0.AddMinutes(2));
        var saved = snaps.For(d);
        T.True(saved.Count == 1 && JsonText(saved[0]).Contains("\"kind\":\"live\"") && JsonText(saved[0]).Contains(Pvt(0, 12.0)), "closing as live keeps the packets of that check");

        // it goes offline on APM while watched: the packets from before it stopped are kept
        var ev = new MonitorEvent("e1", d, "V", Server.Apm, Status.Inactive, T0.AddMinutes(-3), "apm", T0, T0, null, null, "", [], "");
        await snaps.OnEventAsync(ev, T0.AddHours(1), default);
        T.True(snaps.For(d).Count == 2 && JsonText(snaps.For(d)[0]).Contains("\"kind\":\"offline\""), "going offline again keeps the last packets before it stopped");
        var tnEv = ev with { Id = "e2", Server = Server.Tn };
        await snaps.OnEventAsync(tnEv, T0.AddHours(1), default);
        T.Equal(2, snaps.For(d).Count, "a TN-only event saves nothing");

        // 30 days later the old ones are deleted when the next one is saved
        snaps.Save(d, SnapshotService.Offline, a.UserId, [], T0.AddDays(31));
        T.Equal(1, snaps.For(d).Count, "snapshots older than 30 days are deleted");

        // the lead's report counts what each person did, with the command, and says why a device is still inactive
        svc.AddEntry(a, svc.Open(a, assign.Claim(a, "B4", 1, T0.AddHours(2)).Imeis[0], T0.AddHours(2)).Id, new(null, null, null, null, null, $"Command sent: Get vehicle status to {Imei(2)} -> Command sent. GPRS ACTIVE", null), T0.AddHours(2).AddMinutes(1));
        var rep = new MyReports(db); var day = JournalStore.IstDay(T0);
        var wb = rep.Workbook(lead, day, day.AddDays(1), null, store.Read()).Bytes;
        List<string[]> Sh(int n) { using var z = new System.IO.Compression.ZipArchive(new MemoryStream(wb)); using var st = z.GetEntry($"xl/worksheets/sheet{n}.xml")!.Open();
            System.Xml.Linq.XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main"; return [.. System.Xml.Linq.XDocument.Load(st).Descendants(ns + "row").Select(r => r.Descendants(ns + "t").Select(x => x.Value).ToArray())]; }
        var per = Sh(2); var devs = Sh(4);
        T.True(per.Count == 2 && per[1][0] == "sam" && per[1][1] == "2" && per[1][2] == "1" && per[1][5] == "1", "sam: 2 devices worked, 1 made live, 1 command sent");
        T.True(devs.Any(r => r[1] == d && r[5].StartsWith("Made live")), "the closed-live device is listed with its result");
        T.True(devs.Any(r => r.Any(c => c.Contains("Get vehicle status -> Command sent. GPRS ACTIVE"))), "the command name and the answer are listed, not the command text");
        var supportWb = rep.Workbook(a, day, day.AddDays(1), null, store.Read()).Bytes; T.True(supportWb.Length > 0, "support gets their own");
        SqliteConnection.ClearAllPools();
    }

    static string JsonText(object o) => System.Text.Json.JsonSerializer.Serialize(o);
}
