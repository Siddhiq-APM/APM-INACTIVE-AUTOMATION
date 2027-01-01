using ApmIa;
using Microsoft.Extensions.Options;

/// <summary>Bulk FOTA/MOTA: reply rules, who is skipped and why, each way a device ends, FOTA then MOTA, retry, stop, restart, and no FTP password anywhere.</summary>
static class FirmwareRunTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 30, 6, 0, 0, TimeSpan.Zero);
    const string Neo = "861850061510885", A = "861329084271500", B = "861329084271501", Current = "861329084271502", Off = "861329084271503", NoSim = "861329084271504", TwoSim = "861329084271505";
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    sealed class FakeSim : ISimMakeApi
    {
        public string? Make; public int Asked;
        public Task<string?> MakeAsync(string iccid, CancellationToken ct) { Asked++; return Task.FromResult(Make); }
    }
    sealed class FakeApi : IApmCommandApi
    {
        public List<(string Imei, string Command)> Sent = []; public string Reply = "Command sent. OK"; public bool Ok = true;
        public Task<CommandReply> SendAsync(string imei, string command, CancellationToken ct) { Sent.Add((imei, command)); return Task.FromResult(new CommandReply(Ok, 200, Reply)); }
    }
    sealed class Online : IApmEvidenceSource
    {
        public Task<ApmResult> GetAsync(string imei, DateTimeOffset from, DateTimeOffset to, bool includeLogs, CancellationToken ct) => Task.FromResult(new ApmResult(true, 200, null, to, []));
    }
    sealed class Apm : IVersionSource
    {
        public Dictionary<string, (string? Gsm, string? Mcu)> Now = []; public HashSet<string> Offline = []; public HashSet<string> Silent = [];
        public Task<IReadOnlyDictionary<string, ApmVersions>> ReadAsync(IReadOnlyList<string> imeis, DateTimeOffset now, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, ApmVersions>>(imeis.Where(i => !Silent.Contains(i)).ToDictionary(i => i, i =>
            {
                var v = Now.GetValueOrDefault(i);
                return new ApmVersions(Offline.Contains(i) ? now.AddHours(-3) : now.AddMinutes(-1), v.Gsm, now, v.Mcu, now);
            }));
    }

    static async Task RunAsync()
    {
        // ---- reply rules ----
        T.True(ReplyRules.Failed("FOTA UPGRADE FAIL\nERR:FTP LOGIN FAILED"), "failure words");
        T.True(ReplyRules.Failed("file not found"), "not found");
        T.False(ReplyRules.Failed("FOTA START\nSERVER: 10.0.0.1"), "SERVER is not ERR");
        T.Equal("0.1.5", ReplyRules.Version("MCU VER: V0.1.5"), "a single version");
        T.Null(ReplyRules.Version("DOWNLOADING FV_TN1_1.6.4_GND.bin"), "a file name is never a version");
        T.Null(ReplyRules.Version("FILE:FV_TN1_1.6.4_GND.bin"), "even after a colon");
        T.Null(ReplyRules.Version("IP 10.1.1.1"), "an IP address is not a version");
        T.Equal("1.6.4", ReplyRules.Version("IMEI:1\nVER:1.6.4\nIP:10.1.1.1."), "version beside an IP");
        T.Null(ReplyRules.Version("HW 1.0.0 SW 1.6.4"), "two versions: not guessed");

        // a real reply seen on 1 Jan 2027: the device labels its GSM firmware FirVer
        const string Real = "FirVer = TN1_1.6.4\nBuild Date - Dec 17 2026 12:32:12\nSIM Make: AUTO_GND_IDEMIA (AUTO3P)\nProfile: 3 (AIRTEL)\nBinary Size - 60120\nCheckSum 0x51AC";
        T.Equal("1.6.4", ReplyRules.Firmware(Real), "FirVer reply"); T.False(ReplyRules.Failed(Real), "not a failure");
        T.Null(ReplyRules.Firmware("DOWNLOADING FV_TN1_1.6.4_GND.bin"), "a file name is not FirVer");

        // ---- the target is the version in the file's name ----
        T.Equal("1.6.4", SimFiles.VersionOf("FV_TN1_1.6.4_GND.bin"), "the version in the name, not the 1 of TN1");
        T.Equal("0.1.5", SimFiles.VersionOf("GPS_V0.1.5.bin"), "with a V");
        T.Equal("", SimFiles.VersionOf("QT.bin"), "no version");
        // Neoway MCU versions are written AMV4.0 by the device and AMV4_0 in the file's name
        T.Equal("4.0", SimFiles.VersionOf("MCU_AMV4_0.bin"), "AMV file name");
        T.Equal("4.0", ReplyRules.Version("MCU VER: AMV4.0"), "AMV reply");
        T.Null(ReplyRules.Version("MCU_AMV4.0.bin"), "still not from a file name");
        T.Null(ReplyRules.Version("DOWNLOAD MCU_AMV4_0.bin"), "nor with _");
        T.Equal("4.0", ReplyRules.Version("MCU VER: AMV4_0"), "the Neoway device writes _ for the dot");
        T.Equal("4.0", FollowupDeviceService.Clean("AMV4_0"), "APM's value too");
        T.True(FollowupDeviceService.IsOlder("AMV3.9", "4.0") && !FollowupDeviceService.IsOlder("AMV4.0", "4.0"), "AMV compares by number");
        T.Equal("", SimFiles.VersionOf("HW_1.0_FW_1.6.4.bin"), "two versions: not guessed");
        var table = new MonitorSettings(FotaFilesBySimMake: "A=F_1.6.9.bin\nB=F_1.6.10.bin", FotaFileNeoway: "NEO_9.0.0.bin");
        T.Equal("1.6.10", SimFiles.Standard(table, DeviceKind.Neoway, false), "Neoway by SIM make: the highest in the table");
        T.Equal("", SimFiles.Standard(table, DeviceKind.Quicktel, false), "no file, no standard");

        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "fw-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        var all = new[] { Neo, A, B, Current, Off, NoSim, TwoSim };
        var now = T0;
        await store.UpdateAsync(s =>
        {
            s.Settings = s.Settings with { FotaFileNeoway = "NEO_1.6.4.bin", FotaFileQuicktel = "QT_1.6.4.bin", MotaFileNeoway = "NM_0.1.5.bin", MotaFileQuicktel = "QM_V0.1.5.bin", FotaHost = "10.1.1.1", FotaFilesBySimMake = "" };
            foreach (var i in all)
            {
                s.Devices.Add(new Device(i, "V", T0)); s.Status[i] = DeviceState.New(i) with { Apm = ServerState.New() with { LastDataAt = T0.AddMinutes(i == Off ? -60 : -1) } };
                s.Info[i] = new DeviceInfo(T0.AddMinutes(-1), null, null, null, "Airtel", i == Current ? "1.6.4" : "1.6.2");
            }
            return 0;
        }, false, default);
        var vault = new CredentialVault(opts, new TestEnv(dir));
        await vault.SaveAsync(new() { ["apmconnect"] = new("apmuser", "apmpass-zzz"), ["fota-ftp"] = new("ftpuser", "ftppass9") }, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        var sop = new SopService(db); sop.EnsureSeed(); var fu = new FollowupService(db, assign, sop, alerts, store);
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var sup = U("sam", Role.Support); var lead = U("lena", Role.Lead);
        var audit = new Audit(db); var cmds = new CommandStore(db, audit);
        foreach (var c in cmds.List(Role.Admin).Where(c => c.TakesFile)) cmds.SetActive(lead, c.Id, true);
        var api = new FakeApi();
        var details = new ApmDetails(dir); var simApi = new FakeSim(); var makes = new SimMakes(db, simApi, details);
        var cmdSvc = new CommandService(cmds, db, assign, fu, store, new Online(), api, vault, audit, () => now, details: details, simMake: simApi);
        var sms = new SmsQueue(db, cmdSvc, cmds, details, audit, fu, store);
        Directory.CreateDirectory(Path.Combine(dir, "apm-details"));
        foreach (var i in all.Where(i => i != NoSim))
            File.WriteAllText(Path.Combine(dir, "apm-details", i + ".json"), "{\"at\":\"2026-12-30T05:00:00+00:00\",\"device\":{\"deviceInfo\":{\"sims\":[{\"slot\":1,\"vendor\":\"Airtel\",\"number\":\"1000000000001\"}" +
                (i == TwoSim ? ",{\"slot\":2,\"vendor\":\"Airtel\",\"number\":\"1000000000002\"}" : "") + "]}}}");
        var (phone, _) = sms.Pair(sms.NewCode(lead, now), "Lead phone", now);
        var apm = new Apm(); apm.Offline.Add(Off);
        var runs = new FirmwareRuns(db, cmdSvc, cmds, sms, apm, store, details, makes, audit, () => now);
        void Versions(string imei, string? gsm, string? mcu) => apm.Now[imei] = (gsm, mcu);
        foreach (var i in all) Versions(i, i == Current ? "1.6.4" : "1.6.2", i == Current ? "0.1.5" : "0.1.3");

        // The phone: keeps fetching, reports each job sent, and remembers the job per device.
        var jobs = new Dictionary<string, (long Id, string Text)>();
        async Task Phone()
        {
            for (var i = 0; i < 20; i++)
            {
                now = now.AddSeconds(SmsQueue.GapSeconds + 1);
                if (await sms.NextAsync(phone, now) is not { } j) break;
                jobs[j.Imei] = (j.Id, j.Text); await sms.ResultAsync(phone, j.Id, true, "", now);
            }
        }
        Task Answer(string imei, string text) => sms.ResultAsync(phone, jobs[imei].Id, true, text, now);
        async Task Tick(int minutes = 0) { now = now.AddMinutes(minutes); await runs.TickAsync(); }
        RunRow Row(int run, string imei) => runs.View(lead, run).Rows.Single(x => x.Imei == imei);
        async Task<string?> Refused(Func<Task> f) { try { await f(); return null; } catch (ClaimRefused e) { return e.Message; } catch (ForbiddenException e) { return "forbidden: " + e.Message; } }

        // The monitor keeps each device's last data time up to date; do the same.
        Task Fresh() => store.UpdateAsync(x => { foreach (var i in all.Where(i => i != Off)) x.Status[i] = x.Status[i] with { Apm = x.Status[i].Apm with { LastDataAt = now } }; return 0; }, false, default);

        // ---- check ----
        var req = new FirmwareRequest("all", "FOTA", "sms");
        var found = await runs.CheckAsync(lead, req, now);
        T.Equal(0, found.Problems.Count, "nothing missing: " + string.Join(" ", found.Problems));
        T.True(found.Rows.All(x => x.Imei != Current && x.Imei != Off), "without a list, current and offline devices are not offered");
        var listed = await runs.CheckAsync(lead, req with { Text = string.Join('\n', all) + "\n999999999999999\nabc" }, now);
        string? Why(string i) => listed.Rows.Single(x => x.Imei == i).Reason;
        // by SMS an offline device is still updated (its data link can be down while SMS works); the APM API cannot reach it
        var offRow = listed.Rows.Single(x => x.Imei == Off);
        T.True(offRow.Result != "skip" && offRow.Reason!.StartsWith("Offline (last data ") && offRow.Reason.EndsWith("goes by SMS."), "SMS: not skipped, and says why: " + offRow.Reason);
        var byApm = (await runs.CheckAsync(lead, req with { Channel = "apm", Imeis = [Off] }, now)).Rows[0];
        T.True(byApm.Result == "skip" && byApm.Reason!.StartsWith("Offline: last data "), "APM API: skipped with the last data time: " + byApm.Reason);
        T.Equal("Already on the target version.", Why(Current), "current");
        T.True(Why(NoSim)!.Contains("No SIM number"), "no number"); T.Equal(2, listed.Rows.Single(x => x.Imei == TwoSim).Sims.Count, "two SIMs to pick from");
        apm.Offline.Add(Current);
        T.Equal("Already on the target version.", (await runs.CheckAsync(lead, req with { Channel = "apm", Imeis = [Current] }, now)).Rows[0].Reason, "on the target: said even when offline");
        apm.Offline.Remove(Current);
        T.Equal("Not in the app.", Why("999999999999999"), "unknown"); T.Equal(1, listed.Bad.Count, "bad entry reported");
        T.True((await Refused(() => runs.CheckAsync(sup, req, now)))!.StartsWith("forbidden"), "support cannot");

        // ---- listed devices are read from APM now: a saved reading may be old ----
        apm.Offline.Remove(Off);
        T.True((await runs.CheckAsync(lead, req with { Imeis = [Off] }, now)).Rows[0].Result != "skip", "online on APM now, though the saved reading is an hour old");
        apm.Silent.Add(Off);
        var quiet = (await runs.CheckAsync(lead, req with { Channel = "apm", Imeis = [Off] }, now)).Rows[0].Reason!;
        T.True(quiet.StartsWith("APM did not answer. Check again (last data "), "APM does not answer: says so, not just Offline: " + quiet);
        apm.Silent.Clear(); apm.Offline.Add(Off);

        // ---- a file name without a version stops the run ----
        await store.UpdateAsync(s => { s.Settings = s.Settings with { FotaFileQuicktel = "QT.bin" }; return 0; }, false, default);
        var unnamed = await runs.CheckAsync(lead, req with { Imeis = [A] }, now);
        T.True(unnamed.Problems.Any(x => x.Contains("QT.bin has no version")), "says which file: " + string.Join(" ", unnamed.Problems));
        T.Equal("skip", unnamed.Rows[0].Result, "nothing to compare with");
        await store.UpdateAsync(s => { s.Settings = s.Settings with { FotaFileQuicktel = "QT_1.6.4.bin" }; return 0; }, false, default);

        // ---- start, APM confirms; an error reply fails; silence is not confirmed ----
        var list = new FirmwareRequest("all", "FOTA", "sms", Imeis: [Neo, A, B, TwoSim], ConfirmCount: 3);
        T.True((await Refused(() => runs.StartAsync(lead, list with { ConfirmCount = 4 }, now)))!.Contains("3 devices"), "the count must match; an unpicked SIM does not count");
        var run = await runs.StartAsync(lead, list, now);
        T.Equal("SIM not picked.", Row(run, TwoSim).Reason, "unpicked SIM is skipped");
        T.True((await Refused(() => runs.StartAsync(lead, list, now)))!.Contains("still going"), "one run at a time");
        await Tick(); await Phone(); await Tick();
        T.True(jobs[Neo].Text == "SET FOTA 10.1.1.1,21,ftpuser,ftppass9,NEO_1.6.4.bin", "the command for the type");
        T.True(jobs[A].Text.EndsWith(",QT_1.6.4.bin"), "Quicktel file");
        T.Equal(45, Row(run, A).Progress, "sent");
        await Answer(Neo, "FOTA START\nDOWNLOADING");
        await Answer(Neo, "FOTA UPGRADE FAIL\nERR: FTP LOGIN FAILED");
        Versions(A, "1.6.4", "0.1.3");
        await Tick(3);
        T.Equal("failed", Row(run, Neo).State, "an error in a later reply fails it");
        T.Equal("FOTA UPGRADE FAIL\nERR: FTP LOGIN FAILED", Row(run, Neo).Reply, "lines kept");
        T.Equal("updated", Row(run, A).State, "APM shows the new version");
        T.Equal("1.6.4", Row(run, A).GsmAfter, "after");
        await Tick(8);
        await Phone();
        T.Equal("GETVDETAILS", jobs[B].Text, "asked after 10 minutes");
        await Tick(25);
        T.Equal("unconfirmed", Row(run, B).State, "no answer, no version");
        T.Equal("done", runs.Summary(run).State, "finished");

        // ---- retry: the SMS answer to GETVDETAILS proves it, and it is not updated twice ----
        await runs.RetryAsync(lead, run, [B], now);
        await Tick(2); await Phone(); await Tick(); await Tick(11); await Phone();
        T.Equal("GETVDETAILS", jobs[B].Text, "asked again");
        await Answer(B, "IMEI OK\nVER: 1.6.4");
        await Tick(1);
        T.Equal("updated", Row(run, B).State, "the reply's version counts, though APM still shows 1.6.2");
        T.Equal(2, Row(run, B).Attempts, "attempt");
        T.True((await runs.CheckAsync(lead, req with { Imeis = [B] }, now)).Rows[0].Result == "skip", "and Check will not offer it again");

        // ---- FOTA then MOTA, waiting while the device restarts; the version unknown in APM is asked ----
        Versions(Neo, "1.6.2", "0.1.3"); await Fresh();
        var both = await runs.StartAsync(lead, new("all", "BOTH", "sms", Imeis: [Neo], ConfirmCount: 1), now);
        await Tick(2); await Phone(); await Tick();
        Versions(Neo, "1.6.4", null); apm.Offline.Add(Neo);
        await Tick(3); await Tick(2);
        T.Equal("running", Row(both, Neo).State, "offline after FOTA: waits");
        apm.Offline.Remove(Neo); Versions(Neo, "1.6.4", "0.1.3");
        await Tick(2); await Phone(); await Tick();
        T.True(jobs[Neo].Text.StartsWith("SET MOTA "), "then MOTA");
        Versions(Neo, "1.6.4", "V0.1.5");
        await Tick(3);
        T.Equal("updated", Row(both, Neo).State, "both done");
        T.Equal("0.1.5", Row(both, Neo).McuAfter, "MCU");

        // ---- replied but unproven: needs review ----
        Versions(TwoSim, "1.6.2", "0.1.3"); await Fresh();
        var rev = await runs.StartAsync(lead, new("all", "FOTA", "sms", Imeis: [TwoSim], Slots: new() { [TwoSim] = 2 }, ConfirmCount: 1), now);
        await Tick(2); await Phone(); await Tick();
        await Answer(TwoSim, "FOTA START\nWAIT");
        await Tick(31);
        T.Equal("review", Row(rev, TwoSim).State, "a reply but no version");

        // ---- the phone is off: the queued SMS expires ----
        var dead = await runs.RetryAsync(lead, rev, null, now);
        await Tick(2); now = now.AddMinutes(SmsQueue.ExpireMinutes + 1); await Tick();
        T.Equal("failed", Row(rev, TwoSim).State, "expired");
        T.True(Row(rev, TwoSim).Reason!.Contains("SMS not sent"), "says so");

        // ---- APM API: sent through APM; a refusal fails ----
        api.Ok = false; api.Reply = "APM did not accept it: no";
        await Fresh(); await store.UpdateAsync(s => { s.Info[A] = s.Info[A] with { At = now, Firmware = "1.6.2" }; return 0; }, false, default);
        Versions(A, "1.6.2", "0.1.3");
        now = now.AddMinutes(2); await Fresh();
        var viaApm = await runs.StartAsync(lead, new("all", "FOTA", "apm", Imeis: [A], ConfirmCount: 1), now);
        await Tick(2);
        T.Equal("failed", Row(viaApm, A).State, "APM refused");
        T.True(api.Sent.Count > 0, "went through APM");

        // ---- stop and restart ----
        api.Ok = true; api.Reply = "Command sent. OK";
        await runs.RetryAsync(lead, viaApm, null, now);
        await runs.StopAsync(lead, viaApm, now);
        T.Equal("skipped", Row(viaApm, A).State, "stopped before sending");
        await runs.RetryAsync(lead, viaApm, null, now);
        runs.StopInterrupted();
        T.Equal("skipped", Row(viaApm, A).State, "restart");
        var before = api.Sent.Count; await Tick(5);
        T.Equal(before, api.Sent.Count, "nothing is sent again without Retry");

        // ---- each found in review on 30 Dec 2026 ----
        async Task Reset()
        {
            now = now.AddHours(2);
            using (var c = db.Open()) using (var q = c.CreateCommand()) { q.CommandText = "DELETE FROM device_versions"; q.ExecuteNonQuery(); }
            await store.UpdateAsync(s => { foreach (var i in new[] { A, B }) s.Info[i] = s.Info[i] with { At = now, Firmware = "1.6.2" }; return 0; }, false, default);
            Versions(A, "1.6.2", null); Versions(B, "1.6.2", null); await Fresh();
        }
        async Task<int> Begin(string imei, string parts, string channel) { await Reset(); return await runs.StartAsync(lead, new("all", parts, channel, Imeis: [imei], ConfirmCount: 1), now); }
        async Task Finish(int id) { await runs.StopAsync(lead, id, now); await Tick(35); await Tick(1); T.Null(runs.ActiveId(), "run " + id + " ends"); }

        api.Ok = false; api.Reply = "APM command request failed: TaskCanceledException (APM did not reply in 60 seconds; the command may still reach the device, so check before sending again).";
        var slow = await Begin(A, "FOTA", "apm");
        await Tick(2); await Tick(1);
        T.Equal("running", Row(slow, A).State, "no reply from APM is not a device error");
        await Finish(slow);
        api.Ok = true; api.Reply = "Command sent. OK";

        var down = await Begin(A, "FOTA", "sms");
        await Tick(2);
        runs.StopInterrupted();
        now = now.AddSeconds(10);
        T.Null(await sms.NextAsync(phone, now), "a restart cancels the SMS still waiting for the phone");

        var held = await Begin(A, "FOTA", "sms");
        await Tick(2); now = now.AddSeconds(10);
        var taken = (await sms.NextAsync(phone, now))!;
        await runs.StopAsync(lead, held, now);
        T.Equal("running", Row(held, A).State, "the phone already has it: still watched, not offered for Retry");
        await sms.ResultAsync(phone, taken.Id, true, "", now);
        await Tick(2); await Tick(35);
        T.Equal("unconfirmed", Row(held, A).State, "and ends");

        var echo = await Begin(A, "FOTA", "sms");
        await Tick(2); await Phone(); await Tick(); await Tick(11); await Phone();
        T.Equal("GETVDETAILS", jobs[A].Text, "asked");
        await Answer(A, "SET FOTA 10.1.1.1,21,ftpuser,ftppass9,QT_1.6.4.bin"); // a late echo lands on the ask job; the password check below covers it
        await Finish(echo);

        var late = await Begin(B, "BOTH", "sms");
        await Tick(2); await Phone(); await Tick();
        Versions(B, "1.6.4", null);
        await Tick(3); await Tick(2); await Phone(); await Tick();
        T.Equal("GETMCU", jobs[B].Text, "MCU unknown: asked");
        await Answer(B, "VER: 1.6.4"); // the late answer to GETVDETAILS
        await Tick(1);
        T.Equal("running", Row(late, B).State, "a GSM version is not an MCU version");
        await Finish(late);

        var half = await Begin(B, "BOTH", "sms");
        await Tick(2); await Phone(); await Tick();
        await runs.StopAsync(lead, half, now);
        Versions(B, "1.6.4", "0.1.3");
        await Tick(3); await Tick(3);
        T.Equal("skipped", Row(half, B).State, "stopped before MOTA");
        T.Null(runs.ActiveId(), "nothing left running");

        var mute = await Begin(A, "FOTA", "sms");
        apm.Silent.Add(A);
        await Tick(2); await Tick(31);
        T.Equal("unconfirmed", Row(mute, A).State, "APM never answers: the row still ends");
        apm.Silent.Clear();

        // ---- an offline device really is sent its command by SMS ----
        await Reset(); apm.Offline.Add(A); jobs.Remove(A);
        var gone = await runs.StartAsync(lead, new("all", "FOTA", "sms", Imeis: [A], ConfirmCount: 1), now);
        await Tick(2); await Phone(); await Tick();
        T.True(jobs.TryGetValue(A, out var sentOff) && sentOff.Text.StartsWith("SET FOTA "), "sent by SMS though APM shows it offline: " + Row(gone, A).Reason);
        await Finish(gone); apm.Offline.Remove(A);

        // ---- the FirVer reply to the update command itself completes the row, though APM still shows the old version ----
        var told = await Begin(A, "FOTA", "sms");
        await Tick(2); await Phone(); await Tick();
        await Answer(A, Real); await Tick(1);
        T.Equal("updated", Row(told, A).State, "FirVer reply proves it");

        // ---- older than 1.6.2: that file first, then the target once the device is back online on it ----
        async Task On(string imei, string gsm) { await Reset(); Versions(imei, gsm, null); await store.UpdateAsync(s => { s.Info[imei] = s.Info[imei] with { At = now, Firmware = gsm }; return 0; }, false, default); }
        var older = new FirmwareRequest("all", "FOTA", "sms", Imeis: [A], ConfirmCount: 1, Older: true);
        await On(A, "1.5.7");
        T.True((await runs.CheckAsync(lead, older, now)).Problems.Any(x => x.Contains("older than")), "no first file set: says so");
        await store.UpdateAsync(s => { s.Settings = s.Settings with { FotaFirstFileQuicktel = "QT_1.6.2.bin" }; return 0; }, false, default);
        var plan = (await runs.CheckAsync(lead, older, now)).Rows[0];
        T.Equal("1.6.2", plan.Via, "goes through 1.6.2"); T.Equal("QT_1.6.2.bin, QT_1.6.4.bin", plan.Files, "both files shown");
        T.Equal("QT_1.6.4.bin", (await runs.CheckAsync(lead, older with { Older = false }, now)).Rows[0].Files, "unticked: one step, as before");
        T.Equal("QT_9.9.bin", (await runs.CheckAsync(lead, older with { OlderFile = "QT_1.6.3.bin" }, now)).Rows[0].Files.Replace("QT_1.6.3.bin, QT_1.6.4.bin", "QT_9.9.bin"), "a typed file wins over the setting");

        var steps = await runs.StartAsync(lead, older, now);
        await Tick(2); await Phone(); await Tick();
        T.True(jobs[A].Text.StartsWith("SET FOTA 10.1.1.1,21,ftpuser,") && jobs[A].Text.EndsWith(",QT_1.6.2.bin"), "step 1 sends the older file");
        apm.Offline.Add(A);
        await Answer(A, "FirVer = TN1_1.6.2"); await Tick(1); await Tick(3); await Phone();
        T.Equal("running", Row(steps, A).State, "on 1.6.2 but not back online: waits");
        T.True(Row(steps, A).Stage.Contains("1.6.2"), "says what it waits for: " + Row(steps, A).Stage);
        T.True(jobs[A].Text.EndsWith(",QT_1.6.2.bin"), "nothing more sent while offline");
        apm.Offline.Remove(A); Versions(A, "1.6.2", null);
        await Tick(3); await Phone(); await Tick();
        T.True(jobs[A].Text.EndsWith(",QT_1.6.4.bin"), "step 2 sends the target: " + Row(steps, A).Stage);
        await Answer(A, "FirVer = TN1_1.6.4"); await Tick(1);
        T.Equal("updated", Row(steps, A).State, "done"); T.Equal("1.5.7", Row(steps, A).GsmBefore, "where it started"); T.Equal("1.6.4", Row(steps, A).GsmAfter, "where it ended");

        await On(A, "1.6.2");
        T.Equal("QT_1.6.4.bin", (await runs.CheckAsync(lead, older, now)).Rows[0].Files, "already on 1.6.2: straight to the target");

        // a row of a plain run can be retried with the older file first
        await On(A, "1.5.7");
        var plain = await runs.StartAsync(lead, older with { Older = false }, now);
        await runs.StopAsync(lead, plain, now);
        await runs.RetryAsync(lead, plain, [A], now, older: true);
        await Tick(2); await Phone(); await Tick();
        T.True(jobs[A].Text.EndsWith(",QT_1.6.2.bin"), "retried with the older file");
        await Finish(plain);

        // a FirVer answer to a command sent by hand counts too
        now = now.AddHours(1);
        await sms.QueueAsync(lead, B, cmds.List(Role.Admin).Single(c => c.Text == "GETVDETAILS").Id, now, null, default);
        await Phone(); await Answer(B, "FirVer = TN1_1.6.4");
        T.Equal("1.6.4", runs.Known(B, "FOTA"), "read from a reply outside any run");

        // ---- SIM make: read once, shown, and a filter for Neoway ----
        File.WriteAllText(Path.Combine(dir, "apm-details", Neo + ".json"), "{\"at\":\"2026-12-30T05:00:00+00:00\",\"device\":{\"deviceInfo\":{\"sims\":[{\"slot\":1,\"vendor\":\"Airtel\",\"number\":\"1000000000001\",\"iccid\":\"8991000000000000001\"}]}}}");
        await store.UpdateAsync(s => { s.Settings = s.Settings with { FotaFilesBySimMake = "GND=G_1.6.4.bin\nIDEMIA3P=I_1.6.4.bin" }; return 0; }, false, default);
        await Reset(); Versions(Neo, "1.6.2", null);
        T.Equal(0, (await makes.OfAsync(Neo, default)).Count(x => x.Value is not null), "service down: nothing to show");
        simApi.Make = "GND"; var asked = simApi.Asked;
        T.Equal("GND", (await makes.OfAsync(Neo, default))[1], "read by slot");
        await makes.OfAsync(Neo, default);
        T.Equal(asked + 1, simApi.Asked, "a card is read once; a failed read is not remembered");
        var gnd = (await runs.CheckAsync(lead, req with { Imeis = [Neo, A], Make = "GND" }, now)).Rows;
        T.Equal("GND", gnd.Single(x => x.Imei == Neo).Make, "shown in the list");
        T.Equal("G_1.6.4.bin", gnd.Single(x => x.Imei == Neo).Files, "the file for that make");
        T.True(gnd.Single(x => x.Imei == A).Result != "skip", "the filter leaves Quicktel alone");
        var other = (await runs.CheckAsync(lead, req with { Imeis = [Neo], Make = "IDEMIA3P" }, now)).Rows[0];
        T.Equal("SIM make is GND, not IDEMIA3P.", other.Reason, "filtered out");

        // ---- report, and no password anywhere ----
        T.True(runs.Report(lead, run).Length > 500, "a workbook");
        using var cn = db.Open();
        foreach (var sql in new[] { "SELECT text FROM update_events", "SELECT COALESCE(reason,'') || COALESCE(files,'') FROM update_devices", "SELECT detail FROM audit WHERE detail IS NOT NULL",
            "SELECT outcome FROM command_log", "SELECT COALESCE(reply,'') FROM sms_queue", "SELECT remarks FROM followup_entries WHERE remarks IS NOT NULL" })
        {
            using var q = cn.CreateCommand(); q.CommandText = sql; using var r = q.ExecuteReader();
            while (r.Read()) T.False(r.GetString(0).Contains("ftppass9"), "no FTP password: " + sql);
        }
    }
}
