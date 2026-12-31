namespace ApmIa;

/// <summary>What the poller needs from MonitorService (implemented in Task 8).</summary>
public interface IReadingSink
{
    bool Running { get; }
    Task OnReadingAsync(Reading r, CancellationToken ct);
    string? ApmSessionError { get; set; }
}

/// <summary>How far back a packet read looks. Devices that send a position packet only now and then need a wider look than 3 h.</summary>
public static class ApmLogWindow
{
    static readonly int[] Hours = [3, 24, 72];
    public static TimeSpan For(int step) => TimeSpan.FromHours(Hours[Math.Clamp(step, 0, Hours.Length - 1)]);
    public static int Next(int step) => Math.Min(step + 1, Hours.Length - 1);

    /// <summary>What a log answer held, for the issue log: counts by packet type, never the packets themselves.</summary>
    public static string Summary(IReadOnlyList<ApmLogRow> logs)
    {
        if (logs.Count == 0) return "no logs";
        var types = logs.Select(l => Ais140.ToPacket(l.LogAt, l.Data).PacketType ?? "other").GroupBy(t => t).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key} x{g.Count()}");
        var unreadable = logs.Count(l => Ais140.ToPacket(l.LogAt, l.Data) is { PacketType: "PVT" } && Ais140.Info(l.LogAt, l.Data) is null);
        return $"{logs.Count} logs: " + string.Join(", ", types) + (unreadable > 0 ? $"; PVT unreadable x{unreadable}" : "");
    }
}

public sealed class ApmPoller(IReadingSink sink, StateStore store, ApmClient client, ApmDetails details, ILogger<ApmPoller> log) : BackgroundService
{
    DateTimeOffset? startedAt;
    long pausedUntilTicks;
    /// <summary>IMEIs per APM request; up to 4 requests run at once.</summary>
    const int BatchSize = 4;
    // Data time each device's log was last read for, and when, so a device without power packets is not fetched on every
    // check. Read again after an hour anyway: packets can reach APM late.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset Data, DateTimeOffset At)> logsReadFor = new();
    // IMEIs whose shared request failed: asked alone until they succeed, so one bad IMEI cannot keep failing its neighbours.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> askAlone = new();
    // Devices whose last look found no readable position packet: how wide their next look is (ApmLogWindow), and the day their summary was written.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> widen = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateOnly> summarised = new();

    // Packet logs are read by their own workers: a status check must never wait for a download (31 Dec: 13,041
    // devices, APM checks hours behind). One entry per device, so the queue cannot outgrow the fleet.
    const int LogWorkers = 2;
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> wanted = new();
    readonly System.Threading.Channels.Channel<string> logQueue = System.Threading.Channels.Channel.CreateUnbounded<string>();

    void QueueInfo(string imei, DateTimeOffset latest)
    {
        if (wanted.TryAdd(imei, latest)) logQueue.Writer.TryWrite(imei);
        else wanted[imei] = latest;
    }

    async Task LogWorker(CancellationToken ct)
    {
        try
        {
            await foreach (var imei in logQueue.Reader.ReadAllAsync(ct))
            {
                while (DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref pausedUntilTicks)) await Task.Delay(TimeSpan.FromSeconds(1), ct);
                if (!wanted.TryRemove(imei, out var latest) || !sink.Running) continue;
                try { await RefreshInfo(imei, latest, ct); }
                catch (Exception e) when (!ct.IsCancellationRequested) { log.LogWarning("APM log read failed for a device: {Type}", e.GetType().Name); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    protected override Task ExecuteAsync(CancellationToken ct) =>
        Task.WhenAll(Enumerable.Range(0, LogWorkers).Select(_ => LogWorker(ct)).Append(CheckLoop(ct)));

    async Task CheckLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                if (!sink.Running) { startedAt = null; logsReadFor.Clear(); askAlone.Clear(); widen.Clear(); summarised.Clear(); wanted.Clear(); continue; }
                startedAt ??= DateTimeOffset.UtcNow;
                var state = store.Read();
                var now = DateTimeOffset.UtcNow;
                var imeis = state.Devices.Where(d => !d.Untagged).Select(d => d.Imei).ToList();
                foreach (var gone in logsReadFor.Keys.Except(imeis)) logsReadFor.TryRemove(gone, out _); // removed devices start afresh if added again
                var last = imeis.ToDictionary(i => i, i => state.Status.TryGetValue(i, out var s) ? s.Apm.LastCheckedAt : null);
                var due = ApmSchedule.Due(imeis, last, now, startedAt.Value, TimeSpan.FromSeconds(state.Settings.ApmIntervalSeconds),
                    imeis.Where(i => last[i] is null).ToHashSet()); // a device never checked goes first
                await Parallel.ForEachAsync(due.Where(i => !askAlone.ContainsKey(i)).Chunk(BatchSize).Concat(due.Where(askAlone.ContainsKey).Chunk(1)).ToList(), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                    (imeis, c) => new ValueTask(Poll(imeis, state.Settings, c)));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception) { /* a failed loop must not kill the poller; next tick retries */ }
        }
    }

    async Task Poll(string[] imeis, MonitorSettings settings, CancellationToken ct)
    {
        // Backoff after 429/5xx: no new request starts until it passes; the devices stay due for the next tick.
        if (!sink.Running || DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref pausedUntilTicks)) return;
        try { await PollCore(imeis, settings, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) { log.LogWarning("APM poll failed for {Count} device(s): {Type}", imeis.Length, e.GetType().Name); }
    }

