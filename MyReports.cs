namespace ApmIa;

/// <summary>A person's follow-up report, built from the notes they wrote. Support sees only their own; Lead and Admin see everyone, or one person.
/// Counts only: no remarks, no customer details.</summary>
public sealed class MyReports(FollowupDb db)
{
    static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    static DateTimeOffset Start(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), Ist);

    public object Build(Session viewer, DateOnly from, DateOnly to, long? person)
    {
        if (viewer.Role == Role.Support) { if (person is { } p && p != viewer.UserId) throw new ForbiddenException("You can only see your own report."); person = viewer.UserId; }
        if (to < from) (from, to) = (to, from);
        var a = FollowupDb.Stamp(Start(from)); var b = FollowupDb.Stamp(Start(to.AddDays(1)));
        using var c = db.Open();
        List<T> Rows<T>(string sql, Func<Microsoft.Data.Sqlite.SqliteDataReader, T> read)
        {
            using var q = c.CreateCommand(); q.CommandText = sql;
            q.Parameters.AddWithValue("$a", a); q.Parameters.AddWithValue("$b", b); q.Parameters.AddWithValue("$p", person is { } v ? v : DBNull.Value);
            using var r = q.ExecuteReader(); var l = new List<T>(); while (r.Read()) l.Add(read(r)); return l;
        }
        const string From = " FROM followup_entries e JOIN followups f ON f.id = e.followup_id JOIN users u ON u.id = e.by_id WHERE e.at >= $a AND e.at < $b AND ($p IS NULL OR e.by_id = $p)";
        var tot = Rows("SELECT COUNT(*), COUNT(DISTINCT e.followup_id)" + From, r => (r.GetInt32(0), r.GetInt32(1)))[0];
        var outcome = Rows("SELECT COALESCE(NULLIF(e.call_outcome, ''), 'none'), COUNT(*)" + From + " GROUP BY 1 ORDER BY 2 DESC", r => new { code = r.GetString(0), count = r.GetInt32(1) });
        var cat = Rows("SELECT f.category, COUNT(*), COUNT(DISTINCT e.followup_id)" + From + " GROUP BY 1 ORDER BY 1", r => new { category = r.GetString(0), notes = r.GetInt32(1), devices = r.GetInt32(2) });
        var day = Rows("SELECT substr(datetime(e.at, '+330 minutes'), 1, 10), COUNT(*), COUNT(DISTINCT e.followup_id)" + From + " GROUP BY 1 ORDER BY 1", r => new { day = r.GetString(0), notes = r.GetInt32(1), devices = r.GetInt32(2) });
        var closed = Rows("SELECT COUNT(*) FROM followups f WHERE f.closed_at >= $a AND f.closed_at < $b AND ($p IS NULL OR f.assignee_id = $p)", r => r.GetInt32(0))[0];
        var people = viewer.Role == Role.Support ? [] : Rows("SELECT u.id, u.display_name, COUNT(*), COUNT(DISTINCT e.followup_id)" + From + " GROUP BY u.id ORDER BY 3 DESC", r => new { id = r.GetInt64(0), name = r.GetString(1), notes = r.GetInt32(2), devices = r.GetInt32(3) });
        return new { from = from.ToString("yyyy-MM-dd"), to = to.ToString("yyyy-MM-dd"), notes = tot.Item1, devices = tot.Item2, closed, byOutcome = outcome, byCategory = cat, byDay = day, people };
    }
}
