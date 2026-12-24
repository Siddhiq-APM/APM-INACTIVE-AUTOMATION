using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ApmIa;

public sealed record PhoneJob(long Id, string To, string Text);
public sealed record SmsRow(long Id, string State, string Label, string At, string? Reply);
public sealed record PhoneRow(long Id, string Name, string PairedAt, string? LastSeen);

/// <summary>The device's SIM number from the saved APM details: lowest slot with a plain number. Only the phone app ever receives it.</summary>
public static class SimNumber
{
    static readonly Regex Plain = new(@"^\+?\d{8,15}$", RegexOptions.Compiled);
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
public sealed class SmsQueue(FollowupDb db, CommandService commands, CommandStore store, ApmDetails details, Audit audit, FollowupService followups)
{
    public const int ExpireMinutes = 10, CodeMinutes = 10, MaxWrongCodes = 10, MaxText = 160;
    const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    readonly List<DateTimeOffset> wrong = [];
    readonly object gate = new(); readonly SemaphoreSlim one = new(1, 1);

    static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    static string Stamp(DateTimeOffset t) => FollowupDb.Stamp(t);

    long Scalar(string sql, params (string, object)[] p)
    {
        using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = sql;
        foreach (var (n, v) in p) q.Parameters.AddWithValue(n, v);
        return Convert.ToInt64(q.ExecuteScalar() ?? 0L);
    }

    void Exec(string sql, params (string, object?)[] p)
    {
        using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = sql;
        foreach (var (n, v) in p) q.Parameters.AddWithValue(n, v ?? DBNull.Value);
        q.ExecuteNonQuery();
    }

