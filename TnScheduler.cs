using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace ApmIa;

/// <summary>One loop per Chrome worker slot (0-14; only the configured count work): take TN work, run tn_check, guard against bogus
/// no-data popups, and keep idle sessions warm.</summary>
public sealed class TnScheduler(MonitorService monitor, StateStore store, JournalStore journal, TnQueue queue,
    WorkerTrust trust, ITnRunner runner, IOptions<MonitorOptions> options, ILogger<TnScheduler> log) : BackgroundService
{
    const int Slots = Workers.Max;
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    static readonly HttpClient Cdp = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };
    readonly long[] lastAlive = new long[Slots];
    readonly long[] lastReachable = new long[Slots]; // CDP answered, logged in or not
    readonly int[] attachFails = new int[Slots];
    readonly bool[] busy = new bool[Slots];
    // One TN page per slot: a check, a keep-alive and a "Test login" reload must never overlap on it.
    readonly SemaphoreSlim[] slotGate = [.. Enumerable.Range(0, Slots).Select(_ => new SemaphoreSlim(1, 1))];

    protected override Task ExecuteAsync(CancellationToken ct) =>
        Task.WhenAll(Enumerable.Range(0, Slots).Select(s => Task.Run(() => SlotLoop(s, ct), ct)));

    /// <summary>A slot counts as alive while it is mid-check (tn_check can take 120 s) or if its CDP port
    /// answered in the last 30 s, unless its TN session is broken (it takes no work). Undercounting to 1 would
    /// let one worker both suspect and confirm.</summary>
    public static int AliveSlots(long[] lastAliveTicks, bool[] busy, Func<int, bool> broken, DateTimeOffset now) =>
        Math.Max(1, Enumerable.Range(0, lastAliveTicks.Length)
            .Count(i => !broken(i) && (Volatile.Read(ref busy[i]) || now.UtcTicks - Interlocked.Read(ref lastAliveTicks[i]) <= TimeSpan.FromSeconds(30).Ticks)));

    public int AliveWorkers => AliveSlots(lastAlive, busy, trust.Broken, DateTimeOffset.UtcNow);

    /// <summary>Chrome workers whose CDP port answered in the last 30 s (or mid-check), logged in or not; for display.
    /// Unlike AliveWorkers it can be 0.</summary>
    public int ReachableWorkers
    {
        get
        {
            var now = DateTimeOffset.UtcNow.UtcTicks;
            return Enumerable.Range(0, Workers.Count(store.Read().Settings))
                .Count(i => Volatile.Read(ref busy[i]) || now - Interlocked.Read(ref lastReachable[i]) <= TimeSpan.FromSeconds(30).Ticks);
        }
    }

    void StampAlive(int slot) { if (!trust.Broken(slot)) Interlocked.Exchange(ref lastAlive[slot], DateTimeOffset.UtcNow.UtcTicks); }

    /// <summary>"Test login": a keep-alive on an idle slot (recently alive ones first), never on one mid-check.
    /// Returns null when every slot is busy.</summary>
    public async Task<bool?> TestLoginAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.UtcTicks;
        foreach (var slot in Enumerable.Range(0, Workers.Count(store.Read().Settings)).OrderByDescending(i => now - Interlocked.Read(ref lastAlive[i]) <= TimeSpan.FromSeconds(30).Ticks))
        {
            if (!slotGate[slot].Wait(0)) continue;
            try { return await runner.KeepAliveAsync(slot, ct) == TnPage.In; }
            finally { slotGate[slot].Release(); }
        }
        return null;
    }

    /// <summary>Runs long work (reading TN's list) on one healthy idle slot, which counts as alive meanwhile and takes no
    /// checks. Null when every slot is busy or broken.</summary>
    public async Task<T?> OnIdleSlotAsync<T>(Func<int, Task<T>> work, CancellationToken ct) where T : class
    {
        foreach (var slot in Enumerable.Range(0, Workers.Count(store.Read().Settings)))
        {
            if (trust.Broken(slot) || !await CdpUp(slot, ct) || !slotGate[slot].Wait(0)) continue;
            Volatile.Write(ref busy[slot], true);
            try { return await work(slot); }
            finally { StampAlive(slot); Volatile.Write(ref busy[slot], false); slotGate[slot].Release(); }
        }
        return null;
    }

    async Task<bool> CdpUp(int slot, CancellationToken ct)
    {
        if (!options.Value.RequireChromeWorkers) return true;
        try { using var r = await Cdp.GetAsync($"http://127.0.0.1:{9323 + slot}/json/version", ct); return r.IsSuccessStatusCode; }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    async Task SlotLoop(int slot, CancellationToken ct)
    {
        var lastWork = DateTimeOffset.UtcNow;
        var nextRepair = DateTimeOffset.MinValue;
        var probes = trust.Probes;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (slot >= Workers.Count(store.Read().Settings)) { await Task.Delay(TimeSpan.FromSeconds(5), ct); continue; } // not in use
                if (!await CdpUp(slot, ct)) { await Task.Delay(TimeSpan.FromSeconds(10), ct); continue; }
                Interlocked.Exchange(ref lastReachable[slot], DateTimeOffset.UtcNow.UtcTicks);
                StampAlive(slot);
                if (trust.Broken(slot) || probes != trust.Probes)
                {
                    if (DateTimeOffset.UtcNow >= nextRepair || probes != trust.Probes)
                    {
                        probes = trust.Probes;
                        await RepairAsync(slot, ct);
                        lastWork = DateTimeOffset.UtcNow;
                        nextRepair = lastWork.AddSeconds(30);
                    }
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                    continue;
                }
                if (monitor.Running && await RunOneAsync(slot, ct))
                {
                    lastWork = DateTimeOffset.UtcNow;
                    await Task.Delay(TimeSpan.FromSeconds(5), ct); // gap after each TN search
                    continue;
                }
                if (DateTimeOffset.UtcNow - lastWork >= TimeSpan.FromMinutes(4))
                {
                    await RepairAsync(slot, ct); // also finds a page that expired or hung while idle
                    lastWork = DateTimeOffset.UtcNow;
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
        await slotGate[slot].WaitAsync(ct);
        Volatile.Write(ref busy[slot], true);
        try
        {
            var state = store.Read(); // snapshot: the Take callback runs under TnQueue's lock
            var now = DateTimeOffset.UtcNow;
            var alive = AliveSlots(lastAlive, busy, trust.Broken, now);
            var work = queue.Take(slot, alive, now, [.. state.Devices.Where(d => !d.OffTn).Select(d => d.Imei)],
                i => state.Status.TryGetValue(i, out var d) ? d.Tn.LastCheckedAt : null,
                TimeSpan.FromSeconds(state.Settings.TnMinRecheckSeconds));
            if (work is null) return false;
            try
            {
                var raw = await runner.CheckAsync(work.Imei, slot, ct);
                // A frozen TN tab: the port answers but Playwright can never attach. Two in a row -> replace the tab.
                // "frozen tab": Chrome lists TN tabs Playwright cannot attach (tn_check no longer stacks new tabs on them).
                if (raw.Error?.Contains("frozen tab", StringComparison.Ordinal) == true) { attachFails[slot] = 0; trust.RepairFailed(slot); await ResetTabAsync(slot, ct); }
                else if (raw.Error?.Contains("connect_over_cdp", StringComparison.Ordinal) == true)
                {
                    if (++attachFails[slot] >= 2) { attachFails[slot] = 0; trust.RepairFailed(slot); await ResetTabAsync(slot, ct); }
                }
                else if (raw.Error is not ("worker produced no output" or "timeout")) // those two say nothing about Chrome
                {
                    attachFails[slot] = 0;
                    trust.RepairOk(slot);
                    // The check attached to Chrome, so the worker was reachable just now (not only before a long check).
                    Interlocked.Exchange(ref lastReachable[slot], DateTimeOffset.UtcNow.UtcTicks);
                }
                await ResultAsync(slot, work.Imei, work.Priority, raw, alive, ct);
            }
            finally { queue.Done(work.Imei); }
            return true;
        }
        finally
        {
            StampAlive(slot);
            Volatile.Write(ref busy[slot], false);
            slotGate[slot].Release();
        }
    }

    sealed record CdpTarget(string Id, string Type, string Url);

    /// <summary>True when the tab runs script. An open alert or a hung renderer never replies, although Chrome itself does.</summary>
    public static async Task<bool> TabAnswersAsync(string webSocketUrl, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            using var ws = new ClientWebSocket();
            ws.Options.Proxy = null;
            await ws.ConnectAsync(new Uri(webSocketUrl), limit.Token);
            await ws.SendAsync("""{"id":1,"method":"Runtime.evaluate","params":{"expression":"1"}}"""u8.ToArray(), WebSocketMessageType.Text, true, limit.Token);
            return (await ws.ReceiveAsync(new byte[4096], limit.Token)).MessageType == WebSocketMessageType.Text;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    /// <summary>Replaces this worker's hung TN tabs; true when there were any. An alert that opened while nothing was
    /// attached can no longer be dismissed, only closed with its tab. The browser process (and with it the TN login
    /// cookie) stays. A tab that answers is never closed: it may be the login page someone is typing the CAPTCHA into.</summary>
    async Task<bool> ResetTabAsync(int slot, CancellationToken ct)
    {
        if (!options.Value.RequireChromeWorkers) return false;
        var port = 9323 + slot;
        var origin = $"http://127.0.0.1:{port}";
        try
        {
            var tabs = (JsonSerializer.Deserialize<List<CdpTarget>>(await Cdp.GetStringAsync(origin + "/json/list", ct), Web) ?? [])
                .Where(t => t.Type == "page" && t.Url.Contains("stavlts.tn.gov.in", StringComparison.OrdinalIgnoreCase)).ToList();
            var answers = await Task.WhenAll(tabs.Select(t => TabAnswersAsync($"ws://127.0.0.1:{port}/devtools/page/{t.Id}", TimeSpan.FromSeconds(10), ct)));
            var hung = tabs.Where((_, i) => !answers[i]).ToList();
            if (hung.Count == 0) return false;
            if (hung.Count == tabs.Count)
                using (var created = await Cdp.PutAsync(origin + "/json/new?https://stavlts.tn.gov.in/", null, ct)) created.EnsureSuccessStatusCode();
            foreach (var t in hung) { using var _ = await Cdp.GetAsync($"{origin}/json/close/{t.Id}", ct); }
            ReadingStats.Shared.AddTabReset(DateTimeOffset.UtcNow);
            log.LogWarning("TN worker {Slot}: tab was frozen; replaced it ({Closed} closed).", slot + 1, hung.Count);
            await journal.AppendWatchdogAsync(new { at = DateTimeOffset.UtcNow, kind = "tab-reset", worker = slot + 1, closed = hung.Count }, ct);
            await Task.Delay(TimeSpan.FromSeconds(8), ct); // let the new tab load before the next check
            return true;
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { log.LogWarning(e, "TN worker {Slot}: tab reset failed.", slot + 1); return false; }
    }

    readonly TnPage?[] lastPage = new TnPage?[Slots];

    /// <summary>Brings one worker's TN page back: replaces a hung tab, reloads an expired page, and returns a parked
    /// worker to work as soon as its page is logged in. A login form on screen parks it for the CAPTCHA.</summary>
    public async Task RepairAsync(int slot, CancellationToken ct)
    {
        TnPage page;
        await slotGate[slot].WaitAsync(ct);
        Volatile.Write(ref busy[slot], true); // stays in the alive count: see AliveSlots
        try
        {
            await ResetTabAsync(slot, ct);
            page = await runner.KeepAliveAsync(slot, ct);
        }
        finally { Volatile.Write(ref busy[slot], false); slotGate[slot].Release(); }
        if (page == TnPage.Unreachable) trust.RepairFailed(slot); else if (page != TnPage.Unknown) trust.RepairOk(slot);
        if (page == TnPage.Login) SessionBroken(slot);
        else if (page == TnPage.In) SessionOk(slot);
        if (lastPage[slot] == page) return; // a worker waiting hours for its CAPTCHA must not fill the journal
        lastPage[slot] = page;
        await journal.AppendWatchdogAsync(new { at = DateTimeOffset.UtcNow, kind = "keepalive", worker = slot + 1, slot, ok = page == TnPage.In, page = page.ToString() }, ct);
    }

    readonly object sessionGate = new();
    void SessionOk(int slot)
    {
        lock (sessionGate)
        {
            if (!trust.Broken(slot)) return;
            trust.ClearBroken(slot);
            var left = Enumerable.Range(0, Workers.Max).Where(trust.Broken).ToList();
            monitor.TnSessionError = left.Count == 0 ? null : SessionMessage(left);
        }
    }

    void SessionBroken(int slot)
    {
        lock (sessionGate)
        {
            trust.MarkBroken(slot);
            monitor.TnSessionError = SessionMessage(Enumerable.Range(0, Workers.Max).Where(trust.Broken));
        }
    }

    /// <summary>"TN logged out on workers 3, 4, 5 — ..." for every broken slot (0-based in, 1-based out).</summary>
    public static string SessionMessage(IEnumerable<int> brokenSlots)
    {
        var n = brokenSlots.Select(s => s + 1).ToList();
        return $"TN logged out on worker{(n.Count == 1 ? "" : "s")} {string.Join(", ", n)} — open Chrome login and type the CAPTCHA";
    }

    static bool Succeeded(TnRaw raw) =>
        raw.Ok && !StatusRules.IsNoDataPopup(raw.Popup) && StatusRules.ParseTnTime(raw.LastSeenText) is not null;

    readonly HashSet<string> notFoundOnce = [];
    async Task ResultAsync(int slot, string imei, TnPriority priority, TnRaw raw, int alive, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var state = store.Read();
        var trusted = trust.Trusted(slot, now);
        // A confirmation is the last gate before an Inactive event: even a trusted worker's session may have
        // broken since its last success, so its popup is believed only after a canary passes on this slot.
        var confirm = priority <= TnPriority.Confirm;
        // Any no-data popup classifies Inactive, so every popup from an untrusted worker is withheld.
        if (StatusRules.IsNoDataPopup(raw.Popup) && (confirm || !trusted))
        {
            // An expired TN session shows the same popup as a dead device: prove this worker on a healthy Active device first.
            var canary = state.Status.Values
                .Where(d => d.Imei != imei && d.Tn.Confirmed == Status.Active && !d.Tn.Suspected && state.Devices.Any(x => x.Imei == d.Imei))
                .OrderByDescending(d => d.Tn.LastDataAt ?? d.Tn.LastCheckedAt).FirstOrDefault()?.Imei;
            if (canary is null && !trusted)
            {
                queue.Request(imei, TnPriority.Confirm, now.AddSeconds(state.Settings.ConfirmDelaySeconds), avoidSlot: slot);
                log.LogWarning("No-data popup on untrusted TN worker {Slot} and no Active canary; reading withheld and re-queued.", slot + 1);
                return;
            }
            // With no Active device to use as canary, a trusted worker's confirmation falls back to its trust.
            if (canary is not null)
            {
                var accept = false;
                // ponytail: canary runs inline so it is pinned to this slot; TnQueue has no per-slot pinning.
                try { accept = await CanaryAsync(slot, await runner.CheckAsync(canary, slot, ct), alive, ct) && confirm; }
                finally { if (!accept) queue.Request(imei, TnPriority.Confirm, DateTimeOffset.UtcNow, avoidSlot: slot); }
                if (!accept) return;
                now = DateTimeOffset.UtcNow;
            }
        }
        if (Succeeded(raw)) trust.MarkSuccess(slot, now);
        if (raw.NotAuthenticated) SessionBroken(slot);
        await ReportAsync(slot, raw, alive, StatusRules.ClassifyTn(raw, state.Settings, now), ct);
        // Remember "TN has no such IMEI" so the dashboard can say so instead of a bare Unknown,
        // but only after two "not found" answers in a row: a slow TN once listed 18 registered devices as missing.
        var notOnTn = raw.Ok && raw.NotFound && !raw.NotAuthenticated;
        if (notOnTn)
        {
            lock (notFoundOnce) { if (notFoundOnce.Add(imei)) { notOnTn = false; queue.Request(imei, TnPriority.Confirm, now.AddSeconds(state.Settings.ConfirmDelaySeconds), avoidSlot: slot); } }
            if (!notOnTn) return;
        }
        else if (Succeeded(raw)) lock (notFoundOnce) notFoundOnce.Remove(imei);
        if (notOnTn != store.Read().NotOnTn.ContainsKey(imei) && (notOnTn || Succeeded(raw)))
            await store.UpdateAsync(s => { if (notOnTn) s.NotOnTn[imei] = now; else s.NotOnTn.Remove(imei); return 0; }, false, ct);
    }

    /// <summary>Records the canary result; true only when it proved this worker's session healthy.</summary>
    async Task<bool> CanaryAsync(int slot, TnRaw raw, int alive, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var bad = StatusRules.IsNoDataPopup(raw.Popup) || raw.NotAuthenticated;
        var good = !bad && Succeeded(raw);
        if (bad) SessionBroken(slot);
        else if (good) { trust.MarkSuccess(slot, now); trust.ClearBroken(slot); }
        // A reading from a worker just proven broken is recorded as Unknown so it cannot move state.
        await ReportAsync(slot, raw, alive, bad ? (Status.Unknown, null) : StatusRules.ClassifyTn(raw, store.Read().Settings, now), ct);
        return good;
    }

    Task ReportAsync(int slot, TnRaw raw, int alive, (Status Status, DateTimeOffset? LastDataAt) c, CancellationToken ct) =>
        monitor.OnReadingAsync(new Reading(raw.Imei, Server.Tn, c.Status, c.LastDataAt, DateTimeOffset.UtcNow,
            alive == 1 ? null : slot, StatusRules.IsNoDataPopup(raw.Popup), raw.Error, JsonSerializer.Serialize(raw, Web)), ct);
}
