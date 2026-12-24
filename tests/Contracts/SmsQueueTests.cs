using ApmIa;
using Microsoft.Extensions.Options;

/// <summary>SMS commands through the company phone: pairing, who may queue, the same refusals as a normal send, one hand-out per job, expiry, and no number or command text in any record.</summary>
static class SmsQueueTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 24, 6, 0, 0, TimeSpan.Zero);
    const string Dev = "861329084271500", Other = "861329084271501", NoSim = "861329084271502", Number = "1000000000099";
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    sealed class Offline : IApmCommandApi { public Task<CommandReply> SendAsync(string imei, string command, CancellationToken ct) => throw new InvalidOperationException("SMS must never go through APM"); }
    sealed class NoApm : IApmEvidenceSource { public Task<ApmResult> GetAsync(string imei, DateTimeOffset from, DateTimeOffset to, bool includeLogs, CancellationToken ct) => throw new InvalidOperationException("SMS does not need APM online"); }

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "sms-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        await store.UpdateAsync(s => { foreach (var i in new[] { Dev, Other, NoSim }) { s.Devices.Add(new Device(i, "V", T0)); s.Categories[i] = new() { ["B4"] = new("B4", T0, "") }; s.Status[i] = DeviceState.New(i); } return 0; }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        var sop = new SopService(db); sop.EnsureSeed(); var fu = new FollowupService(db, assign, sop, alerts, store);
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var sup = U("sam", Role.Support); var lead = U("lena", Role.Lead); var admin = U("ada", Role.Admin);
        var audit = new Audit(db); var cmds = new CommandStore(db, audit);
        var read = cmds.Save(lead, new(0, "Read status", "GETSTATUSX", 0, false, true));
        var off = cmds.Save(lead, new(0, "Switched off", "NOPEX", 0, false, false));
        var fota = cmds.Save(lead, new(0, "Firmware", "SET FOTA {fota},{file}", 1, true, true));
        var vault = new CredentialVault(opts, new TestEnv(dir));
        var now = T0; var svc = new CommandService(cmds, db, assign, fu, store, new NoApm(), new Offline(), vault, audit, () => now);
        var dets = new ApmDetails(dir); var sms = new SmsQueue(db, svc, cmds, dets, audit, fu);
        IEnumerable<string> Notes(string imei) { using var cc = db.Open(); using var qq = cc.CreateCommand(); qq.CommandText = "SELECT remarks FROM followup_entries WHERE remarks IS NOT NULL"; using var rr = qq.ExecuteReader(); var l = new List<string>(); while (rr.Read()) l.Add(rr.GetString(0)); return l; }
        string? RefusedNow(Action f) { try { f(); return null; } catch (ClaimRefused e) { return e.Message; } catch (ForbiddenException e) { return "forbidden: " + e.Message; } }
        Directory.CreateDirectory(Path.Combine(dir, "apm-details"));
        File.WriteAllText(Path.Combine(dir, "apm-details", Dev + ".json"), "{\"at\":\"2026-12-24T05:00:00+00:00\",\"device\":{\"deviceInfo\":{\"sims\":[{\"slot\":2,\"number\":\"2000000000002\"},{\"slot\":1,\"number\":\"" + Number + "\"}]}}}");
        File.WriteAllText(Path.Combine(dir, "apm-details", Other + ".json"), "{\"at\":\"2026-12-24T05:00:00+00:00\",\"device\":{\"deviceInfo\":{\"sims\":[{\"slot\":1,\"number\":\"x/../y\"}]}}}");

        // ---- no phone yet ----
        T.True(RefusedNow(() => sms.Queue(lead, Dev, read.Id, now))!.Contains("No phone is paired"), "nothing is queued before a phone is paired");

        // ---- pairing: Admin only, one-time, 10 minutes, wrong codes refused ----
        T.True(RefusedNow(() => sms.NewCode(lead, now))!.StartsWith("forbidden"), "only an admin makes a pairing code");
        var code = sms.NewCode(admin, now);
        T.True(RefusedNow(() => sms.Pair("WRONG123", "Office phone", now)) is not null, "a wrong code is refused");
        var (phoneId, token) = sms.Pair(code, "Office phone", now.AddMinutes(1));
        T.True(token.Length >= 40 && token.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'), "the token is long and fits the relay's cookie rule");
        T.True(RefusedNow(() => sms.Pair(code, "Second", now.AddMinutes(1))) is not null, "a code works once");
        var late = sms.NewCode(admin, now); T.True(RefusedNow(() => sms.Pair(late, "Late", now.AddMinutes(11))) is not null, "a code expires after 10 minutes");
        T.Equal(phoneId, sms.PhoneFor(token, now) ?? -1, "the token finds its phone"); T.Null(sms.PhoneFor("nope", now), "an unknown token finds nothing"); T.Null(sms.PhoneFor(null, now), "no token finds nothing");
        for (var i = 0; i < 12; i++) RefusedNow(() => sms.Pair("BAD" + i, "x", now));
        T.True(RefusedNow(() => sms.Pair(sms.NewCode(admin, now), "x", now))!.Contains("Too many"), "many wrong codes lock pairing for a while");
        now = T0.AddMinutes(30);

        // ---- who may queue, and the refusals a normal send also has ----
        assign.AssignDevice(lead, Dev, sup.UserId, T0);
        T.True(RefusedNow(() => sms.Queue(sup, Dev, read.Id, now))!.StartsWith("forbidden"), "Support cannot queue an SMS command");
        T.True(RefusedNow(() => sms.Queue(lead, Dev, off.Id, now)) is not null, "a switched-off command is refused");
        T.True(RefusedNow(() => sms.Queue(lead, Dev, 9999, now)) is not null, "an unknown command is refused");
        T.True(RefusedNow(() => sms.Queue(lead, Dev, fota.Id, now))!.Contains("through APM"), "firmware commands are not sent by SMS");
        T.True(RefusedNow(() => sms.Queue(lead, "861329084279999", read.Id, now)) is not null, "an unknown device is refused");
        T.True(RefusedNow(() => sms.Queue(lead, NoSim, read.Id, now))!.Contains("SIM number"), "no SIM number on record is refused");
        T.True(RefusedNow(() => sms.Queue(lead, Other, read.Id, now))!.Contains("SIM number"), "a malformed SIM number is refused");

        // ---- queue, hand out once, result ----
        fu.Open(sup, Dev, now);
        var job = sms.Queue(lead, Dev, read.Id, now);
        T.True(RefusedNow(() => sms.Queue(lead, Dev, read.Id, now.AddSeconds(5)))!.Length > 0, "a second job for the same device waits for the first");
        var h = sms.Next(phoneId, now.AddSeconds(10));
        T.True(h is not null && h.Id == job && h.To == Number && h.Text == "GETSTATUSX", "the phone gets the lowest slot's number and the exact text");
        T.Null(sms.Next(phoneId, now.AddSeconds(11)), "a job is never handed out twice");
        var phone2 = sms.Pair(sms.NewCode(admin, now.AddMinutes(1)), "Spare", now.AddMinutes(1));
        T.True(RefusedNow(() => sms.Result(phone2.Id, job, true, "hi", now.AddSeconds(20))) is not null, "another phone cannot report this job");
        sms.Result(phoneId, job, true, "STATUS OK GETSTATUSX done", now.AddSeconds(30));
        var row = sms.Recent(Dev).Single();
        T.Equal("sent", row.State, "the job is marked sent"); T.True(row.Reply!.Contains("STATUS OK") && !row.Reply.Contains("GETSTATUSX"), "the command text is scrubbed from the reply");
        T.True(RefusedNow(() => sms.Result(phoneId, job, true, "again", now.AddSeconds(40))) is not null, "a job reports once");
        T.True(fu.Get(Dev).History.Count >= 0 && Notes(Dev).Any(n => n.StartsWith("Command sent by SMS: Read status to " + Dev) && n.Contains("STATUS OK")), "the follow-up has a Command sent by SMS note");

        // ---- expiry: a job nobody fetched in 10 minutes expires and is not sent late ----
        now = T0.AddMinutes(60);
        var late1 = sms.Queue(lead, Dev, read.Id, now);
        T.Null(sms.Next(phoneId, now.AddMinutes(11)), "an expired job is not handed out");
        T.Equal("expired", sms.Recent(Dev).First(r => r.Id == late1).State, "and says so");
        T.True(RefusedNow(() => sms.Result(phoneId, late1, true, "x", now.AddMinutes(12))) is not null, "an expired job takes no result");
        var failed = sms.Queue(lead, Dev, read.Id, now.AddMinutes(13)); sms.Next(phoneId, now.AddMinutes(13)); sms.Result(phoneId, failed, false, "no signal", now.AddMinutes(14));
        T.Equal("failed", sms.Recent(Dev).First(r => r.Id == failed).State, "a failed send is shown as failed");

        // ---- a removed phone stops working ----
        T.True(RefusedNow(() => sms.Remove(lead, phoneId))!.StartsWith("forbidden"), "only an admin removes a phone");
        sms.Remove(admin, phoneId); T.Null(sms.PhoneFor(token, now), "a removed phone's token no longer works");

        // ---- routes: the relay already carries them, the policy table lists them ----
        foreach (var (m, p) in new[] { ("POST", "/api/followup/phone/pair"), ("GET", "/api/followup/phone/next"), ("POST", "/api/followup/phone/5/result") })
        { T.True(RelayRules.Allowed(m, p), "the relay carries " + p); T.Equal(Access.Public, Permissions.For(m, p), p + " checks its own token"); }
        T.Equal(Access.Admin, Permissions.For("POST", "/api/followup/phone/code"), "making a code is for an admin");
        T.Equal(Access.Lead, Permissions.For("POST", "/api/followup/command/sms"), "queueing is for a lead");

        // ---- nothing private in any record ----
        using var c = db.Open();
        foreach (var (table, col) in new[] { ("audit", "detail"), ("followup_entries", "remarks"), ("command_log", "outcome || label") })
        {
            using var q = c.CreateCommand(); q.CommandText = $"SELECT group_concat({col}, ' ') FROM {table}";
            var all = q.ExecuteScalar() as string ?? "";
            T.False(all.Contains(Number) || all.Contains("2000000000002") || all.Contains("GETSTATUSX") || all.Contains(token), "no number, command text or token in " + table);
        }
        using (var a = c.CreateCommand()) { a.CommandText = "SELECT COUNT(*) FROM audit WHERE action LIKE 'sms.%'"; T.True((long)a.ExecuteScalar()! >= 3, "queue, result and pairing are audited"); }
    }
}