    // ---- pairing ----
    public string NewCode(Session admin, DateTimeOffset now)
    {
        if (admin.Role != Role.Admin) throw new ForbiddenException("Only an admin can pair a phone.");
        var code = new string([.. Enumerable.Range(0, 8).Select(_ => Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)])]);
        Exec("DELETE FROM phone_codes WHERE expires_at < $t", ("$t", Stamp(now)));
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
            using var c2 = db.Open(); using var ins = c2.CreateCommand();
            ins.CommandText = "INSERT INTO phones(name, token_hash, paired_by, paired_at) VALUES($n, $h, $u, $t) RETURNING id";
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
        q.CommandText = "UPDATE phones SET last_seen = $t WHERE token_hash = $h AND removed = 0 RETURNING id";
        q.Parameters.AddWithValue("$t", Stamp(now)); q.Parameters.AddWithValue("$h", Hash(token));
        return q.ExecuteScalar() is { } id ? Convert.ToInt64(id) : null;
    }

    public IReadOnlyList<PhoneRow> Phones()
    {
        using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = "SELECT id, name, paired_at, last_seen FROM phones WHERE removed = 0 ORDER BY id";
        using var r = q.ExecuteReader(); List<PhoneRow> l = [];
        while (r.Read()) l.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)));
        return l;
    }

    public void Remove(Session admin, long id)
    {
        if (admin.Role != Role.Admin) throw new ForbiddenException("Only an admin can remove a phone.");
        Exec("UPDATE phones SET removed = 1 WHERE id = $i", ("$i", id));
        audit.Write(admin.UserId, "sms.remove", null, "phone removed", DateTimeOffset.UtcNow);
    }

    // ---- queue ----
    public async Task<long> QueueAsync(Session s, string imei, int commandId, DateTimeOffset now, CancellationToken ct = default)
    {
        if (s.Role is not (Role.Lead or Role.Admin)) throw new ForbiddenException("Only a team lead or admin can send commands by SMS.");
        if (commands.SmsRefusal(s, imei, commandId, now) is { } why) throw new ClaimRefused(why);
        if (Scalar("SELECT COUNT(*) FROM phones WHERE removed = 0") == 0) throw new ClaimRefused("No phone is paired. An admin pairs one in Settings > Commands > SMS phone.");
        var number = details.Read(imei) is { } sv ? SimNumber.Of(sv.Device) : null;
        if (number is null) throw new ClaimRefused("No SIM number is on record for this device yet. APM details are read once a day; try again later.");
        // The text is built now only to refuse early (no firmware file, no FTP login, SIM make unreadable, too long for one SMS); it is built again when the phone asks, and never stored.
        var (text, _, make) = await commands.BuildForSmsAsync(commandId, imei, ct);
        if (text.Length > MaxText) throw new ClaimRefused($"The command is {text.Length} characters: more than one SMS ({MaxText}).");
        Exec("UPDATE sms_queue SET state = 'expired' WHERE state = 'queued' AND expires_at < $t", ("$t", Stamp(now)));
        if (Scalar("SELECT COUNT(*) FROM sms_queue WHERE imei = $i AND state IN ('queued', 'handed')", ("$i", imei)) > 0) throw new ClaimRefused("An SMS command is already waiting for this device.");
        var cmd = store.Get(commandId)!; var label = cmd.Label + (make is null ? "" : $" (SIM make {make})");
        long id;
        using (var c = db.Open()) using (var q = c.CreateCommand())
        {
            q.CommandText = "INSERT INTO sms_queue(imei, user_id, command_id, label, created_at, expires_at, state) VALUES($i, $u, $c, $l, $t, $e, 'queued') RETURNING id";
            q.Parameters.AddWithValue("$i", imei); q.Parameters.AddWithValue("$u", s.UserId); q.Parameters.AddWithValue("$c", cmd.Id); q.Parameters.AddWithValue("$l", label);
            q.Parameters.AddWithValue("$t", Stamp(now)); q.Parameters.AddWithValue("$e", Stamp(now.AddMinutes(ExpireMinutes)));
            id = Convert.ToInt64(q.ExecuteScalar());
        }
        Exec("INSERT INTO command_log(imei, user_id, batch_id, command_id, label, at, outcome) VALUES($i, $u, NULL, $c, $l, $t, 'queued by SMS')",
            ("$i", imei), ("$u", s.UserId), ("$c", cmd.Id), ("$l", label), ("$t", Stamp(now)));
        audit.Write(s.UserId, "sms.queue", imei, label + " queued by SMS", now);
        return id;
    }

    /// <summary>The oldest job still in time, handed to this phone once. The text and number are built here and go nowhere but this reply.</summary>
    public async Task<PhoneJob?> NextAsync(long phoneId, DateTimeOffset now, CancellationToken ct = default)
    {
        await one.WaitAsync(ct);
        try
        {
            Exec("UPDATE sms_queue SET state = 'expired' WHERE state = 'queued' AND expires_at < $t", ("$t", Stamp(now)));
            while (true)
            {
                long id; int cmdId; string imei;
                using (var c = db.Open()) using (var q = c.CreateCommand())
                {
                    q.CommandText = "SELECT id, imei, command_id FROM sms_queue WHERE state = 'queued' ORDER BY id LIMIT 1";
                    using var r = q.ExecuteReader(); if (!r.Read()) return null;
                    (id, imei, cmdId) = (r.GetInt64(0), r.GetString(1), r.GetInt32(2));
                }
                var cmd = store.Get(cmdId); var number = details.Read(imei) is { } sv ? SimNumber.Of(sv.Device) : null; string? text = null, fail = null;
                if (cmd is null || !cmd.Active || number is null) fail = "No longer allowed or no SIM number.";
                else try { text = (await commands.BuildForSmsAsync(cmdId, imei, ct)).Text; if (text.Length > MaxText) fail = "Too long for one SMS."; } catch (ClaimRefused e) { fail = e.Message; }
                if (fail is not null) { Exec("UPDATE sms_queue SET state = 'failed', reply = $r WHERE id = $i", ("$r", fail), ("$i", id)); continue; }
                Exec("UPDATE sms_queue SET state = 'handed', phone_id = $p, delivered_at = $t WHERE id = $i", ("$p", phoneId), ("$t", Stamp(now)), ("$i", id));
                return new(id, number!, text!);
            }
        }
        finally { one.Release(); }
    }

    public async Task ResultAsync(long phoneId, long jobId, bool ok, string? reply, DateTimeOffset now, CancellationToken ct = default)
    {
        await one.WaitAsync(ct);
        try
        {
            string imei, label; long user; int cmdId;
            using (var c = db.Open()) using (var q = c.CreateCommand())
            {
                q.CommandText = "SELECT imei, user_id, command_id, label FROM sms_queue WHERE id = $i AND state = 'handed' AND phone_id = $p";
                q.Parameters.AddWithValue("$i", jobId); q.Parameters.AddWithValue("$p", phoneId);
                using var r = q.ExecuteReader(); if (!r.Read()) throw new ClaimRefused("That job is not waiting for a result from this phone.");
                (imei, user, cmdId, label) = (r.GetString(0), r.GetInt64(1), r.GetInt32(2), r.GetString(3));
            }
            var msg = new string([.. (reply ?? "").Where(ch => !char.IsControl(ch) || ch == ' ')]).Trim();
            try { var (text, secret, _) = await commands.BuildForSmsAsync(cmdId, imei, ct); msg = CommandService.ScrubReply(msg, text, secret); } catch (ClaimRefused) { } // a device that echoes the command or the FTP password never gets it into a note
            if (msg.Length > CommandService.ReplyMax) msg = msg[..CommandService.ReplyMax];
            Exec("UPDATE sms_queue SET state = $s, reply = $r WHERE id = $i", ("$s", ok ? "sent" : "failed"), ("$r", msg), ("$i", jobId));
            audit.Write(user, "sms.result", imei, label + (ok ? " sent by SMS" : " failed by SMS"), now);
            if (followups.Get(imei).Open is { } open)
                followups.AddNote(open.Id, user, $"Command sent by SMS: {label} to {imei} -> {(ok ? (msg.Length > 0 ? msg : "sent, no answer yet") : "failed: " + msg)}", now);
        }
        finally { one.Release(); }
    }

    public IReadOnlyList<SmsRow> Recent(string imei)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT id, state, label, created_at, reply FROM sms_queue WHERE imei = $i ORDER BY id DESC LIMIT 10"; q.Parameters.AddWithValue("$i", imei);
        using var r = q.ExecuteReader(); List<SmsRow> l = [];
        while (r.Read()) l.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
        return l;
    }
}
