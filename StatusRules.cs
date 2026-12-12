using System.Globalization;

namespace ApmIa;

public sealed record TnRaw(string Imei, bool Ok, bool NotAuthenticated, bool NotFound, string? Popup,
    string? LastSeenText, string? TelemetryText, string? AlertsText, string? Error, double DurationSeconds);

public static class StatusRules
{
    static readonly TimeSpan Ist = TimeSpan.FromMinutes(330);
    static readonly TimeSpan FutureSlack = TimeSpan.FromMinutes(5);
    static readonly string[] Formats = ["dd-MM-yy HH:mm:ss", "dd-MM-yyyy HH:mm:ss"];

    public static DateTimeOffset? ParseTnTime(string? text)
    {
        if (!DateTime.TryParseExact(text?.Trim(), Formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return null;
        return new DateTimeOffset(dt, Ist);
    }

    public static bool IsNoDataPopup(string? popup) =>
        popup is not null && (popup.Contains("no data received", StringComparison.OrdinalIgnoreCase)
            || popup.Contains("no vehicle details", StringComparison.OrdinalIgnoreCase));

    public static (Status Status, DateTimeOffset? LastDataAt) ClassifyTn(TnRaw raw, MonitorSettings s, DateTimeOffset now)
    {
        if (raw.NotAuthenticated || raw.NotFound || !raw.Ok || raw.Error != null) return (Status.Unknown, null);
        if (IsNoDataPopup(raw.Popup)) return (Status.Inactive, null);
        var t = ParseTnTime(raw.LastSeenText);
        if (t is null) return (Status.Unknown, null);
        var st = Classify(t, s.TnCutoffHours, now);
        return (st, st == Status.Unknown ? null : t.Value.ToUniversalTime());
    }

    public static Status ClassifyApm(DateTimeOffset? latestDataAt, MonitorSettings s, DateTimeOffset now) =>
        latestDataAt is null ? Status.Unknown : Classify(latestDataAt, s.ApmCutoffHours, now); // no timestamp = not found

    static Status Classify(DateTimeOffset? t, double cutoffHours, DateTimeOffset now)
    {
        var age = now.ToUniversalTime() - t!.Value.ToUniversalTime();
        if (age < -FutureSlack) return Status.Unknown;
        return age > TimeSpan.FromHours(cutoffHours) ? Status.Inactive : Status.Active;
    }
}
