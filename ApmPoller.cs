namespace ApmIa;

/// <summary>What the poller needs from MonitorService (implemented in Task 8).</summary>
public interface IReadingSink
{
    bool Running { get; }
    Task OnReadingAsync(Reading r, CancellationToken ct);
    string? ApmSessionError { get; set; }
}

public sealed class ApmPoller(IReadingSink sink, StateStore store, ApmClient client, ILogger<ApmPoller> log) : BackgroundService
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
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception) { /* a failed loop must not kill the poller; next tick retries */ }
        }
    }

    async Task Poll(string imei, MonitorSettings settings, CancellationToken ct)
    {
        // Backoff after 429/5xx: no new request starts until it passes; the device stays due for the next tick.
        if (!sink.Running || DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref pausedUntilTicks)) return;
        try { await PollCore(imei, settings, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) { log.LogWarning("APM poll failed for a device: {Type}", e.GetType().Name); }
    }

    async Task PollCore(string imei, MonitorSettings settings, CancellationToken ct)
    {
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
        if (r.Ok && r.LatestDataAt is { } latest) await RefreshInfo(imei, latest, ct);
    }

    // The routine poll carries no packets. Fetch logs only when the stored details are missing or 10+ min
    // behind the last packet. Some devices send a $PVT only every 15-60 min, so a first look reaches back
    // 3 h; later looks read only what arrived since the stored packet.
    MonitorSettings settingsNow() => store.Read().Settings;

    async Task RefreshInfo(string imei, DateTimeOffset latest, CancellationToken ct)
    {
        var have = store.Read().Info.GetValueOrDefault(imei);
        if (have is not null && have.At >= latest.AddMinutes(-10)) return;
        var from = have is not null && have.At > latest.AddHours(-3) ? have.At : latest.AddHours(-3);
        var r = await client.GetAsync(imei, from, latest.AddMinutes(1), true, ct);
        if (!r.Ok) return;
        // Walk every new packet oldest first: B2 needs how long the battery stayed low, B5 whether an OTA alert came.
        DeviceInfo? info = have, newest = null; var ota = false;
        foreach (var l in r.Logs.Reverse()) // logs are newest first
        {
            if (have is not null && l.LogAt <= have.At) continue;
            ota |= Ais140.AlertIds(l.Data).Contains("12");
            if (Ais140.Info(l.LogAt, l.Data) is not { } p) continue;
            info = newest = Categories.Track(info, p, ota, settingsNow());
            ota = false;
        }
        if (newest is null) return;
        info = newest;
        await store.UpdateAsync(s => { if (s.Devices.Any(d => d.Imei == imei)) s.Info[imei] = info; return 0; }, false, ct);
    }
}
