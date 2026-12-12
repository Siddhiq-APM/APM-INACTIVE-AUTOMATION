using System.Text.Json;
using Microsoft.Extensions.Options;

namespace ApmIa;

/// <summary>One loop per Chrome worker slot (0-9): take TN work, run tn_check, guard against bogus
/// no-data popups, and keep idle sessions warm.</summary>
public sealed class TnScheduler(MonitorService monitor, StateStore store, JournalStore journal, TnQueue queue,
    WorkerTrust trust, ITnRunner runner, IOptions<MonitorOptions> options, ILogger<TnScheduler> log) : BackgroundService
{
    const int Slots = 10;
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    static readonly HttpClient Cdp = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };
    readonly long[] lastAlive = new long[Slots];
    readonly bool[] busy = new bool[Slots];

    protected override Task ExecuteAsync(CancellationToken ct) =>
        Task.WhenAll(Enumerable.Range(0, Slots).Select(s => Task.Run(() => SlotLoop(s, ct), ct)));

    /// <summary>A slot counts as alive while it is mid-check (tn_check can take 120 s) or if its CDP port
    /// answered in the last 30 s. Undercounting to 1 would let one worker both suspect and confirm.</summary>
    public static int AliveSlots(long[] lastAliveTicks, bool[] busy, DateTimeOffset now) =>
        Math.Max(1, Enumerable.Range(0, lastAliveTicks.Length)
            .Count(i => Volatile.Read(ref busy[i]) || now.UtcTicks - Interlocked.Read(ref lastAliveTicks[i]) <= TimeSpan.FromSeconds(30).Ticks));

    public int AliveWorkers => AliveSlots(lastAlive, busy, DateTimeOffset.UtcNow);

    async Task<bool> CdpUp(int slot, CancellationToken ct)
    {
        if (!options.Value.RequireChromeWorkers) return true;
        try { using var r = await Cdp.GetAsync($"http://127.0.0.1:{9323 + slot}/json/version", ct); return r.IsSuccessStatusCode; }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    async Task SlotLoop(int slot, CancellationToken ct)
    {
        var lastWork = DateTimeOffset.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await CdpUp(slot, ct)) { await Task.Delay(TimeSpan.FromSeconds(10), ct); continue; }
                Interlocked.Exchange(ref lastAlive[slot], DateTimeOffset.UtcNow.UtcTicks);
                if (monitor.Running && !trust.Broken(slot) && await RunOneAsync(slot, ct))
                {
                    lastWork = DateTimeOffset.UtcNow;
                    await Task.Delay(TimeSpan.FromSeconds(5), ct); // gap after each TN search
                    continue;
                }
                if (DateTimeOffset.UtcNow - lastWork >= TimeSpan.FromMinutes(4))
                {
                    // ok:false without notAuthenticated just means no TN page yet; never marks the slot broken.
                    var ok = await runner.KeepAliveAsync(slot, ct);
                    lastWork = DateTimeOffset.UtcNow;
                    await journal.AppendWatchdogAsync(new { at = lastWork, kind = "keepalive", worker = slot + 1, slot, ok }, ct);
                }
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception e)
            {
                log.LogError(e, "TN worker {Slot} loop failed; retrying.", slot + 1);
                try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch (OperationCanceledException) { }
            }
        }
    }

    /// <summary>Takes and runs at most one piece of TN work on this slot. Returns false when there was none.</summary>
    public async Task<bool> RunOneAsync(int slot, CancellationToken ct)
    {
        Volatile.Write(ref busy[slot], true);
        try
        {
            var state = store.Read(); // snapshot: the Take callback runs under TnQueue's lock
            var now = DateTimeOffset.UtcNow;
            var alive = AliveSlots(lastAlive, busy, now);
            var work = queue.Take(slot, alive, now, [.. state.Devices.Select(d => d.Imei)],
                i => state.Status.TryGetValue(i, out var d) ? d.Tn.LastCheckedAt : null,
                TimeSpan.FromSeconds(state.Settings.TnMinRecheckSeconds));
            if (work is null) return false;
            try
            {
                var raw = await runner.CheckAsync(work.Imei, slot, ct);
                await ResultAsync(slot, work.Imei, raw, alive, ct);
            }
            finally { queue.Done(work.Imei); }
            return true;
        }
        finally
        {
            Interlocked.Exchange(ref lastAlive[slot], DateTimeOffset.UtcNow.UtcTicks);
            Volatile.Write(ref busy[slot], false);
        }
    }

    void SessionBroken(int slot)
    {
        trust.MarkBroken(slot);
        monitor.TnSessionError = $"TN session broken on worker {slot + 1} — re-login needed";
    }

    static bool Succeeded(TnRaw raw) =>
        raw.Ok && !StatusRules.IsNoDataPopup(raw.Popup) && StatusRules.ParseTnTime(raw.LastSeenText) is not null;

    async Task ResultAsync(int slot, string imei, TnRaw raw, int alive, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var state = store.Read();
        // Any no-data popup classifies Inactive, so every popup from an untrusted worker is withheld.
        if (StatusRules.IsNoDataPopup(raw.Popup) && !trust.Trusted(slot, now))
        {
            // An expired TN session shows the same popup as a dead device: prove this worker on a healthy Active device first.
            var canary = state.Status.Values
                .Where(d => d.Imei != imei && d.Tn.Confirmed == Status.Active && !d.Tn.Suspected && state.Devices.Any(x => x.Imei == d.Imei))
                .OrderByDescending(d => d.Tn.LastDataAt ?? d.Tn.LastCheckedAt).FirstOrDefault()?.Imei;
            if (canary is null)
            {
                queue.Request(imei, TnPriority.Confirm, now.AddSeconds(state.Settings.ConfirmDelaySeconds), avoidSlot: slot);
                log.LogWarning("No-data popup on untrusted TN worker {Slot} and no Active canary; reading withheld and re-queued.", slot + 1);
                return;
            }
            // ponytail: canary runs inline so it is pinned to this slot; TnQueue has no per-slot pinning.
            try { await CanaryAsync(slot, await runner.CheckAsync(canary, slot, ct), alive, ct); }
            finally { queue.Request(imei, TnPriority.Confirm, DateTimeOffset.UtcNow, avoidSlot: slot); }
            return;
        }
        if (Succeeded(raw)) trust.MarkSuccess(slot, now);
        if (raw.NotAuthenticated) SessionBroken(slot);
        await ReportAsync(slot, raw, alive, StatusRules.ClassifyTn(raw, state.Settings, now), ct);
    }

    async Task CanaryAsync(int slot, TnRaw raw, int alive, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var bad = StatusRules.IsNoDataPopup(raw.Popup) || raw.NotAuthenticated;
        if (bad) SessionBroken(slot);
        else if (Succeeded(raw)) { trust.MarkSuccess(slot, now); trust.ClearBroken(slot); }
        // A reading from a worker just proven broken is recorded as Unknown so it cannot move state.
        await ReportAsync(slot, raw, alive, bad ? (Status.Unknown, null) : StatusRules.ClassifyTn(raw, store.Read().Settings, now), ct);
    }

    Task ReportAsync(int slot, TnRaw raw, int alive, (Status Status, DateTimeOffset? LastDataAt) c, CancellationToken ct) =>
        monitor.OnReadingAsync(new Reading(raw.Imei, Server.Tn, c.Status, c.LastDataAt, DateTimeOffset.UtcNow,
            alive == 1 ? null : slot, StatusRules.IsNoDataPopup(raw.Popup), raw.Error, JsonSerializer.Serialize(raw, Web)), ct);
}
