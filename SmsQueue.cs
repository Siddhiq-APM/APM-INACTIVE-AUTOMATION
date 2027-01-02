using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ApmIa;

public sealed record PhoneJob(long Id, string To, string Text, string Imei = "", string Label = "", string Who = "", string? Batch = null);
public sealed record SmsBatchItem(string Imei, long? JobId, string? Error);
public sealed record SmsBatchResult(string Id, List<SmsBatchItem> Items);
public sealed record SmsBatchRow(long Id, string Imei, string State, string Label, string? Reply);
public sealed record SmsRow(long Id, string State, string Label, string At, string? Reply);
public sealed record PhoneNotice(long Id, string Text);
public sealed record PhoneRow(long Id, string Name, string PairedAt, string? LastSeen, string Owner = "", bool Mine = false, bool Connected = false, bool Team = false);

/// <summary>What the pairing QR code holds: the relay's https address, its certificate fingerprint and the one-time code, so the phone needs no typing. Never the relay key. Null when the relay is not saved, has no fingerprint, or is not https.</summary>
public static class PairingLink
{
    static readonly Regex Hex64 = new("^[0-9A-Fa-f]{64}$", RegexOptions.Compiled);
    public static string? Build(RelaySettings? r, string code)
    {
        var pin = (r?.CertSha256 ?? "").Replace(":", "").Replace(" ", "");
        if (r is null || !Hex64.IsMatch(pin) || !Uri.TryCreate(r.Address, UriKind.Absolute, out var u) || u.Scheme != "wss") return null;
        return $"apmia://pair?a={Uri.EscapeDataString($"https://{u.Host}:{u.Port}")}&p={pin.ToUpperInvariant()}&c={Uri.EscapeDataString(code)}";
    }
}

/// <summary>The device's SIM number from the saved APM details: lowest slot with a plain number. Only the phone app ever receives it.</summary>
public static class SimNumber
{
    static readonly Regex Plain = new(@"^\+?\d{8,15}$", RegexOptions.Compiled);
    /// <summary>Every SIM the device reports with a plain number: slot, operator name, number.</summary>
    public static List<(int Slot, string Operator, string Number)> All(JsonElement device)
    {
        var o = new List<(int, string, string)>();
        if (device.ValueKind != JsonValueKind.Object || !device.TryGetProperty("deviceInfo", out var di) || di.ValueKind != JsonValueKind.Object
            || !di.TryGetProperty("sims", out var sims) || sims.ValueKind != JsonValueKind.Array) return o;
        foreach (var s in sims.EnumerateArray())
        {
            if (s.ValueKind != JsonValueKind.Object || !s.TryGetProperty("number", out var n) || n.ValueKind != JsonValueKind.String) continue;
            var v = (n.GetString() ?? "").Replace(" ", "").Replace("-", ""); if (!Plain.IsMatch(v)) continue;
            var slot = s.TryGetProperty("slot", out var sl) && sl.ValueKind == JsonValueKind.Number && sl.TryGetInt32(out var k) ? k : 99;
            var op = s.TryGetProperty("vendor", out var vn) && vn.ValueKind == JsonValueKind.String ? vn.GetString() ?? "" : "";
            o.Add((slot, op, v));
        }
        return o.OrderBy(x => x.Item1).ToList();
    }

    /// <summary>One name per network: "Vi", "Vodafone Idea" and "IDEA" are the same network; "Bharti Airtel" is Airtel.</summary>
    public static string Canon(string? name)
    {
        var n = new string((name ?? "").Where(char.IsLetter).ToArray()).ToUpperInvariant();
        return n.Contains("AIRTEL") ? "AIRTEL" : n.Contains("VODAFONE") || n.Contains("IDEA") || n == "VI" ? "VODAFONE" : n.Contains("BSNL") || n.Contains("CELLONE") ? "BSNL" : n.Contains("JIO") ? "JIO" : n;
    }

