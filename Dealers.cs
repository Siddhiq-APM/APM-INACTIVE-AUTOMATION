namespace ApmIa;

public sealed record DealerRow(string Name, int Devices, int Held, int InProgress, int MadeLive);

/// <summary>Devices needing follow-up grouped by dealer (franchisee as stored from the portal reads); "Not known" where no dealer was read yet.</summary>
public sealed class DealerService(FollowupDb db, TrackerService tracker)
{
    public const string Unknown = "Not known";
    static string Name(string? s) => string.IsNullOrWhiteSpace(s) ? Unknown : s.Trim();
    static string Key(TrackerRow r) => Name(r.Franchisee);

    public IReadOnlyList<DealerRow> List(DateTimeOffset now)
    {
        var rows = tracker.Everything(now).GroupBy(Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var live = Live().Select(i => (Imei: i, Dealer: tracker.DealerOf(i))).Where(x => x.Dealer is not null).GroupBy(x => Name(x.Dealer), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        return rows.Keys.Union(live.Keys, StringComparer.OrdinalIgnoreCase).Select(k => { var g = rows.GetValueOrDefault(k) ?? []; return new DealerRow(k, g.Count, g.Count(r => r.OwnerId is not null), g.Count(r => r.Status == "in progress"), live.GetValueOrDefault(k)); })
            .OrderByDescending(d => d.Devices).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public IReadOnlyList<TrackerRow> Detail(string dealer, DateTimeOffset now) => tracker.Everything(now).Where(r => string.Equals(Key(r), dealer.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();

    HashSet<string> Live()
    {
        var set = new HashSet<string>();
        using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = "SELECT DISTINCT imei FROM followups WHERE closed_at IS NOT NULL AND final_status LIKE 'Solved%'";
        using var r = q.ExecuteReader(); while (r.Read()) set.Add(r.GetString(0));
        return set;
    }
}
