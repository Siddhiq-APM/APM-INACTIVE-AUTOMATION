using System.Globalization;

namespace ApmIa;

/// <summary>An open category period: since when the device has matched it, and why it started.</summary>
public sealed record CategoryPeriod(string Code, DateTimeOffset Since, string Evidence);
/// <summary>One stored change: a category Started or Cleared at a time, with evidence. Since = when the period began.</summary>
/// <summary>Every open category at the end of one full TN pass (a "loop"); devices with none are left out.</summary>
public sealed record CategoryLoop(DateTimeOffset At, Dictionary<string, Dictionary<string, string>> Open)
{
    public static CategoryLoop Of(AppState s, DateTimeOffset at) => new(at, s.Devices
        .Where(d => s.Categories.GetValueOrDefault(d.Imei) is { Count: > 0 })
        .ToDictionary(d => d.Imei, d => s.Categories[d.Imei].Values.ToDictionary(p => p.Code, p => p.Evidence)));
}

public sealed record CategoryChange(string Imei, string Code, string Change, DateTimeOffset At, DateTimeOffset Since, string Evidence);

/// <summary>Categorization rules A1-B6 (docs/superpowers/specs/2026-12-13-device-categories-design.md).
/// A device carries every category it matches.</summary>
public static class Categories
{
    public static readonly (string Code, string Title)[] All =
    [
        ("A1", "APM live, TN not live"), ("A2", "Intermittent flapping"), ("A3", "Live on TN, APM not live"), ("B1", "Main power disconnected"),
        ("B2", "Internal battery not charging"), ("B3", "Weak signal / low GPS"), ("B4", "No data / logs on APM"),
        ("B5", "Sudden unexplained stoppage"), ("B6", "Long-term offline"), (Untagged, "Untagged (removed from SurakshaMitra)"),
    ];
    /// <summary>TN shows the device untagged: it carries this category alone and nothing checks it.</summary>
    public const string Untagged = "C1";
    /// <summary>The one category a device is followed up under, by the handover order.</summary>
    static readonly string[] MainOrder = [Untagged, "A1", "A2", "A3", "B4", "B1", "B2", "B3", "B6", "B5"];
    public static string? MainCategory(IEnumerable<string> codes) { var set = codes.ToHashSet(); return MainOrder.FirstOrDefault(set.Contains); }

    public static string Title(string code) => All.FirstOrDefault(c => c.Code == code).Title ?? code;
    /// <summary>B2: an internal battery at or below this while main power is on is "not charging".</summary>
    public const double BatteryNotChargingVolts = 3.5;

    static string Ist(DateTimeOffset t) => t.ToOffset(TimeSpan.FromHours(5.5)).ToString("dd MMM, hh:mm tt", CultureInfo.InvariantCulture) + " IST";
    static string V(double v) => v.ToString("0.##", CultureInfo.InvariantCulture) + " V";

    /// <summary>One line per category saying what Evaluate checks; a Cleared change says this rule is no longer met.</summary>
    public static string Rule(string code, MonitorSettings s) => code switch
    {
        "A1" => "APM live and TN not live (or TN does not list the IMEI)",
        "A3" => "live on TN but APM shows no live data (unknown or inactive): check by SMS that the device points to APM",
        "A2" => $"went offline {s.CatFlapCount} or more times in the last 48 h",
        "B1" => $"main power below {V(s.CatMainVoltsBelow)} in a packet within 6 h of APM's last data (any packet once APM stopped)",
        "B2" => $"main power on but internal battery at or below {V(BatteryNotChargingVolts)} and not charging for {s.CatBatteryHours.ToString("0.##", CultureInfo.InvariantCulture)} h",
        "B3" => $"APM stopped with CSQ below {s.CatCsqBelow} or fewer than {s.CatSatsBelow} satellites in the last packet",
        "B4" => "APM checked but has no packets or logs",
        "B5" => "both servers stopped, last packet showed normal power and signal, no OTA command in the 24 h before it",
        "B6" => $"no data on either server for more than {s.CatOfflineDays} days",
        Untagged => "TN's list shows the device untagged (removed from SurakshaMitra)",
        _ => code,
    };

