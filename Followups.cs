using System.Globalization;
using Microsoft.Data.Sqlite;

namespace ApmIa;

/// <summary>What a fresh check found (filled by FreshCheckService). Closing a follow-up as live needs one taken in the last 10 minutes.</summary>
public sealed record FreshCheckResult(DateTimeOffset At, Status Tn, Status Apm, IReadOnlyList<string> CategoriesBefore, IReadOnlyList<string> CategoriesNow,
    string? MainBefore, string? MainNow, bool Changed, string? TnState,
    DateTimeOffset? StartedAt = null, int ApmSeconds = 0, int TnQueuedSeconds = 0, int TnSeconds = 0, IReadOnlyList<SnapPacket>? Packets = null,
    DateTimeOffset? TnLastDataAt = null, DateTimeOffset? ApmLastDataAt = null);

public sealed record Followup(long Id, string Imei, long AssigneeId, string Category, string Categories, int SopVersion, long OpenedBy, DateTimeOffset OpenedAt,
    DateTimeOffset? ClosedAt, string? FinalStatus, DateOnly? NextFollowup);

public sealed record FollowupEntry(string? CallOutcome, string? CustomerSaid, string? DeviceStatus, string? PendingStatus, string? FinalStatus, string? Remarks, DateOnly? NextFollowup, string? SubCategory = null, string? Solution = null,
    string? ActionBucket = null, string? LetterStatus = null, DateOnly? LetterDate = null,
    string? VoiceEn = null, string? VoiceOrig = null, string? VoiceLang = null, string? TomorrowCategory = null, TimeOnly? NextTime = null);
public sealed record EntryView(long Id, DateTimeOffset At, string ByName, FollowupEntry Entry) { public string? FinalStatus => Entry.FinalStatus; }

public sealed record StepView(string Category, string Code, string Text, string Kind, bool Optional, string? Choices, int Version, bool Done, string? ByName, DateTimeOffset? At, string? Note, string? Choice);
public sealed record HistoryRow(DateTimeOffset At, string? ByName, string Action, string? Detail);
public sealed record Pause(long Id, long FollowupId, string Reason, DateTimeOffset RemindAt, DateTimeOffset CreatedAt, DateTimeOffset? ResumedAt);
public sealed record FollowupView(Followup? Open, IReadOnlyList<Followup> History, IReadOnlyList<StepView> Steps, double Percent);

/// <summary>One follow-up per device at a time. The owner (or a team lead or admin, who then takes the device over) works the checklist,
/// writes entries and closes it. Entries and the history are append-only.</summary>
public sealed class FollowupService(FollowupDb db, AssignmentService assignments, SopService sop, AlertService alerts, StateStore store, WatchService? watches = null, SnapshotService? snaps = null)
{
    readonly Audit audit = new(db);
    static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(10);
    const int MaxRemarks = 1000;

    static bool Privileged(Session s) => s.Role is Role.Lead or Role.Admin;
    /// <summary>The moment a next follow-up falls due: that day in IST, at the chosen time or at its start.</summary>
    static DateTimeOffset IstAt(DateOnly d, TimeOnly? t) => new(d.ToDateTime(t ?? default), TimeSpan.FromHours(5.5));

    // ---- reading ----------------------------------------------------------------------------------------------------------
    const string Cols = "id, imei, assignee_id, category, categories, sop_version, opened_by, opened_at, closed_at, final_status, next_followup";
    static Followup Row(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetString(3), r.GetString(4), r.GetInt32(5), r.GetInt64(6),
        DateTimeOffset.Parse(r.GetString(7), CultureInfo.InvariantCulture), r.IsDBNull(8) ? null : DateTimeOffset.Parse(r.GetString(8), CultureInfo.InvariantCulture),
        r.IsDBNull(9) ? null : r.GetString(9), r.IsDBNull(10) ? null : DateOnly.Parse(r.GetString(10), CultureInfo.InvariantCulture));

