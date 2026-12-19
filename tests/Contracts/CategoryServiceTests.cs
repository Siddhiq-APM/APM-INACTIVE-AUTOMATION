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
    }
}
