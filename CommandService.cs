using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ApmIa;

public sealed record CommandReply(bool Ok, int Status, string Message);
public sealed record SendResult(bool Sent, string Message);
public sealed record PreviewRow(string Imei, bool WillSend, string? Reason);
public sealed record BatchRow(string Imei, string State, string? Message);
public sealed record BatchState(int Id, string State, int Total, int Sent, int Skipped, IReadOnlyList<BatchRow> Rows);

public interface IApmCommandApi { Task<CommandReply> SendAsync(string imei, string command, CancellationToken ct); }

/// <summary>Posts one command to APM Connect. The APM login is read from the vault here and nowhere else; nothing from the request is ever returned.</summary>
public sealed class ApmCommandApi(HttpClient http, CredentialVault vault, Microsoft.Extensions.Options.IOptions<MonitorOptions> options) : IApmCommandApi
{
    public async Task<CommandReply> SendAsync(string imei, string command, CancellationToken ct)
    {
        try
        {
            var creds = await vault.ReadAsync(ct);
            if (!creds.TryGetValue("apmconnect", out var c) || string.IsNullOrEmpty(c.Username) || string.IsNullOrEmpty(c.Password))
                return new(false, 0, "APM credentials not saved.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(ReplySeconds));
            using var req = new HttpRequestMessage(HttpMethod.Post, options.Value.CommandApiUrl) { Content = new StringContent(JsonSerializer.Serialize(new { username = c.Username, password = c.Password, imei, command }), Encoding.UTF8, new MediaTypeHeaderValue("application/json")) };
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var buf = new byte[16384]; var n = await (await resp.Content.ReadAsStreamAsync(timeout.Token)).ReadAsync(buf, timeout.Token);
            var body = Encoding.UTF8.GetString(buf, 0, n); var status = (int)resp.StatusCode;
            var ok = status is >= 200 and < 300; string? msg = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.False) ok = false;
                    foreach (var k in new[] { "message", "Message", "result", "error" })
                        if (doc.RootElement.TryGetProperty(k, out var m) && m.ValueKind == JsonValueKind.String) { msg = m.GetString(); break; }
                    // The device's own answer ("response", else "rawResponse") is the useful part: show it after APM's "Command sent."
                    foreach (var k in new[] { "response", "rawResponse" })
                        if (doc.RootElement.TryGetProperty(k, out var rr) && rr.ValueKind == JsonValueKind.String && rr.GetString() is { Length: > 0 } ans)
                        { msg = (msg is { Length: > 0 } ? msg + " " : "") + ans.Replace("\r\n", "\n").Replace('\r', '\n').Trim(); break; }
                }
            }
            catch (JsonException) { msg = body.Length > 0 && body.Length < 300 && ok ? body : null; }
            msg = msg?.Replace(c.Password, "***").Replace(c.Username, "***");
            if (status is < 200 or >= 300) msg = $"APM did not accept it: HTTP {status} ({Meaning(status)}){(msg is { Length: > 0 } ? ". " + msg : ".")}";
            else if (!ok) msg = "APM did not accept it: " + (msg ?? "no reason given.");
            return new(ok, status, msg ?? "Accepted.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) { return new(false, 0, $"APM command request failed: {e.GetType().Name} ({Meaning(e)})."); } // the type only: messages could echo the request
    }

    /// <summary>How long APM is given to answer a command.</summary>
    public const int ReplySeconds = 60;

    public static string Meaning(Exception e) => e switch
    {
        OperationCanceledException => $"APM did not reply in {ReplySeconds} seconds; the command may still reach the device, so check before sending again",
        HttpRequestException => "could not connect to APM; check the internet on the office PC",
        IOException => "the connection to APM broke; the command may still reach the device, so check before sending again",
        _ => "unexpected problem on the office PC",
    };

    static string Meaning(int status) => status switch
    {
        400 => "APM did not understand the request",
        401 or 403 => "APM rejected the saved login",
        404 => "APM does not know this address or device",
        408 or 504 => "APM timed out",
        429 => "APM is busy: too many requests",
        >= 500 => "APM's server had an error",
        _ => "APM refused the request",
    };
}