    async Task PollCore(string[] imeis, MonitorSettings settings, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var full = imeis.Any(i => details.Due(i, now)); // first check, then once a day
        var results = await client.GetManyAsync(imeis, now.AddMinutes(-30), now, false, full, ct);
        if (full)
            foreach (var (imei, r) in results)
                try { if (r.Ok) details.Save(imei, r.Json, now); else details.Postpone(imei, now); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { details.Postpone(imei, now); log.LogWarning("APM details could not be saved: {Type}", e.GetType().Name); }
        if (results.Values.Any(r => r.HttpStatus is 429 or >= 500))
            Interlocked.Exchange(ref pausedUntilTicks, DateTimeOffset.UtcNow.AddSeconds(30).UtcTicks);
        if (results.Values.Any(r => r.Live is not null))
            await store.UpdateAsync(s =>
            {
                foreach (var (imei, r) in results)
                    if (r.Live is not null && s.Devices.Any(d => d.Imei == imei)) s.SetLive(imei, r.Live);
                return 0;
            }, false, ct);
        foreach (var (imei, r) in results)
            if (r.Ok) askAlone.TryRemove(imei, out _);
            else if (imeis.Length > 1 && r.HttpStatus is not (401 or 403)) askAlone[imei] = true;
        foreach (var (imei, r) in results)
            try { await Report(imei, r, settings, ct); }
            catch (Exception e) when (!ct.IsCancellationRequested) { log.LogWarning("APM reading failed for a device: {Type}", e.GetType().Name); }
    }

    async Task Report(string imei, ApmResult r, MonitorSettings settings, CancellationToken ct)
    {
        if (r.HttpStatus is 401 or 403) sink.ApmSessionError = r.Error;
        else if (r.Ok) sink.ApmSessionError = null;
        var checkedAt = DateTimeOffset.UtcNow;
        await sink.OnReadingAsync(r.Ok
            ? new Reading(imei, Server.Apm, StatusRules.ClassifyApm(r.LatestDataAt, settings, checkedAt), r.LatestDataAt, checkedAt, null, false, null, null)
            : new Reading(imei, Server.Apm, Status.Unknown, null, checkedAt, null, false, r.Error, null), ct);
        if (r.Ok && r.LatestDataAt is { } latest) QueueInfo(imei, latest);
    }

    // Power, battery, signal and GPS come with every poll (AppState.Live). Packets add satellites, how long the
    // battery has been low and OTA commands. Fetch logs only when the stored details are missing or 10+ min
    // behind the last packet. Some devices send a $PVT only every 15-60 min, so a first look reaches back
    // 3 h; later looks read only what arrived since the stored packet.
    MonitorSettings settingsNow() => store.Read().Settings;

    async Task RefreshInfo(string imei, DateTimeOffset latest, CancellationToken ct)
    {
        var have = store.Read().Info.GetValueOrDefault(imei);
        if (have is not null && have.At >= latest.AddMinutes(-10)) return;
        if (logsReadFor.TryGetValue(imei, out var read) && read.Data >= latest.AddMinutes(-10) && DateTimeOffset.UtcNow - read.At < TimeSpan.FromHours(1)) return;
        var look = ApmLogWindow.For(widen.GetValueOrDefault(imei));
        var from = have is not null && have.At > latest - look ? have.At : latest - look;
        var r = await client.GetAsync(imei, from, latest.AddMinutes(1), true, ct);
        if (r.HttpStatus is 429 or >= 500) Interlocked.Exchange(ref pausedUntilTicks, DateTimeOffset.UtcNow.AddSeconds(30).UtcTicks);
        if (!r.Ok) return;
        logsReadFor[imei] = (latest, DateTimeOffset.UtcNow);
        // Walk every new packet oldest first: B2 needs how long the battery stayed low, B5 whether an OTA alert came.
        DeviceInfo? info = store.Read().Latest(imei), newest = null; var ota = false;
        foreach (var l in r.Logs.Reverse()) // logs are newest first
        {
            if (have is not null && l.LogAt <= have.At) continue;
            ota |= Ais140.AlertIds(l.Data).Contains("12");
            if (Ais140.Info(l.LogAt, l.Data) is not { } p) continue;
            info = newest = Categories.Track(info, p, ota, settingsNow());
            ota = false;
        }
        if (newest is null)
        {
            // Nothing readable in this look: next time look further back (up to 72 h) and say once a day what APM did return.
            widen[imei] = ApmLogWindow.Next(widen.GetValueOrDefault(imei));
            var day = JournalStore.IstDay(DateTimeOffset.UtcNow);
            if (r.Logs.Count > 0 || have is null)
                if (summarised.TryGetValue(imei, out var done) && done == day) { } else
                {
                    summarised[imei] = day;
                    IssueLog.Current?.Write("server/ApmPoller", "info", "APM logs held no readable position packet for a device",
                        $"device ...{imei[^6..]}: last data {latest:u}, looked back {(latest - from).TotalHours:0} h, answer: {ApmLogWindow.Summary(r.Logs)}");
                }
            return;
        }
        widen.TryRemove(imei, out _);
        info = newest;
        await store.UpdateAsync(s => { if (s.Devices.Any(d => d.Imei == imei)) s.Info[imei] = info; return 0; }, false, ct);
    }
}
