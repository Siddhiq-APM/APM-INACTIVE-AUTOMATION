using System.Globalization;

namespace ApmIa;

/// <summary>One checklist line. Kind is "tick" or "choice" (the person picks one of Choices, separated by |).</summary>
public sealed record SopStep(string Category, string Code, string Text, int Sort, string Kind = "tick", bool Optional = false, string? Choices = null);

/// <summary>The follow-up checklist per category, versioned: a follow-up keeps the version it started with, so an admin's edit never rewrites work in progress.</summary>
public sealed class SopService(FollowupDb db)
{
    readonly Audit audit = new(db);
    const int MaxPerCategory = 60, MaxText = 300;

    public int Current()
    {
        using var c = db.Open();
        using var q = c.CreateCommand(); q.CommandText = "SELECT COALESCE(MAX(version), 0) FROM sop_versions";
        return (int)(long)q.ExecuteScalar()!;
    }

    public IReadOnlyList<SopStep> Steps(string category, int version)
    {
        using var c = db.Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT category, code, text, sort, kind, optional, choices FROM sop_steps WHERE version = $v AND category = $c ORDER BY sort, code";
        q.Parameters.AddWithValue("$v", version); q.Parameters.AddWithValue("$c", category);
        using var r = q.ExecuteReader();
        var all = new List<SopStep>();
        while (r.Read()) all.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetString(4), r.GetInt64(5) == 1, r.IsDBNull(6) ? null : r.GetString(6)));
        return all;
    }

    /// <summary>Version 1 is the SOP (APM-SOP-DIMS-001) as it stands. Returns the current version; does nothing when a version exists.</summary>
    public int EnsureSeed()
    {
        if (Current() > 0) return Current();
        Write(null, SopDefaults.Steps, "Seeded from APM-SOP-DIMS-001", DateTimeOffset.UtcNow);
        return Current();
    }

    /// <summary>Admin only. Saves exactly <paramref name="steps"/> as the next version; older versions stay as they were.</summary>
    public int Publish(Session admin, IReadOnlyList<SopStep> steps, string note)
    {
        if (admin.Role != Role.Admin) throw new ForbiddenException("Only an admin can change the checklist.");
        Validate(steps);
        var version = Write(admin.UserId, steps, note.Trim(), DateTimeOffset.UtcNow);
        audit.Write(admin.UserId, "sop.publish", null, $"version {version}: {steps.Count} steps");
        return version;
    }

    static void Validate(IReadOnlyList<SopStep> steps)
    {
        if (steps.Count == 0) throw new ClaimRefused("The checklist needs at least one step.");
        var known = Categories.All.Select(k => k.Code).ToHashSet();
        foreach (var g in steps.GroupBy(s => s.Category))
        {
            if (!known.Contains(g.Key)) throw new ClaimRefused($"Unknown category {g.Key}.");
            if (g.Count() > MaxPerCategory) throw new ClaimRefused($"{g.Key} has more than {MaxPerCategory} steps.");
            if (g.Select(s => s.Code).Distinct().Count() != g.Count()) throw new ClaimRefused($"{g.Key} has two steps with the same code.");
        }
        foreach (var s in steps)
        {
            if (string.IsNullOrWhiteSpace(s.Code) || s.Code.Length > 20) throw new ClaimRefused("Each step needs a short code.");
            if (string.IsNullOrWhiteSpace(s.Text) || s.Text.Length > MaxText) throw new ClaimRefused($"Step {s.Code}: the text must be 1 to {MaxText} characters.");
            if (s.Kind is not ("tick" or "choice")) throw new ClaimRefused($"Step {s.Code}: kind must be tick or choice.");
            if (s.Kind == "choice" && (s.Choices is null || s.Choices.Split('|').Length < 2)) throw new ClaimRefused($"Step {s.Code}: a choice needs at least two options.");
        }
    }

    int Write(long? by, IReadOnlyList<SopStep> steps, string note, DateTimeOffset now)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        using var v = c.CreateCommand(); v.Transaction = tx;
        v.CommandText = "INSERT INTO sop_versions(version, created_at, created_by, note) VALUES((SELECT COALESCE(MAX(version), 0) + 1 FROM sop_versions), $t, $by, $n) RETURNING version";
        v.Parameters.AddWithValue("$t", FollowupDb.Stamp(now)); v.Parameters.AddWithValue("$by", (object?)by ?? DBNull.Value); v.Parameters.AddWithValue("$n", note);
        var version = (int)(long)v.ExecuteScalar()!;
        foreach (var s in steps)
        {
            using var q = c.CreateCommand(); q.Transaction = tx;
            q.CommandText = "INSERT INTO sop_steps(version, category, code, text, sort, kind, optional, choices) VALUES($v, $c, $code, $t, $s, $k, $o, $ch)";
            q.Parameters.AddWithValue("$v", version); q.Parameters.AddWithValue("$c", s.Category); q.Parameters.AddWithValue("$code", s.Code.Trim());
            q.Parameters.AddWithValue("$t", s.Text.Trim()); q.Parameters.AddWithValue("$s", s.Sort); q.Parameters.AddWithValue("$k", s.Kind);
            q.Parameters.AddWithValue("$o", s.Optional ? 1 : 0); q.Parameters.AddWithValue("$ch", (object?)s.Choices ?? DBNull.Value);
            q.ExecuteNonQuery();
        }
        tx.Commit();
        return version;
    }

    /// <summary>Whole percent of steps done; 0 when there are none.</summary>
    public static double Percent(int done, int total) => total <= 0 ? 0 : Math.Round(100.0 * done / total, MidpointRounding.AwayFromZero);
}
