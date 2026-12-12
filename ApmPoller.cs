namespace ApmIa;

/// <summary>What the poller needs from MonitorService (implemented in Task 8).</summary>
public interface IReadingSink
{
    bool Running { get; }
    Task OnReadingAsync(Reading r, CancellationToken ct);
    string? ApmSessionError { get; set; }
}

public sealed class ApmPoller(IReadingSink sink, StateStore store, ApmClient client) : BackgroundService
{
    DateTimeOffset? startedAt;
    long pausedUntilTicks;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                if (!sink.Running) { startedAt = null; continue; }
                startedAt ??= DateTimeOffset.UtcNow;
                var state = store.Read();
                var now = DateTimeOffset.UtcNow;
                var imeis = state.Devices.Select(d => d.Imei).ToList();
                var last = imeis.ToDictionary(i => i, i => state.Status.TryGetValue(i, out var s) ? s.Apm.LastCheckedAt : null);
                var due = ApmSchedule.Due(imeis, last, now, startedAt.Value, TimeSpan.FromSeconds(state.Settings.ApmIntervalSeconds));
                await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                    (imei, c) => new ValueTask(Poll(imei, state.Settings, c)));
                var wait = new DateTimeOffset(Interlocked.Exchange(ref pausedUntilTicks, 0), TimeSpan.Zero) - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception) { /* a failed loop must not kill the poller; next tick retries */ }
        }
    }

    async Task Poll(string imei, MonitorSettings settings, CancellationToken ct)
    {
        if (!sink.Running) return;
        var now = DateTimeOffset.UtcNow;
        var r = await client.GetAsync(imei, now.AddMinutes(-30), now, false, ct);
        if (r.HttpStatus is 401 or 403) sink.ApmSessionError = r.Error;
        else if (r.Ok) sink.ApmSessionError = null;
        if (r.HttpStatus is 429 or >= 500)
            Interlocked.Exchange(ref pausedUntilTicks, DateTimeOffset.UtcNow.AddSeconds(30).UtcTicks);
        var checkedAt = DateTimeOffset.UtcNow;
        await sink.OnReadingAsync(r.Ok
            ? new Reading(imei, Server.Apm, StatusRules.ClassifyApm(r.LatestDataAt, settings, checkedAt), r.LatestDataAt, checkedAt, null, false, null, null)
            : new Reading(imei, Server.Apm, Status.Unknown, null, checkedAt, null, false, r.Error, null), ct);
    }
}
