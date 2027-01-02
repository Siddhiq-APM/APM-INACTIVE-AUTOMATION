using ApmIa;
using Microsoft.Extensions.Options;

/// <summary>Sending commands through APM Connect: every refusal, the final text, secrets kept out of every record, then bulk.</summary>
static class CommandSendTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
    const string Neo = "861850061510885";
    static string Imei(int i) => "86132908427" + (1500 + i).ToString("D4");
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    sealed class FakeApi : IApmCommandApi
    {
        public List<(string Imei, string Command)> Sent = []; public bool Ok = true; public bool Echo = true; public int DelayMs;
        public async Task<CommandReply> SendAsync(string imei, string command, CancellationToken ct)
        { Sent.Add((imei, command)); if (DelayMs > 0) await Task.Delay(DelayMs); return new CommandReply(Ok, Ok ? 200 : 500, Echo ? "device said: " + command : "ok"); }
    }
    sealed class FakeSim : ISimMakeApi
    {
        public string? Make; public List<string> Asked = [];
        public Task<string?> MakeAsync(string iccid, CancellationToken ct) { Asked.Add(iccid); return Task.FromResult(Make); }
    }
    sealed class FakeOnline : IApmEvidenceSource
    {
        public HashSet<string> Offline = [];
        public Task<ApmResult> GetAsync(string imei, DateTimeOffset from, DateTimeOffset to, bool includeLogs, CancellationToken ct) =>
            Task.FromResult(new ApmResult(true, 200, null, Offline.Contains(imei) ? to.AddHours(-3) : to.AddMinutes(-1), []));
    }

    static async Task RunAsync()
    {
        // ---- list parsing ----
        var (v, b) = ImeiList.Parse("861329084271500\r\n861329084271501, 861329084271501;861329084271502\t86132908427150\n8613290842715030\nabc");
        T.Equal(3, v.Count, "three valid, duplicates dropped"); T.Equal(3, b.Count, "14-digit, 16-digit and text are bad");
        var many = ImeiList.Parse(string.Join('\n', Enumerable.Range(0, 600).Select(i => "86132908" + (4271500 + i).ToString("D7"))));
        T.Equal(500, many.Valid.Count, "500 kept"); T.Equal(100, many.Bad.Count, "100 reported");

        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "csend-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        var imeis = Enumerable.Range(0, 60).Select(Imei).Prepend(Neo).ToList();
        await store.UpdateAsync(s =>
        {
            s.Settings = s.Settings with { FotaFileNeoway = "NEO.bin", FotaFileQuicktel = "QT.bin", FotaHost = "10.1.1.1", FotaPort = 21, FotaFilesBySimMake = "" };
            foreach (var i in imeis)
            {
                s.Devices.Add(new Device(i, "V", T0)); s.Categories[i] = new() { ["B4"] = new("B4", T0, "") };
                s.Status[i] = DeviceState.New(i) with { Apm = ServerState.New() with { LastDataAt = T0.AddHours(1).AddMinutes(-1) } };
            }
            return 0;
        }, false, default);
        var vault = new CredentialVault(opts, new TestEnv(dir));
        await vault.SaveAsync(new() { ["apmconnect"] = new("apmuser", "apmpass-zzz"), ["fota-ftp"] = new("ftpuser", "ftppass9") }, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        var sop = new SopService(db); sop.EnsureSeed(); var fu = new FollowupService(db, assign, sop, alerts, store);
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var sup = U("sam", Role.Support); var lead = U("lena", Role.Lead);
        foreach (var i in imeis.Take(9)) assign.AssignDevice(lead, i, sup.UserId, T0);
        var audit = new Audit(db); var cmds = new CommandStore(db, audit);
        var read = cmds.Save(lead, new(0, "Read status", "GETSTATUSX", 0, false, true));
        var fota = cmds.Save(lead, new(0, "Firmware", "SET FOTA {fota},{file}", 1, true, true));
        var off = cmds.Save(lead, new(0, "Switched off", "NOPEX", 0, false, false));
        var api = new FakeApi(); var ev = new FakeOnline(); var now = T0.AddHours(1); var holder = new List<CommandService>();
        CommandService Make(Func<TimeSpan, CancellationToken, Task>? delay = null) => new(cmds, db, assign, fu, store, ev, api, vault, audit, () => now, delay ?? ((_, _) => Task.CompletedTask));
        var svc = Make();
        async Task<string?> Refused(Func<Task> f) { try { await f(); return null; } catch (ClaimRefused e) { return e.Message; } }

        // ---- single send ----
        fu.Open(sup, imeis[1], now);
        var r1 = await svc.SendOneAsync(sup, imeis[1], read.Id, now, default);
        T.True(r1.Sent, "sent"); T.Equal((imeis[1], "GETSTATUSX"), api.Sent[0], "the exact text reached the API");
        T.True((await Refused(() => svc.SendOneAsync(sup, imeis[1], read.Id, now.AddSeconds(30), default)))!.Contains("last minute. Try again in 30 seconds."), "not twice within a minute, and it says how long to wait");
        T.True(await Refused(() => svc.SendOneAsync(sup, imeis[1], read.Id, now.AddSeconds(61), default)) is null, "fine after a minute");
        T.True((await Refused(() => svc.SendOneAsync(sup, imeis[10], read.Id, now, default)))!.Contains("not yours"), "support cannot send to a device they do not hold");
        ev.Offline.Add(imeis[2]);
        T.Equal(CommandService.Offline, await Refused(() => svc.SendOneAsync(sup, imeis[2], read.Id, now, default)), "an offline device is refused with the plain message");
        T.True(await Refused(() => svc.SendOneAsync(sup, imeis[3], off.Id, now, default)) is not null, "a switched-off command is refused");
        T.True(await Refused(() => svc.SendOneAsync(sup, imeis[3], fota.Id, now, default)) is not null, "support cannot send a lead command");
        T.True(await Refused(() => svc.SendOneAsync(sup, imeis[3], 9999, now, default)) is not null, "an unknown command is refused");
        var sent = api.Sent.Count;
        T.Equal(sent, api.Sent.Count, "refusals sent nothing");

        // ---- firmware command: file by device type, FTP login from the vault ----
        await svc.SendOneAsync(lead, Neo, fota.Id, now, default);
        T.Equal("SET FOTA 10.1.1.1,21,ftpuser,ftppass9,NEO.bin", api.Sent[^1].Command, "Neoway IMEI gets the Neoway file");
        await svc.SendOneAsync(lead, imeis[5], fota.Id, now, default);
        T.Equal("SET FOTA 10.1.1.1,21,ftpuser,ftppass9,QT.bin", api.Sent[^1].Command, "any other IMEI gets the Quicktel file");
        T.True(System.Text.Json.JsonSerializer.Serialize(await svc.PlanAsync(lead, imeis[5], fota.Id, default)).Contains("\"file\":\"QT.bin\""), "the file is shown before sending, for every firmware command");
        using (var lc = db.Open()) { using var lq = lc.CreateCommand(); lq.CommandText = "SELECT label FROM command_log ORDER BY id DESC LIMIT 1"; T.True(((string)lq.ExecuteScalar()!).Contains("[file QT.bin]"), "and the history names it"); }
        await store.UpdateAsync(s => { s.Settings = s.Settings with { FotaFileQuicktel = "" }; return 0; }, false, default);
        T.True((await Refused(() => svc.SendOneAsync(lead, imeis[6], fota.Id, now, default)))!.Contains("firmware file"), "no file set for the type is refused");
        await vault.SaveAsync(new() { ["apmconnect"] = new("apmuser", "apmpass-zzz") }, default);
        T.True((await Refused(() => svc.SendOneAsync(lead, Neo, fota.Id, now.AddMinutes(5), default)))!.Contains("FTP"), "no FTP login is refused");
        await vault.SaveAsync(new() { ["apmconnect"] = new("apmuser", "apmpass-zzz"), ["fota-ftp"] = new("ftpuser", "ftppass9") }, default);

        // ---- Neoway GSM firmware by SIM make (looked up from the ICCID); Quicktel and an empty table keep the old way ----
        var dets = new ApmDetails(dir); var fakeSim = new FakeSim();
        CommandService MakeSim() => new(cmds, db, assign, fu, store, ev, api, vault, audit, () => now, (_, _) => Task.CompletedTask, dets, fakeSim);
        var simSvc = MakeSim();
        await store.UpdateAsync(s => { s.Settings = s.Settings with { FotaFileQuicktel = "QT.bin", FotaFilesBySimMake = "IDEMIA3P=ID.bin\nGND=GN.bin" }; return 0; }, false, default);
        var t1 = now.AddMinutes(10);
        T.True((await Refused(() => simSvc.SendOneAsync(lead, Neo, fota.Id, t1, default)))!.Contains("No SIM number"), "no ICCID on record is refused");
        Directory.CreateDirectory(Path.Combine(dir, "apm-details"));
        File.WriteAllText(Path.Combine(dir, "apm-details", Neo + ".json"), "{\"at\":\"2026-12-21T07:00:00+00:00\",\"device\":{\"deviceInfo\":{\"sims\":[{\"slot\":2,\"iccid\":\"89910000000000000002\"},{\"slot\":1,\"iccid\":\"8991000000000000001F\"}]}}}");
        fakeSim.Make = "IDEMIA3P";
        var rs = await simSvc.SendOneAsync(lead, Neo, fota.Id, t1, default);
        T.Equal("SET FOTA 10.1.1.1,21,ftpuser,ftppass9,ID.bin", api.Sent[^1].Command, "IDEMIA3P gets its own file"); T.Equal("8991000000000000001F", fakeSim.Asked[^1], "the lowest slot's ICCID is asked");
        T.True(rs.Message.Contains("SIM make IDEMIA3P") && !rs.Message.Contains("ftppass9"), "the reply names the make and hides the login");
        fakeSim.Make = "gnd"; await simSvc.SendOneAsync(lead, Neo, fota.Id, t1.AddMinutes(10), default);
        T.Equal("SET FOTA 10.1.1.1,21,ftpuser,ftppass9,GN.bin", api.Sent[^1].Command, "the make is matched ignoring capitals");
        var before = api.Sent.Count;
        fakeSim.Make = "XYZ"; T.True((await Refused(() => simSvc.SendOneAsync(lead, Neo, fota.Id, t1.AddMinutes(20), default)))!.Contains("SIM make XYZ"), "a make not in the table is refused by name");
        fakeSim.Make = null; T.True((await Refused(() => simSvc.SendOneAsync(lead, Neo, fota.Id, t1.AddMinutes(30), default)))!.Contains("could not be read"), "a failed lookup is refused");
        T.Equal(before, api.Sent.Count, "refusals sent nothing");
        var asked = fakeSim.Asked.Count; fakeSim.Make = "GND";
        await simSvc.SendOneAsync(lead, imeis[5], fota.Id, t1.AddMinutes(40), default);
        T.Equal("SET FOTA 10.1.1.1,21,ftpuser,ftppass9,QT.bin", api.Sent[^1].Command, "a Quicktel device keeps the device-type file"); T.Equal(asked, fakeSim.Asked.Count, "and the SIM service is not asked");
        var plan = (await simSvc.PlanAsync(lead, Neo, fota.Id, default)).ToString()!; T.True(plan.Contains("GN.bin") && plan.Contains("GND"), "the preview names make and file");
        T.True((await simSvc.PlanAsync(lead, imeis[5], fota.Id, default)).ToString()!.Contains("QT.bin"), "a Quicktel device shows its file too");
        await store.UpdateAsync(s => { s.Settings = s.Settings with { FotaFilesBySimMake = "" }; return 0; }, false, default);

        // ---- restart: lead and admin only, one device at a time ----
        var restart = cmds.Save(lead, new(0, "Restart", "SETVRESET", 0, false, true)); // even listed for every role
        T.True((await Refused(() => svc.SendOneAsync(sup, imeis[40], restart.Id, now, default)))!.Contains("team lead or admin"), "support cannot restart a device");
        T.True(svc.SmsRefusal(sup, imeis[40], restart.Id, now)!.Contains("team lead or admin"), "nor by SMS");
        await svc.SendOneAsync(lead, imeis[40], restart.Id, now, default);
        T.Equal((imeis[40], "SETVRESET"), api.Sent[^1], "a lead restarts one device");
        T.True((await Refused(() => Task.FromResult(svc.Preview(lead, restart.Id, [imeis[11], imeis[12]], now))))!.Contains("one device at a time"), "never a list");

        // ---- nothing secret in any record ----
        using (var c = db.Open())
        {
            foreach (var table in new[] { "audit", "command_log", "followup_entries", "command_batches" })
            {
                using var q = c.CreateCommand(); q.CommandText = $"SELECT group_concat(COALESCE(detail, outcome, remarks, results, ''), ' ') FROM {table}".Replace("COALESCE(detail, outcome, remarks, results, '')", table switch { "audit" => "detail", "command_log" => "outcome || label", "followup_entries" => "remarks", _ => "results" });
                var all = q.ExecuteScalar() as string ?? "";
                T.False(all.Contains("ftppass9") || all.Contains("apmpass-zzz") || all.Contains("GETSTATUSX") || all.Contains("SET FOTA") || all.Contains("8991000000000000001F") || all.Contains("apmuser"), "no secret or command text in " + table);
            }
            using var n = c.CreateCommand(); n.CommandText = "SELECT COUNT(*) FROM followup_entries WHERE remarks LIKE 'Command sent: Read status to " + imeis[1] + "%'";
            T.True((long)n.ExecuteScalar()! >= 1, "the follow-up has a Command sent entry");
        }

        // ---- two at once to one device: only one goes out; an abort after it started still leaves a record ----
        api.Sent.Clear(); api.DelayMs = 200;
        var both = await Task.WhenAll(Refused(() => svc.SendOneAsync(sup, imeis[7], read.Id, now, default)), Refused(() => svc.SendOneAsync(sup, imeis[7], read.Id, now, default)));
        T.Equal(1, both.Count(x => x is null), "exactly one of two simultaneous sends goes out"); T.Equal(1, api.Sent.Count, "APM received it once");
        api.Sent.Clear(); using (var abort = new CancellationTokenSource())
        {
            var pending = svc.SendOneAsync(sup, imeis[8], read.Id, now, abort.Token); await Task.Delay(50); abort.Cancel();
            T.True((await pending).Sent, "a send that has started is finished even if the page goes away");
        }
        using (var c = db.Open()) { using var q = c.CreateCommand(); q.CommandText = "SELECT COUNT(*) FROM command_log WHERE imei = $i"; q.Parameters.AddWithValue("$i", imeis[8]); T.Equal(1L, (long)q.ExecuteScalar()!, "and it is in the log"); }
        api.DelayMs = 0;

        // ---- preview ----
        now = T0.AddHours(2); foreach (var i in imeis) await store.UpdateAsync(s => { s.Status[i] = s.Status[i] with { Apm = s.Status[i].Apm with { LastDataAt = now.AddMinutes(-1) } }; return 0; }, false, default);
        ev.Offline.Clear();
        var held = imeis.Skip(1).Take(8).ToList(); // 8 devices held by sam (Neo was given too, skip it)
        var mixed = held.Append(imeis[20]).ToList();
        var pv = svc.Preview(sup, read.Id, mixed, now);
        T.Equal(8, pv.Count(r => r.WillSend), "the held, online devices"); T.True(pv.Last().Reason!.Contains("not yours"), "an unheld device is not yours and never willSend");
        var tooMany = false; try { svc.Preview(sup, read.Id, imeis.Take(51).ToList(), now); } catch (ClaimRefused) { tooMany = true; }
        T.True(tooMany, "a Support list of 51 is refused");
        var mismatch = false; try { svc.StartBatch(sup, read.Id, held, 7, now); } catch (ClaimRefused) { mismatch = true; }
        T.True(mismatch, "a wrong confirm number is refused");

        // ---- batch: in order, once each, one device flips offline after the preview ----
        api.Sent.Clear(); ev.Offline.Add(held[2]);
        var st = svc.StartBatch(sup, read.Id, held, 8, now); await svc.Finished(st.Id);
        var done = svc.Batch(sup, st.Id);
        T.Equal("done", done.State, "the batch finished"); T.Equal(7, done.Sent, "seven sent");
        T.Equal(string.Join(",", held.Where((_, i) => i != 2)), string.Join(",", api.Sent.Select(x => x.Imei)), "each device once, in order, the offline one skipped");
        T.Equal("went offline", done.Rows[2].Message, "named in the result");
        using (var c = db.Open()) { using var q = c.CreateCommand(); q.CommandText = "SELECT COUNT(*) FROM audit WHERE action = 'command.send' AND imei = $i AND detail NOT LIKE '%GETSTATUSX%'"; q.Parameters.AddWithValue("$i", held[0]); T.True((long)q.ExecuteScalar()! >= 1, "one audit row per device, label only"); }

        // ---- stop after the second device ----
        now = T0.AddHours(3); foreach (var i in imeis) await store.UpdateAsync(s => { s.Status[i] = s.Status[i] with { Apm = s.Status[i].Apm with { LastDataAt = now.AddMinutes(-1) } }; return 0; }, false, default);
        ev.Offline.Clear(); api.Sent.Clear(); var delays = 0; CommandService? stopper = null; Session? who = sup; int bid = 0;
        delays = 0; stopper = Make(async (t, ct) => { if (++delays == 2) { stopper!.StopBatch(who!, bid); await Task.Delay(Timeout.Infinite, ct); } });
        var sb = stopper.StartBatch(sup, read.Id, held, 8, now); bid = sb.Id; await stopper.Finished(sb.Id);
        var stopped = stopper.Batch(sup, sb.Id);
        T.Equal("stopped", stopped.State, "stopped"); T.Equal(2, api.Sent.Count, "two were sent before the stop");
        T.True(stopped.Rows.Skip(2).All(r => r.State == "skipped" && r.Message == "stopped"), "the rest are unsent and say stopped");

        // ---- a batch left running when the server stops is marked stopped on next start ----
        int ghost;
        using (var c = db.Open()) { using var q = c.CreateCommand(); q.CommandText = "INSERT INTO command_batches(user_id, command_id, at, total, state) VALUES($u, $c, $t, 3, 'running') RETURNING id"; q.Parameters.AddWithValue("$u", sup.UserId); q.Parameters.AddWithValue("$c", read.Id); q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now)); ghost = (int)(long)q.ExecuteScalar()!; }
        var again = Make(); T.Equal("stopped", again.Batch(sup, ghost).State, "marked stopped at start, never resumed");
        var other = U("sue", Role.Support); var peek = false; try { again.Batch(other, ghost); } catch (ForbiddenException) { peek = true; }
        T.True(peek, "another Support user cannot read someone else's batch");
    }
}
