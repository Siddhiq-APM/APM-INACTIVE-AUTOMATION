using ApmIa;
using Microsoft.Extensions.Options;

static class MonitorTests
{
    const string Imei = "861329084271502";

    sealed class FakeApm(Func<ApmResult> result) : IApmEvidenceSource
    {
        public Task<ApmResult> GetAsync(string imei, DateTimeOffset from, DateTimeOffset to, bool includeLogs, CancellationToken ct)
            => Task.FromResult(result());
    }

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

    public static void Run() => RunAsync().GetAwaiter().GetResult();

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
