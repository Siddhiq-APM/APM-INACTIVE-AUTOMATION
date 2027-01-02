using System.Globalization;

namespace ApmIa;

public static class AlertKind
{
    public const string Claim = "claim", Assigned = "assigned", HandOver = "handover", Reminder = "reminder", Late = "late",
        Escalation = "escalation", CategoryChanged = "category", Relapse = "relapse", Stopped = "stopped", Online = "online", Sms = "sms", TnLogin = "tnlogin", Answer = "answer";
}

public sealed record Alert(long Id, long ToUserId, string Kind, string Subject, string? Imei, DateTimeOffset CreatedAt, DateTimeOffset? DueAt, DateTimeOffset? ReadAt);

/// <summary>In-app notices for one person. Nothing is sent outside the app.</summary>
public sealed class AlertService(FollowupDb db)
{
    public void Raise(long toUserId, string kind, string subject, string? imei = null, DateTimeOffset? dueAt = null, DateTimeOffset? at = null)
    {
        using var c = db.Open();
        using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO alerts(to_user_id, kind, subject, imei, created_at, due_at) VALUES($u, $k, $s, $i, $t, $d)";
        q.Parameters.AddWithValue("$u", toUserId); q.Parameters.AddWithValue("$k", kind); q.Parameters.AddWithValue("$s", subject);
        q.Parameters.AddWithValue("$i", (object?)imei ?? DBNull.Value); q.Parameters.AddWithValue("$t", FollowupDb.Stamp(at ?? DateTimeOffset.UtcNow));
        q.Parameters.AddWithValue("$d", dueAt is { } d ? FollowupDb.Stamp(d) : DBNull.Value);
        q.ExecuteNonQuery();
    }

    /// <summary>Tells every active lead and admin that a Chrome worker needs its CAPTCHA; not again while they have that one unread.</summary>
    public void TnLoggedOut(IEnumerable<User> users, int slot)
    {
        var subject = $"TN logged out on Chrome worker {slot + 1}. Someone needs to type the CAPTCHA.";
        foreach (var u in users.Where(u => u.Active && u.Role is Role.Lead or Role.Admin))
            if (!For(u.Id, true).Any(a => a.Kind == AlertKind.TnLogin && a.Subject == subject)) Raise(u.Id, AlertKind.TnLogin, subject);
    }

    public IReadOnlyList<Alert> For(long userId, bool unreadOnly)
    {
        using var c = db.Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT id, to_user_id, kind, subject, imei, created_at, due_at, read_at FROM alerts WHERE to_user_id = $u" + (unreadOnly ? " AND read_at IS NULL" : "") + " ORDER BY id DESC LIMIT 500";
        q.Parameters.AddWithValue("$u", userId);
        using var r = q.ExecuteReader();
        var all = new List<Alert>();
        static DateTimeOffset T(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture);
        while (r.Read())
            all.Add(new(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), T(r.GetString(5)), r.IsDBNull(6) ? null : T(r.GetString(6)), r.IsDBNull(7) ? null : T(r.GetString(7))));
        return all;
    }

    /// <summary>What this role should see: team alerts (someone claimed, a reminder gone late) are for leads and admins only, even if the person
    /// held another role when they were raised; and only the newest "you left devices unfinished" notice is kept, as each one replaces the last.</summary>
    public static IEnumerable<Alert> ForRole(IEnumerable<Alert> alerts, Role role)
    {
        var list = alerts.Where(a => role is Role.Lead or Role.Admin || a.Kind is not (AlertKind.Claim or AlertKind.Late or AlertKind.TnLogin)).ToList();
        var newestStopped = list.Where(a => a.Kind == AlertKind.Stopped).Select(a => (long?)a.Id).Max();
        return list.Where(a => a.Kind != AlertKind.Stopped || a.Id == newestStopped);
    }

    /// <summary>Older alerts name a device by its last digits ("Device 190358"): show the whole IMEI the alert is about.</summary>
    public static string FullImei(string subject, string? imei) =>
        imei is { Length: 15 } ? System.Text.RegularExpressions.Regex.Replace(subject, @"(?<!\d)\d{4,14}(?!\d)", m => imei.EndsWith(m.Value) ? imei : m.Value) : subject;

    /// <summary>Only the person's own alerts can be marked read.</summary>
    public void MarkRead(long userId, long alertId)
    {
        using var c = db.Open();
        using var q = c.CreateCommand();
        q.CommandText = "UPDATE alerts SET read_at = $t WHERE id = $id AND to_user_id = $u AND read_at IS NULL";
        q.Parameters.AddWithValue("$t", FollowupDb.Stamp(DateTimeOffset.UtcNow)); q.Parameters.AddWithValue("$id", alertId); q.Parameters.AddWithValue("$u", userId);
        q.ExecuteNonQuery();
    }
}