    Followup? ById(long id)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = $"SELECT {Cols} FROM followups WHERE id = $id"; q.Parameters.AddWithValue("$id", id);
        using var r = q.ExecuteReader(); return r.Read() ? Row(r) : null;
    }

    /// <summary>A note written by someone other than the owner (an escalation answer). Append-only like every entry.</summary>
    public void AddNote(long followupId, long byId, string remarks, DateTimeOffset now)
    {
        var f = ById(followupId) ?? throw new ClaimRefused("No such follow-up.");
        Insert(f, byId, new(null, null, null, null, null, remarks.Length > MaxRemarks ? remarks[..MaxRemarks] : remarks, null), now);
    }

    /// <summary>Everything done to this device's follow-up, newest first: who, what, when. Read from the append-only audit log, so it outlives the device.</summary>
    public IReadOnlyList<HistoryRow> History(string imei)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT a.at, u.display_name, a.action, a.detail FROM audit a LEFT JOIN users u ON u.id = a.user_id WHERE a.imei = $i AND (a.action LIKE 'followup.%' OR a.action LIKE 'assignment.%' OR a.action LIKE 'escalation.%' OR a.action LIKE 'watch.%') ORDER BY a.id DESC LIMIT 1000";
        q.Parameters.AddWithValue("$i", imei);
        using var r = q.ExecuteReader(); var all = new List<HistoryRow>();
        while (r.Read()) all.Add(new(DateTimeOffset.Parse(r.GetString(0), CultureInfo.InvariantCulture), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)));
        return all;
    }

    public string? ImeiOf(long id) => ById(id)?.Imei;

    public FollowupView Get(string imei)
    {
        Followup? open = null; var history = new List<Followup>();
        using (var c = db.Open())
        {
            using var q = c.CreateCommand(); q.CommandText = $"SELECT {Cols} FROM followups WHERE imei = $i ORDER BY id DESC"; q.Parameters.AddWithValue("$i", imei);
            using var r = q.ExecuteReader();
            while (r.Read()) { var f = Row(r); if (f.ClosedAt is null) open = f; else history.Add(f); }
        }
        if (open is null) return new(null, history, [], 0);
        var state = new Dictionary<string, (bool Done, string? By, DateTimeOffset? At, string? Note, string? Choice)>();
        using (var c = db.Open())
        {
            using var q = c.CreateCommand();
            q.CommandText = "SELECT s.step_code, s.done, u.display_name, s.at, s.note, s.choice FROM followup_steps s JOIN users u ON u.id = s.by_id WHERE s.followup_id = $f";
            q.Parameters.AddWithValue("$f", open.Id);
            using var r = q.ExecuteReader();
            while (r.Read()) state[r.GetString(0)] = (r.GetInt64(1) == 1, r.GetString(2), DateTimeOffset.Parse(r.GetString(3), CultureInfo.InvariantCulture), r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5));
        }
        var steps = open.Categories.Split(',').SelectMany(cat => sop.Steps(cat, open.SopVersion)).Select(s =>
        {
            state.TryGetValue(s.Code, out var t);
            return new StepView(s.Category, s.Code, s.Text, s.Kind, s.Optional, s.Choices, open.SopVersion, t.Done, t.By, t.At, t.Note, t.Choice);
        }).ToList();
        var required = steps.Where(s => !s.Optional).ToList();
        return new(open, history, steps, SopService.Percent(required.Count(s => s.Done), required.Count));
    }

    /// <summary>For My work: per held device, the number of notes in the open follow-up, the newest call outcome, customer words and action, and the next follow-up date.</summary>
    public Dictionary<string, (int Notes, string? Outcome, string? Said, string? Bucket, DateOnly? Next)> NoteSummary(long userId)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT f.imei, (SELECT COUNT(*) FROM followup_entries e WHERE e.followup_id = f.id), l.call_outcome, l.customer_said, l.action_bucket, l.next_followup " +
                        "FROM followups f LEFT JOIN followup_entries l ON l.id = (SELECT MAX(id) FROM followup_entries WHERE followup_id = f.id) " +
                        "WHERE f.closed_at IS NULL AND f.assignee_id = $u";
        q.Parameters.AddWithValue("$u", userId);
        using var r = q.ExecuteReader(); var all = new Dictionary<string, (int, string?, string?, string?, DateOnly?)>();
        static string? S(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
        while (r.Read()) all[r.GetString(0)] = (r.GetInt32(1), S(r, 2), S(r, 3), S(r, 4), S(r, 5) is { } d ? DateOnly.Parse(d, CultureInfo.InvariantCulture) : null);
        return all;
    }

    /// <summary>The person's follow-ups that were opened and not closed, with when each was last touched (opened, a step ticked or a note added).</summary>
    public Dictionary<string, DateTimeOffset> InProgress(long userId)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT f.imei, MAX(f.opened_at, COALESCE((SELECT MAX(at) FROM followup_entries e WHERE e.followup_id = f.id), ''), COALESCE((SELECT MAX(at) FROM followup_steps s WHERE s.followup_id = f.id), '')) " +
                        "FROM followups f WHERE f.closed_at IS NULL AND f.assignee_id = $u";
        q.Parameters.AddWithValue("$u", userId);
        using var r = q.ExecuteReader(); var all = new Dictionary<string, DateTimeOffset>();
        while (r.Read()) all[r.GetString(0)] = DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture);
        return all;
    }

    public IReadOnlyList<EntryView> Entries(long followupId)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT e.id, e.at, u.display_name, e.call_outcome, e.customer_said, e.device_status, e.pending_status, e.final_status, e.remarks, e.next_followup, e.sub_category, e.solution, e.action_bucket, e.letter_status, e.letter_date, e.voice_en, e.voice_orig, e.voice_lang, e.tomorrow_category " +
                        "FROM followup_entries e JOIN users u ON u.id = e.by_id WHERE e.followup_id = $f ORDER BY e.id";
        q.Parameters.AddWithValue("$f", followupId);
        using var r = q.ExecuteReader(); var all = new List<EntryView>();
        static string? S(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
        while (r.Read()) all.Add(new(r.GetInt64(0), DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture), r.GetString(2),
            new(S(r, 3), S(r, 4), S(r, 5), S(r, 6), S(r, 7), S(r, 8), S(r, 9) is { } d ? DateOnly.Parse(d, CultureInfo.InvariantCulture) : null, S(r, 10), S(r, 11), S(r, 12), S(r, 13), S(r, 14) is { } ld ? DateOnly.Parse(ld, CultureInfo.InvariantCulture) : null, S(r, 15), S(r, 16), S(r, 17), S(r, 18))));
        return all;
    }

    /// <summary>The follow-ups this person held that were closed in a window of IST days, newest first.</summary>
    public IReadOnlyList<Followup> ClosedBy(long userId, DateOnly from, DateOnly to)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = $"SELECT {Cols} FROM followups WHERE assignee_id = $u AND closed_at IS NOT NULL ORDER BY closed_at DESC"; q.Parameters.AddWithValue("$u", userId);
        using var r = q.ExecuteReader(); var all = new List<Followup>();
        while (all.Count < 500 && r.Read())
        {
            var f = Row(r); var day = JournalStore.IstDay(f.ClosedAt!.Value);
            if (day >= from && day <= to) all.Add(f);
        }
        return all;
    }

    // ---- opening ----------------------------------------------------------------------------------------------------------
    /// <summary>The owner opens their device's follow-up. A team lead or admin may open anyone's (or a free device) and then holds it; the previous owner is told.</summary>
    public Followup Open(Session by, string imei, DateTimeOffset now)
    {
        var held = assignments.OpenFor(imei);
        if (held is not null && held.AssigneeId != by.UserId && !Privileged(by)) throw new ForbiddenException("This device is with someone else.");
        if (held is null || held.AssigneeId != by.UserId || Get(imei).Open is null) RequireLeft(by, imei); // starting or taking another device: refuse before anything moves
        if (held is null && !Privileged(by)) // starting a device nobody holds takes it, within the holding limit
        {
            if (assignments.ClaimImeis(by, [imei], now).Refused is [var no, ..]) throw new ClaimRefused(no.Why);
        }
        else if (held is null) assignments.AssignDevice(by, imei, by.UserId, now);
        else if (held.AssigneeId != by.UserId) TakeOver(by, imei, held, now);
        assignments.SetHold(imei, null); // opening early ends any wait for the next follow-up date
        var existing = Get(imei).Open;
        if (existing is not null)
        {
            Resume(existing.Id, now);
            if (existing.AssigneeId != by.UserId && assignments.OpenFor(imei) is { } a && a.AssigneeId != existing.AssigneeId) SetAssignee(existing.Id, a.AssigneeId);
            return ById(existing.Id)!;
        }
        var main = Categories.MainCategory(OpenCodes(imei)) ?? assignments.OpenFor(imei)!.Category;
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO followups(imei, assignee_id, category, categories, sop_version, opened_by, opened_at) VALUES($i, $a, $c, $c, $v, $by, $t) RETURNING id";
        q.Parameters.AddWithValue("$i", imei); q.Parameters.AddWithValue("$a", assignments.OpenFor(imei)!.AssigneeId); q.Parameters.AddWithValue("$c", main);
        q.Parameters.AddWithValue("$v", sop.Current()); q.Parameters.AddWithValue("$by", by.UserId); q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now));
        var id = (long)q.ExecuteScalar()!;
        audit.Write(by.UserId, "followup.open", imei, main, now);
        return ById(id)!;
    }

    IEnumerable<string> OpenCodes(string imei) => store.Read().Categories.TryGetValue(imei, out var cats) ? cats.Keys : [];

    /// <summary>A person with another follow-up that still has unticked required steps (and no pause) must leave it with a reason before starting a new one.</summary>
    void RequireLeft(Session by, string imei)
    {
        List<(long Id, string Imei)> mine = [];
        using (var c = db.Open())
        {
            using var q = c.CreateCommand();
            q.CommandText = "SELECT f.id, f.imei FROM followups f JOIN assignments a ON a.imei = f.imei AND a.released_at IS NULL WHERE f.closed_at IS NULL AND a.assignee_id = $u AND f.imei <> $i " +
                            "AND NOT EXISTS (SELECT 1 FROM pauses p WHERE p.followup_id = f.id AND p.resumed_at IS NULL)";
            q.Parameters.AddWithValue("$u", by.UserId); q.Parameters.AddWithValue("$i", imei);
            using var r = q.ExecuteReader(); while (r.Read()) mine.Add((r.GetInt64(0), r.GetString(1)));
        }
        foreach (var m in mine)
            if (Get(m.Imei).Percent < 100) throw new ClaimRefused($"Device {m.Imei} still has steps to do. Leave it with a reason and a reminder first, or finish it. (IMEI {m.Imei})");
    }

    public Pause Leave(Session by, long followupId, string reason, DateTimeOffset remindAt, DateTimeOffset now)
    {
        var f = Mine(by, followupId, now);
        if (string.IsNullOrWhiteSpace(reason)) throw new ClaimRefused("Say why you are leaving it.");
        if (reason.Length > 500) throw new ClaimRefused("The reason is too long.");
        if (remindAt <= now) throw new ClaimRefused("The reminder time must be in the future.");
        if (remindAt > now.AddDays(7)) throw new ClaimRefused("The reminder can be at most 7 days away.");
        Resume(f.Id, now);
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO pauses(followup_id, by_id, reason, remind_at, created_at) VALUES($f, $by, $r, $at, $t) RETURNING id";
        q.Parameters.AddWithValue("$f", f.Id); q.Parameters.AddWithValue("$by", by.UserId); q.Parameters.AddWithValue("$r", reason.Trim());
        q.Parameters.AddWithValue("$at", FollowupDb.Stamp(remindAt)); q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now));
        var id = (long)q.ExecuteScalar()!;
        audit.Write(by.UserId, "followup.leave", f.Imei, reason.Trim(), now);
        return new(id, f.Id, reason.Trim(), remindAt, now, null);
    }

    void Resume(long followupId, DateTimeOffset now)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "UPDATE pauses SET resumed_at = $t WHERE followup_id = $f AND resumed_at IS NULL";
        q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now)); q.Parameters.AddWithValue("$f", followupId); q.ExecuteNonQuery();
    }

    public IReadOnlyList<Pause> Pauses(long followupId)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT id, followup_id, reason, remind_at, created_at, resumed_at FROM pauses WHERE followup_id = $f ORDER BY id"; q.Parameters.AddWithValue("$f", followupId);
        using var r = q.ExecuteReader(); var all = new List<Pause>();
        static DateTimeOffset T(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture);
        while (r.Read()) all.Add(new(r.GetInt64(0), r.GetInt64(1), r.GetString(2), T(r.GetString(3)), T(r.GetString(4)), r.IsDBNull(5) ? null : T(r.GetString(5))));
        return all;
    }

    void SetAssignee(long id, long userId)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "UPDATE followups SET assignee_id = $a WHERE id = $id"; q.Parameters.AddWithValue("$a", userId); q.Parameters.AddWithValue("$id", id); q.ExecuteNonQuery();
    }

    /// <summary>A lead or admin who works someone else's device takes it over: the device and follow-up move to them, the owner is told, and it is on the record (call 3).</summary>
    void TakeOver(Session by, string imei, Assignment held, DateTimeOffset now)
    {
        var was = new UserService(db).Get(held.AssigneeId);
        assignments.AssignDevice(by, imei, by.UserId, now, notifyOthers: false);
        alerts.Raise(held.AssigneeId, AlertKind.HandOver, $"{by.DisplayName} took over device {imei} ({held.Category})", imei);
        audit.Write(by.UserId, "followup.takeover", imei, $"from {was?.Username}", now);
    }

    /// <summary>Who holds the device now (the assignment), falling back to the follow-up's recorded owner.</summary>
    public long? Holder(string imei) => assignments.OpenFor(imei)?.AssigneeId ?? Get(imei).Open?.AssigneeId;

    Followup Mine(Session by, long id, DateTimeOffset now)
    {
        var f = ById(id) ?? throw new ClaimRefused("No such follow-up.");
        if (f.ClosedAt is not null) throw new ClaimRefused("That follow-up is closed.");
        var owner = assignments.OpenFor(f.Imei)?.AssigneeId ?? f.AssigneeId;
        if (owner != by.UserId)
        {
            if (!Privileged(by)) throw new ForbiddenException("This follow-up belongs to someone else.");
            if (assignments.OpenFor(f.Imei) is { } held) { TakeOver(by, f.Imei, held, now); SetAssignee(f.Id, by.UserId); }
        }
        return f;
    }

    // ---- working ----------------------------------------------------------------------------------------------------------
    public void Tick(Session by, long followupId, string stepCode, bool done, string? note, string? choice, DateTimeOffset now)
    {
        var f = Mine(by, followupId, now);
        var step = Get(f.Imei).Steps.FirstOrDefault(s => s.Code == stepCode) ?? throw new ClaimRefused("That step is not on this checklist.");
        if (note is { Length: > MaxRemarks }) throw new ClaimRefused("The note is too long.");
        if (step.Kind == "choice" && done && (choice is null || !step.Choices!.Split('|').Contains(choice))) throw new ClaimRefused("Pick one of the options.");
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO followup_steps(followup_id, step_code, done, note, choice, by_id, at) VALUES($f, $s, $d, $n, $ch, $by, $t) " +
                        "ON CONFLICT(followup_id, step_code) DO UPDATE SET done = $d, note = $n, choice = $ch, by_id = $by, at = $t";
        q.Parameters.AddWithValue("$f", f.Id); q.Parameters.AddWithValue("$s", stepCode); q.Parameters.AddWithValue("$d", done ? 1 : 0);
        q.Parameters.AddWithValue("$n", (object?)note ?? DBNull.Value); q.Parameters.AddWithValue("$ch", (object?)choice ?? DBNull.Value);
        q.Parameters.AddWithValue("$by", by.UserId); q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now));
        q.ExecuteNonQuery();
        audit.Write(by.UserId, done ? "followup.tick" : "followup.untick", f.Imei, stepCode, now);
    }

    public static readonly string[] ActionBuckets = ["Call Follow-Up (Customer / Dealer)", "SMS Commands", "Firmware Command (FOTA)", "Escalate to Technical Solutions Head", "Field Service / RMA", "Letter to Person"];
    public static readonly string[] LetterStatuses = ["none", "prepared", "sent"];

    /// <summary>A lead's or admin's decision that overrides the automatic category for a device; the automatic one stays visible and in the history.</summary>
    public void ConfirmCategory(Session by, string imei, string category, DateTimeOffset now)
    {
        if (by.Role is not (Role.Lead or Role.Admin)) throw new ForbiddenException("Only a team lead or admin can confirm a category.");
        if (!Imports.IsImei(imei)) throw new ClaimRefused("Invalid IMEI.");
        if (!Categories.All.Any(k => k.Code == category)) throw new ClaimRefused("Choose a category from A1 to B6.");
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO category_confirm(imei, category, by_user, at) VALUES($i, $c, $u, $t) ON CONFLICT(imei) DO UPDATE SET category = $c, by_user = $u, at = $t";
        q.Parameters.AddWithValue("$i", imei); q.Parameters.AddWithValue("$c", category); q.Parameters.AddWithValue("$u", by.UserId); q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now));
        q.ExecuteNonQuery();
        audit.Write(by.UserId, "category.confirm", imei, category, now);
    }

    // The complaint date of the handover: the first time this app saw the device inactive (it has an open category). Never overwritten.
    readonly HashSet<string> firstSeen = [];
    public DateTimeOffset? FirstSeen(string imei)
    {
        using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = "SELECT first_at FROM device_first_seen WHERE imei = $i"; q.Parameters.AddWithValue("$i", imei);
        return q.ExecuteScalar() is string s ? DateTimeOffset.Parse(s, CultureInfo.InvariantCulture) : null;
    }
    /// <summary>Records the first sighting of each device once (the pass calls it for every device that has a category; known ones cost nothing).</summary>
    public void NoteFirstSeen(IEnumerable<(string Imei, DateTimeOffset At)> devices)
    {
        var fresh = devices.Where(d => !firstSeen.Contains(d.Imei)).ToList(); if (fresh.Count == 0) return;
        using var c = db.Open(); using var tx = c.BeginTransaction();
        foreach (var (imei, at) in fresh)
        {
            using var q = c.CreateCommand(); q.Transaction = tx; q.CommandText = "INSERT OR IGNORE INTO device_first_seen(imei, first_at) VALUES($i, $t)";
            q.Parameters.AddWithValue("$i", imei); q.Parameters.AddWithValue("$t", FollowupDb.Stamp(at)); q.ExecuteNonQuery();
        }
        tx.Commit();
        foreach (var (imei, _) in fresh) firstSeen.Add(imei);
    }

    public string? ConfirmedCategory(string imei)
    {
        using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = "SELECT category FROM category_confirm WHERE imei = $i"; q.Parameters.AddWithValue("$i", imei);
        return q.ExecuteScalar() as string;
    }

    static void Check(string? value, IEnumerable<string> allowed, string what) { if (value is not null && !allowed.Contains(value)) throw new ClaimRefused($"{what}: not a valid choice."); }

    void Validate(FollowupEntry e, DateTimeOffset now)
    {
        Check(e.CallOutcome, FollowupCodes.CallOutcomes.Select(x => x.Code).Concat(DropdownOptions.Approved(db, "callOutcome")), "Call outcome");
        Check(e.CustomerSaid, FollowupCodes.CustomerSaid.Select(x => x.Code).Concat(DropdownOptions.Approved(db, "customerSaid")), "Customer said");
        Check(e.DeviceStatus, FollowupCodes.DeviceStatus.Concat(DropdownOptions.Approved(db, "deviceStatus")), "Device status");
        Check(e.PendingStatus, FollowupCodes.PendingStatus.Concat(DropdownOptions.Approved(db, "pendingStatus")), "Pending status");
        Check(e.FinalStatus, FollowupCodes.FinalStatus.Concat(DropdownOptions.Approved(db, "finalStatus")), "Final status");
        Check(e.TomorrowCategory, Categories.All.Select(x => x.Code), "Tomorrow category");
        if (e.Remarks is { Length: > MaxRemarks }) throw new ClaimRefused($"Remarks can be at most {MaxRemarks} characters.");
        if (e.NextFollowup is { } d && d < JournalStore.IstDay(now)) throw new ClaimRefused("The next follow-up date cannot be in the past.");
        if (e.NextTime is { } t)
        {
            if (e.NextFollowup is not { } day) throw new ClaimRefused("Choose the follow-up date as well as the time.");
            if (IstAt(day, t) <= now) throw new ClaimRefused("The follow-up time must be in the future.");
        }
    }

    public long AddEntry(Session by, long followupId, FollowupEntry entry, DateTimeOffset now, FreshCheckResult? check = null)
    {
        var f = Mine(by, followupId, now);
        Validate(entry, now);
        // the device's own category list, or the call lists C (customer / vehicle) and Z (not diagnosed yet)
        bool In(IReadOnlyDictionary<string, string[]> d, string list, string cat, string v) => new[] { cat, "C", "Z" }.Any(k => d.TryGetValue(k, out var l) && l.Contains(v)) || DropdownOptions.Approved(db, list, cat).Contains(v);
        if (entry.SubCategory is { Length: > 0 } sc && !In(FollowupLists.Subs, "subCategory", f.Category, sc)) throw new ClaimRefused("That sub-category does not belong to " + f.Category + ".");
        if (entry.Solution is { Length: > 0 } so && !In(FollowupLists.Solutions, "solution", f.Category, so)) throw new ClaimRefused("That solution does not belong to " + f.Category + ".");
        if (entry.VoiceLang is not null && !VoiceService.Languages.Contains(entry.VoiceLang)) throw new ClaimRefused("Voice language: not a valid choice.");
        if ((entry.VoiceEn?.Length ?? 0) > 4000 || (entry.VoiceOrig?.Length ?? 0) > 4000) throw new ClaimRefused("The voice text is too long.");
        Check(entry.ActionBucket, ActionBuckets.Concat(DropdownOptions.Approved(db, "actionBucket")), "Action bucket");
        Check(entry.LetterStatus, LetterStatuses.Concat(DropdownOptions.Approved(db, "letterStatus")), "Letter status");
        if (entry.LetterStatus is not null && f.Category != "B6") throw new ClaimRefused("A letter status is only for devices in B6.");
        if (entry.LetterDate is { } ld2 && ld2 > JournalStore.IstDay(now)) throw new ClaimRefused("The letter date cannot be in the future.");
        var (mo, ms) = FollowupMap.FromSub(entry.SubCategory); // what the sub-category already says about the call; the person's own choice always wins
        if (string.IsNullOrEmpty(entry.CallOutcome) && mo is not null || string.IsNullOrEmpty(entry.CustomerSaid) && ms is not null)
            entry = entry with { CallOutcome = string.IsNullOrEmpty(entry.CallOutcome) ? mo : entry.CallOutcome, CustomerSaid = string.IsNullOrEmpty(entry.CustomerSaid) ? ms : entry.CustomerSaid };
        // A note closes the follow-up when it names a final status, or has a next date after today (then it comes back as pending that day).
        var future = entry.NextFollowup is { } nd && IstAt(nd, entry.NextTime) > now;
        string? closeAs = entry.FinalStatus is { Length: > 0 } fs ? (future && fs is FollowupCodes.SolvedLive or FollowupCodes.SolvedLiveTn ? "Follow-up in Progress" : fs) : future ? "Follow-up in Progress" : null;
        if (closeAs is null && entry.PendingStatus == "No Pending – Closed") throw new ClaimRefused("To close this follow-up choose a final status, or give a next follow-up date.");
        if (closeAs is not null) CheckLive(closeAs, check, now);
        var id = Insert(f, by.UserId, entry, now);
        var said = string.Join(' ', new[] { entry.CallOutcome, entry.CustomerSaid, entry.DeviceStatus, entry.PendingStatus, entry.FinalStatus }.Where(x => !string.IsNullOrEmpty(x)));
        audit.Write(by.UserId, "followup.entry", f.Imei, ((said + " " + entry.Remarks).Trim() is { Length: > 300 } t ? t[..300] : (said + " " + entry.Remarks).Trim()) + (entry.NextFollowup is { } d ? $" (next {d:yyyy-MM-dd})" : ""), now);
        if (closeAs is not null) Close(by, followupId, closeAs, entry.NextFollowup, check, now, entry.NextTime);
        return id;
    }

    long Insert(Followup f, long byId, FollowupEntry e, DateTimeOffset now)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO followup_entries(followup_id, at, by_id, call_outcome, customer_said, device_status, pending_status, final_status, remarks, next_followup, sub_category, solution, action_bucket, letter_status, letter_date, voice_en, voice_orig, voice_lang, tomorrow_category) " +
                        "VALUES($f, $t, $by, $co, $cs, $ds, $ps, $fs, $r, $nf, $sc, $so, $ab, $ls, $ld, $ve, $vo, $vl, $tc) RETURNING id";
        q.Parameters.AddWithValue("$f", f.Id); q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now)); q.Parameters.AddWithValue("$by", byId);
        foreach (var (n, v) in new[] { ("$co", e.CallOutcome), ("$cs", e.CustomerSaid), ("$ds", e.DeviceStatus), ("$ps", e.PendingStatus), ("$fs", e.FinalStatus), ("$r", e.Remarks), ("$sc", e.SubCategory), ("$so", e.Solution), ("$ab", e.ActionBucket), ("$ls", e.LetterStatus), ("$ve", e.VoiceEn), ("$vo", e.VoiceOrig), ("$tc", e.TomorrowCategory), ("$vl", e.VoiceLang) })
            q.Parameters.AddWithValue(n, (object?)v ?? DBNull.Value);
        q.Parameters.AddWithValue("$ld", e.LetterDate is { } ldd ? ldd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : DBNull.Value);
        q.Parameters.AddWithValue("$nf", e.NextFollowup is { } d ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : DBNull.Value);
        return (long)q.ExecuteScalar()!;
    }

    /// <summary>Closing as live needs a fresh check: TN and APM both live, or for "live on TN" TN live (the device may still be off APM).</summary>
    static void CheckLive(string status, FreshCheckResult? check, DateTimeOffset now)
    {
        if (status != FollowupCodes.SolvedLive && status != FollowupCodes.SolvedLiveTn) return;
        var tnOnly = status == FollowupCodes.SolvedLiveTn;
        if (check is null) throw new ClaimRefused(tnOnly ? "Run a fresh check first: closing as live on TN needs TN live right now." : "Run a fresh check first: closing as live needs TN and APM both live right now.");
        if (now - check.At > FreshFor || check.At > now) throw new ClaimRefused("The check is older than 10 minutes. Run it again.");
        if (check.Tn != Status.Active || (!tnOnly && check.Apm != Status.Active)) throw new ClaimRefused(tnOnly ? "The fresh check does not show TN live." : "The fresh check does not show both TN and APM live.");
    }

    /// <summary>Closes the follow-up. As live it needs a fresh check (TN and APM both live, under 10 minutes old). With a next follow-up date the device stays with its
    /// owner on hold until that day; otherwise it is released.</summary>
    public void Close(Session by, long followupId, string finalStatus, DateOnly? nextFollowup, FreshCheckResult? check, DateTimeOffset now, TimeOnly? nextTime = null)
    {
        var f = Mine(by, followupId, now);
        Validate(new(null, null, null, null, finalStatus, null, nextFollowup, NextTime: nextTime), now);
        CheckLive(finalStatus, check, now);
        Insert(f, by.UserId, new(null, null, null, null, finalStatus, "Closed", nextFollowup), now);
        using (var c = db.Open())
        {
            using var q = c.CreateCommand();
            q.CommandText = "UPDATE followups SET closed_at = $t, final_status = $fs, next_followup = $nf WHERE id = $id AND closed_at IS NULL";
            q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now)); q.Parameters.AddWithValue("$fs", finalStatus); q.Parameters.AddWithValue("$id", f.Id);
            q.Parameters.AddWithValue("$nf", nextFollowup is { } d ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : DBNull.Value);
            q.ExecuteNonQuery();
        }
        if (nextFollowup is { } next) assignments.SetHold(f.Imei, IstAt(next, nextTime));
        else assignments.Release(f.Imei, "closed", now);
        audit.Write(by.UserId, "followup.close", f.Imei, finalStatus, now);
        if (nextFollowup is null) EndHelp(f.Imei, by.UserId, finalStatus, now);
        if (finalStatus == FollowupCodes.SolvedLive) watches?.Start(f.Imei, by.UserId, now);
        if (finalStatus is FollowupCodes.SolvedLive or FollowupCodes.SolvedLiveTn) snaps?.Save(f.Imei, SnapshotService.Live, by.UserId, check?.Packets, now);
    }

    /// <summary>A follow-up closed for good ends the help requests still open on that device, and tells whoever asked.</summary>
    void EndHelp(string imei, long? by, string finalStatus, DateTimeOffset now)
    {
        var askers = new List<long>();
        using (var c = db.Open())
        {
            using var q = c.CreateCommand();
            q.CommandText = "UPDATE escalations SET answered_by = $by, answered_at = $t, result = $r, ended = 'closed' WHERE imei = $i AND answered_at IS NULL RETURNING raised_by";
            q.Parameters.AddWithValue("$by", (object?)by ?? DBNull.Value); q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now)); q.Parameters.AddWithValue("$r", "Follow-up closed: " + finalStatus); q.Parameters.AddWithValue("$i", imei);
            using var r = q.ExecuteReader();
            while (r.Read()) askers.Add(r.GetInt64(0));
        }
        foreach (var asker in askers.Where(a => a != by)) alerts.Raise(asker, AlertKind.Answer, $"Your help request about device {imei} ended: the follow-up was closed ({finalStatus}).", imei, null, now);
    }

    /// <summary>TN shows the device untagged: the open follow-up closes as "Device Untagged" (not solved) and the device leaves its holder's list.</summary>
    public void CloseUntagged(string imei, DateTimeOffset now)
    {
        const string Final = "Device Untagged";
        var holder = assignments.OpenFor(imei)?.AssigneeId;
        if (Get(imei).Open is { } f)
        {
            Resume(f.Id, now);
            AddNote(f.Id, holder ?? f.AssigneeId, "TN shows this device as untagged: closed automatically.", now);
            using var c = db.Open(); using var q = c.CreateCommand();
            q.CommandText = "UPDATE followups SET closed_at = $t, final_status = $fs WHERE id = $id AND closed_at IS NULL";
            q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now)); q.Parameters.AddWithValue("$fs", Final); q.Parameters.AddWithValue("$id", f.Id); q.ExecuteNonQuery();
            audit.Write(null, "followup.close", imei, Final, now);
            EndHelp(imei, null, Final, now);
        }
        if (holder is not { } owner) return;
        assignments.Release(imei, "untagged", now);
        alerts.Raise(owner, AlertKind.CategoryChanged, $"Device {imei} is untagged on TN (removed from SurakshaMitra): it has left your list.", imei);
    }

    // ---- category changes --------------------------------------------------------------------------------------------------
    /// <summary>The device's main category changed while a follow-up is open: ticks are kept, the new category's steps are added, the owner is told.</summary>
    public void OnCategoryChange(string imei, DateTimeOffset now)
    {
        if (Get(imei).Open is not { } f) return;
        var main = Categories.MainCategory(OpenCodes(imei));
        if (main is null || main == f.Category) return;
        var seen = f.Categories.Split(',').ToList(); if (!seen.Contains(main)) seen.Add(main);
        using (var c = db.Open())
        {
            using var q = c.CreateCommand(); q.CommandText = "UPDATE followups SET category = $c, categories = $cs WHERE id = $id";
            q.Parameters.AddWithValue("$c", main); q.Parameters.AddWithValue("$cs", string.Join(',', seen)); q.Parameters.AddWithValue("$id", f.Id); q.ExecuteNonQuery();
        }
        alerts.Raise(assignments.OpenFor(imei)?.AssigneeId ?? f.AssigneeId, AlertKind.CategoryChanged, $"Device {imei} is now {main} (was {f.Category}). Your ticks are kept; new steps were added.", imei);
        audit.Write(null, "followup.category", imei, $"{f.Category} to {main}", now);
    }
}