public static class ImeiList
{
    public const int Max = 500;
    /// <summary>15-digit IMEIs separated by lines, commas, semicolons, spaces or tabs, de-duplicated in order. Bad entries and those past the first 500 are reported.</summary>
    public static (List<string> Valid, List<string> Bad) Parse(string? text)
    {
        List<string> valid = [], bad = []; HashSet<string> seen = [];
        foreach (var t in (text ?? "").Split(['\n', '\r', ',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Imports.IsImei(t)) { bad.Add(t.Length > 20 ? t[..20] + "…" : t); continue; }
            if (!seen.Add(t)) continue;
            if (valid.Count >= Max) { bad.Add(t + " (over the limit of " + Max + ")"); continue; }
            valid.Add(t);
        }
        return (valid, bad);
    }
}

/// <summary>Sends allowed commands to devices through APM Connect, one device at a time. The command text is built here, sent, and never stored, logged or audited: only the label is.</summary>
public sealed class CommandService
{
    public const int OnlineMinutes = 15, SupportPerHour = 100, SupportBatchMax = 50, ReplyMax = 500;
    readonly CommandStore commands; readonly FollowupDb db; readonly AssignmentService assignments; readonly FollowupService followups; readonly StateStore store;
    readonly IApmEvidenceSource apm; readonly IApmCommandApi api; readonly CredentialVault vault; readonly Audit audit; readonly Func<DateTimeOffset> clock; readonly Func<TimeSpan, CancellationToken, Task> delay;
    readonly ApmDetails? details; readonly ISimMakeApi? simMake;
    readonly Dictionary<int, (CancellationTokenSource Cts, Task Run)> running = [];
    readonly object gate = new();
    static readonly SemaphoreSlim OneAtATime = new(1, 1);

    public CommandService(CommandStore commands, FollowupDb db, AssignmentService assignments, FollowupService followups, StateStore store, IApmEvidenceSource apm,
        IApmCommandApi api, CredentialVault vault, Audit audit, Func<DateTimeOffset>? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null, ApmDetails? details = null, ISimMakeApi? simMake = null)
    {
        (this.details, this.simMake) = (details, simMake);
        (this.commands, this.db, this.assignments, this.followups, this.store, this.apm, this.api, this.vault, this.audit) = (commands, db, assignments, followups, store, apm, api, vault, audit);
        this.clock = clock ?? (() => DateTimeOffset.UtcNow); this.delay = delay ?? Task.Delay;
        using var c = db.Open(); using var q = c.CreateCommand(); // a batch the server stopped under is never resumed
        q.CommandText = "UPDATE command_batches SET state = 'stopped' WHERE state = 'running'"; q.ExecuteNonQuery();
    }

    bool Held(Session s, string imei) => s.Role is Role.Lead or Role.Admin || assignments.OpenFor(imei)?.AssigneeId == s.UserId;

    /// <summary>Seconds until this device may be sent another command; 0 or less when it may now.</summary>
    int SecondsLeft(string imei, DateTimeOffset now)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT MAX(at) FROM command_log WHERE imei = $i AND at > $t";
        q.Parameters.AddWithValue("$i", imei); q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now.AddSeconds(-60)));
        return q.ExecuteScalar() is string at ? (int)Math.Ceiling((DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture).AddSeconds(60) - now).TotalSeconds) : 0;
    }

    long Count(string sql,params (string, object)[] p)
    {
        using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = sql;
        foreach (var (n, v) in p) q.Parameters.AddWithValue(n, v);
        return (long)q.ExecuteScalar()!;
    }

    /// <summary>The checks that need no network, in the order a person would want them told. Null means this send may go ahead.</summary>
    string? Refusal(Session s, string imei, AllowedCommand? cmd, DateTimeOffset now, int extraThisHour = 0, bool cooldown = true)
    {
        if (cmd is null || !cmd.Active || cmd.Who > (int)s.Role) return "That command is not available to you.";
        if (CommandText.Check(cmd.Text, cmd.TakesFile) is not null) return "That command is not valid. Ask a team lead to fix it in Settings.";
        if (CommandText.IsRestart(cmd.Text) && s.Role < Role.Lead) return "Only a team lead or admin can restart a device.";
        if (!Imports.IsImei(imei) || store.Read().Devices.All(d => d.Imei != imei)) return "Device not found.";
        if (!Held(s, imei)) return "This device is not yours. Claim it first.";
        if (cooldown && SecondsLeft(imei, now) is var wait && wait > 0) return $"A command was sent to this device in the last minute. Try again in {wait} second{(wait == 1 ? "" : "s")}.";
        if (s.Role == Role.Support && Count("SELECT COUNT(*) FROM command_log WHERE user_id = $u AND at > $t", ("$u", s.UserId), ("$t", FollowupDb.Stamp(now.AddHours(-1)))) + extraThisHour >= SupportPerHour) return "Hourly limit reached.";
        return null;
    }

    /// <summary>The refusals that apply to a command sent by SMS (no APM online check: an SMS can reach a device that is off the data network, which is why SMS is used; and no one-minute wait between commands).</summary>
    public string? SmsRefusal(Session s, string imei, int commandId, DateTimeOffset now) => Refusal(s, imei, commands.Get(commandId), now, cooldown: false);

    /// <summary>The final text for an SMS (firmware file and FTP login filled in, SIM make looked up), exactly as a send through APM would build it.</summary>
    internal async Task<(string Text, string? Secret, string? Make, string? File)> BuildForSmsAsync(int commandId, string imei, CancellationToken ct) =>
        await BuildAsync(commands.Get(commandId) ?? throw new ClaimRefused("That command is not available to you."), imei, ct);
    internal static string ScrubReply(string message, string text, string? secret) => Scrub(message, text, secret);
    internal async Task<string> ScrubFtpAsync(string message, CancellationToken ct) =>
        (await vault.ReadAsync(ct)).TryGetValue("fota-ftp", out var f) && f.Password.Length > 0 ? message.Replace(f.Password, "***") : message;

    public const string Offline = "Device is not online on APM Connect. Try again when it is.";

    /// <summary>A fresh APM read for this send: the device must have sent data in the last few minutes.</summary>
    async Task<bool> OnlineAsync(string imei, DateTimeOffset now, CancellationToken ct)
    {
        var r = await apm.GetAsync(imei, now.AddMinutes(-OnlineMinutes * 2), now, false, ct);
        return r.Ok && r.LatestDataAt is { } at && now - at <= TimeSpan.FromMinutes(OnlineMinutes);
    }

    // A send is reserved before any waiting, so two at once (double click, two tabs, a batch and a single) cannot both pass the one-a-minute and hourly rules.
    readonly HashSet<string> inFlight = []; readonly Dictionary<long, int> inFlightBy = [];

    public async Task<SendResult> SendOneAsync(Session s, string imei, int commandId, DateTimeOffset now, CancellationToken ct, int? batchId = null, bool auto = false)
    {
        var cmd = commands.Get(commandId);
        lock (gate)
        {
            if (inFlight.Contains(imei)) throw new ClaimRefused("A command is already being sent to this device.");
            if (Refusal(s, imei, cmd, now, inFlightBy.GetValueOrDefault(s.UserId)) is { } why) throw new ClaimRefused(why);
            inFlight.Add(imei); inFlightBy[s.UserId] = inFlightBy.GetValueOrDefault(s.UserId) + 1;
        }
        try { return await SendReserved(s, imei, cmd!, now, ct, batchId, auto || batchId is not null); }
        finally { lock (gate) { inFlight.Remove(imei); if (--inFlightBy[s.UserId] <= 0) inFlightBy.Remove(s.UserId); } }
    }

    async Task<SendResult> SendReserved(Session s, string imei, AllowedCommand? cmd, DateTimeOffset now, CancellationToken ct, int? batchId, bool auto)
    {
        if (cmd is null) throw new ClaimRefused("That command is not available to you.");
        var (text, secret, make, file) = await BuildAsync(cmd, imei, ct);
        var label = cmd.Label + FileNote(file, make);
        if (!await OnlineAsync(imei, now, ct)) throw new ClaimRefused(Offline);
        var reply = await api.SendAsync(imei, text, CancellationToken.None); // once started it is finished and recorded, even if the page goes away (it has its own 15 s limit)
        var msg = Scrub(reply.Message, text, secret) + (make is null ? "" : $" (SIM make {make})");
        var outcome = reply.Ok ? "sent: " + msg : "failed: " + msg;
        if (reply.Ok) DeviceVersions.Learn(db, imei, msg, now, "apm");
        using (var c = db.Open()) using (var q = c.CreateCommand())
        {
            q.CommandText = "INSERT INTO command_log(imei, user_id, batch_id, command_id, label, at, outcome) VALUES($i, $u, $b, $c, $l, $t, $o)";
            q.Parameters.AddWithValue("$i", imei); q.Parameters.AddWithValue("$u", s.UserId); q.Parameters.AddWithValue("$b", (object?)batchId ?? DBNull.Value);
            q.Parameters.AddWithValue("$c", cmd.Id); q.Parameters.AddWithValue("$l", label); q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now)); q.Parameters.AddWithValue("$o", outcome);
            q.ExecuteNonQuery();
        }
        audit.Write(s.UserId, auto ? "command.auto" : "command.send", imei, label + (reply.Ok ? " sent" : " failed"), now);
        if (followups.Get(imei).Open is { } open) followups.AddNote(open.Id, s.UserId, $"Command sent: {label} to {imei} -> {(reply.Ok ? (msg.Length > 0 ? msg : "sent, no answer yet") : "failed: " + msg)}", now);
        return new(reply.Ok, msg);
    }

        /// <summary>The Neoway GSM firmware file comes from the SIM make (looked up from the device's ICCID); everything else still comes from the device type.</summary>
    bool BySimMake(string text, string imei) =>
        text.StartsWith("SET FOTA ", StringComparison.OrdinalIgnoreCase) && DeviceType.Of(imei) == DeviceKind.Neoway && store.Read().Settings.FotaFilesBySimMake.Trim().Length > 0;

    async Task<(string File, string Make)> SimFileAsync(string imei, CancellationToken ct)
    {
        var iccid = details?.Read(imei) is { } sv ? SimFiles.IccidOf(sv.Device) : null;
        if (iccid is null) throw new ClaimRefused("No SIM number (ICCID) is on record for this device yet. APM details are read once a day; try again later.");
        if (simMake is null || await simMake.MakeAsync(iccid, ct) is not { Length: > 0 } make) throw new ClaimRefused("The SIM make could not be read. Try again in a few minutes.");
        return SimFiles.FileFor(store.Read().Settings.FotaFilesBySimMake, make) is { } f ? (f, make) : throw new ClaimRefused($"No firmware file is set for SIM make {make}. An admin adds it in Settings > Commands.");
    }

    /// <summary>What a firmware command would use for this device: the SIM make and file, or why not. For the preview line before sending.</summary>
    public async Task<object> PlanAsync(Session s, string imei, int commandId, CancellationToken ct)
    {
        var cmd = commands.Get(commandId);
        if (cmd is null || !cmd.Active || cmd.Who > (int)s.Role || !cmd.TakesFile || !Imports.IsImei(imei) || !Held(s, imei)) return new { applies = false };
        try { var (file, make) = await FileForAsync(cmd.Text, imei, ct); return new { applies = true, make, file }; }
        catch (ClaimRefused e) { return new { applies = true, error = e.Message }; }
    }

    /// <summary>The firmware file this device would get (and the SIM make when that decides it), or why there is none.</summary>
    internal async Task<(string File, string? Make)> FileForAsync(string text, string imei, CancellationToken ct)
    {
        if (BySimMake(text, imei)) return await SimFileAsync(imei, ct);
        var st = store.Read().Settings;
        var gps = text.StartsWith("SET MOTA ", StringComparison.OrdinalIgnoreCase); // GPS firmware (MOTA) has its own files; GSM firmware is SET FOTA
        var neo = DeviceType.Of(imei) == DeviceKind.Neoway;
        var file = gps ? (neo ? st.MotaFileNeoway : st.MotaFileQuicktel) : (neo ? st.FotaFileNeoway : st.FotaFileQuicktel);
        return string.IsNullOrEmpty(file) ? throw new ClaimRefused($"No {(gps ? "GPS " : "")}firmware file is set for {DeviceType.Name(imei)} devices. Set it in Settings > Commands.") : (file, null);
    }

    /// <summary>Put after a command's name in every record, so people can check which file went out. A file name is not a secret.</summary>
    internal static string FileNote(string? file, string? make) => (file is null ? "" : $" [file {file}]") + (make is null ? "" : $" (SIM make {make})");

    async Task<(string Text, string? Secret, string? Make, string? File)> BuildAsync(AllowedCommand cmd, string imei, CancellationToken ct)
    {
        var text = cmd.Text; string? secret = null, make = null, file = null;
        if (cmd.TakesFile)
        {
            var st = store.Read().Settings;
            if (cmd.File is { } own) file = own; else (file, make) = await FileForAsync(text, imei, ct);
            text = text.Replace(CommandText.FileMark, file);
            if (text.Contains("{fota}"))
            {
                var creds = await vault.ReadAsync(ct);
                if (string.IsNullOrEmpty(st.FotaHost) || !creds.TryGetValue("fota-ftp", out var f)) throw new ClaimRefused("The firmware (FTP) login is not set. An admin sets it in Settings > Commands.");
                if (f.Username.Contains(',') || f.Password.Contains(',')) throw new ClaimRefused("The FTP login cannot contain a comma.");
                secret = f.Password;
                text = text.Replace("{fota}", $"{st.FotaHost},{st.FotaPort},{f.Username},{f.Password}");
            }
        }
        if (CommandText.Check(text) is not null) throw new ClaimRefused("The command cannot be built without a space. Check the firmware file and FTP login.");
        // A typed firmware command (never stored, negative id) is "SET FOTA ip,port,user,password,file": keep the password out of replies and notes.
        if (cmd.Id < 0 && text.Split(',') is { Length: > 3 } parts) secret = parts[3];
        return (text, secret, make, file);
    }

    static string Scrub(string message, string text, string? secret)
    {
        var m = (message ?? "").Replace(text, "***");
        if (!string.IsNullOrEmpty(secret)) m = m.Replace(secret, "***");
        return m.Length > ReplyMax ? m[..ReplyMax] : m;
    }

    // ---- bulk ----------------------------------------------------------------------------------------------------------
    /// <summary>Who would get the command, from what is already known (no network): the preview of a list. The fresh online check is made again just before each send.</summary>
    public IReadOnlyList<PreviewRow> Preview(Session s, int commandId, IReadOnlyList<string> imeis, DateTimeOffset now)
    {
        var cmd = commands.Get(commandId); var rows = new List<PreviewRow>(); var willSend = 0;
        if (CommandText.IsRestart(cmd?.Text)) throw new ClaimRefused("A restart goes to one device at a time.");
        var cap = s.Role == Role.Support ? SupportBatchMax : ImeiList.Max;
        if (imeis.Count > cap) throw new ClaimRefused($"At most {cap} devices at a time.");
        foreach (var imei in imeis)
        {
            var why = Refusal(s, imei, cmd, now, willSend);
            if (why is null && !(store.Read().Status.TryGetValue(imei, out var d) && d.Apm.LastDataAt is { } at && now - at <= TimeSpan.FromMinutes(OnlineMinutes))) why = "Not online on APM Connect.";
            if (why is null) willSend++;
            rows.Add(new(imei, why is null, why));
        }
        return rows;
    }

    public BatchState StartBatch(Session s, int commandId, IReadOnlyList<string> imeis, int confirmCount, DateTimeOffset now)
    {
        var rows = Preview(s, commandId, imeis, now);
        var send = rows.Where(r => r.WillSend).Select(r => r.Imei).ToList();
        if (send.Count == 0) throw new ClaimRefused("None of these devices can be sent this command.");
        if (confirmCount != send.Count) throw new ClaimRefused($"The list changed: {send.Count} devices would be sent this command, not {confirmCount}.");
        var results = rows.Select(r => new BatchRow(r.Imei, r.WillSend ? "waiting" : "skipped", r.Reason)).ToList();
        int id;
        using (var c = db.Open()) using (var q = c.CreateCommand())
        {
            q.CommandText = "INSERT INTO command_batches(user_id, command_id, at, total, skipped, state, results) VALUES($u, $c, $t, $n, $k, 'running', $r) RETURNING id";
            q.Parameters.AddWithValue("$u", s.UserId); q.Parameters.AddWithValue("$c", commandId); q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now));
            q.Parameters.AddWithValue("$n", rows.Count); q.Parameters.AddWithValue("$k", rows.Count - send.Count); q.Parameters.AddWithValue("$r", JsonSerializer.Serialize(results));
            id = (int)(long)q.ExecuteScalar()!;
        }
        audit.Write(s.UserId, "command.batch", null, $"{commands.Get(commandId)!.Label}: {send.Count} of {rows.Count} devices", now);
        var cts = new CancellationTokenSource();
        lock (gate) running[id] = (cts, Task.Run(() => Run(s, id, commandId, results, cts.Token)));
        return Batch(s, id);
    }

    async Task Run(Session s, int id, int commandId, List<BatchRow> rows, CancellationToken stop)
    {
        await OneAtATime.WaitAsync();
        try
        {
            var sent = 0; var first = true;
            for (var i = 0; i < rows.Count; i++)
            {
                if (rows[i].State != "waiting") continue;
                if (stop.IsCancellationRequested) { rows[i] = rows[i] with { State = "skipped", Message = "stopped" }; continue; }
                if (!first) { try { await delay(TimeSpan.FromSeconds(2), stop); } catch (OperationCanceledException) { rows[i] = rows[i] with { State = "skipped", Message = "stopped" }; continue; } }
                first = false;
                try
                {
                    var r = await SendOneAsync(s, rows[i].Imei, commandId, clock(), CancellationToken.None, id);
                    rows[i] = new(rows[i].Imei, r.Sent ? "sent" : "failed", r.Message); if (r.Sent) sent++;
                }
                catch (ClaimRefused e) { rows[i] = rows[i] with { State = "skipped", Message = e.Message == Offline ? "went offline" : e.Message }; }
                catch (Exception e) { rows[i] = rows[i] with { State = "failed", Message = e.GetType().Name }; }
                Save(id, rows, "running");
            }
            Save(id, rows, stop.IsCancellationRequested ? "stopped" : "done");
        }
        finally { OneAtATime.Release(); }
    }

    void Save(int id, List<BatchRow> rows, string state)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "UPDATE command_batches SET state = $s, sent = $n, skipped = $k, results = $r WHERE id = $i";
        q.Parameters.AddWithValue("$s", state); q.Parameters.AddWithValue("$n", rows.Count(r => r.State == "sent")); q.Parameters.AddWithValue("$k", rows.Count(r => r.State is "skipped" or "failed"));
        q.Parameters.AddWithValue("$r", JsonSerializer.Serialize(rows)); q.Parameters.AddWithValue("$i", id); q.ExecuteNonQuery();
    }

    public BatchState Batch(Session s, int id)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT user_id, state, total, sent, skipped, results FROM command_batches WHERE id = $i"; q.Parameters.AddWithValue("$i", id);
        using var r = q.ExecuteReader();
        if (!r.Read()) throw new ClaimRefused("No such batch.");
        if (r.GetInt64(0) != s.UserId && s.Role == Role.Support) throw new ForbiddenException("That batch belongs to someone else.");
        return new(id, r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), JsonSerializer.Deserialize<List<BatchRow>>(r.GetString(5)) ?? []);
    }

    public void StopBatch(Session s, int id)
    {
        Batch(s, id); // the owner, or a lead or admin
        lock (gate) { if (running.TryGetValue(id, out var r)) r.Cts.Cancel(); }
        audit.Write(s.UserId, "command.stop", null, "batch " + id, clock());
    }

    /// <summary>Waits for a batch to finish (tests and shutdown).</summary>
    public Task Finished(int id) { lock (gate) return running.TryGetValue(id, out var r) ? r.Run : Task.CompletedTask; }
}