    /// <summary>The categories a device matches right now, each with its evidence.</summary>
    public static Dictionary<string, string> Evaluate(DeviceState st, DeviceInfo? i, bool notOnTn, int offlineEvents24h,
        MonitorSettings s, DateTimeOffset now, bool hasPackets = true)
    {
        var c = new Dictionary<string, string>();
        if (st.Untagged) { c[Untagged] = "TN's list shows it untagged: removed from SurakshaMitra, not checked"; return c; }
        notOnTn |= st.TnGone;
        var box = CrossCounts.Box(notOnTn ? st with { TnGone = true } : st);
        bool tnLive = !notOnTn && st.Tn.Confirmed == Status.Active, apmLive = st.Apm.Confirmed == Status.Active;
        bool tnOff = st.Tn.Confirmed == Status.Inactive || notOnTn, apmOff = st.Apm.Confirmed == Status.Inactive;

        if (box == "apm-only") // A1; an IMEI TN does not list is not live on TN either
            c["A1"] = $"APM live (last data {Ist(st.Apm.LastDataAt ?? now)}); " + (notOnTn ? "TN does not list this IMEI (not registered on TN)"
                : $"TN last data {(st.Tn.LastDataAt is { } t ? Ist(t) : "never")}");
        // TN has it live: not an inactive device. If APM is not seeing it, the device may not point at APM (IP/port): check by SMS.
        if (box == "tn-only") // A3
            c["A3"] = $"TN live (last data {(st.Tn.LastDataAt is { } tl ? Ist(tl) : "now")}); APM " + (st.Apm.LastDataAt is { } al ? $"last data {Ist(al)}" : "has no data for it") + ": send the SMS command to check the device points to APM";
        if (offlineEvents24h >= s.CatFlapCount)
            c["A2"] = $"Went offline {offlineEvents24h} times in the last 48 h";

        // B1/B2 are power faults whether or not the device still reports (a power cut runs on battery for hours).
        // A device still reporting is judged only on a $PVT from the last 6 h: some send other packets for days without one.
        var power = i is not null && (apmOff || st.Apm.LastDataAt is not { } ad || ad - i.At <= TimeSpan.FromHours(6)) ? i : null;
        if (power is not null && i!.MainVolts is { } mv && mv < s.CatMainVoltsBelow)
            c["B1"] = $"Main power {V(mv)} in last packet ({Ist(i.At)})";
        if (power is not null && i!.BatteryLowSince is { } bl && i.At - bl >= TimeSpan.FromHours(s.CatBatteryHours))
            c["B2"] = $"Main power on but internal battery {(i.BatteryVolts is { } b ? V(b) : "low")}, not charging since {Ist(bl)}";
        if (apmOff && i is not null)
        {
            var weak = new List<string>();
            if (i.Csq is { } q && q < s.CatCsqBelow) weak.Add($"CSQ {q}");
            if (i.Sats is { } n && n < s.CatSatsBelow) weak.Add($"{n} satellites");
            if (weak.Count > 0) c["B3"] = string.Join(", ", weak) + $" in last packet ({Ist(i.At)})";
        }
        // B4: no packets to read. APM can still show a last-data time (sometimes a bare date) with no packets behind it.
        if (st.Apm.LastCheckedAt is not null && !apmLive && !tnLive && (i is null || !hasPackets)) // live on either server: not "no data" (APM live = A-side fine, TN live = A3)
            c["B4"] = st.Apm.LastDataAt is { } ld
                ? now - ld < TimeSpan.FromDays(3) ? $"APM Connect shows last data {Ist(ld)} but its logs hold no readable position packet yet"
                    : $"APM Connect shows last data {Ist(ld)} but has no packets or logs for it"
                : "APM Connect has no data, packets or logs for this device";
        if (apmOff && tnOff && i is not null && hasPackets && !c.ContainsKey("B1") && !c.ContainsKey("B2") && !c.ContainsKey("B3")
            && (i.OtaAt is null || i.OtaAt < i.At.AddHours(-24)))
            c["B5"] = $"Stopped on both servers; last packet ({Ist(i.At)}) showed normal power and signal, no OTA command";
        var newest = new[] { st.Tn.LastDataAt, st.Apm.LastDataAt }.Max();
        if (tnOff && apmOff && newest is { } nd && now - nd > TimeSpan.FromDays(s.CatOfflineDays))
            c["B6"] = $"No data on either server for {(int)(now - nd).TotalDays} days (last {Ist(nd)})";
        return c;
    }

    /// <summary>Categories read straight off the newest packet: when it no longer shows the fault they clear on the first pass, so a recovered device does not keep its category.</summary>
    public static readonly HashSet<string> ReadingBased = ["B1", "B2", "B3"];

