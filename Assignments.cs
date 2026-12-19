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
        var held = new HashSet<string>();
        using (var q = c.CreateCommand())
        {
            q.CommandText = "SELECT imei FROM assignments WHERE released_at IS NULL";
            using var r = q.ExecuteReader(); while (r.Read()) held.Add(r.GetString(0));
        }
        var cats = store.Read().Categories;
        return cats.Where(kv => !held.Contains(kv.Key) && Categories.MainCategory(kv.Value.Keys) == category)
            .Select(kv => (Imei: kv.Key, Since: kv.Value[category].Since))
            .OrderBy(x => x.Since).ThenBy(x => x.Imei, StringComparer.Ordinal).Take(take).Select(x => x.Imei).ToList();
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

    /// <summary>Team lead or admin gives a person the next <paramref name="n"/> devices of a category.</summary>
    public Batch Assign(Session by, long assigneeId, string category, int n, DateTimeOffset now)
    {
        if (!CanAssign(by)) throw new ForbiddenException("Only a team lead or admin can assign work.");
        if (n < 1) throw new ClaimRefused("Choose a number of devices.");
        var batch = Take(by, assigneeId, category, n, "assigned", now, null);
        if (batch.Imeis.Count > 0) alerts.Raise(assigneeId, AlertKind.Assigned, $"{by.DisplayName} assigned you {batch.Imeis.Count} {category} devices", null);
        return batch;
    }

    IEnumerable<User> LeadsAndAdmins() => new UserService(db).List().Where(u => u.Active && u.Role is Role.Lead or Role.Admin);

    Batch Take(Session by, long assigneeId, string category, int n, string mode, DateTimeOffset now, int? limit)
    {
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
    public void AssignDevice(Session by, string imei, long assigneeId, DateTimeOffset now)
    {
        if (!CanAssign(by)) throw new ForbiddenException("Only a team lead or admin can assign work.");
        if (new UserService(db).Get(assigneeId) is not { Active: true }) throw new ClaimRefused("That person cannot be given work.");
        var cats = store.Read().Categories;
        if (!cats.TryGetValue(imei, out var open) || Categories.MainCategory(open.Keys) is not { } main) throw new ClaimRefused("That device has no open category.");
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
        alerts.Raise(assigneeId, AlertKind.Assigned, $"{by.DisplayName} assigned you device {imei[^6..]}", imei);
    }

    /// <summary>Keeps a finished-for-now device with its owner but out of the pile until <paramref name="until"/>.</summary>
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
        foreach (var imei in gone) { Release(imei, "device removed", now); audit.Write(null, "assignment.released", imei, "device removed from the app", now); }
    }
}