    public static string? Of(JsonElement device)
    {
        if (device.ValueKind != JsonValueKind.Object || !device.TryGetProperty("deviceInfo", out var di) || di.ValueKind != JsonValueKind.Object
            || !di.TryGetProperty("sims", out var sims) || sims.ValueKind != JsonValueKind.Array) return null;
        string? best = null; var bestSlot = int.MaxValue;
        foreach (var s in sims.EnumerateArray())
        {
            if (s.ValueKind != JsonValueKind.Object || !s.TryGetProperty("number", out var n) || n.ValueKind != JsonValueKind.String) continue;
            var v = (n.GetString() ?? "").Replace(" ", "").Replace("-", ""); if (!Plain.IsMatch(v)) continue;
            var slot = s.TryGetProperty("slot", out var sl) && sl.ValueKind == JsonValueKind.Number && sl.TryGetInt32(out var k) ? k : 99;
            if (slot < bestSlot) (best, bestSlot) = (v, slot);
        }
        return best;
    }
}

/// <summary>Commands sent by SMS from the company Android phone. Lead or Admin queues a job (same rules as a normal send); the phone fetches it with its own token,
/// sends it from its SIM and reports back. The command text (a firmware command carries the FTP login) and the SIM number go only to the phone, never into a log, audit line, note or browser reply.</summary>
public sealed class SmsQueue(FollowupDb db, CommandService commands, CommandStore store, ApmDetails details, Audit audit, FollowupService followups, StateStore monitor)
{
    public const int ReplyMinutes = 30, GapSeconds = 5, MaxBatch = 50, HandedMinutes = 5, ExpireMinutes = 10, CodeMinutes = 10, MaxWrongCodes = 10, MaxText = 160;
    const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    readonly List<DateTimeOffset> wrong = [];
    readonly object gate = new(); readonly SemaphoreSlim one = new(1, 1);

    static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    static string Stamp(DateTimeOffset t) => FollowupDb.Stamp(t);

    readonly AlertService alerts = new(db);

    /// <summary>Jobs of a bulk firmware run carry this batch prefix: the run shows their results, so they raise no alert per device.</summary>
    public const string RunBatch = "fw-";
    /// <summary>Every result the phone reports, the command and FTP password already scrubbed: job, IMEI, sent ok, text.</summary>
    public event Action<long, string, bool, string, DateTimeOffset>? Replied;

    /// <summary>Whether the SIM to send to is clear; when not, the slots a person can pick from (none: no number on record).</summary>
    public (bool Clear, string? Why, IReadOnlyList<(int Slot, string Operator)> Slots) SimChoices(string imei)
    {
        var all = details.Read(imei) is { } sv ? SimNumber.All(sv.Device) : [];
        try { _ = Target(imei, null, out _); return (true, null, []); }
        catch (ClaimRefused e) { return (false, e.Message, [.. all.Select(x => (x.Slot, x.Operator))]); }
    }

    /// <summary>Cancels this run's jobs that the phone has not fetched yet.</summary>
    public void CancelRun(int runId) => Exec("UPDATE sms_queue SET state = 'failed', reply = 'Cancelled.' WHERE batch_id = $b AND state = 'queued'", ("$b", RunBatch + runId));

    /// <summary>Tells the person who sent an SMS command what became of it (only them): the device's answer, or that it did not go.</summary>
    void Tell(long user, string imei, string label, string what, DateTimeOffset now) => alerts.Raise(user, AlertKind.Sms, $"{what} ({label})", imei, at: now);

