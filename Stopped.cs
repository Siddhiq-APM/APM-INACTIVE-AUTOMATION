using System.Globalization;

namespace ApmIa;

public sealed record StoppedItem(string Imei, string Category, DateTimeOffset Since, bool Started, double Percent, string? StepReached, string? LastReason);
public sealed record StoppedBatch(long Id, string Category, string Day, int Size, int Open);
public sealed record StoppedView(IReadOnlyList<StoppedBatch> Batches, IReadOnlyList<StoppedItem> Items, int Pending);

/// <summary>What a person left from earlier IST days: batches not finished, devices in progress with the step reached and the last
/// reason for leaving, and how many were never started. Work touched today (even after midnight on a night shift) is not "left over".</summary>
public sealed class StoppedService(FollowupDb db, AssignmentService assignments, FollowupService followups, AlertService alerts)
{
    public StoppedView Get(long userId, DateTimeOffset now)
    {
        var today = JournalStore.IstDay(now);
        var items = new List<StoppedItem>();
        foreach (var a in assignments.OpenOf(userId))
        {
            if (a.HoldUntil is { } h && h > now) continue; // waiting for its next follow-up date
            var last = a.AssignedAt; double percent = 0; string? step = null, reason = null; var started = false;
            var v = followups.Get(a.Imei);
            if (v.Open is { } o)
            {
                started = true; percent = v.Percent;
                var done = v.Steps.Where(s => s.Done && s.At is not null).OrderBy(s => s.At).LastOrDefault();
                if (done is not null) { step = done.Code + " " + done.Text; if (done.At > last) last = done.At!.Value; }
                var entry = followups.Entries(o.Id).LastOrDefault(); if (entry is not null && entry.At > last) last = entry.At;
                var pause = followups.Pauses(o.Id).LastOrDefault(); if (pause is not null) { reason = pause.Reason; if (pause.CreatedAt > last) last = pause.CreatedAt; }
                if (o.OpenedAt > last) last = o.OpenedAt;
            }
            if (JournalStore.IstDay(last) >= today || now - last < TimeSpan.FromHours(4)) continue; // taken just before midnight is not yesterday's work
            items.Add(new(a.Imei, a.Category, a.AssignedAt, started, percent, step, reason));
        }
        var batches = new List<StoppedBatch>();
        using (var c = db.Open())
        {
            using var q = c.CreateCommand();
            q.CommandText = "SELECT b.id, b.category, b.day, b.size, COUNT(a.id) FROM batches b JOIN assignments a ON a.batch_id = b.id AND a.released_at IS NULL " +
                            "WHERE b.assignee_id = $u GROUP BY b.id ORDER BY b.id";
            q.Parameters.AddWithValue("$u", userId);
            using var r = q.ExecuteReader();
            while (r.Read()) if (JournalStore.IstDay(DateTimeOffset.Parse(r.GetString(2) + "T00:00:00+05:30", CultureInfo.InvariantCulture)) < today)
                    batches.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetInt32(4)));
        }
        return new(batches, items, items.Count(i => !i.Started));
    }

    /// <summary>Raises the "you left work yesterday" alert once per person per IST day, only when something is left. True when it was raised.</summary>
    public bool RaiseDaily(long userId, DateTimeOffset now)
    {
        var today = JournalStore.IstDay(now);
        if (alerts.For(userId, false).Any(a => a.Kind == AlertKind.Stopped && JournalStore.IstDay(a.CreatedAt) == today)) return false;
        var v = Get(userId, now);
        if (v.Items.Count == 0) return false;
        alerts.Raise(userId, AlertKind.Stopped, $"You left {v.Items.Count} device{(v.Items.Count == 1 ? "" : "s")} unfinished from an earlier day ({v.Pending} not started). See My work.", null, null, now);
        return true;
    }
}
