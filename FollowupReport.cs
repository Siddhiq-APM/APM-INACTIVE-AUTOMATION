using System.Globalization;

namespace ApmIa;

public sealed record TeamRow(long UserId, string Name, string Role, int Open, int InProgress, int Done, double Percent, int Overdue, DateTimeOffset? LastActivity);
public sealed record PerfPerson(string Name, int Closed, int MadeLive);
public sealed record PerfCat(string Category, string Name, int Closed, int MadeLive);
public sealed record PerfDay(DateOnly Day, int Closed, int MadeLive);
public sealed record PerfView(int Closed, int MadeLive, IReadOnlyList<PerfPerson> ByPerson, IReadOnlyList<PerfCat> ByCategory, IReadOnlyList<PerfDay> Daily);
public sealed record TeamView(IReadOnlyList<TeamRow> Rows, IReadOnlyDictionary<string, int> Unassigned, int OpenEscalations);

/// <summary>Per person: devices held, follow-ups in progress, closed today (IST), average percent, overdue reminders, last activity.
/// Leads and admins see everyone and the pool; support sees only their own row.</summary>
public sealed class TeamService(FollowupDb db, AssignmentService assignments, FollowupService followups, EscalationService escalations, UserService users)
{
    /// <summary>Follow-ups closed in a window of IST days, and how many were made live, per person, per person and category, and per day. Support sees only their own.</summary>
    public PerfView Performance(Session viewer, DateOnly from, DateOnly to, string? category, DateTimeOffset now)
    {
        var privileged = viewer.Role is Role.Lead or Role.Admin;
        var names = users.List().ToDictionary(u => u.Id, u => u.DisplayName);
        var rows = new List<(long Who, string Cat, DateOnly Day, bool Live)>();
        using (var c = db.Open())
        {
            using var q = c.CreateCommand(); q.CommandText = "SELECT assignee_id, category, closed_at, final_status FROM followups WHERE closed_at IS NOT NULL";
            using var r = q.ExecuteReader();
            while (r.Read())
            {
                var day = JournalStore.IstDay(DateTimeOffset.Parse(r.GetString(2), CultureInfo.InvariantCulture));
                if (day < from || day > to) continue;
                if (!privileged && r.GetInt64(0) != viewer.UserId) continue;
                if (!string.IsNullOrWhiteSpace(category) && r.GetString(1) != category) continue;
                rows.Add((r.GetInt64(0), r.GetString(1), day, !r.IsDBNull(3) && r.GetString(3).StartsWith("Solved", StringComparison.Ordinal)));
            }
        }
        string N(long id) => names.GetValueOrDefault(id) ?? "Unknown";
        return new(rows.Count, rows.Count(x => x.Live),
            rows.GroupBy(x => N(x.Who)).Select(g => new PerfPerson(g.Key, g.Count(), g.Count(x => x.Live))).OrderByDescending(p => p.MadeLive).ThenBy(p => p.Name).ToList(),
            rows.GroupBy(x => (x.Cat, Name: N(x.Who))).Select(g => new PerfCat(g.Key.Cat, g.Key.Name, g.Count(), g.Count(x => x.Live))).OrderBy(p => p.Category).ThenBy(p => p.Name).ToList(),
            rows.GroupBy(x => x.Day).Select(g => new PerfDay(g.Key, g.Count(), g.Count(x => x.Live))).OrderByDescending(d => d.Day).ToList());
    }

    /// <summary>Plain text for the daily meeting: one line per person (held now, closed and made live on that day).</summary>
    public string MeetingText(Session viewer, DateOnly day, DateTimeOffset now)
    {
        var team = Get(viewer, now); var perf = Performance(viewer, day, day, null, now);
        var lines = team.Rows.Select(r => { var p = perf.ByPerson.FirstOrDefault(x => x.Name == r.Name); return $"{r.Name}: holding {r.Open}, in progress {r.InProgress}, closed {p?.Closed ?? 0}, made live {p?.MadeLive ?? 0}, overdue reminders {r.Overdue}"; });
        return $"Follow-up report {day:yyyy-MM-dd}\n" + string.Join('\n', lines) + $"\nTotal closed {perf.Closed}, made live {perf.MadeLive}. Open escalations: {team.OpenEscalations}.";
    }

