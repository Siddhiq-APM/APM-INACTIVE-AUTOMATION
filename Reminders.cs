using System.Globalization;
using Microsoft.Extensions.Hosting;

namespace ApmIa;

/// <summary>Every 30 seconds: a person who left a device is reminded when the time they set comes; if the reminder is more than 2 hours
/// old and the device is still left, the team leads and admins are told once. All state is in the database, so a restart repeats nothing.</summary>
public sealed class ReminderService(FollowupDb db, AlertService alerts, UserService users) : BackgroundService
{
    static readonly TimeSpan Late = TimeSpan.FromHours(2);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(30), ct); await TickAsync(DateTimeOffset.UtcNow); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception) { /* a damaged database is reported elsewhere; monitoring goes on */ }
        }
    }

    public Task TickAsync(DateTimeOffset now)
    {
        var rows = new List<(long Id, DateTimeOffset RemindAt, string Reason, string Imei, long Owner, bool Due, bool LateDone)>();
        using (var c = db.Open())
        {
            using var q = c.CreateCommand();
            q.CommandText = "SELECT p.id, p.remind_at, p.reason, f.imei, COALESCE(a.assignee_id, f.assignee_id), p.due_alerted_at IS NOT NULL, p.late_alerted_at IS NOT NULL " +
                            "FROM pauses p JOIN followups f ON f.id = p.followup_id LEFT JOIN assignments a ON a.imei = f.imei AND a.released_at IS NULL " +
                            "WHERE p.resumed_at IS NULL AND f.closed_at IS NULL";
            using var r = q.ExecuteReader();
            while (r.Read()) rows.Add((r.GetInt64(0), DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetInt64(5) == 1, r.GetInt64(6) == 1));
        }
        foreach (var p in rows)
        {
            if (!p.Due && p.RemindAt <= now)
            {
                if (Mark(p.Id, "due_alerted_at", now)) alerts.Raise(p.Owner, AlertKind.Reminder, $"Time to go back to device {p.Imei[^6..]}: {p.Reason}", p.Imei, p.RemindAt);
            }
            if (!p.LateDone && now - p.RemindAt > Late)
            {
                if (!Mark(p.Id, "late_alerted_at", now)) continue;
                var who = users.Get(p.Owner)?.DisplayName ?? "someone";
                foreach (var u in users.List().Where(u => u.Active && (u.Role is Role.Lead or Role.Admin)))
                    alerts.Raise(u.Id, AlertKind.Late, $"{who} has not gone back to device {p.Imei[^6..]} (reminder was due {p.RemindAt.ToOffset(TimeSpan.FromHours(5.5)):dd MMM HH:mm} IST): {p.Reason}", p.Imei, p.RemindAt);
            }
        }
        ReturnHeld(now);
        return Task.CompletedTask;
    }

    /// <summary>A device kept for its next follow-up date comes back to its owner's list on that day, with an alert, once.</summary>
    void ReturnHeld(DateTimeOffset now)
    {
        var due = new List<(long Id, string Imei, long Owner)>();
        using (var c = db.Open())
        {
            using var q = c.CreateCommand();
            q.CommandText = "SELECT id, imei, assignee_id FROM assignments WHERE released_at IS NULL AND hold_until IS NOT NULL AND hold_until <= $t"; q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now));
            using var r = q.ExecuteReader(); while (r.Read()) due.Add((r.GetInt64(0), r.GetString(1), r.GetInt64(2)));
        }
        foreach (var d in due)
        {
            using (var c = db.Open())
            {
                using var q = c.CreateCommand(); q.CommandText = "UPDATE assignments SET hold_until = NULL WHERE id = $id AND hold_until IS NOT NULL"; q.Parameters.AddWithValue("$id", d.Id);
                if (q.ExecuteNonQuery() != 1) continue;
            }
            alerts.Raise(d.Owner, AlertKind.Reminder, $"Device {d.Imei[^6..]} is due for follow-up today.", d.Imei, null, now);
        }
    }

    /// <summary>Marks the alert level done; false when another tick already did (so nothing is raised twice).</summary>
    bool Mark(long id, string column, DateTimeOffset now)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = $"UPDATE pauses SET {column} = $t WHERE id = $id AND {column} IS NULL"; // column names are constants above
        q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now)); q.Parameters.AddWithValue("$id", id);
        return q.ExecuteNonQuery() == 1;
    }
}
