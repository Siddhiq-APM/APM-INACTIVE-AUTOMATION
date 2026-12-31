using System.Globalization;
using Microsoft.Data.Sqlite;

namespace ApmIa;

public sealed class ForbiddenException(string message) : Exception(message);
public sealed class ClaimRefused(string message) : Exception(message);

public sealed record Batch(long Id, string Category, long AssigneeId, string Mode, IReadOnlyList<string> Imeis);
public sealed record Assignment(long Id, string Imei, string Category, long AssigneeId, long? BatchId, string Mode, long AssignedBy, DateTimeOffset AssignedAt, DateTimeOffset? HoldUntil);

/// <summary>Who follows up which device (follow-up spec rules 2 and 5). A device has at most one open assignment; the database enforces it.
/// Claims and assignments run in one write transaction, so two people can never receive the same device.</summary>
public sealed class AssignmentService(FollowupDb db, StateStore store, AlertService alerts)
{
    readonly Audit audit = new(db);

    static bool CanAssign(Session s) => s.Role is Role.Lead or Role.Admin;

    /// <summary>Devices whose main category is <paramref name="category"/> and that nobody holds, oldest category first.</summary>
    public IReadOnlyList<string> Unassigned(string category, int take)
    {
        using var c = db.Open();
        return Pick(c, category, take);
    }

    IReadOnlyList<string> Pick(SqliteConnection c, string category, int take)
    {
        if (category == Categories.Untagged) return []; // removed from SurakshaMitra: nothing to follow up
        var held = new HashSet<string>();
        using (var q = c.CreateCommand())
        {
            q.CommandText = "SELECT imei FROM assignments WHERE released_at IS NULL";
            using var r = q.ExecuteReader(); while (r.Read()) held.Add(r.GetString(0));
        }
        using (var q = c.CreateCommand()) // a device closed as live stays out of the pool while it is watched
        {
            q.CommandText = "SELECT imei FROM watches WHERE ended_at IS NULL AND until > $t"; q.Parameters.AddWithValue("$t", FollowupDb.Stamp(DateTimeOffset.UtcNow));
            using var r = q.ExecuteReader(); while (r.Read()) held.Add(r.GetString(0));
        }
        var cats = store.Read().Categories;
        return cats.Where(kv => !held.Contains(kv.Key) && Categories.MainCategory(kv.Value.Keys) == category)
            .Select(kv => (Imei: kv.Key, Since: kv.Value[category].Since))
            .OrderBy(x => x.Since).ThenBy(x => x.Imei, StringComparer.Ordinal).Take(take).Select(x => x.Imei).ToList();
    }

    public IReadOnlyList<Assignment> OpenOf(long userId)
    {
        using var c = db.Open();
        using var q = c.CreateCommand(); q.CommandText = "SELECT imei FROM assignments WHERE assignee_id = $u AND released_at IS NULL ORDER BY assigned_at, imei"; q.Parameters.AddWithValue("$u", userId);
        using var r = q.ExecuteReader(); var imeis = new List<string>(); while (r.Read()) imeis.Add(r.GetString(0));
        return imeis.Select(OpenFor).OfType<Assignment>().ToList();
    }