    public TeamView Get(Session viewer, DateTimeOffset now)
    {
        var privileged = viewer.Role is Role.Lead or Role.Admin;
        var today = JournalStore.IstDay(now);
        var done = new Dictionary<long, int>(); var overdue = new Dictionary<long, int>(); var last = new Dictionary<long, DateTimeOffset>();
        using (var c = db.Open())
        {
            using (var q = c.CreateCommand())
            {
                q.CommandText = "SELECT a.user_id, a.at FROM audit a WHERE a.action = 'followup.close' AND a.user_id IS NOT NULL";
                using var r = q.ExecuteReader();
                while (r.Read()) if (JournalStore.IstDay(DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture)) == today) done[r.GetInt64(0)] = done.GetValueOrDefault(r.GetInt64(0)) + 1;
            }
            using (var q = c.CreateCommand())
            {
                q.CommandText = "SELECT p.by_id, COUNT(*) FROM pauses p JOIN followups f ON f.id = p.followup_id WHERE p.resumed_at IS NULL AND f.closed_at IS NULL AND p.remind_at < $t GROUP BY p.by_id";
                q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now));
                using var r = q.ExecuteReader(); while (r.Read()) overdue[r.GetInt64(0)] = (int)r.GetInt64(1);
            }
            using (var q = c.CreateCommand())
            {
                q.CommandText = "SELECT user_id, MAX(at) FROM audit WHERE user_id IS NOT NULL AND action LIKE 'followup.%' GROUP BY user_id";
                using var r = q.ExecuteReader(); while (r.Read()) last[r.GetInt64(0)] = DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture);
            }
        }
        var rows = new List<TeamRow>();
        foreach (var u in users.List().Where(u => u.Active && (privileged || u.Id == viewer.UserId)))
        {
            var held = assignments.OpenOf(u.Id);
            var open = held.Select(h => followups.Get(h.Imei)).Where(f => f.Open is not null).ToList();
            rows.Add(new(u.Id, u.DisplayName, u.Role.ToString(), held.Count, open.Count, done.GetValueOrDefault(u.Id), open.Count == 0 ? 0 : Math.Round(open.Average(f => f.Percent)),
                overdue.GetValueOrDefault(u.Id), last.TryGetValue(u.Id, out var l) ? l : null));
        }
        var pool = privileged ? Categories.All.ToDictionary(k => k.Code, k => assignments.Unassigned(k.Code, int.MaxValue).Count) : new Dictionary<string, int>();
        return new(rows, pool, privileged ? escalations.Open(viewer).Count : 0);
    }
}

public static class FollowupReport
{
    /// <summary>The tracker as a sheet: device, vehicle, dealer, category, who holds it, status, since when. No owner, address or mobile of the vehicle.</summary>
    public static byte[] BuildTracker(IReadOnlyList<TrackerRow> rows) => Xlsx.Build([("Tracker", [["IMEI", "Vehicle", "Dealer", "Category", "Held by", "Status", "Category since (IST)", "Customer said"],
        .. rows.Select(r => new[] { r.Imei, r.Vehicle, r.Franchisee, r.Category, r.Owner ?? "", r.Status, r.Since.ToOffset(TimeSpan.FromHours(5.5)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), r.Customer ?? "" })])]);

    /// <summary>One sheet per view, no IMEIs and no personal data: names are the team's own display names only.</summary>
    public static byte[] Build(TeamView v) => Xlsx.Build([
        ("Team", [["Name", "Role", "Devices held", "In progress", "Closed today", "Average percent", "Overdue reminders", "Last activity (IST)"],
            .. v.Rows.Select(r => new[] { r.Name, r.Role, r.Open.ToString(CultureInfo.InvariantCulture), r.InProgress.ToString(CultureInfo.InvariantCulture), r.Done.ToString(CultureInfo.InvariantCulture),
                r.Percent.ToString(CultureInfo.InvariantCulture), r.Overdue.ToString(CultureInfo.InvariantCulture), r.LastActivity?.ToOffset(TimeSpan.FromHours(5.5)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "" })]),
        ("Not yet held", [["Category", "Devices nobody holds"], .. v.Unassigned.Select(k => new[] { k.Key, k.Value.ToString(CultureInfo.InvariantCulture) })]),
    ]);
}
