using ApmIa;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

static class MonitorTests
{
    const string Imei = "861329084271502";

    sealed class FakeApm(Func<ApmResult> result) : IApmEvidenceSource
    {
        public Task<ApmResult> GetAsync(string imei, DateTimeOffset from, DateTimeOffset to, bool includeLogs, CancellationToken ct)
            => Task.FromResult(result());
    }

    sealed class FakeRunner(Func<string, int, TnRaw> check) : ITnRunner
    {
        public readonly List<int> KeepAlives = [];
        public Task<TnRaw> CheckAsync(string imei, int slot, CancellationToken ct) => Task.FromResult(check(imei, slot));
        public TnPage Page = TnPage.In;
        public TaskCompletionSource? Hold;
        public async Task<TnPage> KeepAliveAsync(int slot, CancellationToken ct) { lock (KeepAlives) KeepAlives.Add(slot); if (Hold is { } h) await h.Task; return Page; }
    }

    /// <summary>CheckAsync waits until Release: keeps a slot mid-check.</summary>
    sealed class BlockingRunner : ITnRunner
    {
        public readonly TaskCompletionSource<TnRaw> Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<int> KeepAlives = [];
        public Task<TnRaw> CheckAsync(string imei, int slot, CancellationToken ct) => Gate.Task;
        public TnPage Page = TnPage.In;
        public Task<TnPage> KeepAliveAsync(int slot, CancellationToken ct) { lock (KeepAlives) KeepAlives.Add(slot); return Task.FromResult(Page); }
    }

    sealed class WalkRunner(Func<string, int, TnRaw> search, Func<string, TnRaw> walk, params string[] page) : ITnRunner
    {
        readonly Func<string, TnRaw> walkOf = walk;
        readonly string[] pageOf = page;
        public readonly List<string> Searched = [], Walked = [];
        public int Opened, Disposed;
        public Task<TnRaw> CheckAsync(string imei, int slot, CancellationToken ct) { Searched.Add(imei); return Task.FromResult(search(imei, slot)); }
        public Task<TnPage> KeepAliveAsync(int slot, CancellationToken ct) => Task.FromResult(TnPage.In);
        public Task<ITnWalk> OpenWalkAsync(int slot, CancellationToken ct) => Task.FromResult<ITnWalk>(new Walk(this));
        sealed class Walk(WalkRunner r) : ITnWalk
        {
            public Task<TnPageRows?> OpenAsync(int p, CancellationToken ct) { r.Opened++; return Task.FromResult<TnPageRows?>(new(p, 1, r.pageOf)); }
            public Task<TnRaw> CheckAsync(string imei, CancellationToken ct) { r.Walked.Add(imei); return Task.FromResult(r.walkOf(imei)); }
            public ValueTask DisposeAsync() { r.Disposed++; return ValueTask.CompletedTask; }
        }
    }

    static TnRaw Seen(string imei, DateTimeOffset at) =>
        new(imei, true, false, false, null, at.ToOffset(TimeSpan.FromHours(5.5)).ToString("dd-MM-yy HH:mm:ss"), "Date & Time", null, null, 1);

    static TnRaw Popup(string imei, string? lastSeen = null) =>
        new(imei, true, false, false, "No data received", lastSeen, null, null, null, 1);

