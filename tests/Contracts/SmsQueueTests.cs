using ApmIa;
using Microsoft.Extensions.Options;

/// <summary>SMS commands through the company phone: pairing, who may queue, the same refusals as a normal send, one hand-out per job, expiry, and no number or command text in any record.</summary>
static class SmsQueueTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 24, 6, 0, 0, TimeSpan.Zero);
    const string Neo = "861850061510885", Dev = "861329084271500", Other = "861329084271501", NoSim = "861329084271502", Number = "1000000000099";
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    sealed class FakeSim : ISimMakeApi { public string? Make; public Task<string?> MakeAsync(string iccid, CancellationToken ct) => Task.FromResult(Make); }
    sealed class Offline : IApmCommandApi { public Task<CommandReply> SendAsync(string imei, string command, CancellationToken ct) => throw new InvalidOperationException("SMS must never go through APM"); }
    sealed class NoApm : IApmEvidenceSource { public Task<ApmResult> GetAsync(string imei, DateTimeOffset from, DateTimeOffset to, bool includeLogs, CancellationToken ct) => throw new InvalidOperationException("SMS does not need APM online"); }

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "sms-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        await store.UpdateAsync(s => { foreach (var i in new[] { Dev, Other, NoSim, Neo }) { s.Devices.Add(new Device(i, "V", T0)); s.Categories[i] = new() { ["B4"] = new("B4", T0, "") }; s.Status[i] = DeviceState.New(i); }
            s.Info[Dev] = new DeviceInfo(T0, null, null, null, "Airtel", null); s.Info[Neo] = new DeviceInfo(T0, null, null, null, "Airtel", null); return 0; }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        var sop = new SopService(db); sop.EnsureSeed(); var fu = new FollowupService(db, assign, sop, alerts, store);
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var sup = U("sam", Role.Support); var lead = U("lena", Role.Lead); var admin = U("ada", Role.Admin);
        var audit = new Audit(db); var cmds = new CommandStore(db, audit);
        var read = cmds.Save(lead, new(0, "Read status", "GETSTATUSX", 0, false, true));
        var off = cmds.Save(lead, new(0, "Switched off", "NOPEX", 0, false, false));
        var fota = cmds.Save(lead, new(0, "Firmware", "SET FOTA {fota},{file}", 1, true, true));
        var mota = cmds.Save(lead, new(0, "GPS firmware", "SET MOTA {fota},{file}", 1, true, true));
        var vault = new CredentialVault(opts, new TestEnv(dir));
        var now = T0; var svc = new CommandService(cmds, db, assign, fu, store, new NoApm(), new Offline(), vault, audit, () => now);
        var dets = new ApmDetails(dir); var sms = new SmsQueue(db, svc, cmds, dets, audit, fu, store);
        IEnumerable<string> Notes(string imei) { using var cc = db.Open(); using var qq = cc.CreateCommand(); qq.CommandText = "SELECT remarks FROM followup_entries WHERE remarks IS NOT NULL"; using var rr = qq.ExecuteReader(); var l = new List<string>(); while (rr.Read()) l.Add(rr.GetString(0)); return l; }
        string? RefusedA(Func<Task> f) { try { f().GetAwaiter().GetResult(); return null; } catch (ClaimRefused e) { return e.Message; } catch (ForbiddenException e) { return "forbidden: " + e.Message; } }
        string? RefusedNow(Action f) { try { f(); return null; } catch (ClaimRefused e) { return e.Message; } catch (ForbiddenException e) { return "forbidden: " + e.Message; } }
        Directory.CreateDirectory(Path.Combine(dir, "apm-details"));
        File.WriteAllText(Path.Combine(dir, "apm-details", Dev + ".json"), "{\"at\":\"2026-12-24T05:00:00+00:00\",\"device\":{\"deviceInfo\":{\"sims\":[{\"slot\":2,\"vendor\":\"BSNL\",\"number\":\"2000000000002\"},{\"slot\":1,\"vendor\":\"Airtel\",\"number\":\"" + Number + "\"},{\"slot\":3,\"vendor\":\"VODAFONE\",\"number\":\"4000000000004\"}]}}}");
        File.WriteAllText(Path.Combine(dir, "apm-details", Other + ".json"), "{\"at\":\"2026-12-24T05:00:00+00:00\",\"device\":{\"deviceInfo\":{\"sims\":[{\"slot\":1,\"number\":\"x/../y\"}]}}}");

        // ---- no phone yet ----
        T.True(RefusedA(() => sms.QueueAsync(lead, Dev, read.Id, now))!.Contains("Pair your phone first"), "nothing is queued before the sender has paired their own phone");

        // ---- the pairing link (what the QR code holds): relay https address, certificate fingerprint, one-time code; never the relay key ----
        var pin = new string('a', 64);
        T.Equal("apmia://pair?a=https%3A%2F%2F78.46.190.117%3A50201&p=" + pin.ToUpperInvariant() + "&c=ABCD2345", PairingLink.Build(new RelaySettings("wss://78.46.190.117:50201/relay/connect", "RELAYKEY", true, pin), "ABCD2345"), "the link carries address, fingerprint and code");
        T.False((PairingLink.Build(new RelaySettings("wss://78.46.190.117:50201/relay/connect", "RELAYKEY", true, pin), "X") ?? "").Contains("RELAYKEY"), "the relay key is never in the link");
        T.Null(PairingLink.Build(new RelaySettings("wss://78.46.190.117:50201/relay/connect", "K", true, ""), "X"), "no fingerprint, no link");
        T.Null(PairingLink.Build(new RelaySettings("ws://78.46.190.117:50201/relay/connect", "K", true, pin), "X"), "a plain (not https) relay gives no link");
        T.Null(PairingLink.Build(null, "X"), "no relay saved, no link");
        // ---- pairing: Admin only, one-time, 10 minutes, wrong codes refused ----
        var code = sms.NewCode(lead, now); // every user pairs their own phone
        T.True(sms.NewCode(sup, now).Length == 8, "a Support user makes a code for themselves too");
        T.True(RefusedNow(() => sms.Pair("WRONG123", "Office phone", now)) is not null, "a wrong code is refused");
        var (phoneId, token) = sms.Pair(code, "Office phone", now.AddMinutes(1));
        T.True(token.Length >= 40 && token.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'), "the token is long and fits the relay's cookie rule");
        T.True(RefusedNow(() => sms.Pair(code, "Second", now.AddMinutes(1))) is not null, "a code works once");
        var late = sms.NewCode(admin, now); T.True(RefusedNow(() => sms.Pair(late, "Late", now.AddMinutes(11))) is not null, "a code expires after 10 minutes");
        T.Equal(phoneId, sms.PhoneFor(token, now) ?? -1, "the token finds its phone"); T.Null(sms.PhoneFor("nope", now), "an unknown token finds nothing"); T.Null(sms.PhoneFor(null, now), "no token finds nothing");
        // ---- live status: connected means the phone asked within the last minute ----
        T.True(sms.Phones(admin, now.AddSeconds(30)).Single(x => x.Id == phoneId).Connected, "a phone that asked 30 s ago is connected");
        T.False(sms.Phones(admin, now.AddSeconds(90)).Single(x => x.Id == phoneId).Connected, "silent for 90 s: not connected");
        for (var i = 0; i < 12; i++) RefusedNow(() => sms.Pair("BAD" + i, "x", now));
        T.True(RefusedNow(() => sms.Pair(sms.NewCode(admin, now), "x", now))!.Contains("Too many"), "many wrong codes lock pairing for a while");
        now = T0.AddMinutes(30);

        // ---- who may queue, and the refusals a normal send also has ----
        assign.AssignDevice(lead, Dev, sup.UserId, T0);
        var supNow = T0.AddMinutes(28);
        T.True(RefusedA(() => sms.QueueAsync(sup, Dev, read.Id, supNow))!.Contains("Pair your phone first"), "Support has no phone yet: refused, and the lead's phone is not used");
        var (supPhone, supToken) = sms.Pair(sms.NewCode(sup, supNow), "Sam phone", supNow);
        var supJob = await sms.QueueAsync(sup, Dev, read.Id, supNow);
        T.Null(await sms.NextAsync(phoneId, supNow.AddSeconds(1)), "a job goes only to its sender's phone, not to the lead's");
        T.True((await sms.NextAsync(supPhone, supNow.AddSeconds(2)))?.Id == supJob, "it is handed to the sender's own phone");
        T.Equal(1, sms.Phones(sup).Count, "a user sees only their own phone");
        T.True(sms.Phones(admin).Count >= 2, "an admin sees every phone");
        T.True(sms.Phones(admin).Any(x => x.Owner == "sam"), "with its owner");
        T.True(RefusedNow(() => sms.Remove(lead, supPhone))!.StartsWith("forbidden"), "a user cannot remove someone else's phone");
        var (supPhone2, supToken2) = sms.Pair(sms.NewCode(sup, supNow), "Sam new phone", supNow.AddSeconds(3));
        T.Null(sms.PhoneFor(supToken, supNow.AddSeconds(4)), "pairing again replaces the old phone (one active phone per user)");
        T.True(sms.PhoneFor(supToken2, supNow.AddSeconds(4)) == supPhone2, "the new one works");
        T.Equal(1, sms.Phones(sup).Count, "still one phone for that user");
        T.True(supJob > 0, "Support can send an SMS command to a device they hold");
        T.Equal(0, sms.Cancel(lead, "861329084270001", supNow), "cancel touches only the named device");
        T.Equal(1, sms.Cancel(sup, Dev, supNow), "Support can cancel their own waiting SMS");
        await sms.QueueAsync(lead, Dev, read.Id, supNow.AddMinutes(1));
        T.Equal(0, sms.Cancel(sup, Dev, supNow.AddMinutes(1)), "Support cannot cancel someone else's SMS");
        T.Equal(1, sms.Cancel(lead, Dev, supNow.AddMinutes(1)), "a lead can");
        T.True(RefusedA(() => sms.QueueAsync(lead, Dev, off.Id, now)) is not null, "a switched-off command is refused");
        T.True(RefusedA(() => sms.QueueAsync(lead, Dev, 9999, now)) is not null, "an unknown command is refused");
        T.True(RefusedA(() => sms.QueueAsync(lead, "861329084279999", read.Id, now)) is not null, "an unknown device is refused");
        T.True(RefusedA(() => sms.QueueAsync(lead, NoSim, read.Id, now))!.Contains("SIM number"), "no SIM number on record is refused");
        T.True(RefusedA(() => sms.QueueAsync(lead, Other, read.Id, now))!.Contains("SIM number"), "a malformed SIM number is refused");

        // ---- queue, hand out once, result ----
        fu.Open(sup, Dev, now);
        var job = await sms.QueueAsync(lead, Dev, read.Id, now);
        T.True(RefusedA(() => sms.QueueAsync(lead, Dev, read.Id, now.AddSeconds(5)))!.Length > 0, "a second job for the same device waits for the first");
        var h = await sms.NextAsync(phoneId, now.AddSeconds(10));
        T.True(h is not null && h.Id == job && h.To == Number && h.Text == "GETSTATUSX", "the phone gets the lowest slot's number and the exact text");
        T.Null(await sms.NextAsync(phoneId, now.AddSeconds(11)), "a job is never handed out twice");
        var phone2 = sms.Pair(sms.NewCode(admin, now.AddMinutes(1)), "Spare", now.AddMinutes(1));
        T.True(RefusedA(() => sms.ResultAsync(phone2.Id, job, true, "hi", now.AddSeconds(20))) is not null, "another phone cannot report this job");
        await sms.ResultAsync(phoneId, job, true, "STATUS OK GETSTATUSX done", now.AddSeconds(30));
        var row = sms.Recent(Dev, now).First();
        T.Equal("sent", row.State, "the job is marked sent"); T.True(row.Reply!.Contains("STATUS OK") && !row.Reply.Contains("GETSTATUSX"), "the command text is scrubbed from the reply");
        await sms.ResultAsync(phoneId, job, true, "SECOND line\r\nERR: x", now.AddSeconds(40));
        T.True(sms.Recent(Dev, now).First().Reply!.EndsWith("\nSECOND line\nERR: x"), "a later answer is added, its lines kept");
        T.True(RefusedA(() => sms.ResultAsync(phoneId, job, true, "much later", now.AddMinutes(31))) is not null, "answers are taken for 30 minutes only");
        T.True(fu.Get(Dev).History.Count >= 0 && Notes(Dev).Any(n => n.StartsWith("Command sent by SMS: Read status (SIM 1 Airtel) to " + Dev) && n.Contains("STATUS OK")), "the follow-up has a Command sent by SMS note");

        // ---- expiry: a job nobody fetched in 10 minutes expires and is not sent late ----
        now = T0.AddMinutes(60);
        var late1 = await sms.QueueAsync(lead, Dev, read.Id, now);
        T.Null(await sms.NextAsync(phoneId, now.AddMinutes(11)), "an expired job is not handed out");
        T.Equal("expired", sms.Recent(Dev, now).First(r => r.Id == late1).State, "and says so");
        T.True(RefusedA(() => sms.ResultAsync(phoneId, late1, true, "x", now.AddMinutes(12))) is not null, "an expired job takes no result");
        Session Lead() => lead;
        T.True(alerts.For(Lead().UserId, true).Any(a => a.Kind == AlertKind.Sms && a.Imei == Dev && a.Subject.Contains("not sent")), "an expired SMS command alerts its sender");
        var failed = await sms.QueueAsync(lead, Dev, read.Id, now.AddMinutes(13)); await sms.NextAsync(phoneId, now.AddMinutes(13)); await sms.ResultAsync(phoneId, failed, false, "no signal", now.AddMinutes(14));
        T.Equal("failed", sms.Recent(Dev, now).First(r => r.Id == failed).State, "a failed send is shown as failed");
        T.True(alerts.For(lead.UserId, true).Any(a => a.Kind == AlertKind.Sms && a.Imei == Dev && a.Subject.Contains("failed") && a.Subject.Contains("no signal")), "a failed send alerts its sender with the reason");

        var se = await sms.QueueAsync(lead, Dev, read.Id, now.AddMinutes(15)); await sms.NextAsync(phoneId, now.AddMinutes(15)); await sms.ResultAsync(phoneId, se, false, "Could not send: SecurityException", now.AddMinutes(16));
        T.True(sms.Recent(Dev, now).First(r => r.Id == se).Reply!.Contains("SMS permission is off"), "a phone error is explained");

        // ---- which SIM: the one the device is on (from its last packet), or the one a lead picks ----
        now = T0.AddMinutes(100);
        await store.UpdateAsync(s => { s.Info[Dev] = new DeviceInfo(T0, null, null, null, "BSNL", null); return 0; }, false, default);
        var sj = await sms.QueueAsync(lead, Dev, read.Id, now);
        T.Equal("2000000000002", (await sms.NextAsync(phoneId, now.AddSeconds(5)))!.To, "a device on BSNL gets the command on its BSNL number");
        T.True(sms.Recent(Dev, now).First().Label.Contains("BSNL"), "the job names the SIM it goes to");
        await sms.ResultAsync(phoneId, sj, true, "", now.AddSeconds(10));
        now = now.AddMinutes(2);
        var pj = await sms.QueueAsync(lead, Dev, read.Id, now, 3);
        T.Equal("4000000000004", (await sms.NextAsync(phoneId, now.AddSeconds(5)))!.To, "a lead can pick the SIM by slot");
        await sms.ResultAsync(phoneId, pj, true, "", now.AddSeconds(10));
        now = now.AddMinutes(2);
        await store.UpdateAsync(s => { s.Info[Dev] = new DeviceInfo(T0, null, null, null, "Vi", null); return 0; }, false, default);
        var vj = await sms.QueueAsync(lead, Dev, read.Id, now);
        T.Equal("4000000000004", (await sms.NextAsync(phoneId, now.AddSeconds(5)))!.To, "Vi is Vodafone Idea: the VODAFONE SIM");
        await sms.ResultAsync(phoneId, vj, true, "", now.AddSeconds(10));
        now = now.AddMinutes(2);
        await store.UpdateAsync(s => { s.Info[Dev] = new DeviceInfo(T0, null, null, null, "XYZNET", null); return 0; }, false, default);
        T.True(RefusedA(() => sms.QueueAsync(lead, Dev, read.Id, now))!.Contains("Cannot tell which SIM"), "an unknown network is refused, never guessed");
        T.True(RefusedA(() => sms.QueueAsync(lead, Dev, read.Id, now, 4))!.Contains("no number"), "a slot without a number is refused");
        var simsJson = System.Text.Json.JsonSerializer.Serialize(sms.Sims(Dev)); T.True(simsJson.Contains("BSNL") && !simsJson.Contains("2000000000002") && !simsJson.Contains(Number), "the card is told the SIMs, never their numbers");
        await store.UpdateAsync(s => { s.Info[Dev] = new DeviceInfo(T0, null, null, null, "Airtel", null); return 0; }, false, default);

        // ---- a job the phone never reports on must not block the device for ever (phone reset, turned off, app data cleared) ----
        now = T0.AddMinutes(110);
        var hj = await sms.QueueAsync(lead, Dev, read.Id, now);
        T.True(await sms.NextAsync(phoneId, now.AddSeconds(5)) is not null, "the job is handed to the phone");
        T.True(RefusedA(() => sms.QueueAsync(lead, Dev, read.Id, now.AddMinutes(1)))!.Contains("already waiting"), "one minute in, it is still waiting");
        var later = now.AddMinutes(6);
        var hj2 = await sms.QueueAsync(lead, Dev, read.Id, later);
        T.True(hj2 != hj, "after 5 minutes of silence the device is free again");
        var stale = sms.Recent(Dev, later).First(x => x.Id == hj);
        T.True(stale.State == "failed" && stale.Reply!.Contains("did not report back"), "the silent job is shown as failed with the reason: " + stale.State + " " + stale.Reply);
        // a lead can also cancel a waiting job at once; support cannot
        T.Equal(1, sms.Cancel(lead, Dev, later), "a lead cancels the waiting job");
        T.Equal("failed", sms.Recent(Dev, later).First(x => x.Id == hj2).State, "the cancelled job is failed");
        T.True(sms.Recent(Dev, later).First(x => x.Id == hj2).Reply!.Contains("Cancelled"), "and says it was cancelled");
        await sms.QueueAsync(lead, Dev, read.Id, later.AddSeconds(70)); // the device is free again (an SMS has no one-minute wait)
        sms.Cancel(lead, Dev, later.AddSeconds(71));
        now = later.AddMinutes(2);

        // ---- firmware commands by SMS: the text is built when the phone fetches it; the FTP login stays out of every record ----
        now = T0.AddMinutes(120);
        await store.UpdateAsync(s => { s.Settings = s.Settings with { FotaFileQuicktel = "QT.bin", MotaFileQuicktel = "QM.bin", FotaFileNeoway = "NEO.bin", FotaHost = "10.1.1.1", FotaPort = 21, FotaFilesBySimMake = "IDEMIA3P=ID.bin" }; return 0; }, false, default);
        T.True(RefusedA(() => sms.QueueAsync(lead, Dev, fota.Id, now))!.Contains("FTP"), "no FTP login saved: refused when queued, not when the phone asks");
        await vault.SaveAsync(new() { ["fota-ftp"] = new("ftpuser", "ftppass9") }, default);
        var fj = await sms.QueueAsync(lead, Dev, fota.Id, now);
        var fh = await sms.NextAsync(phoneId, now.AddSeconds(5));
        T.True(fh is not null && fh.Id == fj && fh.To == Number && fh.Text == "SET FOTA 10.1.1.1,21,ftpuser,ftppass9,QT.bin", "GSM firmware text is built with the FTP login and the device-type file");
        await sms.ResultAsync(phoneId, fj, true, "OK " + fh!.Text + " pw ftppass9", now.AddSeconds(30));
        var frow = sms.Recent(Dev, now).First(r => r.Id == fj); T.True(frow.State == "sent" && !frow.Reply!.Contains("ftppass9") && !frow.Reply.Contains("SET FOTA"), "the FTP password and the built text are scrubbed from the reply");
        now = now.AddMinutes(3);
        var mj = await sms.QueueAsync(lead, Dev, mota.Id, now);
        T.Equal("SET MOTA 10.1.1.1,21,ftpuser,ftppass9,QM.bin", (await sms.NextAsync(phoneId, now.AddSeconds(5)))!.Text, "GPS firmware text uses the MOTA file");
        await sms.ResultAsync(phoneId, mj, false, "no signal", now.AddSeconds(20));
        // every role updates firmware, with the file name on record; a file changed after confirming is not sent
        var fwAll = cmds.Save(lead, new(0, "Firmware for all", "SET FOTA {fota},{file}", 0, true, true));
        now = now.AddMinutes(3);
        var fwj = await sms.QueueAsync(sup, Dev, fwAll.Id, now);
        T.True(sms.Recent(Dev, now).First(r => r.Id == fwj).Label.Contains("[file QT.bin]"), "Support can send firmware by SMS, and the job names the file");
        await store.UpdateAsync(s => { s.Settings = s.Settings with { FotaFileQuicktel = "QT2.bin" }; return 0; }, false, default);
        T.Null(await sms.NextAsync(supPhone2, now.AddSeconds(5)), "a different file than the confirmed one is never sent");
        T.True(sms.Recent(Dev, now).First(r => r.Id == fwj).Reply!.Contains("changed"), "and the job says why");
        await store.UpdateAsync(s => { s.Settings = s.Settings with { FotaFileQuicktel = "QT.bin" }; return 0; }, false, default);
        File.WriteAllText(Path.Combine(dir, "apm-details", Neo + ".json"), "{\"at\":\"2026-12-24T05:00:00+00:00\",\"device\":{\"deviceInfo\":{\"sims\":[{\"slot\":1,\"vendor\":\"Airtel\",\"number\":\"3000000000003\",\"iccid\":\"8991000000000000001F\"}]}}}");
        var fake = new FakeSim { Make = "IDEMIA3P" };
        var svc2 = new CommandService(cmds, db, assign, fu, store, new NoApm(), new Offline(), vault, audit, () => now, null, dets, fake);
        var sms2 = new SmsQueue(db, svc2, cmds, dets, audit, fu, store);
        now = now.AddMinutes(3);
        var nj = await sms2.QueueAsync(lead, Neo, fota.Id, now);
        T.True(sms2.Recent(Neo, now).First().Label.Contains("SIM make IDEMIA3P"), "the SIM make is shown on the job");
        T.Equal("SET FOTA 10.1.1.1,21,ftpuser,ftppass9,ID.bin", (await sms2.NextAsync(phoneId, now.AddSeconds(5)))!.Text, "a Neoway GSM firmware command takes its file from the SIM make");
        await sms2.ResultAsync(phoneId, nj, true, "", now.AddSeconds(20));
        fake.Make = null; now = now.AddMinutes(3);
        T.True(RefusedA(() => sms2.QueueAsync(lead, Neo, fota.Id, now))!.Contains("could not be read"), "an unreadable SIM make is refused when queued");

        // ---- a TN logout reaches the phones of leads and admins with their next poll ----
        alerts.TnLoggedOut(users.List(), 2);
        T.True(sms.Notices(phoneId).Single().Text.Contains("worker 3"), "the lead's phone is told which worker needs the CAPTCHA");
        T.Equal(0, sms.Notices(supPhone2).Count, "a Support user's phone is not, and SMS alerts are not repeated as notices");

        // ---- one phone shared with the whole team; no one-minute wait between SMS commands ----
        var st = T0.AddMinutes(300);
        var nina = U("nina", Role.Support); assign.AssignDevice(lead, Neo, nina.UserId, T0);
        T.True(RefusedA(() => sms.QueueAsync(nina, Neo, read.Id, st))!.Contains("Pair your phone first"), "no phone and no team phone: refused");
        T.True(RefusedNow(() => sms.SetTeam(sup, true, st))!.StartsWith("forbidden"), "Support cannot share a phone");
        sms.SetTeam(lead, true, st);
        T.True(sms.Phones(nina, st).Single().Team, "everyone is shown the team phone");
        var tj = await sms.QueueAsync(nina, Neo, read.Id, st);
        T.True((await sms.NextAsync(phoneId, st.AddSeconds(5)))?.Id == tj, "a sender with no phone goes through the team phone");
        await sms.ResultAsync(phoneId, tj, true, "TEAM OK", st.AddSeconds(8));
        T.True(alerts.For(nina.UserId, true).Any(a => a.Subject.Contains("TEAM OK")), "the answer reaches the sender");
        var tj2 = await sms.QueueAsync(nina, Neo, read.Id, st.AddSeconds(20));
        T.True(tj2 > tj, "a second command 20 seconds later is queued");
        sms.Cancel(nina, Neo, st.AddSeconds(21));
        sms.Pair(sms.NewCode(nina, st), "Nina phone", st);
        var tj3 = await sms.QueueAsync(nina, Neo, read.Id, st.AddSeconds(30));
        T.True((await sms.NextAsync(phoneId, st.AddSeconds(35)))?.Id == tj3, "an own phone that is not connected is passed over");
        await sms.ResultAsync(phoneId, tj3, true, "", st.AddSeconds(36));
        var (again, againToken) = sms.Pair(sms.NewCode(nina, st), "Nina phone", st.AddSeconds(40)); sms.PhoneFor(againToken, st.AddSeconds(50));
        var tj4 = await sms.QueueAsync(nina, Neo, read.Id, st.AddSeconds(55));
        T.Null(await sms.NextAsync(phoneId, st.AddSeconds(60)), "a connected own phone wins: the team phone is not given the job");
        T.True((await sms.NextAsync(again, st.AddSeconds(61)))?.Id == tj4, "the own phone gets it");
        await sms.ResultAsync(again, tj4, true, "", st.AddSeconds(62));
        var moved = sms.Pair(sms.NewCode(lead, st), "Office phone 2", st.AddSeconds(70));
        T.True(sms.Phones(sup, st).Any(x => x.Team && x.Id == moved.Id), "pairing again keeps the phone as the team phone");
        phoneId = moved.Id; token = moved.Token;
        T.Equal(Access.Lead, Permissions.For("POST", "/api/followup/phone/team"), "only a lead or admin may share a phone");

        // ---- a removed phone stops working ----
        T.True(RefusedNow(() => sms.Remove(sup, phoneId))!.StartsWith("forbidden"), "only the owner or an admin removes a phone");
        sms.Remove(lead, phoneId); T.Null(sms.PhoneFor(token, now), "a removed phone's token no longer works");

        // ---- routes: the relay already carries them, the policy table lists them ----
        foreach (var (m, p) in new[] { ("POST", "/api/followup/phone/pair"), ("GET", "/api/followup/phone/next"), ("POST", "/api/followup/phone/5/result") })
        { T.True(RelayRules.Allowed(m, p), "the relay carries " + p); T.Equal(Access.Public, Permissions.For(m, p), p + " checks its own token"); }
        T.Equal(Access.Support, Permissions.For("POST", "/api/followup/phone/code"), "every signed-in user makes a code for their own phone");
        T.Equal(Access.Support, Permissions.For("POST", "/api/followup/command/sms"), "queueing is open to every signed-in role");

        // ---- bulk: one job per device, each device's own rules and SIM, paced for the carrier, late replies kept ----
        var bt = T0.AddMinutes(400);
        sms.Cancel(lead, Dev, bt); sms.Cancel(lead, Neo, bt);
        var bulkPhone = sms.Pair(sms.NewCode(lead, bt), "Bulk phone", bt).Id;
        var batch = await sms.QueueBatchAsync(lead, [Dev, Neo, NoSim, "12345", Dev], read.Id, bt);
        T.Equal(4, batch.Items.Count, "the same device twice is queued once");
        T.True(batch.Items[0].JobId is not null && batch.Items[1].JobId is not null, "two devices were queued");
        T.True(batch.Items[2].Error!.Contains("SIM number") && batch.Items[3].Error is not null, "a device with no SIM number and a bad IMEI each get their own error");
        var b1 = await sms.NextAsync(bulkPhone, bt.AddSeconds(1));
        T.True(b1 is not null, "the first job is handed out");
        T.True(b1!.Imei.Length == 15 && b1.Label.Length > 0 && b1.Who.Length > 0, "the phone is told device, label and who asked");
        T.Null(await sms.NextAsync(bulkPhone, bt.AddSeconds(3)), "the next one waits: one SMS every 5 seconds");
        var b2 = await sms.NextAsync(bulkPhone, bt.AddSeconds(7));
        T.True(b2 is not null && b2.Id != b1!.Id, "and is handed out after the gap");
        await sms.ResultAsync(bulkPhone, b1!.Id, true, "", bt.AddSeconds(8));
        T.Equal("sent", sms.Recent(Dev, bt.AddSeconds(8)).First(x => x.Id == b1.Id).State, "sent with no answer yet");
        await sms.ResultAsync(bulkPhone, b1.Id, true, "STATUS LATE OK", bt.AddSeconds(60));
        T.Equal("STATUS LATE OK", sms.Recent(Dev, bt.AddSeconds(60)).First(x => x.Id == b1.Id).Reply, "a late answer is added to the job");
        T.Equal(1, alerts.For(lead.UserId, true).Count(a => a.Kind == AlertKind.Sms && a.Imei == Dev && a.Subject.Contains("STATUS LATE OK") && a.Subject.Contains(Dev)), "the device's answer raises one alert naming the IMEI and the answer");
        T.False(alerts.For(admin.UserId, true).Any(a => a.Subject.Contains("STATUS LATE OK")), "only the person who sent it is alerted");
        T.True(RefusedA(() => sms.ResultAsync(bulkPhone, b1.Id, true, "again", bt.AddMinutes(31))) is not null, "a job takes no answer after 30 minutes");
        T.Equal(2, sms.Batch(batch.Id, bt.AddSeconds(70)).Count, "the batch lists its jobs");
        await sms.ResultAsync(bulkPhone, b2!.Id, true, "STATUS SECOND OK", bt.AddSeconds(75));
        foreach (var (imei, answer) in new[] { (b1.Imei, "STATUS LATE OK"), (b2.Imei, "STATUS SECOND OK") })
            T.True(alerts.For(lead.UserId, true).Any(a => a.Kind == AlertKind.Sms && a.Imei == imei && a.Subject.Contains(imei) && a.Subject.Contains(answer)), "every device of a bulk send gets its own alert with IMEI and answer");
        T.True(RefusedA(() => sms.QueueBatchAsync(lead, Enumerable.Range(0, 51).Select(i => "86132908427" + (2000 + i)).ToList(), read.Id, bt.AddMinutes(30)))!.Contains("50"), "a batch is at most 50 devices");

        // ---- a user who is switched off: their phone stops, their waiting jobs fail ----
        var gone = U("gwen", Role.Support); var gp = sms.Pair(sms.NewCode(gone, bt.AddMinutes(60)), "Gwen phone", bt.AddMinutes(60));
        assign.AssignDevice(lead, Dev, gone.UserId, T0);
        var gj = await sms.QueueAsync(gone, Dev, read.Id, bt.AddMinutes(61));
        users.Deactivate(gone.UserId);
        T.Null(sms.PhoneFor(gp.Token, bt.AddMinutes(62)), "a deactivated user's phone token stops working");
        T.Equal("failed", sms.Recent(Dev, bt.AddMinutes(62)).First(x => x.Id == gj).State, "and their waiting job fails");

        // ---- nothing private in any record ----
        using var c = db.Open();
        foreach (var (table, col) in new[] { ("audit", "detail"), ("followup_entries", "remarks"), ("command_log", "outcome || label"), ("sms_queue", "label || COALESCE(reply, '')") })
        {
            using var q = c.CreateCommand(); q.CommandText = $"SELECT group_concat({col}, ' ') FROM {table}";
            var all = q.ExecuteScalar() as string ?? "";
            T.False(all.Contains(Number) || all.Contains("2000000000002") || all.Contains("GETSTATUSX") || all.Contains("ftppass9") || all.Contains("SET FOTA") || all.Contains("SET MOTA") || all.Contains("3000000000003") || all.Contains("4000000000004") || all.Contains("2000000000002") || all.Contains(token), "no number, command text or token in " + table);
        }
        using (var a = c.CreateCommand()) { a.CommandText = "SELECT COUNT(*) FROM audit WHERE action LIKE 'sms.%'"; T.True((long)a.ExecuteScalar()! >= 3, "queue, result and pairing are audited"); }
    }
}
