namespace ApmIa;

public sealed record DropdownOption(long Id, string List, string Value, string Scope, bool Approved, string AddedBy, string AddedAt);

/// <summary>Options people add to the follow-up dropdowns. A Support person's addition waits for a lead or admin; only approved ones are offered or accepted.
/// Scope is the device category for sub-category and solution, empty for the other lists.</summary>
public sealed class DropdownOptions(FollowupDb db, Audit audit)
{
    public const int MaxLength = 80;
    const int Waiting = 0, Live = 1, Gone = 2;

    static IEnumerable<string> BuiltIn(string list, string scope) => list switch
    {
        "callOutcome" => FollowupCodes.CallOutcomes.SelectMany(x => new[] { x.Code, x.Title }),
        "customerSaid" => FollowupCodes.CustomerSaid.SelectMany(x => new[] { x.Code, x.Title }),
        "deviceStatus" => FollowupCodes.DeviceStatus,
        "pendingStatus" => FollowupCodes.PendingStatus,
        "finalStatus" => FollowupCodes.FinalStatus,
        "subCategory" => FollowupLists.Subs.GetValueOrDefault(scope) ?? [],
        "solution" => FollowupLists.Solutions.GetValueOrDefault(scope) ?? [],
        "actionBucket" => FollowupService.ActionBuckets,
        "letterStatus" => FollowupService.LetterStatuses,
        _ => throw new ClaimRefused("That list cannot take new options."),
    };

    static bool Scoped(string list) => list is "subCategory" or "solution";

    static List<DropdownOption> Read(FollowupDb db, string where, params (string Name, object Value)[] args)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT o.id, o.list, o.value, o.scope, o.status, COALESCE(u.display_name, ''), o.added_at FROM dropdown_options o LEFT JOIN users u ON u.id = o.added_by WHERE " + where + " ORDER BY o.id";
        foreach (var (n, v) in args) q.Parameters.AddWithValue(n, v);
        using var r = q.ExecuteReader(); var all = new List<DropdownOption>();
        while (r.Read()) all.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4) == Live, r.GetString(5), r.GetString(6)));
        return all;
    }

    /// <summary>The approved additions to a list; scopes narrows sub-category and solution to the device's categories.</summary>
    public static IEnumerable<string> Approved(FollowupDb db, string list, params string[] scopes) =>
        Read(db, "o.status = 1 AND o.list = $l", ("$l", list)).Where(o => scopes.Length == 0 || scopes.Contains(o.Scope)).Select(o => o.Value);

    /// <summary>Everything waiting or live, for the lead's list.</summary>
    public List<DropdownOption> All() => Read(db, "o.status < 2");

    /// <summary>Returns true when the option is live at once (a lead or admin added it), false when it waits for approval.</summary>
    public bool Add(Session s, string? list, string? value, string? scope, DateTimeOffset now)
    {
        list ??= ""; value = (value ?? "").Trim(); scope = Scoped(list) ? (scope ?? "").Trim() : "";
        var builtIn = BuiltIn(list, scope);
        if (value.Length is 0 or > MaxLength || value.Any(char.IsControl)) throw new ClaimRefused($"An option is 1 to {MaxLength} characters.");
        if (Scoped(list) && !FollowupLists.Subs.ContainsKey(scope)) throw new ClaimRefused("Open a device first, then add the option there.");
        // "Solved..." counts as fixed in reports, and only the two built-in ones go through the live check.
        if (list == "finalStatus" && value.StartsWith("Solved", StringComparison.OrdinalIgnoreCase)) throw new ClaimRefused("A new final status cannot start with \"Solved\".");
        bool Same(string x) => x.Equals(value, StringComparison.OrdinalIgnoreCase);
        var mine = Read(db, "o.list = $l AND o.scope = $s", ("$l", list), ("$s", scope)).FirstOrDefault(o => Same(o.Value));
        if (builtIn.Any(Same) || (mine is not null && All().Any(o => o.Id == mine.Id))) throw new ClaimRefused("That option is already there, or waiting for approval.");
        var live = s.Role is Role.Lead or Role.Admin;
        Exec("INSERT INTO dropdown_options(list, value, scope, status, added_by, added_at) VALUES($l, $v, $s, $st, $u, $t) " +
             "ON CONFLICT(list, scope, value) DO UPDATE SET status = $st, added_by = $u, added_at = $t",
             ("$l", list), ("$v", value), ("$s", scope), ("$st", live ? Live : Waiting), ("$u", s.UserId), ("$t", FollowupDb.Stamp(now)));
        audit.Write(s.UserId, "option.add", null, $"{list}: {value}");
        return live;
    }

    /// <summary>Approve a waiting option, or remove one (waiting or live). Records already saved with it keep their text.</summary>
    public void Decide(Session s, long id, bool approve)
    {
        if (s.Role is not (Role.Lead or Role.Admin)) throw new ForbiddenException("Only a team lead or admin can approve options.");
        var o = All().FirstOrDefault(x => x.Id == id) ?? throw new ClaimRefused("No such option.");
        Exec("UPDATE dropdown_options SET status = $st, decided_by = $u WHERE id = $i", ("$st", approve ? Live : Gone), ("$u", s.UserId), ("$i", id));
        audit.Write(s.UserId, approve ? "option.approve" : "option.remove", null, $"{o.List}: {o.Value}");
    }

    void Exec(string sql, params (string Name, object Value)[] args)
    {
        using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = sql;
        foreach (var (n, v) in args) q.Parameters.AddWithValue(n, v);
        q.ExecuteNonQuery();
    }
}
