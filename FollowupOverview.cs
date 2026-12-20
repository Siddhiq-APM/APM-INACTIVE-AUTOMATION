using System.Globalization;

namespace ApmIa;

public sealed record OverviewCat(string Code, string Title, int Devices, int Held, int InProgress, int Free, int ClosedToday, int MadeLive);
public sealed record AgeBand(string Label, int Count);
public sealed record OverviewView(int TotalDevices, int TotalHeld, int TotalInProgress, int TotalFree, int ClosedToday, int MadeLive, IReadOnlyList<OverviewCat> Categories, IReadOnlyList<AgeBand> Ages);

/// <summary>Counts per category for the follow-up overview: devices now, held, in progress, free, closed and made live today (IST).</summary>
public sealed class OverviewService(FollowupDb db, StateStore store, AssignmentService assignments)
{
    public OverviewView Get(DateTimeOffset now)
    {
        var today = JournalStore.IstDay(now);
        var cats = store.Read().Categories;
        var main = cats.Select(kv => (Imei: kv.Key, Main: Categories.MainCategory(kv.Value.Keys))).Where(x => x.Main is not null).ToList();
        var held = new Dictionary<string, int>(); var progress = new Dictionary<string, int>(); var closed = new Dictionary<string, int>(); var live = new Dictionary<string, int>();
        using (var c = db.Open())
        {
            Fill(c, "SELECT category, COUNT(*) FROM assignments WHERE released_at IS NULL GROUP BY category", held);
            Fill(c, "SELECT category, COUNT(*) FROM followups WHERE closed_at IS NULL GROUP BY category", progress);
            using var q = c.CreateCommand(); q.CommandText = "SELECT category, closed_at, final_status FROM followups WHERE closed_at IS NOT NULL ORDER BY id DESC LIMIT 5000";
            using var r = q.ExecuteReader();
            while (r.Read())
            {
                if (JournalStore.IstDay(DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture)) != today) continue;
                var k = r.GetString(0); closed[k] = closed.GetValueOrDefault(k) + 1;
                if (!r.IsDBNull(2) && r.GetString(2).StartsWith("Solved", StringComparison.Ordinal)) live[k] = live.GetValueOrDefault(k) + 1;
            }
        }
        var rows = Categories.All.Select(k => new OverviewCat(k.Code, k.Title, main.Count(x => x.Main == k.Code), held.GetValueOrDefault(k.Code), progress.GetValueOrDefault(k.Code),
            assignments.Unassigned(k.Code, int.MaxValue).Count, closed.GetValueOrDefault(k.Code), live.GetValueOrDefault(k.Code))).ToList();
        int Age(TimeSpan lo, TimeSpan? hi) => main.Count(x => { var d = now - cats[x.Imei][x.Main!].Since; return d >= lo && (hi is null || d < hi); });
        var ages = new List<AgeBand> { new("Under 1 day", Age(TimeSpan.MinValue, TimeSpan.FromDays(1))), new("1 to 3 days", Age(TimeSpan.FromDays(1), TimeSpan.FromDays(3))),
            new("3 to 7 days", Age(TimeSpan.FromDays(3), TimeSpan.FromDays(7))), new("Over 7 days", Age(TimeSpan.FromDays(7), null)) };
        return new(main.Count, rows.Sum(x => x.Held), rows.Sum(x => x.InProgress), rows.Sum(x => x.Free), rows.Sum(x => x.ClosedToday), rows.Sum(x => x.MadeLive), rows, ages);
    }

    static void Fill(Microsoft.Data.Sqlite.SqliteConnection c, string sql, Dictionary<string, int> into)
    {
        using var q = c.CreateCommand(); q.CommandText = sql; using var r = q.ExecuteReader();
        while (r.Read()) into[r.GetString(0)] = (int)r.GetInt64(1);
    }
}

public sealed record TrackerQuery { public string? Category { get; init; } public long? Owner { get; init; } public string? Status { get; init; } public string? Q { get; init; } public int Page { get; init; } = 1; public int PageSize { get; init; } = 50; }
public sealed record TrackerRow(string Imei, string Vehicle, string Franchisee, string Category, string? Owner, long? OwnerId, string Status, DateTimeOffset Since);
public sealed record TrackerPage(int Total, int Page, int PageSize, IReadOnlyList<TrackerRow> Rows);

