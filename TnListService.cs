namespace ApmIa;

public sealed record TnListResult(bool Ok, int Read, int Total, int Added, int Gone, int Back, string? Error);

/// <summary>Reads TN's own Vehicle List on one idle Chrome: at Start when the last complete read is over 24 h old, then
/// daily, and on the "Read TN list now" button. Only while "Use TN's device list" is on.</summary>
public sealed class TnListService(StateStore store, MonitorService monitor, TnScheduler scheduler, ITnRunner runner, TnQueue queue, ContactStore contacts,
    ILogger<TnListService> log) : BackgroundService
{
    readonly SemaphoreSlim one = new(1, 1);
    DateTimeOffset lastTry;
    public bool Reading => one.CurrentCount == 0;
    public TnListResult? Last { get; private set; }

    public async Task<TnListResult> ReadNowAsync(CancellationToken ct)
    {
        if (!await one.WaitAsync(0, CancellationToken.None)) return new(false, 0, 0, 0, 0, 0, "A read is already running.");
        try
        {
            lastTry = DateTimeOffset.UtcNow;
            var table = await scheduler.OnIdleSlotAsync(slot => runner.ReadTableAsync(slot, "vehicles", ct), ct);
            if (table is null) return Last = new(false, 0, 0, 0, 0, 0, "Every Chrome is busy or not logged in to TN. It will try again.");
            if (table.NotAuthenticated) return Last = new(false, 0, 0, 0, 0, 0, "TN asks for a login: type the CAPTCHA in a worker Chrome.");
            var now = DateTimeOffset.UtcNow;
            var known = store.Read().Devices.Select(d => d.Imei).ToHashSet();
            var (added, gone, back) = await store.UpdateAsync(s => TnList.Apply(s, table, now), true, ct);
            if (table.Ok) { try { contacts.SaveAll(table.Rows, now); } catch (Microsoft.Data.Sqlite.SqliteException e) { log.LogWarning("Customer details were not saved ({Code})", e.SqliteErrorCode); } }
            // New devices are checked first, like a device whose APM status just changed.
            foreach (var r in table.Rows.Where(r => !known.Contains(r.Imei))) queue.Request(r.Imei, TnPriority.ApmChanged, now);
            Last = new(table.Ok && table.Complete, table.Rows.Count, table.Total, added, gone, back,
                table.Complete ? null : table.Error ?? $"TN's list is incomplete: {table.Rows.Count} of {table.Total} devices read.");
            if (!Last.Ok) log.LogWarning("TN list read: {Error}", Last.Error);
            return Last;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        finally { one.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                var s = store.Read();
                var now = DateTimeOffset.UtcNow;
                if (s.Settings.UseTnList && monitor.Running && now - lastTry >= TimeSpan.FromMinutes(10)
                    && (s.TnListAt is not { } at || now - at >= TimeSpan.FromHours(24)))
                    await ReadNowAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception e) { log.LogError(e, "TN list read failed; will retry."); }
        }
    }
}
