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
    // Walking (with "Use TN's device list"): one helper per Chrome keeps the Vehicle List open and checks the devices on it.
    readonly ITnWalk?[] walks = new ITnWalk?[Slots];
    readonly IReadOnlyList<string>[] pageImeis = Enumerable.Repeat<IReadOnlyList<string>>([], Slots).ToArray();
    readonly int[] walkPage = Enumerable.Range(0, Slots).ToArray(); // each Chrome starts on a different page
    readonly bool[] needOpen = Enumerable.Repeat(true, Slots).ToArray();
    readonly int[] walkFails = new int[Slots];
    readonly DateTimeOffset[] searchUntil = new DateTimeOffset[Slots];
    readonly bool[] lastWasWalk = new bool[Slots];
    /// <summary>Of ten Chromes two take the urgent work (confirmations, canaries, changed devices) by search first.</summary>
    public static int SearchSlots(int workers) => Math.Max(1, workers / 5);
    /// <summary>Three failures in a row and a Chrome goes back to searching for an hour.</summary>
    public static string ModeAfter(int walkFailures) => walkFailures >= 3 ? "search" : "walk";
    /// <summary>At least 1 s between devices; 5 s while over 20% of the TN checks of the last 5 minutes failed.</summary>
    public static int GapSeconds(int checks, int failed) => checks >= 10 && failed * 5 > checks ? 5 : 1;

    async Task ReleaseWalkAsync(int slot)
    {
        if (walks[slot] is not { } w) return;
        walks[slot] = null;
        needOpen[slot] = true;
        try { await w.DisposeAsync(); } catch (Exception e) { log.LogWarning(e, "TN worker {Slot}: closing the walk failed.", slot + 1); }
    }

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
            try { await ReleaseWalkAsync(slot); return await runner.KeepAliveAsync(slot, ct) == TnPage.In; }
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
            try { await ReleaseWalkAsync(slot); return await work(slot); }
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
                    var (checks, failed) = ReadingStats.Shared.Counts(Server.Tn, DateTimeOffset.UtcNow.AddMinutes(-5));
                    await Task.Delay(TimeSpan.FromSeconds(lastWasWalk[slot] ? GapSeconds(checks, failed) : 5), ct); // gap after each TN check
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
            var imeis = (IReadOnlyList<string>)[.. state.Devices.Where(d => !d.OffTn && !d.Untagged).Select(d => d.Imei)];
            Func<string, DateTimeOffset?> last = i => state.Status.TryGetValue(i, out var d) ? d.Tn.LastCheckedAt : null;
            var recheck = TimeSpan.FromSeconds(state.Settings.TnMinRecheckSeconds);
            var walking = state.Settings.UseTnList && now >= searchUntil[slot];
            // Walking: the urgent kinds go by search on the search slots; everything else is walked; the devices no walked page
            // held are finished by search, so a round always ends.
            var work = !walking ? queue.Take(slot, alive, now, imeis, last, recheck)
                : slot < SearchSlots(Workers.Count(state.Settings)) ? queue.Take(slot, alive, now, imeis, last, recheck, TnPriority.ApmChanged) : null;
            ITnWalk? walk = null;
            if (work is null && walking && SomethingDue(imeis, last, now, recheck)) (work, walk) = await NextOnPageAsync(slot, alive, now, last, recheck, ct);
            if (work is null && walking && SomethingDue(imeis, last, now, recheck)) work = queue.Take(slot, alive, now, imeis, last, recheck);
            if (work is null) return false;
            lastWasWalk[slot] = walk is not null;
            try
            {
                TnRaw raw;
                if (walk is not null) raw = await WalkCheckAsync(slot, walk, work.Imei, ct);
                else
                {
                    await ReleaseWalkAsync(slot);
                    raw = await runner.CheckAsync(work.Imei, slot, ct);
                }
                // A frozen TN tab: the port answers but Playwright can never attach. Two in a row -> replace the tab.
                // "frozen tab": Chrome lists TN tabs Playwright cannot attach (tn_check no longer stacks new tabs on them).
                if (walk is not null) { }
                else if (raw.Error?.Contains("frozen tab", StringComparison.Ordinal) == true) { attachFails[slot] = 0; trust.RepairFailed(slot); await ResetTabAsync(slot, ct); }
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

    static bool SomethingDue(IReadOnlyList<string> imeis, Func<string, DateTimeOffset?> last, DateTimeOffset now, TimeSpan recheck) =>
        imeis.Any(i => last(i) is not { } t || now - t >= recheck);

    /// <summary>The next due device on this Chrome's page, opening the next page when none is due (three pages at most).</summary>
    async Task<(TnWork?, ITnWalk?)> NextOnPageAsync(int slot, int alive, DateTimeOffset now, Func<string, DateTimeOffset?> last, TimeSpan recheck, CancellationToken ct)
    {
        for (var opened = 0; opened < 3; opened++)
        {
            var w = walks[slot] ??= await runner.OpenWalkAsync(slot, ct);
            if (needOpen[slot])
            {
                var page = await w.OpenAsync(walkPage[slot], ct);
                if (page is null) { await WalkFailedAsync(slot, "could not list the TN page"); return (null, null); }
                var untagged = store.Read().Devices.Where(d => d.Untagged).Select(d => d.Imei).ToHashSet();
                pageImeis[slot] = [.. page.Imeis.Where(i => !untagged.Contains(i))];
                walkPage[slot] = page.Page;
                needOpen[slot] = false;
            }
            if (queue.TakeFrom(slot, alive, now, pageImeis[slot], last, recheck) is { } work) return (work, w);
            walkPage[slot]++; // nothing due on this page: another, which TN lists in another order
            needOpen[slot] = true;
        }
        return (null, null);
    }

    async Task<TnRaw> WalkCheckAsync(int slot, ITnWalk walk, string imei, CancellationToken ct)
    {
        var raw = await walk.CheckAsync(imei, ct);
        if (raw.Ok) { walkFails[slot] = 0; return raw; }
        await WalkFailedAsync(slot, raw.Error ?? "failed"); // the reading is still recorded: Unknown, never Inactive
        return raw;
    }

    async Task WalkFailedAsync(int slot, string why)
    {
        walkFails[slot]++;
        await ReleaseWalkAsync(slot); // a new helper and a fresh page next time
        if (ModeAfter(walkFails[slot]) != "search") return;
        walkFails[slot] = 0;
        searchUntil[slot] = DateTimeOffset.UtcNow.AddHours(1);
        log.LogWarning("TN worker {Slot}: walking failed 3 times in a row ({Why}); searching for an hour.", slot + 1, why);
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
            await ReleaseWalkAsync(slot);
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

    /// <summary>A worker (0-based) has just shown TN's login form and was working until now.</summary>
    public event Action<int>? LoggedOut;

    void SessionBroken(int slot)
    {
        lock (sessionGate)
        {
            if (!trust.Broken(slot))
                try { LoggedOut?.Invoke(slot); } catch (Exception e) { log.LogWarning(e, "TN worker {Slot}: the logout alert failed.", slot + 1); }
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
                await ReleaseWalkAsync(slot); // the canary is a search on this Chrome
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
