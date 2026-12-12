namespace ApmIa;

public interface IApmEvidenceSource
{
    Task<ApmResult> GetAsync(string imei, DateTimeOffset from, DateTimeOffset to, bool includeLogs, CancellationToken ct);
}

/// <summary>Fetches the APM log window around a transition and splits it for ReasonEngine.</summary>
public sealed class EvidenceCollector(IApmEvidenceSource apm)
{
    public async Task<(Evidence Evidence, ApmResult Window, DateTimeOffset From, DateTimeOffset To)> CollectAsync(
        Transition t, DeviceState state, DateTimeOffset now, CancellationToken ct)
    {
        var inactive = t.To == Status.Inactive;
        var split = inactive ? t.LastDataAt : t.PreviousSince ?? t.DetectedAt;
        var from = inactive ? split.AddHours(-2) : split.AddMinutes(-30);
        ApmResult window;
        // Any failure (including shutdown) still yields an event: the caller records NoLogs.
        try { window = await apm.GetAsync(t.Imei, from, now, true, ct); }
        catch (Exception e) { window = new(false, null, $"APM log fetch failed: {e.GetType().Name}.", null, []); }
        var packets = window.Logs.OrderBy(l => l.LogAt).Select(l => Ais140.ToPacket(l.LogAt, l.Data)).ToList();
        var other = t.Server == Server.Tn ? state.Apm : state.Tn;
        var evidence = new Evidence(t, other.Confirmed, other.Since,
            [.. packets.Where(p => p.LogAt <= split)], [.. packets.Where(p => p.LogAt > split)], window.Ok);
        return (evidence, window, from, now);
    }
}