/// <summary>Every device with an open category, who holds it and how far it is; filtered and paged on the server. Support sees only their own devices.</summary>
public sealed class TrackerService(FollowupDb db, StateStore store, UserService users)
{
    public TrackerPage Get(Session viewer, TrackerQuery q, DateTimeOffset now) => Page(All(viewer, q, now), q);

    public string DealerOf(string imei) => store.Read().Devices.FirstOrDefault(d => d.Imei == imei)?.Franchisee ?? "";

    /// <summary>Every row, for the dealers page (callers decide who may see it).</summary>
    public IReadOnlyList<TrackerRow> Everything(DateTimeOffset now) => Build(true, 0, new TrackerQuery(), now);

    public IReadOnlyList<TrackerRow> All(Session viewer, TrackerQuery q, DateTimeOffset now) => Build(viewer.Role is Role.Lead or Role.Admin, viewer.UserId, q, now);

    IReadOnlyList<TrackerRow> Build(bool privileged, long viewerId, TrackerQuery q, DateTimeOffset now)
    {
        var state = store.Read(); var vehicles = state.Devices.ToDictionary(d => d.Imei);
        var names = users.List().ToDictionary(u => u.Id, u => u.DisplayName);
        var owner = new Dictionary<string, (long Id, DateTimeOffset? Hold)>(); var open = new HashSet<string>(); var watching = new HashSet<string>();
        using (var c = db.Open())
        {
            Read(c, "SELECT imei, assignee_id, hold_until FROM assignments WHERE released_at IS NULL", r => owner[r.GetString(0)] = (r.GetInt64(1), r.IsDBNull(2) ? null : DateTimeOffset.Parse(r.GetString(2), CultureInfo.InvariantCulture)));
            Read(c, "SELECT imei FROM followups WHERE closed_at IS NULL", r => open.Add(r.GetString(0)));
            Read(c, "SELECT imei, until FROM watches WHERE ended_at IS NULL", r => { if (DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture) > now) watching.Add(r.GetString(0)); });
        }
        var rows = new List<TrackerRow>();
        foreach (var (imei, cats) in state.Categories)
        {
            if (Categories.MainCategory(cats.Keys) is not { } main) continue;
            owner.TryGetValue(imei, out var o); var held = owner.ContainsKey(imei);
            if (!privileged && !(held && o.Id == viewerId)) continue;
            var status = held ? (o.Hold is { } h && h > now ? "on hold" : open.Contains(imei) ? "in progress" : "taken") : watching.Contains(imei) ? "watching" : "not taken";
            vehicles.TryGetValue(imei, out var d);
            rows.Add(new(imei, d?.Vehicle ?? "", d?.Franchisee ?? "", main, held ? names.GetValueOrDefault(o.Id) : null, held ? o.Id : null, status, cats[main].Since));
        }
        IEnumerable<TrackerRow> f = rows;
        if (!string.IsNullOrWhiteSpace(q.Category)) f = f.Where(r => r.Category == q.Category);
        if (q.Owner is { } who) f = f.Where(r => r.OwnerId == who);
        if (!string.IsNullOrWhiteSpace(q.Status)) f = f.Where(r => r.Status == q.Status!.ToLowerInvariant());
        if (!string.IsNullOrWhiteSpace(q.Q)) f = f.Where(r => r.Imei.Contains(q.Q!, StringComparison.OrdinalIgnoreCase) || r.Vehicle.Contains(q.Q!, StringComparison.OrdinalIgnoreCase) || r.Franchisee.Contains(q.Q!, StringComparison.OrdinalIgnoreCase));
        return f.OrderBy(r => r.Since).ThenBy(r => r.Imei, StringComparer.Ordinal).ToList();
    }

    static TrackerPage Page(IReadOnlyList<TrackerRow> all, TrackerQuery q)
    {
        var size = Math.Clamp(q.PageSize, 1, 200); var page = Math.Max(1, q.Page);
        return new(all.Count, page, size, all.Skip((page - 1) * size).Take(size).ToList());
    }

    static void Read(Microsoft.Data.Sqlite.SqliteConnection c, string sql, Action<Microsoft.Data.Sqlite.SqliteDataReader> each)
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = sql; using var r = cmd.ExecuteReader(); while (r.Read()) each(r);
    }
}
