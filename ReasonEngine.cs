namespace ApmIa;

public sealed record Evidence(Transition Transition, Status OtherStatus, DateTimeOffset? OtherSince,
    IReadOnlyList<PacketInfo> Before, IReadOnlyList<PacketInfo> After, bool ApmLogsOk);

public static class Reasons
{
    public const string ForwardingToTn = "Data reaching APM but not TN — forwarding problem between APM and TN, not the device";
    public const string MainPowerOff = "Main power disconnected";
    public const string Tamper = "Device tampered or box opened";
    public const string BatteryDrained = "Backup battery drained after power cut";
    public const string WeakNetwork = "Poor network coverage";
    public const string Parked = "Vehicle parked with ignition off; device may be sleeping";
    public const string StoppedNoClue = "Device stopped sending; no cause visible in the last logs";
    public const string NoLogs = "No logs in APM for this period; cannot determine";
    public const string ForwardingResumed = "Forwarding to TN resumed";
    public const string Restarted = "Device restarted / reconnected";
    public const string PowerRestored = "Main power restored";
    public const string Backlog = "Stored data uploaded after network came back";
    public const string Started = "Vehicle started";
    public const string NetworkRecovered = "Network recovered";
    public const string ResumedNoClue = "Device resumed sending; no cause visible in the logs";
}

public static class ReasonEngine
{
    const int Window = 5;

    public static ReasonResult Explain(Evidence e, MonitorSettings s)
    {
        var tn = e.Transition.Server == Server.Tn;
        var matched = new List<(string Reason, IEnumerable<PacketInfo> Used)>();
        void Try(string reason, IEnumerable<PacketInfo>? used) { if (used is not null) matched.Add((reason, used)); }
        string fallback;

        if (e.Transition.To == Status.Inactive)
        {
            var last = e.Before.TakeLast(Window).ToList();
            var pvts = last.Where(p => p.Pvt is not null).ToList();
            Try(Reasons.ForwardingToTn, tn && e.OtherStatus == Status.Active && e.After.Count > 0 ? [] : null);
            Try(Reasons.MainPowerOff, Any(last.Where(p => p.Pvt?.MainPowerConnected == false || p.AlertIds.Contains("03"))));
            Try(Reasons.Tamper, Any(last.Where(p => p.AlertIds.Contains("09") || p.AlertIds.Contains("16"))));
            var lp = last.LastOrDefault();
            Try(Reasons.BatteryDrained, lp?.Pvt is { MainPowerConnected: false, BatteryVoltage: { } bv } && bv < s.BatteryLowVolts ? [lp] : null);
            Try(Reasons.WeakNetwork, Any(pvts.TakeLast(3).Where(p => p.Pvt!.Gsm < s.GsmWeakBelow)));
            var lv = pvts.LastOrDefault();
            Try(Reasons.Parked, lv?.Pvt is { Ignition: false, Speed: <= 0.5, MainPowerConnected: not false } ? [lv] : null);
            fallback = e.Before.Count == 0 ? Reasons.NoLogs : Reasons.StoppedNoClue;
        }
        else
        {
            var first = e.After.Take(Window).ToList();
            var b = e.Before.LastOrDefault(p => p.Pvt is not null);
            var a = first.FirstOrDefault(p => p.Pvt is not null);
            Try(Reasons.ForwardingResumed, tn && e.OtherStatus == Status.Active && e.OtherSince <= e.Transition.PreviousSince ? [] : null);
            Try(Reasons.Restarted, Any(first.Where(p => p.PacketType is "LGN" or "LOGIN")));
            Try(Reasons.PowerRestored, Any(first.Where(p => p.AlertIds.Contains("06"))) ??
                (b?.Pvt?.MainPowerConnected == false && a?.Pvt?.MainPowerConnected == true ? [b, a] : null));
            var stale = e.After.Where(p => p.Pvt?.DeviceTime is { } d && p.LogAt - d >= TimeSpan.FromMinutes(10)).ToList();
            Try(Reasons.Backlog, stale.Count >= 10 ? stale : null);
            Try(Reasons.Started, Any(first.Where(p => p.AlertIds.Contains("07"))) ??
                (b?.Pvt?.Ignition == false && a?.Pvt?.Ignition == true ? [b, a] : null));
            Try(Reasons.NetworkRecovered, b?.Pvt?.Gsm < s.GsmWeakBelow && a?.Pvt?.Gsm >= s.GsmWeakBelow ? [b, a] : null);
            fallback = Reasons.ResumedNoClue;
        }

        if (matched.Count == 0) return new ReasonResult(fallback, [], []);
        return new ReasonResult(matched[0].Reason, [.. matched.Skip(1).Select(m => m.Reason)],
            [.. matched.SelectMany(m => m.Used).Select(p => p.Raw).Distinct()]);
    }

    static List<PacketInfo>? Any(IEnumerable<PacketInfo> q) { var l = q.ToList(); return l.Count > 0 ? l : null; }
}
