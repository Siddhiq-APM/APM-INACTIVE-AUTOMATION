using ApmIa;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

/// <summary>An open category shows today's evidence, and a change of evidence alone is saved.</summary>
static class CategoryServiceTests
{
    sealed class Sink : IReadingSink
    {
        public bool Running => true;
        public Task OnReadingAsync(Reading r, CancellationToken ct) => Task.CompletedTask;
        public string? ApmSessionError { get; set; }
    }

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        const string imei = "861329084271502";
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "catsvc-" + Guid.NewGuid().ToString("N")));
        await using var store = new StateStore(Options.Create(new MonitorOptions { DataDirectory = dir }), new TestEnv(dir));
        await store.InitializeAsync(default);
        var now = DateTimeOffset.UtcNow;
        async Task SetApm(DateTimeOffset last) => await store.UpdateAsync(s =>
        {
            if (s.Devices.Count == 0) s.Devices.Add(new Device(imei, "V", default));
            s.Status[imei] = DeviceState.New(imei) with { Apm = ServerState.New() with { Confirmed = Status.Inactive, LastDataAt = last, LastCheckedAt = now } };
            return 0;
        }, false, default);
        var svc = new CategoryService(new Sink(), store, new JournalStore(store), NullLogger<CategoryService>.Instance);

        await SetApm(now.AddDays(-9));
        await svc.PassAsync(now, default);                    // seen once
        await svc.PassAsync(now.AddMinutes(1), default);      // seen twice: B4 starts
        var first = store.Read().Categories[imei]["B4"];
        T.True(first.Evidence.Contains("last data"), "B4 started with the first evidence");

        await SetApm(now.AddDays(-2));                        // APM's last data moved; still no packets
        await svc.PassAsync(now.AddMinutes(2), default);
        var later = store.Read().Categories[imei]["B4"];
        T.Equal(first.Since, later.Since, "same period");
        T.True(later.Evidence != first.Evidence, "the evidence moved on with the data, it did not stay at the first one");

        // The history files are only a log: if one cannot be written, the categories still move (they once froze for good on such an error).
        const string imei2 = "861329084271503";
        var journalDir = Path.Combine(dir, "categories");
        if (Directory.Exists(journalDir)) Directory.Delete(journalDir, true);
        File.WriteAllText(journalDir, "not a folder");
        await store.UpdateAsync(s =>
        {
            s.Devices.Add(new Device(imei2, "V2", default));
            s.Status[imei2] = DeviceState.New(imei2) with { Apm = ServerState.New() with { Confirmed = Status.Inactive, LastDataAt = now.AddDays(-9), LastCheckedAt = now } };
            return 0;
        }, false, default);
        await svc.PassAsync(now.AddMinutes(3), default);
        await svc.PassAsync(now.AddMinutes(4), default);
        T.True(store.Read().Categories.GetValueOrDefault(imei2)?.ContainsKey("B4") == true, "a category starts even when the history file cannot be written");
        T.True(CategoryService.Health.Error is not null && CategoryService.Health.LastPassAt is not null, "and the failure is reported, not silent");
        // a device that no longer meets B4 clears too
        await store.UpdateAsync(s => { s.Status[imei2] = DeviceState.New(imei2) with { Apm = ServerState.New() with { Confirmed = Status.Active, LastDataAt = now, LastCheckedAt = now } }; return 0; }, false, default);
        await svc.PassAsync(now.AddMinutes(5), default); await svc.PassAsync(now.AddMinutes(6), default);
        T.False(store.Read().Categories.ContainsKey(imei2) && store.Read().Categories[imei2].ContainsKey("B4"), "and clears again after two passes");

        // B1 follows the newest reading: 0 V in the packet starts it, a newer live reading at 25 V clears it on the very next pass
        const string imei3 = "861329084271504";
        await store.UpdateAsync(s =>
        {
            s.Devices.Add(new Device(imei3, "V3", default));
            s.Status[imei3] = DeviceState.New(imei3) with { Apm = ServerState.New() with { Confirmed = Status.Active, LastDataAt = now, LastCheckedAt = now } };
            s.Info[imei3] = new DeviceInfo(now, 20, 0, 3.8, "airtel", "1.6", true, 8);
            return 0;
        }, false, default);
        await svc.PassAsync(now.AddMinutes(7), default); await svc.PassAsync(now.AddMinutes(8), default);
        T.True(store.Read().Categories.GetValueOrDefault(imei3)?.ContainsKey("B1") == true, "0 V in the newest packet is B1");
        await store.UpdateAsync(s => { s.Live[imei3] = new DeviceInfo(now.AddMinutes(1), 20, 25.1, 3.9, null, null, true); return 0; }, false, default);
        await svc.PassAsync(now.AddMinutes(9), default);
        T.False(store.Read().Categories.GetValueOrDefault(imei3)?.ContainsKey("B1") == true, "a newer reading at 25 V clears B1 on the next pass");
        // APM's live record with no power or battery at all (it could not report) never overrides a packet that showed normal power
        await store.UpdateAsync(s => { s.Info[imei3] = new DeviceInfo(now.AddMinutes(1), 20, 24.0, 3.9, "airtel", "1.6", true, 8); s.Live[imei3] = new DeviceInfo(now.AddMinutes(2), 20, null, null, null, null, true); return 0; }, false, default);
        await svc.PassAsync(now.AddMinutes(10), default); await svc.PassAsync(now.AddMinutes(11), default);
        T.False(store.Read().Categories.GetValueOrDefault(imei3)?.ContainsKey("B1") == true, "a live record that could not report does not make B1");
    }
}