    /// <summary>A1 and A3 are the two server statuses side by side, each already confirmed before it changed: they start and clear on the same pass.</summary>
    public static readonly HashSet<string> StatusBased = ["A1", "A3"];

    /// <summary>One pass: any other category starts only if this pass and the previous one both saw it, and clears only if
    /// neither did (no flicker). Returns the new open periods and the changes to store.</summary>
    public static (Dictionary<string, CategoryPeriod> Open, List<CategoryChange> Changes) Step(string imei,
        IReadOnlyDictionary<string, CategoryPeriod> open, IReadOnlyDictionary<string, string> now,
        IReadOnlyDictionary<string, string>? previous, Func<string, string> clearEvidence, DateTimeOffset at)
    {
        var next = new Dictionary<string, CategoryPeriod>(open);
        var changes = new List<CategoryChange>();
        foreach (var (code, evidence) in now)
            if (!next.ContainsKey(code) && (code == Untagged || StatusBased.Contains(code) || previous?.ContainsKey(code) == true))
            {
                next[code] = new(code, at, evidence);
                changes.Add(new(imei, code, "Started", at, at, evidence));
            }
        foreach (var p in open.Values)
            if (now.TryGetValue(p.Code, out var newer)) { if (newer != p.Evidence) next[p.Code] = p with { Evidence = newer }; } // still met: show today's evidence, not the first
            else if (now.ContainsKey(Untagged) || p.Code == Untagged || StatusBased.Contains(p.Code) || ReadingBased.Contains(p.Code) || previous?.ContainsKey(p.Code) != true) // a recovered reading clears at once; the others need two clean passes
            {
                next.Remove(p.Code);
                changes.Add(new(imei, p.Code, "Cleared", at, p.Since, clearEvidence(p.Code)));
            }
        return (next, changes);
    }

    /// <summary>Carries B2/B5 tracking from the previous packet into a newer one (packets fed oldest first).</summary>
    public static DeviceInfo Track(DeviceInfo? prior, DeviceInfo p, bool ota, MonitorSettings s)
    {
        DateTimeOffset? since = prior?.BatteryLowSince;
        if (p.MainVolts is { } mv && mv >= s.CatMainVoltsBelow && p.BatteryVolts is { } b && b <= BatteryNotChargingVolts) since ??= p.At;
        else if (p.BatteryVolts is not null || p.MainVolts is not null) since = null; // charging, or main power off
        return p with { BatteryLowSince = since, OtaAt = ota ? p.At : prior?.OtaAt };
    }

    public static string StatusLine(DeviceState st, DeviceInfo? i) =>
        $"TN {st.Tn.Confirmed}, APM {st.Apm.Confirmed}" + (i is null ? "" :
            $"; last packet power {(i.MainVolts is { } m ? V(m) : "—")}, CSQ {i.Csq?.ToString(CultureInfo.InvariantCulture) ?? "—"}, " +
            $"{i.Sats?.ToString(CultureInfo.InvariantCulture) ?? "—"} satellites, battery {(i.BatteryVolts is { } b ? V(b) : "—")}");
}

/// <summary>Re-evaluates every device's categories once a minute while monitoring runs, storing each start/clear.</summary>
public sealed record PassHealth(DateTimeOffset? LastPassAt, string? Error, int Devices, int Changes);

