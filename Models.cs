namespace ApmIa;

public enum Server { Tn, Apm }
public enum Status { Unknown, Active, Inactive }
public sealed record Device(string Imei, string Vehicle, DateTimeOffset AddedAt);
public sealed record ServerState(Status Confirmed, DateTimeOffset? Since, DateTimeOffset? LastDataAt,
    DateTimeOffset? LastCheckedAt, Status LastReading, bool Suspected, int? SuspectSlot, DateTimeOffset? SuspectedAt)
{ public static ServerState New() => new(Status.Unknown, null, null, null, Status.Unknown, false, null, null); }
public sealed record DeviceState(string Imei, ServerState Tn, ServerState Apm)
{ public static DeviceState New(string imei) => new(imei, ServerState.New(), ServerState.New()); }
/// <summary>Latest device details from an APM packet: CSQ, main/internal battery volts, SIM operator, firmware.</summary>
public sealed record DeviceInfo(DateTimeOffset At, int? Csq, double? MainVolts, double? BatteryVolts, string? Sim, string? Firmware, bool? GpsFix = null,
    int? Sats = null, DateTimeOffset? BatteryLowSince = null, DateTimeOffset? OtaAt = null);
public sealed record Reading(string Imei, Server Server, Status Status, DateTimeOffset? LastDataAt,
    DateTimeOffset CheckedAt, int? WorkerSlot, bool Popup, string? Error, string? Raw);
public sealed record MonitorSettings(double TnCutoffHours = 2, double ApmCutoffHours = 2,
    int ApmIntervalSeconds = 300, int TnMinRecheckSeconds = 300, int ConfirmDelaySeconds = 120,
    int GsmWeakBelow = 10, double BatteryLowVolts = 3.6, bool AutoStart = true, bool Sound = true, int WorkerCount = 10,
    int CatOfflineDays = 10, double CatBatteryHours = 6, int CatFlapCount = 2, int CatCsqBelow = 12, int CatSatsBelow = 7, double CatMainVoltsBelow = 10);
/// <summary>Chrome TN workers: ports 9323.. one per slot. Arrays are sized for Max; only the first Count are used.</summary>
public static class Workers
{
    public const int Max = 15;
    public static int Count(MonitorSettings s) => Math.Clamp(s.WorkerCount, 1, Max);
}
public sealed record Transition(string Imei, Server Server, Status To, DateTimeOffset LastDataAt,
    string LastDataSource /* "tn" | "apm" | "detected" */, DateTimeOffset DetectedAt,
    DateTimeOffset ConfirmedAt, DateTimeOffset? PreviousSince);
/// <summary>One checked fact about the device at the change, with its value; Problem marks the likely issue.</summary>
public sealed record Finding(string Item, string Value, bool Problem);
public sealed record ReasonResult(string Primary, string[] Supporting, string[] EvidenceLines);
public sealed record MonitorEvent(string Id, string Imei, string Vehicle, Server Server, Status Direction,
    DateTimeOffset LastDataAt, string LastDataSource, DateTimeOffset DetectedAt, DateTimeOffset ConfirmedAt,
    DateTimeOffset? PreviousStatusSince, TimeSpan? DurationOfPreviousState, string PrimaryReason,
    string[] SupportingReasons, string EvidenceFile, Finding[]? Findings = null);
public sealed class AppState
{
    public List<Device> Devices { get; set; } = [];
    public Dictionary<string, DeviceState> Status { get; set; } = [];
    public MonitorSettings Settings { get; set; } = new();
    public Dictionary<string, DeviceInfo> Info { get; set; } = [];
    /// <summary>IMEIs TN's vehicle list does not contain, with when TN last said so. Cleared on any real TN reading.</summary>
    public Dictionary<string, DateTimeOffset> NotOnTn { get; set; } = [];
    /// <summary>Open category periods per IMEI (code -> since, evidence). History is in data/categories.</summary>
    public Dictionary<string, Dictionary<string, CategoryPeriod>> Categories { get; set; } = [];
    public bool Running { get; set; }
    public DateTimeOffset? RunningSince { get; set; }
}
public sealed record Result<T>(T? Value, string? Error)
{
    public bool IsSuccess => Error is null;
    public static Result<T> Ok(T value) => new(value, null);
    public static Result<T> Fail(string error) => new(default, error);
}