    /// <summary>Closes jobs that will never finish and tells each sender.</summary>
    void Close(string what, string sql, DateTimeOffset now, params (string, object)[] p)
    {
        List<(long User, string Imei, string Label, bool Quiet)> gone = [];
        using (var c = db.Open()) using (var q = c.CreateCommand())
        {
            q.CommandText = sql + " RETURNING user_id, imei, label, COALESCE(batch_id, '') LIKE 'fw-%'";
            foreach (var (n, v) in p) q.Parameters.AddWithValue(n, v);
            using var r = q.ExecuteReader(); while (r.Read()) gone.Add((r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3) != 0));
        }
        foreach (var g in gone.Where(g => !g.Quiet)) Tell(g.User, g.Imei, g.Label, $"SMS to {g.Imei} {what}", now);
    }

    long Scalar(string sql, params (string, object)[] p)
    {
        using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = sql;
        foreach (var (n, v) in p) q.Parameters.AddWithValue(n, v);
        return Convert.ToInt64(q.ExecuteScalar() ?? 0L);
    }

    void Exec(string sql, params (string, object?)[] p) => ExecCount(sql, p);

    int ExecCount(string sql, params (string, object?)[] p)
    {
        using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = sql;
        foreach (var (n, v) in p) q.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return q.ExecuteNonQuery();
    }

    // ---- pairing ----
    public string NewCode(Session admin, DateTimeOffset now)
    {
        // Every user pairs their own phone: the code belongs to the user who asked, one open code each.
        var code = new string([.. Enumerable.Range(0, 8).Select(_ => Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)])]);
        Exec("DELETE FROM phone_codes WHERE expires_at < $t", ("$t", Stamp(now)));
        Exec("DELETE FROM phone_codes WHERE created_by = $u", ("$u", admin.UserId));
        Exec("INSERT INTO phone_codes(code_hash, created_by, expires_at) VALUES($h, $u, $e)", ("$h", Hash(code)), ("$u", admin.UserId), ("$e", Stamp(now.AddMinutes(CodeMinutes))));
        audit.Write(admin.UserId, "sms.code", null, "pairing code made", now);
        return code;
    }

    public (long Id, string Token) Pair(string? code, string? name, DateTimeOffset now)
    {
        lock (gate)
        {
            wrong.RemoveAll(t => t < now.AddMinutes(-10));
            if (wrong.Count >= MaxWrongCodes) throw new ClaimRefused("Too many wrong codes. Wait 10 minutes and ask the admin for a new code.");
            var h = Hash((code ?? "").Trim().ToUpperInvariant());
            long by;
            using (var c = db.Open())
            {
                using var q = c.CreateCommand(); q.CommandText = "DELETE FROM phone_codes WHERE code_hash = $h AND expires_at >= $t RETURNING created_by";
                q.Parameters.AddWithValue("$h", h); q.Parameters.AddWithValue("$t", Stamp(now));
                var r = q.ExecuteScalar();
                if (r is null) { wrong.Add(now); throw new ClaimRefused("That code is wrong, used or out of time."); }
                by = Convert.ToInt64(r);
            }
            var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
            var label = new string([.. (name ?? "").Where(ch => !char.IsControl(ch))]).Trim(); if (label.Length == 0) label = "Phone"; if (label.Length > 40) label = label[..40];
            var team = Scalar("SELECT COUNT(*) FROM phones WHERE paired_by = $u AND removed = 0 AND team = 1", ("$u", by)); // the new phone stays the team phone
            Exec("UPDATE phones SET removed = 1 WHERE paired_by = $u AND removed = 0", ("$u", by)); // one active phone per user: pairing again replaces the old one
            using var c2 = db.Open(); using var ins = c2.CreateCommand();
            ins.CommandText = "INSERT INTO phones(name, token_hash, paired_by, paired_at, team) VALUES($n, $h, $u, $t, $m) RETURNING id";
            ins.Parameters.AddWithValue("$m", team);
            ins.Parameters.AddWithValue("$n", label); ins.Parameters.AddWithValue("$h", Hash(token)); ins.Parameters.AddWithValue("$u", by); ins.Parameters.AddWithValue("$t", Stamp(now));
            var id = Convert.ToInt64(ins.ExecuteScalar());
            audit.Write(by, "sms.pair", null, "phone paired: " + label, now);
            return (id, token);
        }
    }

    /// <summary>The phone this token belongs to, or null (unknown, removed, or a person's session token).</summary>
    public long? PhoneFor(string? token, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 200) return null;
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "UPDATE phones SET last_seen = $t WHERE token_hash = $h AND removed = 0 AND EXISTS(SELECT 1 FROM users WHERE users.id = phones.paired_by AND users.active = 1) RETURNING id";
        q.Parameters.AddWithValue("$t", Stamp(now)); q.Parameters.AddWithValue("$h", Hash(token));
        return q.ExecuteScalar() is { } id ? Convert.ToInt64(id) : null;
    }

    // The team phone counts only while its owner is still an active lead or admin.
    const string IsTeam = "(p.team = 1 AND u.active = 1 AND u.role >= 1)";

    /// <summary>A lead or admin shares their own phone with the whole team (or stops). One team phone at a time.</summary>
    public void SetTeam(Session s, bool on, DateTimeOffset now)
    {
        if (s.Role is not (Role.Lead or Role.Admin)) throw new ForbiddenException("Only a team lead or an admin can share a phone with the team.");
        if (Scalar("SELECT COUNT(*) FROM phones WHERE removed = 0 AND paired_by = $u", ("$u", s.UserId)) == 0) throw new ClaimRefused("Pair your phone first.");
        if (on) Exec("UPDATE phones SET team = 0");
        Exec("UPDATE phones SET team = $m WHERE removed = 0 AND paired_by = $u", ("$m", on ? 1 : 0), ("$u", s.UserId));
        audit.Write(s.UserId, "sms.team", null, on ? "phone shared with the team" : "phone no longer shared with the team", now);
    }

    /// <summary>Whose phone sends: your own while it is connected, else the team phone, else your own (the job waits for it).</summary>
    long Via(long user, DateTimeOffset now)
    {
        var own = "SELECT COUNT(*) FROM phones WHERE removed = 0 AND paired_by = $u";
        if (Scalar(own + " AND last_seen > $t", ("$u", user), ("$t", Stamp(now.AddSeconds(-60)))) > 0) return user;
        var team = Scalar("SELECT p.paired_by FROM phones p JOIN users u ON u.id = p.paired_by WHERE p.removed = 0 AND " + IsTeam);
        if (team > 0) return team;
        return Scalar(own, ("$u", user)) > 0 ? user : throw new ClaimRefused("Pair your phone first (open Send command, press Pair my phone and scan the code with the APM IA Phone app), or ask a team lead to share their phone with the team.");
    }

    /// <summary>Your own phone; an admin sees everyone's, with the owner. Never a token or a SIM number.</summary>
    public IReadOnlyList<PhoneRow> Phones(Session s, DateTimeOffset? now = null)
    {
        // The app asks every 15 seconds (5 while sending), so a minute of silence means it is not connected.
        var alive = Stamp((now ?? DateTimeOffset.UtcNow).AddSeconds(-60));
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT p.id, p.name, p.paired_at, p.last_seen, COALESCE(u.display_name, ''), p.paired_by, COALESCE(" + IsTeam + ", 0) FROM phones p LEFT JOIN users u ON u.id = p.paired_by WHERE p.removed = 0 AND ($all = 1 OR p.paired_by = $u OR " + IsTeam + ") ORDER BY p.id";
        q.Parameters.AddWithValue("$all", s.Role == Role.Admin ? 1 : 0); q.Parameters.AddWithValue("$u", s.UserId);
        using var r = q.ExecuteReader(); List<PhoneRow> l = [];
        while (r.Read()) l.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetString(4), r.GetInt64(5) == s.UserId, !r.IsDBNull(3) && string.CompareOrdinal(r.GetString(3), alive) > 0, r.GetInt64(6) == 1));
        return l;
    }

    public void Remove(Session s, long id)
    {
        if (ExecCount("UPDATE phones SET removed = 1 WHERE id = $i AND removed = 0 AND ($a = 1 OR paired_by = $u)", ("$i", id), ("$a", s.Role == Role.Admin ? 1 : 0), ("$u", s.UserId)) == 0)
            throw new ForbiddenException("Only the owner of a phone or an admin can remove it.");
        audit.Write(s.UserId, "sms.remove", null, "phone removed", DateTimeOffset.UtcNow);
    }

    /// <summary>The SIM slots the card can offer, with the network the device is on now; never the numbers.</summary>
    public object Sims(string imei)
    {
        var all = details.Read(imei) is { } sv ? SimNumber.All(sv.Device) : [];
        var on = SimNumber.Canon(monitor.Read().Latest(imei)?.Sim);
        return all.Select(x => new { slot = x.Slot, @operator = x.Operator, current = on.Length > 0 && SimNumber.Canon(x.Operator) == on }).ToList();
    }

    /// <summary>The number to send to: the slot a lead picked, else the SIM on the network the device is latched on (from its last packet). Never a guess.</summary>
    string Target(string imei, int? slot, out string label)
    {
        var all = details.Read(imei) is { } sv ? SimNumber.All(sv.Device) : [];
        if (all.Count == 0) throw new ClaimRefused("No SIM number is on record for this device yet. APM details are read once a day; try again later.");
        (int Slot, string Operator, string Number) pick;
        if (slot is { } k)
        {
            if (all.FirstOrDefault(x => x.Slot == k) is not { Number: not null } f) throw new ClaimRefused($"SIM slot {k} has no number on record.");
            pick = f;
        }
        else
        {
            var on = SimNumber.Canon(monitor.Read().Latest(imei)?.Sim);
            var m = on.Length == 0 ? [] : all.Where(x => SimNumber.Canon(x.Operator) == on).ToList();
            if (m.Count != 1) throw new ClaimRefused(on.Length == 0 ? "Cannot tell which SIM the device is on (no network seen yet). Pick the SIM." : $"Cannot tell which SIM the device is on ({m.Count} SIMs match the network). Pick the SIM.");
            pick = m[0];
        }
        label = $" (SIM {pick.Slot}{(pick.Operator.Length > 0 ? " " + pick.Operator : "")})";
        return pick.Number;
    }

    /// <summary>Old jobs are closed so they never block a device: a queued job expires after 10 minutes; a handed job whose phone never reported back
    /// (phone reset, switched off, app data cleared, or removed) is failed after 5 minutes, or at once when its phone was removed.</summary>
    public void Sweep(DateTimeOffset now)
    {
        Close("not sent: the phone did not fetch it within 10 minutes", "UPDATE sms_queue SET state = 'expired' WHERE state = 'queued' AND expires_at < $t", now, ("$t", Stamp(now)));
        Exec("UPDATE sms_queue SET state = 'failed', reply = 'The person who asked is no longer active.' WHERE state IN ('queued', 'handed') AND EXISTS(SELECT 1 FROM users WHERE users.id = sms_queue.user_id AND users.active = 0)");
        Close("failed: the phone did not report back", "UPDATE sms_queue SET state = 'failed', reply = 'The phone did not report back (it may have been reset, turned off or removed). Check the phone app, then send again.' WHERE state = 'handed' AND (delivered_at < $t OR phone_id IN (SELECT id FROM phones WHERE removed = 1))", now, ("$t", Stamp(now.AddMinutes(-HandedMinutes))));
    }

    /// <summary>Closes the SMS command still waiting for this device, so a new one can be sent. Returns how many were closed.</summary>
    public int Cancel(Session s, string imei, DateTimeOffset now)
    {
        // A lead or admin closes any waiting job; everyone else only their own.
        var own = s.Role is Role.Lead or Role.Admin ? "" : " AND user_id = $u";
        var n = ExecCount("UPDATE sms_queue SET state = 'failed', reply = 'Cancelled.' WHERE imei = $i AND state IN ('queued', 'handed')" + own, ("$i", imei), ("$u", s.UserId));
        if (n > 0) audit.Write(s.UserId, "sms.cancel", imei, "waiting SMS command cancelled", now);
        return n;
    }

    // ---- queue ----
    public async Task<long> QueueAsync(Session s, string imei, int commandId, DateTimeOffset now, int? slot = null, CancellationToken ct = default, string? batch = null)
    {
        // Everyone may send by SMS, firmware included (a Support user only to a device they hold: the normal send rules below).
        if (commands.SmsRefusal(s, imei, commandId, now) is { } why) throw new ClaimRefused(why);
        var via = Via(s.UserId, now);
        _ = Target(imei, slot, out var simLabel);
        // The text is built now only to refuse early (no firmware file, no FTP login, SIM make unreadable, too long for one SMS); it is built again when the phone asks, and never stored.
        var (text, _, make, file) = await commands.BuildForSmsAsync(commandId, imei, ct);
        if (text.Length > MaxText) throw new ClaimRefused($"The command is {text.Length} characters: more than one SMS ({MaxText}).");
        Sweep(now);
        if (Scalar("SELECT COUNT(*) FROM sms_queue WHERE imei = $i AND state IN ('queued', 'handed')", ("$i", imei)) > 0) throw new ClaimRefused("An SMS command is already waiting for this device.");
        var cmd = store.Get(commandId)!; var label = cmd.Label + CommandService.FileNote(file, make) + simLabel;
        long id;
        using (var c = db.Open()) using (var q = c.CreateCommand())
        {
            q.CommandText = "INSERT INTO sms_queue(imei, user_id, command_id, label, created_at, expires_at, state, sim_slot, batch_id, via_user) VALUES($i, $u, $c, $l, $t, $e, 'queued', $sl, $b, $v) RETURNING id";
            q.Parameters.AddWithValue("$v", via);
            q.Parameters.AddWithValue("$b", (object?)batch ?? DBNull.Value);
            q.Parameters.AddWithValue("$sl", slot is { } sk ? sk : DBNull.Value);
            q.Parameters.AddWithValue("$i", imei); q.Parameters.AddWithValue("$u", s.UserId); q.Parameters.AddWithValue("$c", cmd.Id); q.Parameters.AddWithValue("$l", label);
            q.Parameters.AddWithValue("$t", Stamp(now)); q.Parameters.AddWithValue("$e", Stamp(now.AddMinutes(ExpireMinutes)));
            id = Convert.ToInt64(q.ExecuteScalar());
        }
        Exec("INSERT INTO command_log(imei, user_id, batch_id, command_id, label, at, outcome) VALUES($i, $u, NULL, $c, $l, $t, 'queued by SMS')",
            ("$i", imei), ("$u", s.UserId), ("$c", cmd.Id), ("$l", label), ("$t", Stamp(now)));
        audit.Write(s.UserId, batch?.StartsWith(RunBatch, StringComparison.Ordinal) == true ? "sms.auto" : "sms.queue", imei, label + " queued by SMS", now);
        return id;
    }

    /// <summary>One SMS job per device for the same command, each with its own rules and SIM; a device that cannot be queued gets its own error and the rest still go.
    /// The phone sends them one at a time, GapSeconds apart, so the carrier does not take a burst for spam.</summary>
    public async Task<SmsBatchResult> QueueBatchAsync(Session s, IEnumerable<string> imeis, int commandId, DateTimeOffset now, CancellationToken ct = default)
    {
        var list = imeis.Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).Distinct().ToList();
        if (list.Count == 0) throw new ClaimRefused("Choose at least one device.");
        if (list.Count > MaxBatch) throw new ClaimRefused($"A batch is at most {MaxBatch} devices ({list.Count} chosen).");
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(); var items = new List<SmsBatchItem>();
        foreach (var imei in list)
        {
            try { items.Add(new(imei, await QueueAsync(s, imei, commandId, now, null, ct, id), null)); }
            catch (Exception e) when (e is ClaimRefused or ForbiddenException) { items.Add(new(imei, null, e.Message)); }
        }
        audit.Write(s.UserId, "sms.batch", null, $"batch {id}: {items.Count(i => i.JobId is not null)} of {items.Count} queued by SMS", now);
        return new(id, items);
    }

    public IReadOnlyList<SmsBatchRow> Batch(string id, DateTimeOffset? now = null)
    {
        Sweep(now ?? DateTimeOffset.UtcNow);
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT id, imei, state, label, reply FROM sms_queue WHERE batch_id = $b ORDER BY id"; q.Parameters.AddWithValue("$b", id);
        using var r = q.ExecuteReader(); List<SmsBatchRow> l = [];
        while (r.Read()) l.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
        return l;
    }

    /// <summary>TN logout alerts the phone's owner has not read; the phone notifies each once. SMS replies are not listed: the phone reads those itself.</summary>
    public IReadOnlyList<PhoneNotice> Notices(long phoneId)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT id, subject FROM alerts WHERE kind = $k AND read_at IS NULL AND to_user_id = (SELECT paired_by FROM phones WHERE id = $p) ORDER BY id";
        q.Parameters.AddWithValue("$k", AlertKind.TnLogin); q.Parameters.AddWithValue("$p", phoneId);
        using var r = q.ExecuteReader(); List<PhoneNotice> l = [];
        while (r.Read()) l.Add(new(r.GetInt64(0), r.GetString(1)));
        return l;
    }

    /// <summary>The oldest job still in time, handed to this phone once. The text and number are built here and go nowhere but this reply.</summary>
    public async Task<PhoneJob?> NextAsync(long phoneId, DateTimeOffset now, CancellationToken ct = default)
    {
        await one.WaitAsync(ct);
        try
        {
            Sweep(now);
            if (Scalar("SELECT COUNT(*) FROM sms_queue WHERE phone_id = $p AND delivered_at > $t", ("$p", phoneId), ("$t", Stamp(now.AddSeconds(-GapSeconds)))) > 0) return null; // one SMS every few seconds
            while (true)
            {
                long id; int cmdId; string imei, label, who; string? batch; int? slot;
                using (var c = db.Open()) using (var q = c.CreateCommand())
                {
                    q.CommandText = "SELECT id, imei, command_id, sim_slot, label, COALESCE((SELECT display_name FROM users WHERE users.id = sms_queue.user_id), ''), batch_id FROM sms_queue WHERE state = 'queued' AND COALESCE(via_user, user_id) = (SELECT paired_by FROM phones WHERE id = $ph) ORDER BY id LIMIT 1";
                    q.Parameters.AddWithValue("$ph", phoneId);
                    using var r = q.ExecuteReader(); if (!r.Read()) return null;
                    (id, imei, cmdId, slot, label, who, batch) = (r.GetInt64(0), r.GetString(1), r.GetInt32(2), r.IsDBNull(3) ? null : r.GetInt32(3), r.GetString(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6));
                }
                var cmd = store.Get(cmdId); string? number = null, text = null, fail = null;
                try { number = Target(imei, slot, out _); } catch (ClaimRefused e) { fail = e.Message; }
                if (fail is null && (cmd is null || !cmd.Active)) fail = "No longer allowed.";
                if (fail is null) try
                {
                    var built = await commands.BuildForSmsAsync(cmdId, imei, ct); text = built.Text;
                    if (text.Length > MaxText) fail = "Too long for one SMS.";
                    else if (built.File is not null && !label.Contains($"[file {built.File}]")) fail = "The firmware file changed since this was queued. Send it again."; // only the file the person confirmed
                } catch (ClaimRefused e) { fail = e.Message; }
                if (fail is not null) { Close("failed: " + fail, "UPDATE sms_queue SET state = 'failed', reply = $r WHERE id = $i", now, ("$r", fail), ("$i", id)); continue; }
                if (ExecCount("UPDATE sms_queue SET state = 'handed', phone_id = $p, delivered_at = $t WHERE id = $i AND state = 'queued'", ("$p", phoneId), ("$t", Stamp(now)), ("$i", id)) == 0) continue; // cancelled while it was being built
                return new(id, number!, text!, imei, label, who, batch);
            }
        }
        finally { one.Release(); }
    }

    public async Task ResultAsync(long phoneId, long jobId, bool ok, string? reply, DateTimeOffset now, CancellationToken ct = default)
    {
        await one.WaitAsync(ct);
        try
        {
            string imei, label, old, batch; long user; int cmdId; bool late;
            using (var c = db.Open()) using (var q = c.CreateCommand())
            {
                // The phone reports "sent" at once and adds the device's answers as they come (up to 30 minutes), one report each.
                q.CommandText = "SELECT imei, user_id, command_id, label, state, COALESCE(reply, ''), COALESCE(batch_id, '') FROM sms_queue WHERE id = $i AND phone_id = $p AND (state = 'handed' OR (state = 'sent' AND delivered_at > $t))";
                q.Parameters.AddWithValue("$i", jobId); q.Parameters.AddWithValue("$p", phoneId); q.Parameters.AddWithValue("$t", Stamp(now.AddMinutes(-ReplyMinutes)));
                using var r = q.ExecuteReader(); if (!r.Read()) throw new ClaimRefused("That job is not waiting for a result from this phone.");
                (imei, user, cmdId, label, late, old, batch) = (r.GetString(0), r.GetInt64(1), r.GetInt32(2), r.GetString(3), r.GetString(4) == "sent", r.GetString(5), r.GetString(6));
            }
            var msg = new string([.. (reply ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Where(ch => !char.IsControl(ch) || ch == '\n')]).Trim();
            if (!ok) msg = Explain(msg);
            try { var (text, secret, _, _) = await commands.BuildForSmsAsync(cmdId, imei, ct); msg = CommandService.ScrubReply(msg, text, secret); } catch (ClaimRefused) { } // a device that echoes the command or the FTP password never gets it into a note
            msg = await commands.ScrubFtpAsync(msg, ct); // a late echo of a SET command can land on a job that has no secret of its own
            if (msg.Length > CommandService.ReplyMax) msg = msg[..CommandService.ReplyMax];
            if (late && (msg.Length == 0 || ("\n" + old + "\n").Contains("\n" + msg + "\n"))) return; // nothing new
            var all = late && old.Length > 0 ? old + "\n" + msg : msg;
            Exec("UPDATE sms_queue SET state = $s, reply = $r WHERE id = $i", ("$s", late || ok ? "sent" : "failed"), ("$r", all.Length > 2000 ? all[..2000] : all), ("$i", jobId));
            audit.Write(user, late ? "sms.reply" : "sms.result", imei, label + (late ? " answered by the device" : ok ? " sent by SMS" : " failed by SMS"), now);
            if (late || ok) DeviceVersions.Learn(db, imei, msg, now, "sms");
        Replied?.Invoke(jobId, imei, late || ok, msg, now);
            var quiet = batch.StartsWith(RunBatch, StringComparison.Ordinal);
            if (quiet) { }
            else if (!ok && !late) Tell(user, imei, label, $"SMS to {imei} failed{(msg.Length > 0 ? ": " + msg : "")}", now);
            else if (msg.Length > 0) Tell(user, imei, label, $"Reply from {imei}: {msg}", now);
            if (late) { if (followups.Get(imei).Open is { } o2) followups.AddNote(o2.Id, user, $"Device answered the SMS command: {label} to {imei} -> {msg}", now); return; }
            if (followups.Get(imei).Open is { } open)
                followups.AddNote(open.Id, user, $"Command sent by SMS: {label} to {imei} -> {(ok ? (msg.Length > 0 ? msg : "sent, no answer yet") : "failed: " + msg)}", now);
        }
        finally { one.Release(); }
    }

    /// <summary>The phone app reports a failed send by the Android error's name: say what it means.</summary>
    static string Explain(string reply) => !reply.StartsWith("Could not send: ", StringComparison.Ordinal) ? reply : reply + " (" + reply["Could not send: ".Length..] switch
    {
        "SecurityException" => "SMS permission is off on the sending phone: allow SMS for the APM IA Phone app",
        "IllegalArgumentException" => "Android refused the number or the text",
        "UnsupportedOperationException" or "NullPointerException" => "the sending phone has no SIM that can send SMS",
        _ => "the sending phone could not send it; check its SIM and signal",
    } + ")";

    public IReadOnlyList<SmsRow> Recent(string imei, DateTimeOffset? now = null)
    {
        Sweep(now ?? DateTimeOffset.UtcNow);
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT id, state, label, created_at, reply FROM sms_queue WHERE imei = $i ORDER BY id DESC LIMIT 10"; q.Parameters.AddWithValue("$i", imei);
        using var r = q.ExecuteReader(); List<SmsRow> l = [];
        while (r.Read()) l.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
        return l;
    }
}
