namespace ApmIa;

public enum Server { Tn, Apm }
public enum Status { Unknown, Active, Inactive }
/// <summary>TnMissed counts complete reads of TN's own list that did not contain the device, in a row; TN details are
/// filled from that list (owner, address and mobile are never read).</summary>
public sealed record Device(string Imei, string Vehicle, DateTimeOffset AddedAt, string Chassis = "", string Rto = "",
    string Class = "", string TnStatus = "", string Franchisee = "", int TnMissed = 0)
{
    public bool OffTn => TnMissed >= 2;
    /// <summary>TN's list has contained it: an uploaded device TN never listed is "Not on TN", not "gone".</summary>
    public bool ListedByTn => TnStatus.Length > 0;
}
public sealed record ServerState(Status Confirmed, DateTimeOffset? Since, DateTimeOffset? LastDataAt,
    DateTimeOffset? LastCheckedAt, Status LastReading, bool Suspected, int? SuspectSlot, DateTimeOffset? SuspectedAt)
{ public static ServerState New() => new(Status.Unknown, null, null, null, Status.Unknown, false, null, null); }
public sealed record DeviceState(string Imei, ServerState Tn, ServerState Apm)
{ public static DeviceState New(string imei) => new(imei, ServerState.New(), ServerState.New()); }
/// <summary>Latest device details from an APM packet: CSQ, main/internal battery volts, SIM operator, firmware.</summary>
public sealed record DeviceInfo(DateTimeOffset At, int? Csq, double? MainVolts, double? BatteryVolts, string? Sim, string? Firmware, bool? GpsFix = null,
    int? Sats = null, DateTimeOffset? BatteryLowSince = null, DateTimeOffset? OtaAt = null,
    bool? Ignition = null, double? Speed = null, string? VehicleStatus = null);
public sealed record Reading(string Imei, Server Server, Status Status, DateTimeOffset? LastDataAt,
    DateTimeOffset CheckedAt, int? WorkerSlot, bool Popup, string? Error, string? Raw);
public sealed record MonitorSettings(double TnCutoffHours = 2, double ApmCutoffHours = 2,
    int ApmIntervalSeconds = 300, int TnMinRecheckSeconds = 300, int ConfirmDelaySeconds = 120,
    int GsmWeakBelow = 10, double BatteryLowVolts = 3.6, bool AutoStart = true, bool Sound = true, int WorkerCount = 10,
    int CatOfflineDays = 10, double CatBatteryHours = 6, int CatFlapCount = 3, int CatCsqBelow = 12, int CatSatsBelow = 7, double CatMainVoltsBelow = 10,
    bool UseTnList = false, string FirmwareNeoway = "1.6.3", string FirmwareQuicktel = "1.6.2", string FotaFileNeoway = "", string FotaFileQuicktel = "", string FotaHost = "", int FotaPort = 21, string MotaFileNeoway = "", string MotaFileQuicktel = "",
    string SimMakeUrl = "http://78.46.190.117:50001/api/sim/simmake/", string FotaFilesBySimMake = "IDEMIA3P=FV_TN1_1.6.4_ID3.bin\nGND=FV_TN1_1.6.4_GND.bin");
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
/// <summary>One server's row of live monitor tiles (15 Dec): its own states and today's events only.</summary>
public sealed record ServerCounts(int Active, int Inactive, int Unknown, int OfflineToday, int OnlineToday)
{
    public static ServerCounts Of(IReadOnlyList<DeviceState> states, IEnumerable<MonitorEvent> today, Server server)
    {
        int Is(Status x) => states.Count(d => (server == Server.Tn ? d.Tn : d.Apm).Confirmed == x);
        var mine = today.Where(e => e.Server == server).ToList();
        int Went(Status d) => mine.Where(e => e.Direction == d).Select(e => e.Imei).Distinct().Count();
        return new(Is(Status.Active), Is(Status.Inactive), Is(Status.Unknown), Went(Status.Inactive), Went(Status.Active));
    }