    static string Temp() => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "monitor-" + Guid.NewGuid().ToString("N")));

    static async Task<StateStore> Store(string dir, bool addDevice)
    {
        var store = new StateStore(Options.Create(new MonitorOptions { DataDirectory = dir }), new TestEnv(dir));
        await store.InitializeAsync(default);
        if (addDevice) await store.UpdateAsync(s => { s.Devices.Add(new Device(Imei, "TN01AB1234", DateTimeOffset.UtcNow)); return 0; }, true, default);
        return store;
    }

    static MonitorService Make(StateStore store, TnQueue q, IApmEvidenceSource apm) =>
        new(store, new JournalStore(store), q, new EvidenceCollector(apm), new SleepGuard());

    static Reading Tn(Status st, DateTimeOffset? lastData, int slot) =>
        new(Imei, Server.Tn, st, lastData, DateTimeOffset.UtcNow, slot, false, null, null);

    static Reading Apm(Status st, DateTimeOffset? lastData) =>
        new(Imei, Server.Apm, st, lastData, DateTimeOffset.UtcNow, null, false, null, null);

    public static void Run() { RunAsync().GetAwaiter().GetResult(); SchedulerAsync().GetAwaiter().GetResult(); }

    static async Task SchedulerAsync()
    {
        const string Other = "861329084271503";
        var now = DateTimeOffset.UtcNow;

        // busy slots stay counted alive however long their check takes (Critical 1)
        var ticks = new long[10];
        var busy = new bool[10];
        busy[0] = busy[1] = busy[2] = true;
        ticks[3] = now.AddSeconds(-10).UtcTicks;
        ticks[4] = now.AddSeconds(-90).UtcTicks;
        T.Equal(4, TnScheduler.AliveSlots(ticks, busy, _ => false, now), "busy slots counted alive");
        T.Equal(1, TnScheduler.AliveSlots(new long[10], new bool[10], _ => false, now), "never below one");
        // broken slots take no work, so they are not alive (Important 4)
        var up = new long[10];
        up[0] = up[1] = now.UtcTicks;
        T.Equal(1, TnScheduler.AliveSlots(up, new bool[10], s => s == 1, now), "2 up, one broken");
        up[2] = now.UtcTicks;
        T.Equal(2, TnScheduler.AliveSlots(up, new bool[10], s => s == 1, now), "3 up, one broken");
        var busyBroken = new bool[10];
        busyBroken[5] = true;
        T.Equal(2, TnScheduler.AliveSlots(up, busyBroken, s => s is 1 or 5, now), "busy but broken not alive");

        // Confirm on a TRUSTED worker still runs the canary first (Important 3)
        foreach (var canaryOk in new[] { false, true })
        {
            await using var store = await Store(Temp(), true);
            await store.UpdateAsync(s => { s.Devices.Add(new Device(Other, "TN02", now)); return 0; }, true, default);
            var q = new TnQueue();
            var trust = new WorkerTrust();
            trust.MarkSuccess(2, DateTimeOffset.UtcNow);
            var m = Make(store, q, new FakeApm(() => new(true, 200, null, null, [])));
            await m.OnReadingAsync(Tn(Status.Active, now.AddMinutes(-1), 0), default);
            await m.OnReadingAsync(new Reading(Other, Server.Tn, Status.Active, now.AddMinutes(-1), now, 0, false, null, null), default);
            await m.OnReadingAsync(Tn(Status.Inactive, now.AddHours(-3), 0), default); // suspected by slot 0
            T.True(store.Read().Status[Imei].Tn.Suspected, "suspected");
            var checkedImeis = new List<string>();
            var sched = new TnScheduler(m, store, new JournalStore(store), q, trust,
                new FakeRunner((i, _) => { checkedImeis.Add(i); return i == Other && canaryOk ? Seen(i, DateTimeOffset.UtcNow.AddMinutes(-2)) : Popup(i); }),
                Options.Create(new MonitorOptions()), NullLogger<TnScheduler>.Instance);
            while (q.Pending().Count > 0) q.Take(9, 10, now.AddHours(1), [], _ => null, TimeSpan.Zero); // drop the delayed confirm
            q.Done(Imei);
            q.Request(Imei, TnPriority.Confirm, now);
            T.True(await sched.RunOneAsync(2, default), "confirm taken");
            T.Equal(Other, checkedImeis.Last(), "canary ran for trusted confirm");
            var tn = store.Read().Status[Imei].Tn;
            if (canaryOk)
            {
                T.Equal(Status.Inactive, tn.Confirmed, "canary passed: popup confirms");
                T.False(trust.Broken(2), "slot not broken");
            }
            else
            {
                T.Equal(Status.Active, tn.Confirmed, "canary failed: no inactive confirmation");
                T.True(trust.Broken(2), "slot broken");
                T.False(trust.Trusted(2, DateTimeOffset.UtcNow), "trust revoked");
                T.True(q.Pending().Contains((Imei, TnPriority.Confirm)), "confirm re-requested");
            }
        }

        // walking: a slot checks the devices on its TN page through the walk, and three failures in a row go back to searching
        {
            T.Equal(2, TnScheduler.SearchSlots(10), "two of ten take urgent searches first");
            T.Equal(1, TnScheduler.SearchSlots(3), "at least one");
            T.Equal("walk", TnScheduler.ModeAfter(2), "two failures: still walking");
            T.Equal("search", TnScheduler.ModeAfter(3), "three failures in a row: search for an hour");
            T.Equal(1, TnScheduler.GapSeconds(100, 20), "20% failed: 1 s");
            T.Equal(5, TnScheduler.GapSeconds(100, 21), "over 20% failed: 5 s");
            T.Equal(1, TnScheduler.GapSeconds(3, 3), "too few checks to judge");

            await using var store = await Store(Temp(), true);
            await store.UpdateAsync(s => { s.Devices.Add(new Device(Other, "TN02", now)); s.Settings = s.Settings with { UseTnList = true }; return 0; }, true, default);
            var q = new TnQueue();
            var trust = new WorkerTrust();
            var m = Make(store, q, new FakeApm(() => new(true, 200, null, null, [])));
            var ok = true;
            var runner = new WalkRunner((i, _) => Seen(i, DateTimeOffset.UtcNow.AddMinutes(-1)), i => ok ? Seen(i, DateTimeOffset.UtcNow.AddMinutes(-1)) : new(i, false, false, false, null, null, null, null, "not on this page", 0), Imei, Other);
            var sched = new TnScheduler(m, store, new JournalStore(store), q, trust, runner, Options.Create(new MonitorOptions()), NullLogger<TnScheduler>.Instance);
            T.True(await sched.RunOneAsync(5, default), "walked a device");
            T.True(await sched.RunOneAsync(5, default), "and the next");
            T.False(await sched.RunOneAsync(5, default), "nothing due on the page: idle, not a page re-read every 2 seconds");
            T.Equal(2, runner.Walked.Count, "both devices checked by walking");
            T.Equal(0, runner.Searched.Count, "no search was needed");
            T.Equal(Status.Active, store.Read().Status[Imei].Tn.Confirmed, "results go through the usual reading path");
            T.Equal(Status.Active, store.Read().Status[Other].Tn.Confirmed, "for both");
            ok = false;
            await store.UpdateAsync(s => { s.Settings = s.Settings with { TnMinRecheckSeconds = 0 }; s.Status[Imei] = DeviceState.New(Imei); s.Status[Other] = DeviceState.New(Other); return 0; }, true, default);
            for (var n = 0; n < 3; n++) T.True(await sched.RunOneAsync(5, default), "a failing walk still reports");
            T.Equal(Status.Unknown, store.Read().Status[Imei].Tn.Confirmed, "a failed walk is Unknown, never Inactive");
            T.True(runner.Disposed >= 1, "the helper is closed after a failure");
            var walked = runner.Walked.Count;
            await store.UpdateAsync(s => { s.Status[Imei] = DeviceState.New(Imei); s.Status[Other] = DeviceState.New(Other); return 0; }, true, default);
            T.True(await sched.RunOneAsync(5, default), "after three failures the slot searches");
            T.Equal(walked, runner.Walked.Count, "and no longer walks");
            T.Equal(1, runner.Searched.Count, "one search");
        }

        // size: a first suspicion is not saved at once, a transition is (12,289 devices cannot be rewritten for every check)
        {
            await using var store = await Store(Temp(), true);
            var q = new TnQueue();
            var m = Make(store, q, new FakeApm(() => new(true, 200, null, null, [])));
            await m.OnReadingAsync(Tn(Status.Active, now.AddMinutes(-1), 0), default);
            var saves = store.Saves;
            await m.OnReadingAsync(Tn(Status.Inactive, now.AddHours(-3), 0), default); // suspected, confirm requested
            T.True(store.Read().Status[Imei].Tn.Suspected, "suspected");
            T.True(q.Pending().Contains((Imei, TnPriority.Confirm)), "the confirmation is requested");
            T.Equal(saves, store.Saves, "a first suspicion does not save at once");
            await m.OnReadingAsync(Tn(Status.Inactive, now.AddHours(-3), 1), default); // confirmed by another worker
            T.Equal(Status.Inactive, store.Read().Status[Imei].Tn.Confirmed, "transition");
            T.True(store.Saves > saves, "a transition saves at once");
        }

        // a non-confirm popup on a trusted worker is reported without a canary
        await using (var store = await Store(Temp(), true))
        {
            await store.UpdateAsync(s => { s.Devices.Add(new Device(Other, "TN02", now)); return 0; }, true, default);
            var q = new TnQueue();
            var trust = new WorkerTrust();
            trust.MarkSuccess(2, DateTimeOffset.UtcNow);
            var m = Make(store, q, new FakeApm(() => new(true, 200, null, null, [])));
            await m.OnReadingAsync(new Reading(Other, Server.Tn, Status.Active, now.AddMinutes(-1), now, 0, false, null, null), default);
            var checkedImeis = new List<string>();
            var sched = new TnScheduler(m, store, new JournalStore(store), q, trust,
                new FakeRunner((i, _) => { checkedImeis.Add(i); return Popup(i); }), Options.Create(new MonitorOptions()), NullLogger<TnScheduler>.Instance);
            q.Request(Imei, TnPriority.ApmChanged, now);
            T.True(await sched.RunOneAsync(2, default), "work taken");
            T.Equal(Imei, string.Join(",", checkedImeis), "no canary for non-confirm on trusted");
            T.Equal(Status.Inactive, store.Read().Status[Imei].Tn.LastReading, "reported");
        }

        // TN "not found" marks the device Not on TN; a later real TN reading clears it
        await using (var store = await Store(Temp(), true))
        {
            var q = new TnQueue();
            var m = Make(store, q, new FakeApm(() => new(true, 200, null, null, [])));
            var found = false;
            await store.UpdateAsync(s => { s.Settings = s.Settings with { ConfirmDelaySeconds = 0 }; return 0; }, true, default);
            var sched = new TnScheduler(m, store, new JournalStore(store), q, new WorkerTrust(),
                new FakeRunner((i, _) => found ? Seen(i, DateTimeOffset.UtcNow.AddMinutes(-1)) : new TnRaw(i, true, false, true, null, null, null, null, null, 1)),
                Options.Create(new MonitorOptions()), NullLogger<TnScheduler>.Instance);
            q.Request(Imei, TnPriority.Confirm, now);
            T.True(await sched.RunOneAsync(0, default), "not-found check ran");
            T.False(store.Read().NotOnTn.ContainsKey(Imei), "one not-found is not enough (TN may just be slow)");
            T.True(await sched.RunOneAsync(1, default), "the automatic re-check ran on another worker");
            T.True(store.Read().NotOnTn.ContainsKey(Imei), "marked not on TN after two in a row");
            found = true;
            q.Request(Imei, TnPriority.Confirm, now);
            T.True(await sched.RunOneAsync(0, default), "found check ran");
            T.False(store.Read().NotOnTn.ContainsKey(Imei), "cleared after a real TN reading");
        }

        // "Test login" never runs on a slot that is mid-check
        await using (var store = await Store(Temp(), true))
        {
            var q = new TnQueue();
            var runner = new BlockingRunner();
            var m = Make(store, q, new FakeApm(() => new(true, 200, null, null, [])));
            var sched = new TnScheduler(m, store, new JournalStore(store), q, new WorkerTrust(), runner,
                Options.Create(new MonitorOptions()), NullLogger<TnScheduler>.Instance);
            q.Request(Imei, TnPriority.Confirm, now);
            var check = sched.RunOneAsync(0, default);
            T.Equal(true, await sched.TestLoginAsync(default), "test login ok");
            T.Equal("1", string.Join(",", runner.KeepAlives), "idle slot used, not busy slot 0");
            runner.Gate.SetResult(new TnRaw(Imei, false, false, false, null, null, null, null, "x", 1));
            T.True(await check, "check finished");
        }

        // 16 Dec: worker 4's keep-alive was ok 10 times over 37 min while it stayed parked. A parked worker whose page is
        // logged in goes back to work, and the message then names only the workers still logged out.
        await using (var store = await Store(Temp(), false))
        {
            var trust = new WorkerTrust();
            var m = Make(store, new TnQueue(), new FakeApm(() => new(true, 200, null, null, [])));
            var runner = new FakeRunner((i, _) => Popup(i));
            var sched = new TnScheduler(m, store, new JournalStore(store), new TnQueue(), trust, runner,
                Options.Create(new MonitorOptions { RequireChromeWorkers = false }), NullLogger<TnScheduler>.Instance);
            runner.Page = TnPage.Login;
            var told = new List<int>(); sched.LoggedOut += told.Add;
            await sched.RepairAsync(3, default); await sched.RepairAsync(5, default); await sched.RepairAsync(5, default);
            T.Equal("3,5", string.Join(",", told), "each logout is announced once, not on every look at the same login form");
            T.True(trust.Broken(3) && trust.Broken(5), "login form on screen: parked");
            T.Equal("TN logged out on workers 4, 6 — open Chrome login and type the CAPTCHA", m.TnSessionError, "both named");
            runner.Page = TnPage.Dead;
            await sched.RepairAsync(3, default);
            T.True(trust.Broken(3), "dead page stays parked"); T.Equal(0, trust.FailedRepairs(3), "a dead page is not a hung Chrome");
            runner.Page = TnPage.In;
            await sched.RepairAsync(3, default);
            T.False(trust.Broken(3), "logged in again: released");
            T.Equal("TN logged out on worker 6 — open Chrome login and type the CAPTCHA", m.TnSessionError, "only the other one left");
            await sched.RepairAsync(5, default);
            T.Null(m.TnSessionError, "all released: error cleared");
            runner.Page = TnPage.Unreachable;
            await sched.RepairAsync(5, default);
            T.Equal(1, trust.FailedRepairs(5), "Chrome did not let us attach"); T.False(trust.Broken(5), "unreachable is not logged out");
            runner.Page = TnPage.Unknown;
            await sched.RepairAsync(5, default);
            T.Equal(1, trust.FailedRepairs(5), "a helper that ran out of time says nothing about Chrome");

            // After a wake every worker repairs at once; counted as not alive, one worker could suspect and confirm alone.
            runner.Page = TnPage.In; runner.Hold = new TaskCompletionSource();
            var woken = new TnScheduler(m, store, new JournalStore(store), new TnQueue(), trust, runner,
                Options.Create(new MonitorOptions { RequireChromeWorkers = false }), NullLogger<TnScheduler>.Instance);
            var both = new[] { woken.RepairAsync(0, default), woken.RepairAsync(1, default) };
            T.Equal(2, woken.AliveWorkers, "workers under repair stay counted");
            runner.Hold.SetResult(); await Task.WhenAll(both); runner.Hold = null;
        }

        // (a) untrusted slot, popup even with a stale time, no canary: withheld, confirm re-requested
        await using (var store = await Store(Temp(), true))
        {
            var q = new TnQueue();
            var trust = new WorkerTrust();
            var m = Make(store, q, new FakeApm(() => new(true, 200, null, null, [])));
            await m.OnReadingAsync(Tn(Status.Active, now.AddMinutes(-1), 0), default);
            var sched = new TnScheduler(m, store, new JournalStore(store), q, trust,
                new FakeRunner((i, _) => Popup(i, now.AddHours(-5).ToOffset(TimeSpan.FromHours(5.5)).ToString("dd-MM-yy HH:mm:ss"))),
                Options.Create(new MonitorOptions()), NullLogger<TnScheduler>.Instance);
            q.Request(Imei, TnPriority.Confirm, now);
            T.True(await sched.RunOneAsync(0, default), "work taken");
            var tn = store.Read().Status[Imei].Tn;
            T.Equal(Status.Active, tn.LastReading, "popup not reported");
            T.False(tn.Suspected, "not suspected");
            T.False((await new JournalStore(store).RecentReadingsAsync(Imei, 10, default)).Any(r => r.Status == Status.Inactive), "no inactive journaled");
            T.True(q.Pending().Contains((Imei, TnPriority.Confirm)), "confirm re-requested");
            T.False(trust.Trusted(0, DateTimeOffset.UtcNow), "popup never marks success");
        }

        // (b) canary also shows the popup: slot broken, session error, canary reading recorded as Unknown
        await using (var store = await Store(Temp(), true))
        {
            await store.UpdateAsync(s => { s.Devices.Add(new Device(Other, "TN02", now)); return 0; }, true, default);
            var q = new TnQueue();
            var trust = new WorkerTrust();
            var m = Make(store, q, new FakeApm(() => new(true, 200, null, null, [])));
            await m.OnReadingAsync(Tn(Status.Active, now.AddMinutes(-1), 0), default);
            await m.OnReadingAsync(new Reading(Other, Server.Tn, Status.Active, now.AddMinutes(-1), now, 0, false, null, null), default);
            var checkedImeis = new List<string>();
            var sched = new TnScheduler(m, store, new JournalStore(store), q, trust,
                new FakeRunner((i, _) => { checkedImeis.Add(i); return Popup(i); }),
                Options.Create(new MonitorOptions()), NullLogger<TnScheduler>.Instance);
            q.Request(Imei, TnPriority.Confirm, now);
            T.True(await sched.RunOneAsync(3, default), "work taken");
            T.Equal(Other, checkedImeis.Last(), "canary checked on the same slot");
            T.True(trust.Broken(3), "slot broken");
            T.True(m.TnSessionError?.Contains("worker 4") == true, "session error names worker");
            var canary = (await new JournalStore(store).RecentReadingsAsync(Other, 10, default)).Last();
            T.Equal(Status.Unknown, canary.Status, "canary reading unknown");
            T.Equal(Status.Active, store.Read().Status[Other].Tn.Confirmed, "canary still active");
            T.False(store.Read().Status[Other].Tn.Suspected, "canary not suspected");
            T.Equal(Status.Active, store.Read().Status[Imei].Tn.LastReading, "original not reported");
            T.True(q.Pending().Contains((Imei, TnPriority.Confirm)), "original confirm re-requested");
        }
    }


    static async Task RunAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var today = JournalStore.IstDay(now);
        var lastData = now.AddHours(-3);
        var rows = new ApmResult(true, 200, null, lastData,
            [new ApmLogRow(lastData.AddMinutes(-10), ReasonTests.Pvt(power: "0", dev: lastData.AddMinutes(-10)))]);

        // two confirmations from different workers produce exactly one event, with evidence
        var dir = Temp();
        await using (var store = await Store(dir, true))
        {
            var q = new TnQueue();
            var m = Make(store, q, new FakeApm(() => rows));
            var raised = 0;
            m.EventRaised += _ => raised++;
            await m.OnReadingAsync(Tn(Status.Active, now.AddMinutes(-1), 0), default);
            await m.OnReadingAsync(Tn(Status.Inactive, lastData, 0), default);
            T.True(q.Pending().Contains((Imei, TnPriority.Confirm)), "confirm requested after first inactive");
            T.Equal(0, (await new JournalStore(store).ReadEventsAsync(today, today, default)).Count, "no event before confirm");

            // a restart while suspected requeues the confirm and writes no event (Review Focus 3)
            // (a clean shutdown saves the state; a crash inside the 15 s save window loses the suspicion, which a later check makes again)
            await store.FlushAsync(default);
            await using (var again = await Store(dir, false))
            {
                var q2 = new TnQueue();
                await Make(again, q2, new FakeApm(() => rows)).RequeueSuspectedAsync(default);
                T.True(q2.Pending().Contains((Imei, TnPriority.Confirm)), "suspect requeued after restart");
            }

            await m.OnReadingAsync(Tn(Status.Inactive, lastData, 1), default);
            var j = new JournalStore(store);
            var events = await j.ReadEventsAsync(today, today, default);
            T.Equal(1, events.Count, "one event");
            T.Equal(Status.Inactive, events[0].Direction, "direction");
            T.Equal("TN01AB1234", events[0].Vehicle, "vehicle");
            T.Equal(1, raised, "event raised once");
            using var doc = await j.ReadEvidenceAsync(events[0].EvidenceFile, default);
            T.NotNull(doc, "evidence file exists");
            T.Equal(Reasons.MainPowerOff, doc!.RootElement.GetProperty("reason").GetProperty("primary").GetString(), "evidence reason");
            T.Equal(Reasons.MainPowerOff, events[0].PrimaryReason, "event reason");
            T.Equal(1, doc.RootElement.GetProperty("apmWindow").GetProperty("rowCount").GetInt32(), "row count");
        }

        // an APM status change asks TN for a check
        await using (var store = await Store(Temp(), true))
        {
            var q = new TnQueue();
            var m = Make(store, q, new FakeApm(() => rows));
            await m.OnReadingAsync(Apm(Status.Active, now.AddMinutes(-1)), default);
            await m.OnReadingAsync(Apm(Status.Inactive, lastData), default);
            T.True(q.Pending().Contains((Imei, TnPriority.ApmChanged)), "apm change requests tn");
        }

        // a failed state save (file locked by antivirus etc.) must not lose the confirm request or the event
        var lockedDir = Temp();
        await using (var store = await Store(lockedDir, true))
        {
            var q = new TnQueue();
            var m = Make(store, q, new FakeApm(() => rows));
            await m.OnReadingAsync(Tn(Status.Active, now.AddMinutes(-1), 0), default);
            var blocker = Path.Combine(lockedDir, "state.json.tmp");
            Directory.CreateDirectory(blocker); // every save now fails
            await m.OnReadingAsync(Tn(Status.Inactive, lastData, 0), default);
            T.True(q.Pending().Contains((Imei, TnPriority.Confirm)), "confirm queued despite failed save");
            await m.OnReadingAsync(Tn(Status.Inactive, lastData, 1), default);
            var events = await new JournalStore(store).ReadEventsAsync(today, today, default);
            T.Equal(1, events.Count, "event written despite failed save");
            Directory.Delete(blocker);
        }

        // evidence fetch failure still writes the event, as NoLogs
        await using (var store = await Store(Temp(), true))
        {
            var m = Make(store, new TnQueue(), new FakeApm(() => throw new HttpRequestException("down")));
            await m.OnReadingAsync(Tn(Status.Active, now.AddMinutes(-1), 0), default);
            await m.OnReadingAsync(Tn(Status.Inactive, lastData, 0), default);
            await m.OnReadingAsync(Tn(Status.Inactive, lastData, 1), default);
            var events = await new JournalStore(store).ReadEventsAsync(today, today, default);
            T.Equal(1, events.Count, "event despite fetch failure");
            T.Equal(Reasons.NoLogs, events[0].PrimaryReason, "no logs reason");
        }

        // log fetch failed, but APM is Active with data newer than TN's last data: forwarding problem
        await using (var store = await Store(Temp(), true))
        {
            var m = Make(store, new TnQueue(), new FakeApm(() => throw new HttpRequestException("down")));
            await m.OnReadingAsync(Apm(Status.Active, now.AddMinutes(-2)), default);
            await m.OnReadingAsync(Tn(Status.Active, now.AddMinutes(-1), 0), default);
            await m.OnReadingAsync(Tn(Status.Inactive, lastData, 0), default);
            await m.OnReadingAsync(Tn(Status.Inactive, lastData, 1), default);
            var events = await new JournalStore(store).ReadEventsAsync(today, today, default);
            T.Equal(Reasons.ForwardingToTn, events.Single().PrimaryReason, "forwarding reason without logs");
        }

        // only non-Unknown readings count as useful, per server
        await using (var store = await Store(Temp(), true))
        {
            var m = Make(store, new TnQueue(), new FakeApm(() => rows));
            await m.OnReadingAsync(Tn(Status.Unknown, null, 0), default);
            await m.OnReadingAsync(Apm(Status.Unknown, null), default);
            T.NotNull(m.LastReadingAt, "unknown still counts as a reading");
            T.Null(m.LastUsefulTnAt, "unknown tn not useful"); T.Null(m.LastUsefulApmAt, "unknown apm not useful");
            await m.OnReadingAsync(Apm(Status.Active, now.AddMinutes(-1)), default);
            T.NotNull(m.LastUsefulApmAt, "apm useful"); T.Null(m.LastUsefulTnAt, "apm does not refresh tn");
            await m.OnReadingAsync(Tn(Status.Active, now.AddMinutes(-1), 0), default);
            T.NotNull(m.LastUsefulTnAt, "tn useful");
        }

        // start/stop persist the running flag
        var sdir = Temp();
        await using (var store = await Store(sdir, false))
        {
            var m = Make(store, new TnQueue(), new FakeApm(() => rows));
            await m.StartAsync(default);
            T.True(m.Running, "running");
            T.NotNull(store.Read().RunningSince, "running since");
            await using (var disk = await Store(sdir, false))
            { T.True(disk.Read().Running, "running on disk"); T.NotNull(disk.Read().RunningSince, "since on disk"); }
            await m.StopAsync(default);
            T.False(m.Running, "stopped");
            await using (var disk = await Store(sdir, false)) T.False(disk.Read().Running, "stopped on disk");
        }
    }
}
