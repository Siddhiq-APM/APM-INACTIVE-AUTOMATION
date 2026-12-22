using System.Text.Json;

namespace ApmIa;

/// <summary>Takes every TN/APM reading, applies transition detection, schedules TN follow-ups
/// and writes events with APM log evidence.</summary>
public sealed class MonitorService(StateStore store, JournalStore journal, TnQueue queue, EvidenceCollector evidence,
    SleepGuard sleep, ILogger<MonitorService>? log = null) : IReadingSink
{
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public bool Running => store.Read().Running;
    public string? ApmSessionError { get; set; }
    public string? TnSessionError { get; set; }
    public DateTimeOffset? LastReadingAt { get; private set; }
    /// <summary>Last non-Unknown reading per server: Unknown readings (failed checks) prove nothing is being monitored.</summary>
    public DateTimeOffset? LastUsefulTnAt { get; private set; }
    public DateTimeOffset? LastUsefulApmAt { get; private set; }
    public int DeviceCount => store.Read().Devices.Count;
    public event Action<MonitorEvent>? EventRaised;

    public TnPasses Passes { get; } = new();

    public async Task StartAsync(CancellationToken ct)
    {
        await store.UpdateAsync(s =>
        {
            if (!s.Running) { s.Running = true; s.RunningSince = DateTimeOffset.UtcNow; }
            return 0;
        }, true, ct);
        sleep.Enable();
    }

    public async Task StopAsync(CancellationToken ct)
    {
        await store.UpdateAsync(s => { s.Running = false; return 0; }, true, ct);
        sleep.Disable();
    }

    public Task RequeueSuspectedAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var d in store.Read().Status.Values.Where(d => d.Tn.Suspected))
            queue.Request(d.Imei, TnPriority.Confirm, now, avoidSlot: d.Tn.SuspectSlot);
        return Task.CompletedTask;
    }

    public async Task OnReadingAsync(Reading r, CancellationToken ct)
    {
        await journal.AppendReadingAsync(r, ct);
        LastReadingAt = r.CheckedAt;
        ReadingStats.Shared.Add(r.CheckedAt, r.Server, r.Error);
        if (r.Status != Status.Unknown)
        {
            if (r.Server == Server.Tn) LastUsefulTnAt = r.CheckedAt; else LastUsefulApmAt = r.CheckedAt;
        }
        var now = DateTimeOffset.UtcNow;
        var u = await store.UpdateAsync(s =>
        {
            var device = s.Devices.FirstOrDefault(d => d.Imei == r.Imei);
            if (device is null) return null; // removed while the check was running
            var prev = s.Status.TryGetValue(r.Imei, out var d) ? d : DeviceState.New(r.Imei);
            var res = TransitionDetector.Apply(prev, r, now);
            s.Status[r.Imei] = res.Next;
            return new { Device = device, Prev = prev, Res = res, s.Settings };
        }, false, ct);
        if (u is null) return;
        var (res, settings) = (u.Res, u.Settings);
        if (res.Transition is not null) // a first suspicion waits for the routine save: 12,289 devices cannot be rewritten for every check
        {
            // The change is already committed in memory and stays dirty, so the store retries the save on
            // its next update; a locked state file must never cost the confirm request or the event.
            try { await store.FlushAsync(CancellationToken.None); }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException)
            {
                log?.LogError(x, "State save failed; continuing so the event is still recorded.");
                if (log is null) Console.Error.WriteLine("State save failed; continuing: " + x.Message);
            }
        }

        if (r.Server == Server.Tn && res.NeedsConfirm)
            queue.Request(r.Imei, TnPriority.Confirm, now.AddSeconds(settings.ConfirmDelaySeconds), avoidSlot: r.WorkerSlot);
        if (r.Server == Server.Apm && r.Status != Status.Unknown && u.Prev.Apm.LastReading != Status.Unknown && r.Status != u.Prev.Apm.LastReading)
            queue.Request(r.Imei, TnPriority.ApmChanged, now);
        if (r.Server == Server.Tn && r.Status == Status.Inactive)
            queue.Request(r.Imei, TnPriority.WasInactive, now.AddSeconds(settings.TnMinRecheckSeconds));

        if (res.Transition is { } t)
            await RecordEventAsync(t, u.Device, res.Next, r, settings, now, ct);
    }

    // The transition is already committed, so the event is written even if shutdown cancels the fetch.
    async Task RecordEventAsync(Transition t, Device device, DeviceState state, Reading r, MonitorSettings settings,
        DateTimeOffset now, CancellationToken ct)
    {
        var (ev, window, from, to) = await evidence.CollectAsync(t, state, now, ct);
        var reason = window.Ok ? ReasonEngine.Explain(ev, settings)
            : new ReasonResult(t.Server == Server.Tn && t.To == Status.Inactive && state.Apm.Confirmed == Status.Active
                && state.Apm.LastDataAt > t.LastDataAt ? Reasons.ForwardingToTn : Reasons.NoLogs, [], []);
        TimeSpan? duration = t.PreviousSince is { } ps ? (t.To == Status.Active ? t.ConfirmedAt : t.LastDataAt) - ps : null;
        var e = new MonitorEvent(Guid.NewGuid().ToString("N"), t.Imei, device.Vehicle, t.Server, t.To, t.LastDataAt,
            t.LastDataSource, t.DetectedAt, t.ConfirmedAt, t.PreviousSince, duration, reason.Primary, reason.Supporting, "",
            window.Ok ? ReasonEngine.Findings(t.Server, t.To, ev.Before, ev.After, settings, t.PreviousSince, t.LastDataAt) : null);
        TnRaw? tnReading = null;
        if (r.Server == Server.Tn && r.Raw is not null)
            try { tnReading = JsonSerializer.Deserialize<TnRaw>(r.Raw, Web); } catch (JsonException) { }
        try
        {
            var file = await journal.WriteEvidenceAsync(e, new
            {
                @event = e, tnReading,
                apmWindow = new { from, to, ok = window.Ok, error = window.Error, rowCount = window.Logs.Count },
                packets = ev.Before.Concat(ev.After), reason
            }, CancellationToken.None);
            e = e with { EvidenceFile = file };
        }
        // The event matters more than its evidence: record it with an empty EvidenceFile.
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        {
            log?.LogError(x, "Evidence file write failed; event recorded without evidence.");
            if (log is null) Console.Error.WriteLine("Evidence file write failed: " + x.Message);
        }
        // ponytail: 3 tries over ~3 s covers antivirus/indexer locks; a dead disk still loses the event (logged).
        for (var attempt = 1; ; attempt++)
        {
            try { await journal.AppendEventAsync(e, CancellationToken.None); break; }
            catch (Exception x) when (attempt < 3 && x is IOException or UnauthorizedAccessException)
            {
                log?.LogWarning(x, "Event append failed (attempt {Attempt}); retrying.", attempt);
                await Task.Delay(1000 * attempt, CancellationToken.None);
            }
        }
        try { EventRaised?.Invoke(e); }
        catch (Exception x) { log?.LogError(x, "Event subscriber failed."); }
    }
}