public sealed class CategoryService(IReadingSink monitor, StateStore store, JournalStore journal, ILogger<CategoryService> log, FollowupService? followups = null, WatchService? watches = null) : BackgroundService
{
    Dictionary<string, Dictionary<string, string>> previous = [];
    /// <summary>The latest pass's findings, so the UI can show a category seen once and awaiting its confirming pass.</summary>
    // ponytail: static for the one CategoryService in the process; pass it through DI if there are ever two.
    public static volatile Dictionary<string, Dictionary<string, string>> LastPass = [];
    /// <summary>How the last pass went, so a stuck category check shows on the monitor instead of leaving old categories in place unnoticed.</summary>
    public static volatile PassHealth Health = new(null, null, 0, 0);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(60), ct);
                if (monitor.Running) await PassAsync(DateTimeOffset.UtcNow, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception e) { log.LogWarning("Category pass failed: {Type} {Message}", e.GetType().Name, e.Message); }
        }
    }

    public async Task PassAsync(DateTimeOffset now, CancellationToken ct)
    {
        string? problem = null; // the first thing that went wrong this pass; the pass still finishes, so the categories never freeze on one bad file or device
        var s = store.Read();
        var today = JournalStore.IstDay(now);
        Dictionary<string, int> offline = [];
        try
        {
            offline = (await journal.ReadEventsAsync(today.AddDays(-2), today, ct))
                .Where(e => e.Direction == Status.Inactive && e.ConfirmedAt > now.AddHours(-48)) // handover: A2 = 3 offline events in 48 h
                .GroupBy(e => e.Imei).ToDictionary(g => g.Key, g => g.Count());
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        { problem = "events history unreadable: " + e.GetType().Name; log.LogWarning("Category pass: events history unreadable: {Type} {Message}", e.GetType().Name, e.Message); }
        var current = new Dictionary<string, Dictionary<string, string>>();
        var updates = new Dictionary<string, Dictionary<string, CategoryPeriod>>();
        var changes = new List<CategoryChange>();
        foreach (var d in s.Devices)
        {
            try
            {
                var st = s.StateOf(d);
                var info = s.Latest(d.Imei);
                var cur = Categories.Evaluate(st, info, s.NotOnTn.ContainsKey(d.Imei), offline.GetValueOrDefault(d.Imei), s.Settings, now, s.Info.ContainsKey(d.Imei));
                current[d.Imei] = cur;
                var open = s.Categories.GetValueOrDefault(d.Imei) ?? [];
                var (next, ch) = Categories.Step(d.Imei, open, cur, previous.GetValueOrDefault(d.Imei),
                    code => $"No longer met: {Categories.Rule(code, s.Settings)} · now: {Categories.StatusLine(st, info)}", now);
                if (ch.Count > 0 || next.Any(k => open.TryGetValue(k.Key, out var o) && o.Evidence != k.Value.Evidence)) updates[d.Imei] = next;
                changes.AddRange(ch);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            { problem ??= "one device could not be judged: " + e.GetType().Name; log.LogWarning("Category pass skipped one device: {Type} {Message}", e.GetType().Name, e.Message); }
        }
        previous = current;
        LastPass = current;
        if (updates.Count > 0)
        {
            // The state first: it is what the pages show. The history files are only a log of it.
            await store.UpdateAsync(x =>
            {
                foreach (var (imei, open) in updates)
                    if (x.Devices.Any(d => d.Imei == imei)) { if (open.Count == 0) x.Categories.Remove(imei); else x.Categories[imei] = open; }
                return 0;
            }, false, ct);
            foreach (var c in changes)
                try { await journal.AppendCategoryAsync(c, ct); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { problem ??= "history file not writable: " + e.GetType().Name; log.LogWarning("Category history not written: {Type} {Message}", e.GetType().Name, e.Message); break; }
        }
        Health = new(now, problem, s.Devices.Count, changes.Count);
        if (updates.Count == 0) return;
        if (followups is not null)
            try { followups.NoteFirstSeen(s.Categories.Where(k => k.Value.Count > 0).Select(k => (k.Key, k.Value.Values.Min(p => p.Since)))); }
            catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException) { log.LogWarning("First-seen dates skipped: {Type}", e.GetType().Name); }
        // Removed from SurakshaMitra: its follow-up closes and it leaves whoever holds it. Done once, when C1 starts.
        if (followups is not null)
            foreach (var ch in changes.Where(x => x.Change == "Started" && x.Code == Categories.Untagged))
                try { followups.CloseUntagged(ch.Imei, now); }
                catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or ClaimRefused or InvalidOperationException) { log.LogWarning("Untagged close skipped: {Type}", e.GetType().Name); }
        // A recovered device that gets any category while watched is a relapse.
        if (watches is not null)
            foreach (var ch in changes.Where(x => x.Change == "Started" && x.Code != Categories.Untagged))
                try { watches.OnCategory(ch.Imei, ch.Code, now); }
                catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or ClaimRefused or InvalidOperationException) { log.LogWarning("Watch check skipped: {Type}", e.GetType().Name); }
        // An open follow-up whose main category just changed keeps its ticks, gets the new steps and tells its owner.
        if (followups is not null)
            foreach (var imei in updates.Keys)
                try { followups.OnCategoryChange(imei, now); }
                catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or ClaimRefused or InvalidOperationException) { log.LogWarning("Follow-up category update skipped: {Type}", e.GetType().Name); }
    }
}