    /// <summary>Devices-page filters for one server's status ("tn-inactive", "apm-unknown", ...); null when the filter is not one of these.</summary>
    public static bool? Matches(string filter, DeviceState d)
    {
        var parts = filter.Split('-');
        if (parts.Length != 2) return null;
        var side = parts[0] switch { "tn" => d.Tn, "apm" => d.Apm, _ => null };
        Status? want = parts[1] switch { "active" => Status.Active, "inactive" => Status.Inactive, "unknown" => Status.Unknown, _ => null };
        return side is null || want is null ? null : side.Confirmed == want;
    }
}
/// <summary>The "Both servers" row of the live monitor: every device in exactly one box, from its TN and APM status together.</summary>
public sealed record CrossCounts(int Both, int ApmOnly, int TnOnly, int Neither, int Unclear)
{
    public static readonly string[] Filters = ["both-live", "apm-only", "tn-only", "neither", "unclear"];

    /// <summary>Which box a device is in: live on both; live on APM only (TN inactive or unknown, category A1); live on TN only (APM inactive or unknown, A3);
    /// not live on either (both inactive); everything else has an unknown side and no live server on the other.</summary>
    public static string Box(DeviceState d)
    {
        bool tn = d.Tn.Confirmed == Status.Active, apm = d.Apm.Confirmed == Status.Active;
        return tn && apm ? "both-live" : apm ? "apm-only" : tn ? "tn-only" : d.Tn.Confirmed == Status.Inactive && d.Apm.Confirmed == Status.Inactive ? "neither" : "unclear";
    }

    public static CrossCounts Of(IEnumerable<DeviceState> states)
    {
        var n = states.GroupBy(Box).ToDictionary(g => g.Key, g => g.Count());
        int C(string k) => n.GetValueOrDefault(k);
        return new(C("both-live"), C("apm-only"), C("tn-only"), C("neither"), C("unclear"));
    }

    public static bool? Matches(string filter, DeviceState d) => Filters.Contains(filter) ? Box(d) == filter : null;
}
public sealed class AppState
{
    public List<Device> Devices { get; set; } = [];
    public Dictionary<string, DeviceState> Status { get; set; } = [];
    public MonitorSettings Settings { get; set; } = new();
    public Dictionary<string, DeviceInfo> Info { get; set; } = [];
    /// <summary>Power, battery, signal and GPS from the last APM check. Info holds the last $PVT packet, which can be hours older.</summary>
    public Dictionary<string, DeviceInfo> Live { get; set; } = [];
    /// <summary>Saves a check's live values, carrying on how long the battery has been low.</summary>
    public void SetLive(string imei, DeviceInfo l) => Live[imei] = ApmIa.Categories.Track(Latest(imei), l, false, Settings);
    /// <summary>The newest values for a device: the live ones when newer, else the last packet. Their readings are never
    /// mixed, or an old power value would get a new time; only what live values lack by nature comes from the packet.</summary>
    public DeviceInfo? Latest(string imei)
    {
        var i = Info.GetValueOrDefault(imei);
        if (Live.GetValueOrDefault(imei) is not { } l) return i;
        if (i is null) return l;
        if (l.At <= i.At || (l.MainVolts is null && l.BatteryVolts is null)) return i;
        return l with { Sim = i.Sim, Firmware = i.Firmware, Sats = l.At - i.At <= TimeSpan.FromHours(1) ? i.Sats : null,
            OtaAt = i.OtaAt > l.OtaAt || l.OtaAt is null ? i.OtaAt : l.OtaAt };
    }
    /// <summary>IMEIs TN's vehicle list does not contain, with when TN last said so. Cleared on any real TN reading.</summary>
    public Dictionary<string, DateTimeOffset> NotOnTn { get; set; } = [];
    /// <summary>Open category periods per IMEI (code -> since, evidence). History is in data/categories.</summary>
    public Dictionary<string, Dictionary<string, CategoryPeriod>> Categories { get; set; } = [];
    public bool Running { get; set; }
    public DateTimeOffset? RunningSince { get; set; }
    /// <summary>The last COMPLETE read of TN's Vehicle List, and the total TN said it had then.</summary>
    public DateTimeOffset? TnListAt { get; set; }
    public int TnListTotal { get; set; }
}
public sealed record Result<T>(T? Value, string? Error)
{
    public bool IsSuccess => Error is null;
    public static Result<T> Ok(T value) => new(value, null);
    public static Result<T> Fail(string error) => new(default, error);
}
