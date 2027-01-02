using System.Text.Json;
using ApmIa;
using Microsoft.Extensions.Options;

/// <summary>Device data on the follow-up page: held devices only, firmware against the standard for the type.</summary>
static class FollowupDeviceTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
    const string Neo = "861850061510885", Quick = "861329084271502", Free = "861329084271999";
    static JsonElement J(object o) => JsonSerializer.SerializeToElement(o);
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        T.True(FollowupDeviceService.IsOlder("1.6.2", "1.6.3") && !FollowupDeviceService.IsOlder("1.6.3", "1.6.3") && !FollowupDeviceService.IsOlder("1.6.10", "1.6.9")
               && FollowupDeviceService.IsOlder("1.6.9", "1.6.10") && FollowupDeviceService.IsOlder("1.5", "1.6.0"), "dotted versions compare by part, numerically");
        T.False(FollowupDeviceService.IsOlder(null, "1.6.3") || FollowupDeviceService.IsOlder("V?", "1.6.3"), "an unreadable firmware is not called older");
        T.Equal("1.6.4", FollowupDeviceService.Clean("V1.6.4"), "a leading V is dropped");

        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "fdev-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        await store.UpdateAsync(s =>
        {
            foreach (var (imei, fw) in new[] { (Neo, "1.6.2"), (Quick, "1.6.1"), (Free, "1.6.3") })
            {
                s.Devices.Add(new Device(imei, "V", T0)); s.Categories[imei] = new() { ["B4"] = new("B4", T0, "") };
                s.Settings = s.Settings with { FotaFilesBySimMake = "", FotaFileNeoway = "NEO_1.6.3.bin", FotaFileQuicktel = "QT_1.6.2.bin" };
                s.SetLive(imei, new DeviceInfo(T0.AddMinutes(-3), 21, 12.8, 4.1, "Airtel", fw, true, 9, null, null, true, 0));
                s.Status[imei] = DeviceState.New(imei) with { Apm = ServerState.New() with { LastDataAt = T0.AddMinutes(-2) }, Tn = ServerState.New() with { LastDataAt = T0.AddMinutes(-30) } };
            }
            return 0;
        }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var a = U("sam", Role.Support); var b = U("sue", Role.Support); var lead = U("lena", Role.Lead);
        assign.AssignDevice(lead, Neo, a.UserId, T0); assign.AssignDevice(lead, Quick, a.UserId, T0);
        var audit = new Audit(db); var fake = new FakeApm(80);
        var svc = new FollowupDeviceService(store, audit, fake, db: db);

        var d = J(svc.Data(a, Neo, T0));
        T.Equal("Neoway", d.GetProperty("deviceType").GetString(), "type from the IMEI");
        T.Equal(12.8, d.GetProperty("mainVolts").GetDouble(), "main power"); T.Equal(4.1, d.GetProperty("batteryVolts").GetDouble(), "battery");
        T.Equal(21, d.GetProperty("csq").GetInt32(), "CSQ"); T.True(d.GetProperty("gpsFixed").GetBoolean(), "GPS fix"); T.Equal(9, d.GetProperty("sats").GetInt32(), "satellites");
        T.Equal("1.6.2", d.GetProperty("firmware").GetString(), "firmware");
        T.Equal("1.6.3", d.GetProperty("firmwareStandard").GetString(), "Neoway standard 1.6.3");
        T.True(d.GetProperty("firmwareOlder").GetBoolean(), "1.6.2 is older than the Neoway standard");
        var q = J(svc.Data(a, Quick, T0));
        T.Equal(d.GetRawText(), J(FollowupDeviceService.Snapshot(store.Read(), Neo)).GetRawText(), "the list rows carry the same numbers");
        T.Equal("Quicktel", q.GetProperty("deviceType").GetString(), "Quicktel"); T.Equal("1.6.2", q.GetProperty("firmwareStandard").GetString(), "Quicktel standard 1.6.2");
        T.True(q.GetProperty("firmwareOlder").GetBoolean(), "1.6.1 is older than 1.6.2");
        T.Equal(T0.AddMinutes(-2), q.GetProperty("apmLastData").GetDateTimeOffset(), "APM last data");

        T.Equal("Neoway", J(svc.Data(b, Neo, T0)).GetProperty("deviceType").GetString(), "support may look at a colleague's device");
        svc.Data(a, Free, T0); // and at one nobody holds
        T.Equal("Neoway", J(svc.Data(lead, Neo, T0)).GetProperty("deviceType").GetString(), "a lead may read any device");
        var nf = false; try { svc.Data(lead, "861329084279998", T0); } catch (ClaimRefused) { nf = true; }
        T.True(nf, "unknown device");

        // ---- a version a command's answer gives shows on the device ----
        DeviceVersions.Learn(db, Quick, "Current MCU Version : V0.1.3", T0, "sms");
        DeviceVersions.Learn(db, Quick, "Attemping FTP for MOTA... MCU Version 9.9.9", T0.AddMinutes(1), "sms");
        DeviceVersions.Learn(db, Quick, "SERVER 2.0.1 OK", T0.AddMinutes(1), "sms");
        var read = J(svc.Data(a, Quick, T0));
        T.Equal("0.1.3", read.GetProperty("mcu").GetString(), "MCU from the GETMCU answer, not from update talk");
        T.Equal("1.6.1", read.GetProperty("firmware").GetString(), "another number is not taken for a version");
        DeviceVersions.Learn(db, Quick, "FirVer = TN1_1.6.4", T0, "apm");
        read = J(svc.Data(a, Quick, T0));
        T.True(read.GetProperty("firmware").GetString() == "1.6.4" && !read.GetProperty("firmwareOlder").GetBoolean(), "firmware from an answer newer than the packet");

        // ---- raw packets on demand ----
        var raw = J(await svc.RawAsync(a, Neo, 99999, T0, default));
        T.Equal(50, raw.GetProperty("packets").GetArrayLength(), "at most 50 packets");
        T.Equal(1440, fake.Minutes, "minutes are clamped to a day");
        T.True(raw.GetProperty("packets")[0].GetProperty("at").GetDateTimeOffset() > raw.GetProperty("packets")[1].GetProperty("at").GetDateTimeOffset(), "newest first");
        T.Equal("PVT", raw.GetProperty("packets")[0].GetProperty("type").GetString(), "type named");
        T.True(raw.GetProperty("packets")[0].GetProperty("raw").GetString()!.StartsWith("$PVT"), "the raw text is there");
        await svc.RawAsync(a, Neo, 1, T0, default); T.Equal(5, fake.Minutes, "and at least five minutes");
        // the device stopped sending days ago: APM still holds its logs, so the page shows what it sent before it stopped
        fake.Cutoff = T0;
        var later = J(await svc.RawAsync(a, Neo, 120, T0.AddDays(5), default));
        T.True(later.GetProperty("olderThanWindow").GetBoolean() && later.GetProperty("packets").GetArrayLength() > 0, "nothing lately: the packets from before it stopped are shown");
        T.True(later.GetProperty("lastHeard").GetDateTimeOffset() <= T0, "and the time it was last heard is given");
        var recent = J(await svc.RawAsync(a, Neo, 120, T0, default)); T.False(recent.GetProperty("olderThanWindow").GetBoolean(), "a device heard lately is read as before");
        fake.Cutoff = DateTimeOffset.MinValue; var none = J(await svc.RawAsync(a, Neo, 120, T0.AddDays(5), default)); T.Equal(0, none.GetProperty("packets").GetArrayLength(), "if APM holds nothing at all, the list is empty, not an error");
        fake.Cutoff = null;
        using (var c = db.Open())
        {
            using var q2 = c.CreateCommand(); q2.CommandText = "SELECT COUNT(*), COALESCE(MAX(length(COALESCE(detail,''))),0) FROM audit WHERE action = 'raw.view' AND imei = $i"; q2.Parameters.AddWithValue("$i", Neo);
            using var r = q2.ExecuteReader(); r.Read();
            T.Equal(5, r.GetInt32(0), "each successful raw view is audited"); T.Equal(0, r.GetInt32(1), "with no packet text in it");
        }
        fake.Fail = true;
        var failed = false; try { await svc.RawAsync(a, Neo, 60, T0, default); } catch (ClaimRefused) { failed = true; }
        T.True(failed, "an APM failure is a refusal with a message, not a crash");
    }

    sealed class FakeApm(int count) : IApmEvidenceSource
    {
        public int Minutes; public bool Fail; public DateTimeOffset? Cutoff;
        public Task<ApmResult> GetAsync(string imei, DateTimeOffset from, DateTimeOffset to, bool includeLogs, CancellationToken ct)
        {
            Minutes = (int)(to - from).TotalMinutes;
            if (Fail) return Task.FromResult(new ApmResult(false, 500, "boom", null, []));
            var rows = Cutoff is { } cut && to > cut ? [] : Enumerable.Range(0, count).Select(i => new ApmLogRow(to.AddMinutes(-i), "$PVT,APMG,1.6.2,NR,01,L," + imei + ",TN00XX0000,1,21122026,060000,12.9716,N,77.5946,E,0.0,90,9,900,1.2,0.9,Airtel,1,12.4,12.4,4.1,0,C,25*")).ToList();
            return Task.FromResult(new ApmResult(true, 200, null, to, rows));
        }
    }
}