    public Assignment? OpenFor(string imei)
    {
        using var c = db.Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT id, imei, category, assignee_id, batch_id, mode, assigned_by, assigned_at, hold_until FROM assignments WHERE imei = $i AND released_at IS NULL";
        q.Parameters.AddWithValue("$i", imei);
        using var r = q.ExecuteReader();
        return r.Read() ? new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.IsDBNull(4) ? null : r.GetInt64(4), r.GetString(5), r.GetInt64(6),
            DateTimeOffset.Parse(r.GetString(7), CultureInfo.InvariantCulture), r.IsDBNull(8) ? null : DateTimeOffset.Parse(r.GetString(8), CultureInfo.InvariantCulture)) : null;
    }

    /// <summary>Any role may take work for themselves, from the unassigned pile only, up to their open limit (setting ClaimLimit, default 100).</summary>
    public Batch Claim(Session by, string category, int n, DateTimeOffset now)
    {
        if (n < 1) throw new ClaimRefused("Choose a number of devices.");
        var limit = int.TryParse(db.Setting("ClaimLimit", "100"), out var l) ? l : 100;
        var batch = Take(by, by.UserId, category, n, "claimed", now, limit);
        if (batch.Imeis.Count > 0)
            foreach (var u in LeadsAndAdmins().Where(u => u.Id != by.UserId))
                alerts.Raise(u.Id, AlertKind.Claim, $"{by.DisplayName} claimed {batch.Imeis.Count} {category} devices", null);
        return batch;
    }

    /// <summary>A person takes named devices for themselves: only ones nobody holds and nobody is watching, up to their open limit. Each refusal says why.</summary>
    public (List<string> Taken, List<(string Imei, string Why)> Refused) ClaimImeis(Session by, IReadOnlyList<string> imeis, DateTimeOffset now)
    {
        var limit = int.TryParse(db.Setting("ClaimLimit", "100"), out var l) ? l : 100;
        var taken = new List<string>(); var refused = new List<(string, string)>();
        ReleaseMissing(now);
        using (var c = db.Open())
        {
            Exec(c, "BEGIN IMMEDIATE");
            try
            {
                using var count = c.CreateCommand(); count.CommandText = "SELECT COUNT(*) FROM assignments WHERE assignee_id = $u AND released_at IS NULL"; count.Parameters.AddWithValue("$u", by.UserId);
                var open = (long)count.ExecuteScalar()!;
                var cats = store.Read().Categories; var free = new Dictionary<string, HashSet<string>>();
                foreach (var imei in imeis.Distinct())
                {
                    if (!cats.TryGetValue(imei, out var has) || Categories.MainCategory(has.Keys) is not { } main) { refused.Add((imei, "Not an inactive device (no open category).")); continue; }
                    if (main == Categories.Untagged) { refused.Add((imei, "Untagged: removed from SurakshaMitra.")); continue; }
                    if (!free.TryGetValue(main, out var set)) free[main] = set = Pick(c, main, int.MaxValue).ToHashSet();
                    if (!set.Contains(imei)) { refused.Add((imei, "Someone already holds it, or it is being watched.")); continue; }
                    if (open + taken.Count >= limit) { refused.Add((imei, $"You hold {open + taken.Count} open devices and the limit is {limit}. Finish some first.")); continue; }
                    Insert(c, imei, main, by.UserId, null, "claimed", by.UserId, now);
                    set.Remove(imei); taken.Add(imei);
                }
                Exec(c, "COMMIT");
            }
            catch { try { Exec(c, "ROLLBACK"); } catch (SqliteException) { } throw; }
        }
        if (taken.Count > 0)
        {
            audit.Write(by.UserId, "assignment.claimed", taken.Count == 1 ? taken[0] : null, $"{taken.Count} by IMEI", now);
            foreach (var u in LeadsAndAdmins().Where(u => u.Id != by.UserId))
                alerts.Raise(u.Id, AlertKind.Claim, $"{by.DisplayName} claimed {taken.Count} device{(taken.Count == 1 ? "" : "s")} by IMEI", null);
        }
        return (taken, refused);
    }

    /// <summary>Team lead or admin gives a person the next <paramref name="n"/> devices of a category.</summary>
    public Batch Assign(Session by, long assigneeId, string category, int n, DateTimeOffset now)
    {
        if (!CanAssign(by)) throw new ForbiddenException("Only a team lead or admin can assign work.");
        if (n < 1) throw new ClaimRefused("Choose a number of devices.");
        var batch = Take(by, assigneeId, category, n, "assigned", now, null);
        if (batch.Imeis.Count > 0) alerts.Raise(assigneeId, AlertKind.Assigned, $"{by.DisplayName} assigned you {batch.Imeis.Count} {category} devices", null);
        return batch;
    }

    /// <summary>Gives rows <paramref name="from"/> to <paramref name="to"/> (1-based, oldest category first, counting every device of the category) to a person. Refused if any of them is already held.</summary>
    public Batch AssignRows(Session by, long assigneeId, string category, int from, int to, DateTimeOffset now)
    {
        if (!CanAssign(by)) throw new ForbiddenException("Only a team lead or admin can assign work.");
        if (from < 1 || to < from) throw new ClaimRefused("Row numbers start at 1 and the last row cannot be before the first.");
        if (to - from + 1 > 1000) throw new ClaimRefused("At most 1000 devices at a time.");
        var batch = Take(by, assigneeId, category, to - from + 1, "assigned", now, null, (from, to));
        if (batch.Imeis.Count > 0) alerts.Raise(assigneeId, AlertKind.Assigned, $"{by.DisplayName} assigned you {batch.Imeis.Count} {category} devices", null);
        return batch;
    }

    IEnumerable<User> LeadsAndAdmins() => new UserService(db).List().Where(u => u.Active && (u.Role is Role.Lead or Role.Admin));

    Batch Take(Session by, long assigneeId, string category, int n, string mode, DateTimeOffset now, int? limit, (int From, int To)? rows = null)
    {
        if (category == Categories.Untagged) throw new ClaimRefused("These devices are untagged (removed from SurakshaMitra): there is nothing to follow up.");
        var who = new UserService(db).Get(assigneeId);
        if (who is not { Active: true }) throw new ClaimRefused("That person cannot be given work.");
        ReleaseMissing(now);
        using var c = db.Open();
        Exec(c, "BEGIN IMMEDIATE"); // takes the write lock now: everyone else waits here, so the pile cannot be read twice
        try
        {
            if (limit is { } max)
            {
                using var count = c.CreateCommand(); count.CommandText = "SELECT COUNT(*) FROM assignments WHERE assignee_id = $u AND released_at IS NULL"; count.Parameters.AddWithValue("$u", assigneeId);
                var open = (long)count.ExecuteScalar()!;
                if (open + n > max) throw new ClaimRefused($"You hold {open} open devices and the limit is {max}. Finish some first.");
            }
            var imeis = Pick(c, category, n);
            if (rows is { } r)
            {
                var all = store.Read().Categories.Where(kv => Categories.MainCategory(kv.Value.Keys) == category)
                    .OrderBy(kv => kv.Value[category].Since).ThenBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key).ToList();
                if (r.To > all.Count) throw new ClaimRefused($"{category} has only {all.Count} devices; rows go up to {all.Count}.");
                var slice = all.Skip(r.From - 1).Take(r.To - r.From + 1).ToList();
                var free = Pick(c, category, int.MaxValue).ToHashSet();
                var taken = slice.Count(i => !free.Contains(i));
                if (taken > 0) throw new ClaimRefused($"Rows {r.From} to {r.To} include {taken} device{(taken == 1 ? "" : "s")} that someone already holds or that are being watched. Nothing was given.");
                imeis = slice;
            }
            long batchId = 0;
            if (imeis.Count > 0)
            {
                using var b = c.CreateCommand();
                b.CommandText = "INSERT INTO batches(category, assignee_id, by_id, mode, day, size) VALUES($c, $a, $b, $m, $d, $s) RETURNING id";
                b.Parameters.AddWithValue("$c", category); b.Parameters.AddWithValue("$a", assigneeId); b.Parameters.AddWithValue("$b", by.UserId);
                b.Parameters.AddWithValue("$m", mode); b.Parameters.AddWithValue("$d", JournalStore.IstDay(now).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)); b.Parameters.AddWithValue("$s", imeis.Count);
                batchId = (long)b.ExecuteScalar()!;
                foreach (var imei in imeis) Insert(c, imei, category, assigneeId, batchId, mode, by.UserId, now);
            }
            Exec(c, "COMMIT");
            if (imeis.Count > 0) audit.Write(by.UserId, "assignment." + mode, null, $"{imeis.Count} {category} to user {assigneeId}", now);
            return new Batch(batchId, category, assigneeId, mode, imeis);
        }
        catch { try { Exec(c, "ROLLBACK"); } catch (SqliteException) { } throw; }
    }

    static void Insert(SqliteConnection c, string imei, string category, long assignee, long? batch, string mode, long by, DateTimeOffset now)
    {
        using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO assignments(imei, category, assignee_id, batch_id, mode, assigned_by, assigned_at) VALUES($i, $c, $a, $b, $m, $by, $t)";
        q.Parameters.AddWithValue("$i", imei); q.Parameters.AddWithValue("$c", category); q.Parameters.AddWithValue("$a", assignee);
        q.Parameters.AddWithValue("$b", batch is { } id ? id : DBNull.Value); q.Parameters.AddWithValue("$m", mode); q.Parameters.AddWithValue("$by", by);
        q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now));
        q.ExecuteNonQuery();
    }

    static void Exec(SqliteConnection c, string sql) { using var q = c.CreateCommand(); q.CommandText = sql; q.ExecuteNonQuery(); }

    /// <summary>Team lead or admin hands one device to a person, moving it from whoever holds it now.</summary>
    public void AssignDevice(Session by, string imei, long assigneeId, DateTimeOffset now, bool notifyOthers = true)
    {
        if (!CanAssign(by)) throw new ForbiddenException("Only a team lead or admin can assign work.");
        if (new UserService(db).Get(assigneeId) is not { Active: true }) throw new ClaimRefused("That person cannot be given work.");
        var previous = OpenFor(imei);
        var cats = store.Read().Categories;
        if (!cats.TryGetValue(imei, out var open) || Categories.MainCategory(open.Keys) is not { } main) throw new ClaimRefused("That device has no open category.");
        if (main == Categories.Untagged && assigneeId != by.UserId) throw new ClaimRefused("That device is untagged (removed from SurakshaMitra): it cannot be given to anyone.");
        using var c = db.Open();
        Exec(c, "BEGIN IMMEDIATE");
        try
        {
            using (var rel = c.CreateCommand())
            {
                rel.CommandText = "UPDATE assignments SET released_at = $t, release_reason = 'reassigned' WHERE imei = $i AND released_at IS NULL";
                rel.Parameters.AddWithValue("$t", FollowupDb.Stamp(now)); rel.Parameters.AddWithValue("$i", imei); rel.ExecuteNonQuery();
            }
            Insert(c, imei, main, assigneeId, null, "assigned", by.UserId, now);
            Exec(c, "COMMIT");
        }
        catch { try { Exec(c, "ROLLBACK"); } catch (SqliteException) { } throw; }
        audit.Write(by.UserId, "assignment.device", imei, $"to user {assigneeId}", now);
        if (assigneeId != by.UserId) alerts.Raise(assigneeId, AlertKind.Assigned, $"{by.DisplayName} assigned you device {imei}", imei);
        if (notifyOthers && previous is not null)
        {
            var to = new UserService(db).Get(assigneeId)?.DisplayName ?? "someone";
            if (previous.AssigneeId != by.UserId && previous.AssigneeId != assigneeId) alerts.Raise(previous.AssigneeId, AlertKind.HandOver, $"{by.DisplayName} reassigned device {imei} from you to {to}", imei);
            foreach (var u in LeadsAndAdmins().Where(u => u.Id != by.UserId && u.Id != assigneeId && u.Id != previous.AssigneeId)) alerts.Raise(u.Id, AlertKind.HandOver, $"{by.DisplayName} reassigned device {imei} to {to}", imei);
        }
    }

    /// <summary>Keeps a finished-for-now device with its owner but out of the pile until <paramref name="until"/>.</summary>
    /// <summary>Puts a recovered device that went offline again back in its previous owner's list. False when someone already holds it.</summary>
    public bool Reopen(string imei, long ownerId, DateTimeOffset now)
    {
        if (OpenFor(imei) is not null) return false;
        var cats = store.Read().Categories;
        var main = cats.TryGetValue(imei, out var open) ? Categories.MainCategory(open.Keys) : null;
        using var c = db.Open();
        Insert(c, imei, main ?? "B4", ownerId, null, "relapsed", ownerId, now);
        audit.Write(null, "assignment.relapsed", imei, $"back to user {ownerId}", now);
        return true;
    }

    public void SetHold(string imei, DateTimeOffset? until)
    {
        using var c = db.Open();
        using var q = c.CreateCommand();
        q.CommandText = "UPDATE assignments SET hold_until = $h WHERE imei = $i AND released_at IS NULL";
        q.Parameters.AddWithValue("$h", until is { } u ? FollowupDb.Stamp(u) : DBNull.Value); q.Parameters.AddWithValue("$i", imei);
        q.ExecuteNonQuery();
    }

    public void Release(string imei, string reason, DateTimeOffset now)
    {
        using var c = db.Open();
        using var q = c.CreateCommand();
        q.CommandText = "UPDATE assignments SET released_at = $t, release_reason = $r WHERE imei = $i AND released_at IS NULL";
        q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now)); q.Parameters.AddWithValue("$r", reason); q.Parameters.AddWithValue("$i", imei);
        q.ExecuteNonQuery();
    }

    /// <summary>The owner, a team lead or an admin hands a device to another active person. A reason is required; the receiver, leads and admins are told.</summary>
    public void HandOver(Session by, string imei, long toUserId, string reason, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new ClaimRefused("Say why you are handing this over.");
        var open = OpenFor(imei) ?? throw new ClaimRefused("Nobody holds that device.");
        if (open.AssigneeId != by.UserId && !CanAssign(by)) throw new ForbiddenException("You can only hand over your own devices.");
        if (toUserId == open.AssigneeId) throw new ClaimRefused("The device is already with that person.");
        if (new UserService(db).Get(toUserId) is not { Active: true } to) throw new ClaimRefused("That person cannot be given work.");
        Move(open, toUserId, "handover", by.UserId, "handed over", now);
        reason = reason.Trim();
        audit.Write(by.UserId, "assignment.handover", imei, $"to user {toUserId}: {reason}", now);
        alerts.Raise(toUserId, AlertKind.HandOver, $"{by.DisplayName} handed you device {imei} ({open.Category}): {reason}", imei);
        foreach (var u in LeadsAndAdmins().Where(u => u.Id != by.UserId && u.Id != toUserId))
            alerts.Raise(u.Id, AlertKind.HandOver, $"{by.DisplayName} handed device {imei} to {to.DisplayName}: {reason}", imei);
    }

    void Move(Assignment open, long toUserId, string mode, long byId, string releaseReason, DateTimeOffset now)
    {
        using var c = db.Open();
        Exec(c, "BEGIN IMMEDIATE");
        try
        {
            using (var rel = c.CreateCommand())
            {
                rel.CommandText = "UPDATE assignments SET released_at = $t, release_reason = $r WHERE id = $id AND released_at IS NULL";
                rel.Parameters.AddWithValue("$t", FollowupDb.Stamp(now)); rel.Parameters.AddWithValue("$r", releaseReason); rel.Parameters.AddWithValue("$id", open.Id);
                if (rel.ExecuteNonQuery() == 0) throw new ClaimRefused("That device changed hands a moment ago. Look again.");
            }
            Insert(c, open.Imei, open.Category, toUserId, null, mode, byId, now);
            Exec(c, "COMMIT");
        }
        catch { try { Exec(c, "ROLLBACK"); } catch (SqliteException) { } throw; }
    }

    /// <summary>Before an admin deactivates someone: all their open devices go to <paramref name="moveTo"/>, or back to the pool when it is null.</summary>
    public int MoveOpenWork(Session by, long userId, long? moveTo, DateTimeOffset now)
    {
        if (by.Role != Role.Admin) throw new ForbiddenException("Only an admin can do this.");
        var users = new UserService(db);
        if (moveTo is { } to && (to == userId || users.Get(to) is not { Active: true })) throw new ClaimRefused("That person cannot be given work.");
        List<Assignment> open;
        using (var c = db.Open())
        {
            using var q = c.CreateCommand(); q.CommandText = "SELECT imei FROM assignments WHERE assignee_id = $u AND released_at IS NULL"; q.Parameters.AddWithValue("$u", userId);
            using var r = q.ExecuteReader(); var imeis = new List<string>(); while (r.Read()) imeis.Add(r.GetString(0));
            open = imeis.Select(OpenFor).OfType<Assignment>().ToList();
        }
        foreach (var a in open)
        {
            if (moveTo is { } t) Move(a, t, "handover", by.UserId, "owner deactivated", now);
            else Release(a.Imei, "returned", now);
        }
        if (moveTo is { } esc)
        {
            using var ec = db.Open(); using var eq = ec.CreateCommand();
            eq.CommandText = "UPDATE escalations SET to_user_id = $to WHERE to_user_id = $u AND answered_at IS NULL"; eq.Parameters.AddWithValue("$to", esc); eq.Parameters.AddWithValue("$u", userId); eq.ExecuteNonQuery();
        }
        var name = users.Get(userId)?.DisplayName ?? "A user";
        var where = moveTo is { } m ? $"moved to {users.Get(m)!.DisplayName}" : "returned to the pool";
        audit.Write(by.UserId, "assignment.deactivation", null, $"user {userId}: {open.Count} devices {where}", now);
        if (moveTo is { } dest && open.Count > 0) alerts.Raise(dest, AlertKind.HandOver, $"{open.Count} devices moved to you because {name} was deactivated", null);
        if (open.Count > 0) foreach (var u in LeadsAndAdmins().Where(u => u.Id != by.UserId && u.Id != moveTo)) alerts.Raise(u.Id, AlertKind.HandOver, $"{name} was deactivated: {open.Count} devices {where}", null);
        return open.Count;
    }

    /// <summary>A device taken out of the app cannot stay assigned to anyone.</summary>
    public void ReleaseMissing(DateTimeOffset now)
    {
        var present = store.Read().Devices.Select(d => d.Imei).ToHashSet();
        using var c = db.Open();
        var gone = new List<string>();
        using (var q = c.CreateCommand())
        {
            q.CommandText = "SELECT imei FROM assignments WHERE released_at IS NULL";
            using var r = q.ExecuteReader(); while (r.Read()) if (!present.Contains(r.GetString(0))) gone.Add(r.GetString(0));
        }
        foreach (var imei in gone)
        {
            using var pq = c.CreateCommand(); // its reminders stop with it
            pq.CommandText = "UPDATE pauses SET resumed_at = $t WHERE resumed_at IS NULL AND followup_id IN (SELECT id FROM followups WHERE imei = $i AND closed_at IS NULL)";
            pq.Parameters.AddWithValue("$t", FollowupDb.Stamp(now)); pq.Parameters.AddWithValue("$i", imei); pq.ExecuteNonQuery();
        }
        foreach (var imei in gone) { Release(imei, "device removed", now); audit.Write(null, "assignment.released", imei, "device removed from the app", now); }
    }
}
