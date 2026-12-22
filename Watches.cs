using System.Globalization;

namespace ApmIa;

/// <summary>A device closed as live is watched for a few days (setting WatchDays, default 7). If it goes offline on TN or APM again, or gets any
/// category, the owner and the team leads are told once and the device goes back to the owner's list as "relapsed" (rule 12).</summary>
public sealed class WatchService(FollowupDb db, AlertService alerts, UserService users, AssignmentService assignments)
{
    readonly Audit audit = new(db);
    int Days => int.TryParse(db.Setting("WatchDays", "7"), out var d) && d is > 0 and <= 60 ? d : 7;

    public void Start(string imei, long ownerId, DateTimeOffset now)
    {
        using var c = db.Open();
        using (var end = c.CreateCommand()) { end.CommandText = "UPDATE watches SET ended_at = $t, outcome = 'replaced' WHERE imei = $i AND ended_at IS NULL"; end.Parameters.AddWithValue("$t", FollowupDb.Stamp(now)); end.Parameters.AddWithValue("$i", imei); end.ExecuteNonQuery(); }
        using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO watches(imei, owner_id, started_at, until) VALUES($i, $o, $t, $u)";
        q.Parameters.AddWithValue("$i", imei); q.Parameters.AddWithValue("$o", ownerId); q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now)); q.Parameters.AddWithValue("$u", FollowupDb.Stamp(now.AddDays(Days)));
        q.ExecuteNonQuery();
        audit.Write(ownerId, "watch.start", imei, $"{Days} days", now);
    }

    (long Id, long Owner)? Active(string imei, DateTimeOffset now)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT id, owner_id, until FROM watches WHERE imei = $i AND ended_at IS NULL"; q.Parameters.AddWithValue("$i", imei);
        using var r = q.ExecuteReader();
        return r.Read() && DateTimeOffset.Parse(r.GetString(2), CultureInfo.InvariantCulture) > now ? (r.GetInt64(0), r.GetInt64(1)) : null;
    }

    public bool IsWatched(string imei, DateTimeOffset now) => Active(imei, now) is not null;
    public long? OwnerOf(string imei, DateTimeOffset now) => Active(imei, now) is { } w ? w.Owner : null;

    public void OnEvent(MonitorEvent e, DateTimeOffset now)
    {
        if (e.Direction == Status.Inactive) Relapse(e.Imei, $"went offline on {(e.Server == Server.Tn ? "TN" : "APM")}", now);
    }

    public void OnCategory(string imei, string code, DateTimeOffset now) => Relapse(imei, $"is now in category {code}", now);

    void Relapse(string imei, string what, DateTimeOffset now)
    {
        if (Active(imei, now) is not { } w) return;
        using (var c = db.Open())
        {
            using var q = c.CreateCommand(); q.CommandText = "UPDATE watches SET ended_at = $t, outcome = 'relapsed' WHERE id = $id AND ended_at IS NULL";
            q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now)); q.Parameters.AddWithValue("$id", w.Id);
            if (q.ExecuteNonQuery() != 1) return; // another event got there first
        }
        var owner = users.Get(w.Owner);
        var reopened = owner is { Active: true } && assignments.Reopen(imei, w.Owner, now);
        var text = $"Device {imei} {what} after it was recovered{(owner is null ? "" : $" by {owner.DisplayName}")}.";
        if (reopened) alerts.Raise(w.Owner, AlertKind.Relapse, text + " It is back in your list.", imei, null, now);
        foreach (var u in users.List().Where(u => u.Active && (u.Role is Role.Lead or Role.Admin) && !(reopened && u.Id == w.Owner)))
            alerts.Raise(u.Id, AlertKind.Relapse, text + (reopened ? "" : " Nobody holds it now."), imei, null, now);
        audit.Write(null, "watch.relapse", imei, what, now);
    }
}
