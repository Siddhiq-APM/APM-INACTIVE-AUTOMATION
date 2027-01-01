using System.Globalization;

namespace ApmIa;

/// <summary>A person's follow-up report, built from the notes they wrote. Support sees only their own; Lead and Admin see everyone, or one person.
/// Counts only: no remarks, no customer details.</summary>
public sealed class MyReports(FollowupDb db, ApmDetails? apm = null)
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

    /// <summary>The same window as an Excel file: one row per person per day (first and last activity, time on the app, counts) and every note written.
    /// The notes sheet has the person's own remarks but never the voice text, and no owner, address or mobile number.</summary>
    public (byte[] Bytes, string Person) Workbook(Session viewer, DateOnly from, DateOnly to, long? person, AppState? state = null)
    {
        if (viewer.Role == Role.Support) { if (person is { } p && p != viewer.UserId) throw new ForbiddenException("You can only see your own report."); person = viewer.UserId; }
        if (to < from) (from, to) = (to, from);
        var a = FollowupDb.Stamp(Start(from)); var b = FollowupDb.Stamp(Start(to.AddDays(1)));
        static DateTimeOffset T(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture).ToOffset(Ist);
        static string Hm(DateTimeOffset? t) => t?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "";
        using var c = db.Open();
        List<string[]> Rows(string sql, int n)
        {
            using var q = c.CreateCommand(); q.CommandText = sql;
            q.Parameters.AddWithValue("$a", a); q.Parameters.AddWithValue("$b", b); q.Parameters.AddWithValue("$p", person is { } v ? v : DBNull.Value);
            using var r = q.ExecuteReader(); var l = new List<string[]>();
            while (r.Read()) l.Add(Enumerable.Range(0, n).Select(i => r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture) ?? "").ToArray());
            return l;
        }
        // first and last thing each person did per India day, from the audit table. What the app wrote by itself (phone results,
        // firmware runs, bulk sends still going) is not the person working. "signed out" only when signing out came last.
        var days = Rows("SELECT a.user_id, u.display_name, substr(datetime(a.at, '+330 minutes'), 1, 10), MIN(a.at), MAX(a.at || CASE WHEN a.action = 'logout' THEN '|out' ELSE '|' END) " +
            "FROM audit a JOIN users u ON u.id = a.user_id WHERE a.at >= $a AND a.at < $b AND ($p IS NULL OR a.user_id = $p) " +
            "AND a.action NOT IN ('sms.result', 'sms.reply', 'sms.auto', 'command.auto', 'watch.start', 'denied') GROUP BY 1, 3 ORDER BY 3, 2", 5);
        var counts = Rows("SELECT e.by_id, substr(datetime(e.at, '+330 minutes'), 1, 10), COUNT(*), COUNT(DISTINCT e.followup_id) FROM followup_entries e WHERE e.at >= $a AND e.at < $b AND ($p IS NULL OR e.by_id = $p) GROUP BY 1, 2", 4)
            .ToDictionary(x => (x[0], x[1]), x => (x[2], x[3]));
        var closed = Rows("SELECT f.assignee_id, substr(datetime(f.closed_at, '+330 minutes'), 1, 10), COUNT(*) FROM followups f WHERE f.closed_at >= $a AND f.closed_at < $b AND ($p IS NULL OR f.assignee_id = $p) GROUP BY 1, 2", 3)
            .ToDictionary(x => (x[0], x[1]), x => x[2]);
        var summary = new List<string[]> { new[] { "Date", "Person", "First activity (IST)", "Signed out / last activity (IST)", "How it ended", "Time on the app (h:mm)", "Notes written", "Devices followed up", "Follow-ups closed" } };
        int dayCount = 0, noteSum = 0, devSum = 0, closeSum = 0; var spent = TimeSpan.Zero;
        foreach (var d in days)
        {
            var last = d[4].Split('|'); var first = T(d[3]); var end = T(last[0]); var span = end - first;
            counts.TryGetValue((d[0], d[2]), out var n); closed.TryGetValue((d[0], d[2]), out var cl);
            summary.Add([d[2], d[1], Hm(first), Hm(end), last[1] == "out" ? "signed out" : "last activity (did not sign out)",
                $"{(int)span.TotalHours}:{span.Minutes:00}", n.Item1 ?? "0", n.Item2 ?? "0", cl ?? "0"]);
            dayCount++; noteSum += int.Parse(n.Item1 ?? "0"); devSum += int.Parse(n.Item2 ?? "0"); closeSum += int.Parse(cl ?? "0"); spent += span;
        }
        var notes = new List<string[]> { new[] { "Date", "Time (IST)", "Person", "IMEI", "Category", "Call outcome", "Customer said", "Device status", "Pending status", "Final status", "Sub-category", "Solution", "Action", "Next follow-up", "Tomorrow category", "Remarks" } };
        foreach (var r in Rows("SELECT e.at, u.display_name, f.imei, f.category, e.call_outcome, e.customer_said, e.device_status, e.pending_status, e.final_status, e.sub_category, e.solution, e.action_bucket, e.next_followup, e.tomorrow_category, e.remarks " +
            "FROM followup_entries e JOIN followups f ON f.id = e.followup_id JOIN users u ON u.id = e.by_id WHERE e.at >= $a AND e.at < $b AND ($p IS NULL OR e.by_id = $p) ORDER BY e.at", 15))
        { var t = T(r[0]); notes.Add([t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Hm(t), .. r[1..]]); }
        var who = person is null ? "All team" : Rows("SELECT display_name FROM users WHERE id = $p", 1).FirstOrDefault()?[0] ?? "Unknown";
        var cover = new List<string[]>
        {
            new[] { "APM Inactive Automation – Follow-up report", "" }, new[] { "Prepared for", who },
            new[] { "Period", $"{from.ToString("dd MMM yyyy", CultureInfo.InvariantCulture)} to {to.ToString("dd MMM yyyy", CultureInfo.InvariantCulture)} (India time)" },
            new[] { "Generated", DateTimeOffset.UtcNow.ToOffset(Ist).ToString("dd MMM yyyy, HH:mm", CultureInfo.InvariantCulture) + " IST" }, new[] { "", "" },
            new[] { "Days on the app", dayCount.ToString(CultureInfo.InvariantCulture) }, new[] { "Time on the app (h:mm)", $"{(int)spent.TotalHours}:{spent.Minutes:00}" },
            new[] { "Notes written", noteSum.ToString(CultureInfo.InvariantCulture) }, new[] { "Devices followed up (added up per day)", devSum.ToString(CultureInfo.InvariantCulture) },
            new[] { "Follow-ups closed", closeSum.ToString(CultureInfo.InvariantCulture) }, new[] { "", "" },
            new[] { "Prepared by", who }, new[] { "Signature and date", "" }, new[] { "Reviewed by (team lead)", "" }, new[] { "Signature and date", "" },
        };
        // devices worked: what each person did, how many went live, what was sent, whether it went offline again or came back by itself, and why it is still inactive
        var worked = Rows("SELECT f.id, f.imei, f.category, u.display_name, COALESCE(f.final_status, ''), COALESCE(f.closed_at, ''), f.assignee_id FROM followups f JOIN users u ON u.id = f.assignee_id " +
            "WHERE f.id IN (SELECT e.followup_id FROM followup_entries e WHERE e.at >= $a AND e.at < $b AND ($p IS NULL OR e.by_id = $p)) OR (f.closed_at >= $a AND f.closed_at < $b AND ($p IS NULL OR f.assignee_id = $p)) ORDER BY u.display_name, f.id", 7);
        var cmds = Rows("SELECT e.followup_id, e.remarks FROM followup_entries e WHERE e.at >= $a AND e.at < $b AND e.remarks LIKE 'Command sent:%' AND ($p IS NULL OR e.by_id = $p) ORDER BY e.at", 2)
            .ToLookup(x => x[0], x => System.Text.RegularExpressions.Regex.Match(x[1], @"^Command sent: (.*?) to \d{15} -> (.*)$", System.Text.RegularExpressions.RegexOptions.Singleline) is { Success: true } m
                ? $"{m.Groups[1].Value} -> {(m.Groups[2].Value.Length > 70 ? m.Groups[2].Value[..70] + "…" : m.Groups[2].Value)}" : x[1].Replace("Command sent: ", ""));
        var relapsed = Rows("SELECT imei, owner_id, ended_at FROM watches WHERE outcome = 'relapsed' AND ended_at >= $a AND ended_at < $b AND ($p IS NULL OR owner_id = $p)", 3).ToLookup(x => (x[0], x[1]), x => T(x[2]));
        var cameBack = Rows("SELECT imei, owner_id, at FROM device_snapshots WHERE kind = 'online' AND at >= $a AND at < $b AND ($p IS NULL OR owner_id = $p)", 3).ToLookup(x => (x[0], x[1]), x => T(x[2]));
        string StillInactive(string imei)
        {
            if (state is null || !state.Status.ContainsKey(imei)) return "";
            var st = state.StateOf(imei, state.Devices.Any(d => d.Imei == imei && d.OffTn));
            var tn = st.Tn.Confirmed == Status.Inactive; var apm = st.Apm.Confirmed == Status.Inactive;
            if (!tn && !apm) return "No: live now";
            var cat = state.Categories.TryGetValue(imei, out var open) ? ApmIa.Categories.MainCategory(open.Keys) : null;
            return $"Yes: {(tn && apm ? "TN and APM" : tn ? "TN" : "APM")} inactive" + (cat is not null ? $" · {cat}: {(FollowupLists.Actions.TryGetValue(cat, out var a) ? a.Rule : "")}" : "");
        }
        (string Gsm, string Mcu) Versions(string imei)
        {
            if (apm?.Read(imei) is not { } saved) return ("", "");
            var read = ApmVersionSource.Read(saved.Device, saved.At);
            return (read.Gsm ?? "", read.Mcu ?? "");
        }
        var devices = new List<string[]> { new[] { "Person", "IMEI", "GSM version (APM)", "MCU version (APM)", "Category", "Result", "Commands sent", "Went offline again", "Came online by itself", "Still inactive now, and why" } };
        var people = new Dictionary<string, int[]>(); // devices, made live, offline again, came back, commands, still inactive
        foreach (var w in worked)
        {
            var live = w[4] is FollowupCodes.SolvedLive or FollowupCodes.SolvedLiveTn;
            var sent = cmds[w[0]].ToList(); var off = relapsed[(w[1], w[6])].ToList(); var back = cameBack[(w[1], w[6])].ToList(); var still = StillInactive(w[1]);
            var (gsm, mcu) = Versions(w[1]);
            devices.Add([w[3], w[1], gsm, mcu, w[2], w[5].Length == 0 ? "Open" : live ? "Made live: " + w[4] : "Closed: " + w[4], string.Join("; ", sent),
                off.Count > 0 ? "Yes, " + Hm(off[^1]) + " on " + off[^1].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "", back.Count > 0 ? "Yes, " + Hm(back[^1]) + " on " + back[^1].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "", still]);
            var p = people.TryGetValue(w[3], out var arr) ? arr : people[w[3]] = new int[6];
            p[0]++; p[1] += live ? 1 : 0; p[2] += off.Count > 0 ? 1 : 0; p[3] += back.Count > 0 ? 1 : 0; p[4] += sent.Count; p[5] += still.StartsWith("Yes") ? 1 : 0;
        }
        var perPerson = new List<string[]> { new[] { "Person", "Devices worked", "Made live", "Went offline again", "Came online by themselves", "Commands sent", "Still inactive now" } };
        perPerson.AddRange(people.OrderBy(x => x.Key).Select(x => new[] { x.Key }.Concat(x.Value.Select(n => n.ToString(CultureInfo.InvariantCulture))).ToArray()));
        return (Xlsx.Build([("Report", cover), ("Per person", perPerson), ("Days", summary), ("Devices", devices), ("Notes", notes)]), who);
    }
}
