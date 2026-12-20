namespace ApmIa;

public enum DeviceKind { Quicktel, Neoway }

/// <summary>Two device types, told apart by IMEI only: 8618500... is Neoway, everything else Quicktel (owner rule, 20 Dec 2026).</summary>
public static class DeviceType
{
    public static DeviceKind Of(string? imei) => (imei ?? "").Trim().StartsWith("8618500", StringComparison.Ordinal) ? DeviceKind.Neoway : DeviceKind.Quicktel;
    public static string Name(string? imei) => Of(imei).ToString();
}
