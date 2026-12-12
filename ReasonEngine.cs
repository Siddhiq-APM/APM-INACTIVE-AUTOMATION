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
            // The device is still sending to APM, so device-side causes (parked, power, signal) do not explain TN.
            if (matched.Count > 0) return new ReasonResult(Reasons.ForwardingToTn, [], []);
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

    static string Ist(DateTimeOffset t) => t.ToOffset(TimeSpan.FromHours(5.5)).ToString("dd MMM, hh:mm tt", System.Globalization.CultureInfo.InvariantCulture) + " IST";

    /// <summary>Exact checks with values: server side (TN vs APM), main power, CSQ, GPS fix, internal battery, ignition.
    /// Read from the last packet before going inactive, or the first packet after coming back.</summary>
    public static Finding[] Findings(Server server, Status to, IReadOnlyList<PacketInfo> before, IReadOnlyList<PacketInfo> after, MonitorSettings s,
        DateTimeOffset? offlineFrom = null, DateTimeOffset? offlineTo = null)
    {
        var f = new List<Finding>();
        // Coming back: what APM saw while this server had no data.
        if (to == Status.Active && offlineFrom is { } of && offlineTo is { } ot && ot > of)
        {
            var during = before.Concat(after).Where(p => p.LogAt > of && p.LogAt < ot).Select(p => p.LogAt).OrderBy(t => t).ToList();
            var edges = during.Prepend(of).Append(ot).ToList();
            var gaps = edges.Zip(edges.Skip(1)).Where(g => g.Second - g.First >= TimeSpan.FromMinutes(10)).ToList();
            string Clock(DateTimeOffset t) => t.ToOffset(TimeSpan.FromHours(5.5)).ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
            var gapText = string.Join(", ", gaps.Take(5).Select(g => $"{Clock(g.First)}–{Clock(g.Second)}")) + (gaps.Count > 5 ? $" (+{gaps.Count - 5} more)" : "");
            if (server == Server.Apm) { }
            else if (during.Count == 0)
                f.Add(new("APM during outage", "No packets on APM either. Device was off or had no network", true));
            else if (gaps.Count >= 2)
                f.Add(new("APM during outage", $"Device sent in bursts ({during.Count} packets), silent {gapText} IST. Sleep mode / ignition off; TN did not record the bursts", true));
            else
                f.Add(new("APM during outage", $"APM kept receiving ({during.Count} packets) while TN had none. TN server/forwarding issue, not the device", true));
            if (server == Server.Apm && gaps.Count > 0)
                f.Add(new("No data", $"APM silent {gapText} IST", true));
        }
        var inactive = to == Status.Inactive;
        if (before.Count == 0 && after.Count == 0) return [new("APM logs", "No packets in APM for this period", true)];
        if (server == Server.Tn && inactive)
            f.Add(after.Count > 0
                ? new("Server", $"TN not receiving, APM is live (last APM packet {Ist(after[^1].LogAt)}). TN server/forwarding issue, not the device", true)
                : new("Server", "APM also stopped receiving. Device or network side", false));
        else if (server == Server.Tn)
            f.Add(new("Server", "TN receiving again", false));
        var tail = inactive ? before.TakeLast(Window).ToList() : after.Take(Window).ToList();
        var pvt = (inactive ? before.LastOrDefault(p => p.Pvt is not null) : after.FirstOrDefault(p => p.Pvt is not null))
            ?? before.Concat(after).LastOrDefault(p => p.Pvt is not null);
        var last = inactive ? before.LastOrDefault() : after.FirstOrDefault();
        if (last is not null) f.Add(new(inactive ? "Last packet" : "First packet", $"{Ist(last.LogAt)} ({last.PacketType ?? "unknown"})", false));
        if (pvt?.Pvt is not { } p) { f.Add(new("Telemetry", "No location (PVT) packet in the window", true)); return [.. f]; }
        var powerAlert = inactive && tail.Any(x => x.AlertIds.Contains("03"));
        string V(double? v) => v is { } x ? $"{x:0.##} V" : "voltage not reported";
        f.Add(p.MainPowerConnected == false || powerAlert
            ? new("Main power", $"DISCONNECTED ({V(p.MainVoltage)})", true)
            : new("Main power", $"Connected ({V(p.MainVoltage)})", false));
        f.Add(p.Gsm is { } g
            ? new("Signal", g < s.GsmWeakBelow ? $"WEAK, CSQ {g} (below {s.GsmWeakBelow})" : $"CSQ {g}", g < s.GsmWeakBelow)
            : new("Signal", "CSQ not reported", false));
        f.Add(p.GpsFix == false ? new("GPS", "NOT FIXED", true) : new("GPS", p.GpsFix == true ? "Fixed" : "not reported", false));
        f.Add(p.BatteryVoltage is { } b
            ? new("Internal battery", b < s.BatteryLowVolts ? $"LOW {b:0.##} V (below {s.BatteryLowVolts} V)" : $"{b:0.##} V", b < s.BatteryLowVolts)
            : new("Internal battery", "not reported", false));
        if (p.Ignition is { } ig) f.Add(new("Ignition", ig ? "On" : "Off", false));
        if (tail.Any(x => x.AlertIds.Contains("09") || x.AlertIds.Contains("16"))) f.Add(new("Tamper", "Box opened / tamper alert", true));
        // Problems first, so the issue reads first.
        return [.. f.Where(x => x.Problem), .. f.Where(x => !x.Problem)];
    }

    /// <summary>Same split as EvidenceCollector, for events recorded before findings existed.</summary>
    public static Finding[] FindingsFromPackets(MonitorEvent e, IEnumerable<PacketInfo> packets, MonitorSettings s)
    {
        var split = e.Direction == Status.Inactive ? e.LastDataAt : e.PreviousStatusSince ?? e.DetectedAt;
        var all = packets.OrderBy(p => p.LogAt).ToList();
        return Findings(e.Server, e.Direction, [.. all.Where(p => p.LogAt <= split)], [.. all.Where(p => p.LogAt > split)], s,
            e.PreviousStatusSince, e.LastDataAt);
    }

    static List<PacketInfo>? Any(IEnumerable<PacketInfo> q) { var l = q.ToList(); return l.Count > 0 ? l : null; }
}
