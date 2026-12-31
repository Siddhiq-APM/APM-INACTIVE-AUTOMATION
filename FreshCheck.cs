using System.Collections.Concurrent;

namespace ApmIa;

public sealed record CheckProgress(string Id, string Imei, string Stage, FreshCheckResult? Result, string? Error);

/// <summary>A fresh look at one device for the person following it up: APM now, TN at the front of the queue (two at a time at most).
/// The readings go into the normal history. Categories are worked out on the spot (no two-pass wait). A TN that does not answer is Unknown, never Inactive.</summary>
public sealed class FreshCheckService(IApmEvidenceSource apm, IReadingSink sink, TnQueue queue, StateStore store, JournalStore journal, TimeSpan? tnWait = null)
{
    static readonly TimeSpan Gap = TimeSpan.FromSeconds(60);
    readonly TimeSpan wait = tnWait ?? TimeSpan.FromMinutes(3);
    readonly ConcurrentDictionary<string, CheckProgress> checks = new();
    readonly ConcurrentDictionary<string, FreshCheckResult> latest = new();
    readonly ConcurrentDictionary<(long, string), DateTimeOffset> started = new();

    public FreshCheckResult? Latest(string imei) => latest.GetValueOrDefault(imei);
    public CheckProgress? Progress(string id) => checks.GetValueOrDefault(id);

    /// <summary>Starts a check and returns its id at once. One per device per person per 60 seconds.</summary>
    public string Start(Session by, string imei, DateTimeOffset now)
    {
        var key = (by.UserId, imei);
        lock (started)
        {
            if (started.TryGetValue(key, out var last) && now - last < Gap) throw new ClaimRefused("You just checked this device. Wait a minute.");
            started[key] = now;
        }
        var id = Guid.NewGuid().ToString("N");
        checks[id] = new(id, imei, "starting", null, null);
        if (checks.Count > 200) foreach (var old in checks.Values.Where(c => c.Result is not null || c.Error is not null).Take(100)) checks.TryRemove(old.Id, out _);
        _ = Task.Run(async () =>
        {
            try { var r = await RunAsync(by, imei, CancellationToken.None, id); checks[id] = new(id, imei, "done", r, null); }
            catch (Exception e) { checks[id] = new(id, imei, "failed", null, e.GetType().Name); }
        });
        return id;
    }

    void Stage(string? id, string imei, string stage) { if (id is not null) checks[id] = new(id, imei, stage, null, null); }

    public async Task<FreshCheckResult> RunAsync(Session by, string imei, CancellationToken ct, string? checkId = null)
    {
        var begun = DateTimeOffset.UtcNow;
        var s0 = store.Read();
        var before = s0.Categories.TryGetValue(imei, out var open) ? open.Keys.ToList() : [];
        var settings = s0.Settings;

        Stage(checkId, imei, "APM");
        var a = await apm.GetAsync(imei, begun.AddHours(-3), begun.AddMinutes(1), true, ct);
        var apmNow = a.Ok ? StatusRules.ClassifyApm(a.LatestDataAt, settings, begun) : Status.Unknown;
        await sink.OnReadingAsync(a.Ok
            ? new Reading(imei, Server.Apm, apmNow, a.LatestDataAt, begun, null, false, null, null)
            : new Reading(imei, Server.Apm, Status.Unknown, null, begun, null, false, a.Error, null), ct);

        // The fresh power, battery, signal and GPS are kept, so Device data shows what Check now just read (the monitor's own pass may be hours behind on a big list).
        if (a.Ok && a.Live is not null) await store.UpdateAsync(s => { if (s.Devices.Any(d => d.Imei == imei)) s.SetLive(imei, a.Live); return 0; }, false, ct);
        // The firmware version rides in the position packet: keep the newest one APM just returned, or Device data shows the version from the last long pass (a device updated to 1.6.4 stayed at 1.6.2).
        if (a.Ok && a.Logs.Select(l => Ais140.Info(l.LogAt, l.Data)).FirstOrDefault(p => p is not null) is { } pkt)
            await store.UpdateAsync(s => { if (s.Devices.Any(d => d.Imei == imei) && (s.Info.GetValueOrDefault(imei) is not { } h || pkt.At > h.At)) s.Info[imei] = Categories.Track(s.Latest(imei), pkt, false, s.Settings); return 0; }, false, ct);
        var apmDone = DateTimeOffset.UtcNow; int? queuedFor = null;
        queue.Request(imei, TnPriority.Followup, begun);
        var until = DateTime.UtcNow + wait; var tnNow = Status.Unknown; var tnState = "failed";
        while (DateTime.UtcNow < until)
        {
            ct.ThrowIfCancellationRequested();
            var tn = store.Read().Status.GetValueOrDefault(imei)?.Tn;
            if (tn?.LastCheckedAt is { } t && t >= begun)
            {
                if (tn.LastReading != Status.Unknown) { tnNow = tn.LastReading; tnState = "done"; }
                break;
            }
            var pos = queue.FollowupPosition(imei);
            if (pos == 0 && queuedFor is null) queuedFor = (int)(DateTimeOffset.UtcNow - apmDone).TotalSeconds; // it left the queue and a Chrome is on it
            Stage(checkId, imei, pos is > 0 ? $"TN queued {pos}" : "TN");
            await Task.Delay(100, ct);
        }
        if (tnState == "failed") queue.Cancel(imei, TnPriority.Followup);

        var s = store.Read();
        var st = s.Status.GetValueOrDefault(imei) ?? DeviceState.New(imei);
        st = st with { Tn = st.Tn with { Confirmed = tnNow, LastDataAt = tnNow == Status.Active ? st.Tn.LastDataAt : null }, Apm = st.Apm with { Confirmed = apmNow, LastDataAt = a.LatestDataAt ?? st.Apm.LastDataAt } };
        var today = JournalStore.IstDay(begun);
        var offline = (await journal.ReadEventsAsync(today.AddDays(-2), today, ct)).Count(e => e.Imei == imei && e.Direction == Status.Inactive && e.ConfirmedAt > begun.AddHours(-48));
        var now = Categories.Evaluate(st with { Untagged = s.Devices.Any(d => d.Imei == imei && d.Untagged) }, s.Latest(imei), s.NotOnTn.ContainsKey(imei) || s.Devices.Any(d => d.Imei == imei && d.OffTn), offline, s.Settings, begun, s.Info.ContainsKey(imei));
        var nowCodes = now.Keys.ToList();
        string? mainBefore = Categories.MainCategory(before), mainNow = Categories.MainCategory(nowCodes);
        var r = new FreshCheckResult(DateTimeOffset.UtcNow, tnNow, apmNow, before, nowCodes, mainBefore, mainNow, mainBefore != mainNow, tnState,
            begun, (int)(apmDone - begun).TotalSeconds, queuedFor ?? (int)(DateTimeOffset.UtcNow - apmDone).TotalSeconds, (int)(DateTimeOffset.UtcNow - apmDone).TotalSeconds, a.Ok ? SnapshotService.Take(a.Logs, true) : null,
            s.Status.GetValueOrDefault(imei)?.Tn.LastDataAt, st.Apm.LastDataAt);
        latest[imei] = r;
        await store.UpdateAsync(x => { if (x.Devices.Any(d => d.Imei == imei)) x.LastChecks[imei] = new(r.At, r.Tn, r.Apm, r.TnLastDataAt, r.ApmLastDataAt, r.TnState == "done", r.CategoriesNow); return 0; }, false, ct);
        return r;
    }
}
