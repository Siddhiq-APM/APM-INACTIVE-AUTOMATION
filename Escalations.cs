using System.Globalization;

namespace ApmIa;

public sealed record Escalation(long Id, string Imei, long RaisedBy, string RaisedByName, long ToUserId, string ToName, string Cause, string Message, DateTimeOffset At);

/// <summary>Raising a device to a named app user, and the answer coming back as an entry on the device. Help from people without an account is
/// recorded by the owner as a note (call 4). Nothing is sent outside the app.</summary>
public sealed class EscalationService(FollowupDb db, AlertService alerts, FollowupService followups)
{
    public static readonly string[] Causes = ["technical", "field service", "letter", "SIM or plan", "dealer", "other"];
    readonly Audit audit = new(db);
    readonly UserService users = new(db);

    public long Raise(Session by, string imei, long toUserId, string cause, string message, DateTimeOffset now)
    {
        if (!Causes.Contains(cause)) throw new ClaimRefused("Choose a cause from the list.");
        if (string.IsNullOrWhiteSpace(message) || message.Length > 1000) throw new ClaimRefused("Write what you need (up to 1000 characters).");
        if (users.Get(toUserId) is not { Active: true } to) throw new ClaimRefused("That person cannot be given work.");
        if (followups.Get(imei).Open is not { } f) throw new ClaimRefused("Open this device's follow-up first.");
        if (followups.Holder(imei) != by.UserId && by.Role is not (Role.Lead or Role.Admin)) throw new ForbiddenException("This device is with someone else.");
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO escalations(imei, followup_id, raised_by, to_user_id, cause, message, created_at) VALUES($i, $f, $by, $to, $c, $m, $t) RETURNING id";
        q.Parameters.AddWithValue("$i", imei); q.Parameters.AddWithValue("$f", f.Id); q.Parameters.AddWithValue("$by", by.UserId); q.Parameters.AddWithValue("$to", toUserId);
        q.Parameters.AddWithValue("$c", cause); q.Parameters.AddWithValue("$m", message.Trim()); q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now));
        var id = (long)q.ExecuteScalar()!;
        audit.Write(by.UserId, "escalation.raise", imei, $"to {to.DisplayName} ({cause}): {message.Trim()}", now);
        if (toUserId != by.UserId) alerts.Raise(toUserId, AlertKind.Escalation, $"{by.DisplayName} needs your help with device {imei[^6..]} ({cause}): {message.Trim()}", imei, null, now);
        return id;
    }

    public void Answer(Session by, long id, string result, DateTimeOffset now)
    {
        var (imei, followupId, raisedBy, to, answered) = Load(id);
        if (by.UserId != to && by.Role is not (Role.Lead or Role.Admin)) throw new ForbiddenException("Only the person asked, a team lead or an admin can answer.");
        if (string.IsNullOrWhiteSpace(result) || result.Length > 1000) throw new ClaimRefused("Write the answer (up to 1000 characters).");
        if (answered) throw new ClaimRefused("That was already answered.");
        using (var c = db.Open())
        {
            using var q = c.CreateCommand();
            q.CommandText = "UPDATE escalations SET answered_by = $by, answered_at = $t, result = $r WHERE id = $id AND answered_at IS NULL";
            q.Parameters.AddWithValue("$by", by.UserId); q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now)); q.Parameters.AddWithValue("$r", result.Trim()); q.Parameters.AddWithValue("$id", id);
            if (q.ExecuteNonQuery() != 1) throw new ClaimRefused("That was already answered.");
        }
        followups.AddNote(followupId, by.UserId, "Answer to escalation: " + result.Trim(), now);
        audit.Write(by.UserId, "escalation.answer", imei, result.Trim(), now);
        if (raisedBy != by.UserId) alerts.Raise(raisedBy, AlertKind.Escalation, $"{by.DisplayName} answered your request about device {imei[^6..]}: {result.Trim()}", imei, null, now);
    }

    /// <summary>Someone outside the app helped (a SIM vendor, a dealer): the owner writes down who and what they said.</summary>
    public void RecordOutside(Session by, long followupId, string who, string answer, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(who) || string.IsNullOrWhiteSpace(answer)) throw new ClaimRefused("Write who helped and what they said.");
        followups.AddEntry(by, followupId, new(null, null, null, null, null, $"Outside help from {who.Trim()}: {answer.Trim()}", null), now);
    }

    public IReadOnlyList<Escalation> Open(Session viewer)
    {
        var all = new List<Escalation>();
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT e.id, e.imei, e.raised_by, r.display_name, e.to_user_id, t.display_name, e.cause, e.message, e.created_at FROM escalations e " +
                        "JOIN users r ON r.id = e.raised_by JOIN users t ON t.id = e.to_user_id WHERE e.answered_at IS NULL ORDER BY e.id DESC";
        using var rd = q.ExecuteReader();
        var all2 = viewer.Role is Role.Lead or Role.Admin;
        while (rd.Read())
        {
            var e = new Escalation(rd.GetInt64(0), rd.GetString(1), rd.GetInt64(2), rd.GetString(3), rd.GetInt64(4), rd.GetString(5), rd.GetString(6), rd.GetString(7), DateTimeOffset.Parse(rd.GetString(8), CultureInfo.InvariantCulture));
            if (all2 || e.RaisedBy == viewer.UserId || e.ToUserId == viewer.UserId) all.Add(e);
        }
        return all;
    }

    (string Imei, long FollowupId, long RaisedBy, long To, bool Answered) Load(long id)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT imei, followup_id, raised_by, to_user_id, answered_at IS NOT NULL FROM escalations WHERE id = $id"; q.Parameters.AddWithValue("$id", id);
        using var r = q.ExecuteReader();
        return r.Read() ? (r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4) == 1) : throw new ClaimRefused("No such request.");
    }
}