/// <summary>Counts TN full passes since monitoring started: a pass ends once every device has been checked on TN
/// after the previous pass ended. ponytail: in memory, so a server restart starts the count again at 0.</summary>
public sealed class TnPasses
{
    readonly object gate = new();
    DateTimeOffset runningSince, passStart;
    int done;

    public (int Done, int Checked) Update(DateTimeOffset since, IReadOnlyList<DateTimeOffset?> lastTnCheck, DateTimeOffset now)
    {
        lock (gate)
        {
            if (since != runningSince) { runningSince = since; passStart = since; done = 0; }
            var count = lastTnCheck.Count(t => t >= passStart);
            if (lastTnCheck.Count > 0 && count == lastTnCheck.Count) { done++; passStart = now; count = 0; }
            return (done, count);
        }
    }

    /// <summary>Minutes to check <paramref name="remaining"/> devices at the rate of the last window; 0 = no rate yet.</summary>
    public static int MinutesLeft(int remaining, int checksInWindow, double windowMinutes) =>
        checksInWindow == 0 || windowMinutes <= 0 ? 0 : (int)Math.Ceiling(remaining / (checksInWindow / windowMinutes));

    /// <summary>Rate over the last 15 minutes, or over the span the readings actually cover (after a restart).</summary>
    public static int MinutesLeft(ReadingStats stats, int remaining, DateTimeOffset now)
    {
        var since = now.AddMinutes(-15);
        var first = stats.First(Server.Tn, since);
        return first is null ? 0 : MinutesLeft(remaining, stats.Counts(Server.Tn, since).Total, Math.Max(1, (now - first.Value).TotalMinutes));
    }
}
