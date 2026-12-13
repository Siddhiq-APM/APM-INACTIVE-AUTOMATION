using System.Globalization;
using System.Text.RegularExpressions;

namespace ApmIa;

public sealed record PvtTelemetry(DateTimeOffset? DeviceTime, bool? GpsFix, double? Speed, bool? Ignition,
    bool? MainPowerConnected, double? MainVoltage, double? BatteryVoltage, int? Gsm, string? Tamper);
public sealed record PacketInfo(DateTimeOffset LogAt, string Raw, string? PacketType, PvtTelemetry? Pvt, string[] AlertIds);

// Port of APM-DIMS check_device.py AIS-140 helpers. Only explicit alert ids/codes/names count;
// numbers elsewhere in a raw packet (coordinates, IMEIs, dates) are never alarms.
public static class Ais140
{
    static readonly (string Id, string[] Codes, string[] Phrases)[] Alerts =
    [
        ("03", ["BD"], ["main battery disconnect"]),
        ("04", ["BL"], ["low battery"]),
        ("05", ["BC"], ["low battery removed", "charged again", "battery recovered"]),
        ("06", ["BR"], ["main battery reconnect"]),
        ("07", ["IN"], ["ignition on"]),
        ("08", ["IF"], ["ignition off"]),
        ("09", ["TA", "DT"], ["gps box opened", "box opened"]),
        ("10", ["EA"], ["emergency state on", "emergency button"]),
        ("11", ["EO"], ["emergency state off", "emergency cleared"]),
        ("12", ["CFG", "PC", "OT"], ["parameter change", "over-the-air", "ota parameter"]),
        ("13", ["HB"], ["harsh braking"]),
        ("14", ["HA"], ["harsh acceleration"]),
        ("15", ["RT"], ["rash turning"]),
        ("16", ["TA", "DT"], ["device tampered", "tampering", "wire cut"]),
        ("17", ["GI"], ["geofence in"]),
        ("18", ["GO"], ["geofence out"]),
        ("19", ["TILT", "CO"], ["collision alert", "collision detected"]),
        ("20", ["OS"], ["overspeed", "over speed"]),
    ];

    public static PvtTelemetry? ParsePvt(string packet)
    {
        var v = (packet ?? "").Trim().TrimEnd('\\').TrimEnd('*').Split(',');
        if (v.Length < 29 || !v[0].Trim().Equals("$PVT", StringComparison.OrdinalIgnoreCase)) return null;
        double? Num(int i) => double.TryParse(v[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
        bool? Flag(int i) => v[i].Trim() == "1" ? true : v[i].Trim() == "0" ? false : null;
        DateTimeOffset? dt = DateTimeOffset.TryParseExact(v[9].Trim() + v[10].Trim(), "ddMMyyyyHHmmss",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;
        var tamper = v[27].Trim();
        return new PvtTelemetry(dt, Flag(8), Num(15), Flag(22), Flag(23), Num(24), Num(25),
            Num(28) is { } g ? (int)g : null, tamper.Length == 0 ? null : tamper);
    }

    /// <summary>AIS-140 PVT: [2] firmware, [21] network operator, [24] main volts, [25] internal battery volts, [28] GSM CSQ.
    /// Some firmware shifts the operator one field right, so the first non-numeric of [21]/[22] is taken.</summary>
    public static DeviceInfo? Info(DateTimeOffset logAt, string packet)
    {
        var v = (packet ?? "").Trim().TrimEnd('\\').TrimEnd('*').Split(',');
        if (v.Length < 29 || !v[0].Trim().Equals("$PVT", StringComparison.OrdinalIgnoreCase)) return null;
        double? Num(int i) => double.TryParse(v[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
        string? Text(int i) => v[i].Trim() is { Length: > 0 } t ? t : null;
        var sim = new[] { 21, 22 }.Select(Text).FirstOrDefault(t => t is not null && !double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out _));
        var fix = v[8].Trim() == "1" ? true : v[8].Trim() == "0" ? false : (bool?)null;
        // [17] satellites in view (B3: weak GPS).
        return new DeviceInfo(logAt, Num(28) is { } g ? (int)g : null, Num(24), Num(25), sim, Text(2), fix, Num(17) is { } n ? (int)n : null);
    }

    public static string[] AlertIds(string raw)
    {
        raw ??= "";
        var lowered = raw.ToLowerInvariant();
        var ids = new List<string>();
        foreach (var (id, codes, phrases) in Alerts)
        {
            var n = int.Parse(id);
            var explicitId = Regex.IsMatch(raw, $@"\balert(?:\s*(?:id|type))?\s*[:=#-]?\s*0?{n}\b", RegexOptions.IgnoreCase);
            var named = phrases.Any(lowered.Contains);
            var coded = codes.Any(c => Regex.IsMatch(raw, $@"\b{Regex.Escape(c)}\s*(?:[:/#-]\s*)0?{n}\b", RegexOptions.IgnoreCase));
            var ambiguous = id is "09" or "16" && !(explicitId || named);
            if ((explicitId || named || coded) && !ambiguous) ids.Add(id);
        }
        return [.. ids];
    }

    public static PacketInfo ToPacket(DateTimeOffset logAt, string raw)
    {
        var head = (raw ?? "").Trim().Split(',', 2)[0];
        var type = Regex.IsMatch(head, @"^\$[A-Za-z0-9]+$") ? head[1..].ToUpperInvariant() : null;
        return new PacketInfo(logAt, raw ?? "", type, ParsePvt(raw ?? ""), AlertIds(raw ?? ""));
    }
}
