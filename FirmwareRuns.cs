using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace ApmIa;

/// <summary>What a device's reply to a firmware or version command says. Failure is read from words; success only ever from a version.</summary>
public static class ReplyRules
{
    // To be tightened once real replies are seen (spec, 30 Dec 2026).
    static readonly Regex Failure = new(@"(?<![A-Za-z])(FAIL[A-Z]*|ERR|ERRORS?|INVALID|DENIED|UNABLE|TIMEOUT|NOT[ _]FOUND)(?![A-Za-z])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // x.y.z (or a Neoway MCU's AMV4.0) on its own: not part of a file name (FV_TN1_1.6.4_GND.bin) and not part of an IP address.
    static readonly Regex Number = new(@"(?<![A-Za-z0-9_.])(?:[Vv]?(?<n>\d+\.\d+\.\d+)|AMV(?<n>\d+[._]\d+(?:[._]\d+)?))(?!\d|\.\d|_|\.bin)", RegexOptions.Compiled);
    static readonly Regex UpdateTalk = new(@"FOTA|MOTA|DOWNLOAD|\.bin", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool Failed(string reply) => Failure.IsMatch(reply ?? "");

    // "FirVer = TN1_1.6.4": the device's own label for its GSM firmware, so it counts in a reply to any command.
    static readonly Regex FirVer = new(@"(?<![A-Za-z])FirVer\s*[=:]\s*(?:[A-Za-z0-9]+_)?[Vv]?(?<n>\d+\.\d+\.\d+)(?!\d|\.\d|_|\.bin)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    public static string? Firmware(string reply) => FirVer.Match(reply ?? "") is { Success: true } m ? m.Groups["n"].Value : null;

    /// <summary>The version in an answer to GETVDETAILS or GETMCU: only when there is exactly one, and the text is not about an update in progress.</summary>
    public static string? Version(string reply)
    {
        if (UpdateTalk.IsMatch(reply ?? "")) return null;
        var found = Number.Matches(reply ?? "").Select(m => m.Groups["n"].Value.Replace('_', '.')).Distinct().ToList();
        return found.Count == 1 ? found[0] : null;
    }
}

/// <summary>Versions a device told us in answer to a command, kept beside what APM and firmware runs record.</summary>
public static class DeviceVersions
{
    static readonly Regex McuTalk = new(@"MCU[ _]*VER", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Only an answer that names what it is: "FirVer = …" for GSM, "MCU … Version" for the MCU. Any other number is left alone.</summary>
    public static void Learn(FollowupDb db, string imei, string reply, DateTimeOffset at, string source)
    {
        if (ReplyRules.Firmware(reply) is { } gsm) Store(db, imei, "FOTA", gsm, at, source);
        else if (McuTalk.IsMatch(reply ?? "") && ReplyRules.Version(reply!) is { } mcu) Store(db, imei, "MOTA", mcu, at, source);
    }

    static void Store(FollowupDb db, string imei, string part, string version, DateTimeOffset at, string source)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO device_versions(imei, part, version, at, source) VALUES($i, $p, $v, $t, $s) ON CONFLICT(imei, part) DO UPDATE SET version = $v, at = $t, source = $s WHERE $t > at";
        q.Parameters.AddWithValue("$i", imei); q.Parameters.AddWithValue("$p", part); q.Parameters.AddWithValue("$v", FollowupDeviceService.Clean(version)); q.Parameters.AddWithValue("$t", FollowupDb.Stamp(at)); q.Parameters.AddWithValue("$s", source);
        q.ExecuteNonQuery();
    }

    public static (string Version, DateTimeOffset At)? Answered(FollowupDb db, string imei, string part)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT version, at FROM device_versions WHERE imei = $i AND part = $p";
        q.Parameters.AddWithValue("$i", imei); q.Parameters.AddWithValue("$p", part);
        using var r = q.ExecuteReader();
        return r.Read() ? (r.GetString(0), DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture)) : null;
    }
}

public sealed record ApmVersions(DateTimeOffset? LastData, string? Gsm, DateTimeOffset? GsmAt, string? Mcu, DateTimeOffset? McuAt);
/// <summary>A live APM read. A device APM did not answer for is left out, so a failed read is never taken for "offline".</summary>
public interface IVersionSource { Task<IReadOnlyDictionary<string, ApmVersions>> ReadAsync(IReadOnlyList<string> imeis, DateTimeOffset now, CancellationToken ct); }

public sealed class ApmVersionSource(ApmClient apm, ApmDetails details) : IVersionSource
{
    public async Task<IReadOnlyDictionary<string, ApmVersions>> ReadAsync(IReadOnlyList<string> imeis, DateTimeOffset now, CancellationToken ct)
    {
        var found = new Dictionary<string, ApmVersions>();
        foreach (var (imei, r) in await apm.GetManyAsync(imeis, now.AddMinutes(-30), now, false, true, ct))
        {
            if (!r.Ok) continue;
            if (r.Json is not null) details.Save(imei, r.Json, now);
            var (gsm, gsmAt, mcu, mcuAt) = r.Json is null ? default : Read(JsonDocument.Parse(r.Json).RootElement, now);
            found[imei] = new(r.LatestDataAt, gsm, gsmAt, mcu, mcuAt);
        }
        return found;
    }

    /// <summary>device.firmwareVersion / mcuVersion with the time APM last saw each (India wall clock); without one, <paramref name="at"/>.</summary>
    public static (string? Gsm, DateTimeOffset? GsmAt, string? Mcu, DateTimeOffset? McuAt) Read(JsonElement answer, DateTimeOffset at)
    {
        if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("device", out var d) || d.ValueKind != JsonValueKind.Object) return default;
        string? Text(string name) => d.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString()!.Trim() : null;
        DateTimeOffset When(string name) => DateTimeOffset.TryParse(Text(name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
            ? new DateTimeOffset(t.DateTime, TimeSpan.FromMinutes(330)).ToUniversalTime() : at;
        return (Text("firmwareVersion"), When("firmwareLastSeenAt"), Text("mcuVersion"), When("mcuLastSeenAt"));
    }
}

public sealed record FirmwareRequest(string? Type, string? Parts, string? Channel, string? Text = null, string[]? Imeis = null, Dictionary<string, int>? Slots = null, int ConfirmCount = 0, string? Make = null, bool Older = false, string? OlderFile = null);
public sealed record FirmwareRetry(string[]? Imeis, bool Older = false, string? OlderFile = null);
public sealed record SimSlot(int Slot, string Operator);
public sealed record CheckRow(string Imei, string Type, string? Gsm, string? Mcu, string Files, string Result, string? Reason, IReadOnlyList<SimSlot> Sims, string? Make = null, string? Via = null);
public sealed record CheckResult(IReadOnlyList<CheckRow> Rows, IReadOnlyList<string> Bad, IReadOnlyList<string> Problems);
public sealed record RunSummary(int Id, string At, string By, string Type, string Parts, string Channel, string State, int Total, int Updated, int Running, int Failed, int Unconfirmed, int Skipped);
public sealed record RunRow(string Imei, string Type, string State, string Part, string Stage, int Progress, int Attempts, string? Reason, string? GsmBefore, string? GsmAfter,
    string? McuBefore, string? McuAfter, string? Files, string? Reply, string? StartedAt, string? FinishedAt, string? Make = null);
public sealed record RunView(RunSummary Run, IReadOnlyList<RunRow> Rows);
public sealed record RunEvent(string At, string Source, string Kind, string Text);

/// <summary>Bulk FOTA (GSM) and MOTA (MCU): each device is read, asked if its version is unknown, sent its command and watched until a version proves it.
/// Every send goes through SmsQueue or CommandService, so their rules, logs, notes and secret handling apply. Command text is never stored here.</summary>
public sealed class FirmwareRuns(FollowupDb db, CommandService commands, CommandStore store, SmsQueue sms, IVersionSource apm, StateStore monitor, ApmDetails details,
    SimMakes makes, Audit audit, Func<DateTimeOffset>? clock = null) : BackgroundService
{
    public const int Max = 500, AtOnce = 10, AskAfter = 10, AskAgainAfter = 20, GiveUpAfter = 30;
    const string Fota = "FOTA", Mota = "MOTA", Both = "BOTH";
    const string FotaText = "SET FOTA {fota},{file}", MotaText = "SET MOTA {fota},{file}", AskGsm = "GETVDETAILS", AskMcu = "GETMCU";

    readonly Func<DateTimeOffset> clock = clock ?? (() => DateTimeOffset.UtcNow);
    readonly SemaphoreSlim gate = new(1, 1);
    readonly Dictionary<string, (DateTimeOffset At, DateTimeOffset? LastData)> reads = [];
    readonly Dictionary<(string Imei, string Part), (DateTimeOffset At, string File)> targets = [];
    readonly AlertService alerts = new(db);
    bool hooked;

    sealed record Row(int Run, string Imei, string State, string Step, string Part, int? Slot, int Attempts, string? Reason, string? GsmBefore, string? GsmAfter,
        string? McuBefore, string? McuAfter, string? Files, long? Job, int Asks, DateTimeOffset? StepAt, DateTimeOffset? Started, DateTimeOffset? Finished);
    sealed record Info(int Id, long User, string Kind, string Parts, string Channel, string State, string? First);

    void Hook()
    {
        if (hooked) return;
        hooked = true; sms.Replied += OnReply;
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try { StopInterrupted(); } catch (SqliteException) { }
        while (!stop.IsCancellationRequested)
        {
            try { await TickAsync(stop); await Task.Delay(TimeSpan.FromSeconds(5), stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) { IssueLog.Current?.Write("server/FirmwareRuns", "error", "Firmware run step failed", e.GetType().Name + ": " + e.Message); try { await Task.Delay(TimeSpan.FromSeconds(30), stop); } catch (OperationCanceledException) { return; } }
        }
    }

    public override Task StartAsync(CancellationToken ct) { Hook(); return base.StartAsync(ct); }

    /// <summary>A run the app stopped under is never carried on by itself: a person presses Retry.</summary>
    public void StopInterrupted()
    {
        Hook();
        Exec("UPDATE update_runs SET state = 'stopped' WHERE state = 'running'");
        foreach (var id in Ids("SELECT id FROM update_runs")) sms.CancelRun(id);
        Exec("UPDATE update_devices SET state = 'skipped', reason = CASE WHEN step = 'confirm' THEN 'The app restarted after the command may have gone out. Check the device before Retry.' ELSE 'The app restarted. Press Retry.' END, finished_at = $t WHERE state IN ('waiting', 'running')", ("$t", Stamp(clock())));
    }

    // ---- check ----------------------------------------------------------------------------------------------------------

    public async Task<CheckResult> CheckAsync(Session s, FirmwareRequest r, DateTimeOffset now, CancellationToken ct = default)
    {
        Lead(s);
        var (kind, parts, channel) = Choices(r);
        var state = monitor.Read(); var set = state.Settings;
        var given = r.Imeis is { Length: > 0 } ? (Valid: r.Imeis.Where(Imports.IsImei).Distinct().ToList(), Bad: new List<string>())
            : string.IsNullOrWhiteSpace(r.Text) ? (Valid: new List<string>(), Bad: new List<string>()) : ImeiList.Parse(r.Text);
        var listed = (r.Imeis is { Length: > 0 }) || !string.IsNullOrWhiteSpace(r.Text);
        var known = state.Devices.Select(d => d.Imei).ToHashSet();
        var busy = Busy();
        var first = PartsOf(parts).Contains(Fota) ? FirstFile(r.Older, r.OlderFile) : null;
        var firstBad = FirstError(first);
        // Listed devices are read from APM now: the monitor's saved reading can be older than the online limit.
        var live = new Dictionary<string, ApmVersions>();
        if (listed)
            foreach (var chunk in given.Valid.Where(i => known.Contains(i) && (kind == "all" || kind == DeviceType.Name(i))).Chunk(AtOnce))
            {
                var got = await apm.ReadAsync(chunk, now, ct);
                if (got.Count == 0) break; // APM is not answering: the saved readings count, and a long list does not wait on it
                foreach (var (imei, v) in got) live[imei] = v;
            }
        var rows = new List<CheckRow>(); var taken = 0; var askMakes = true;
        foreach (var imei in listed ? given.Valid : state.Devices.Select(d => d.Imei))
        {
            var type = DeviceType.Name(imei);
            var seen = live.TryGetValue(imei, out var read) ? read.LastData : state.Status.GetValueOrDefault(imei)?.Apm.LastDataAt;
            var online = seen is { } at && now - at <= TimeSpan.FromMinutes(CommandService.OnlineMinutes);
            var gsm = Known(imei, Fota); var mcu = Known(imei, Mota);
            var rightType = kind == "all" || kind == type;
            if (!listed && (!rightType || !online)) continue;
            // An SMS can reach a device whose data link is down, so only the APM API needs it online.
            var bySms = channel == "sms";
            var last = seen is { } d ? "last data " + d.ToOffset(TimeSpan.FromMinutes(330)).ToString("dd MMM HH:mm", CultureInfo.InvariantCulture) : "no data from APM";
            string? skip = !known.Contains(imei) ? "Not in the app." : !rightType ? $"Not a {kind} device." : null;
            var offline = online || bySms ? null : listed && !live.ContainsKey(imei) ? $"APM did not answer. Check again ({last})." : $"Offline: {last}.";
            // Once the service has not answered, show only what is remembered: a long list must not wait on it device by device.
            var make = await makes.MainAsync(imei, ct, askMakes && skip is null);
            if (make is null && skip is null && details.Read(imei) is { } card && SimFiles.IccidOf(card.Device) is not null) askMakes = false;
            // The filter is for Neoway: only their firmware file depends on the SIM make.
            if (skip is null && !string.IsNullOrEmpty(r.Make) && DeviceType.Of(imei) == DeviceKind.Neoway && !r.Make.Equals(make, StringComparison.OrdinalIgnoreCase))
            {
                if (!listed) continue;
                skip = make is null ? "SIM make not read." : $"SIM make is {make}, not {r.Make}.";
            }
            var todo = new List<string>(); var names = new List<string>(); // todo: older than the file, or not known
            if (skip is null)
            {
                try
                {
                    foreach (var p in PartsOf(parts))
                    {
                        var file = (await commands.FileForAsync(p == Fota ? FotaText : MotaText, imei, ct)).File;
                        var target = SimFiles.VersionOf(file);
                        if (target.Length == 0) { skip = NoVersion(file); break; }
                        if (Older(p == Fota ? gsm : mcu, target) == false) continue;
                        todo.Add(p); names.Add(file);
                    }
                    skip ??= todo.Count == 0 ? "Already on the target version." : offline; // a device already there needs no signal
                }
                catch (ClaimRefused e) { skip = e.Message; }
            }
            if (!listed && skip == "Already on the target version.") continue;
            skip ??= busy.Contains(imei) ? "Already being updated." : taken >= Max ? $"Over the limit of {Max}." : null;
            var via = skip is null && firstBad is null && NeedsFirst(imei, gsm, first) ? SimFiles.VersionOf(first!) : null;
            if (via is not null) names.Insert(0, first!);
            var files = skip is null ? string.Join(", ", names) : ""; IReadOnlyList<SimSlot> sims = []; string? why = null;
            if (skip is null)
            {
                if (skip is null && channel == "sms")
                {
                    var sim = sms.SimChoices(imei);
                    if (!sim.Clear)
                    {
                        if (sim.Slots.Count == 0) skip = sim.Why;
                        else (sims, why) = ([.. sim.Slots.Select(x => new SimSlot(x.Slot, x.Operator))], sim.Why);
                    }
                }
            }
            if (skip is null) taken++;
            var result = skip is not null ? "skip" : todo.Any(p => (p == Fota ? gsm : mcu) is null) ? "ask" : "update";
            var note = skip is null && !online ? $"Offline ({last}): the command goes by SMS." : null;
            rows.Add(new(imei, type, gsm, mcu, files, result, skip ?? why ?? note, sims, make, via));
        }
        var problems = Problems(s, parts, channel, kind);
        if (firstBad is not null) problems.Add(firstBad);
        return new(rows, given.Bad, problems);
    }

    /// <summary>The file for the step before the target: what was typed, else the setting. Null when the first step is not asked for.</summary>
    string? FirstFile(bool older, string? typed) => !older ? null : string.IsNullOrWhiteSpace(typed) ? monitor.Read().Settings.FotaFirstFileQuicktel : typed.Trim();

    string? FirstError(string? file) => file is null ? null : SimFiles.VersionOf(file).Length == 0 || Api.FotaFileError(file) is not null
        || !(Older(SimFiles.VersionOf(file), SimFiles.Standard(monitor.Read().Settings, DeviceKind.Quicktel, false)) ?? false)
        ? "Set the older than target firmware file for Quicktel: a .bin name with a version older than the target, like QT_1.6.2.bin (Settings > Commands)." : null;

    /// <summary>Quicktel only: this device is below the first-step version.</summary>
    static bool NeedsFirst(string imei, string? gsm, string? file) => file is not null && DeviceType.Of(imei) != DeviceKind.Neoway && Older(gsm, SimFiles.VersionOf(file)) == true;

    List<string> Problems(Session s, string parts, string channel, string kind)
    {
        var set = monitor.Read().Settings; var list = new List<string>();
        foreach (var p in PartsOf(parts))
        {
            var name = p == Fota ? "GSM firmware (FOTA)" : "GPS firmware (MOTA)";
            if (Command(p == Fota ? FotaText : MotaText) is not { Active: true }) list.Add($"The command \"Set {name}\" is switched off. Switch it on in Settings > Commands.");
            foreach (var (type, device) in new[] { ("Quicktel", DeviceKind.Quicktel), ("Neoway", DeviceKind.Neoway) })
            {
                if (kind != "all" && kind != type) continue;
                var files = SimFiles.Configured(set, device, p == Mota);
                if (files.Count == 0) list.Add($"No {(p == Fota ? "GSM" : "GPS")} firmware file is set for {type}. An admin sets it in Settings > Commands.");
                list.AddRange(files.Where(f => SimFiles.VersionOf(f).Length == 0).Select(NoVersion));
            }
        }
        foreach (var text in PartsOf(parts).Select(p => p == Fota ? AskGsm : AskMcu))
            if (Command(text) is not { Active: true }) list.Add($"The command {text} is switched off. Switch it on in Settings > Commands.");
        if (channel == "sms" && !sms.Phones(s, clock()).Any(x => x.Mine || x.Team)) list.Add("No phone to send from: pair your phone first (Send command > Pair my phone).");
        return list;
    }

    static string NoVersion(string file) => $"The firmware file {file} has no version in its name. Rename it like QT_1.6.2.bin, on the FTP server and in Settings > Commands.";

    // ---- start, retry, stop -----------------------------------------------------------------------------------------------

    public async Task<int> StartAsync(Session s, FirmwareRequest r, DateTimeOffset now, CancellationToken ct = default)
    {
        Hook(); Lead(s);
        await gate.WaitAsync(ct);
        try
        {
            var (kind, parts, channel) = Choices(r);
            if (ActiveId() is not null) throw new ClaimRefused("A run is still going. Wait for it to finish or stop it.");
            var check = await CheckAsync(s, r, now, ct);
            targets.Clear(); // a new run reads the settings as they are now
            if (check.Problems.Count > 0) throw new ClaimRefused(check.Problems[0]);
            int? Slot(CheckRow x) => r.Slots is not null && r.Slots.TryGetValue(x.Imei, out var k) && x.Sims.Any(m => m.Slot == k) ? k : null;
            bool Goes(CheckRow x) => x.Result != "skip" && (x.Sims.Count == 0 || Slot(x) is not null);
            var go = check.Rows.Count(Goes);
            if (go == 0) throw new ClaimRefused("None of these devices can be updated.");
            if (r.ConfirmCount != go) throw new ClaimRefused($"The list changed: {go} devices would be updated, not {r.ConfirmCount}. Check it again.");
            var id = (int)Convert.ToInt64(Scalar("INSERT INTO update_runs(user_id, at, kind, parts, channel, state, first_file) VALUES($u, $t, $k, $p, $c, 'running', $ff) RETURNING id",
                ("$u", s.UserId), ("$t", Stamp(now)), ("$k", kind), ("$p", parts), ("$c", channel), ("$ff", PartsOf(parts).Contains(Fota) ? FirstFile(r.Older, r.OlderFile) : null)));
            foreach (var x in check.Rows)
            {
                var goes = Goes(x);
                Exec("INSERT INTO update_devices(run_id, imei, state, step, part, slot, reason, gsm_before, mcu_before, finished_at) VALUES($r, $i, $s, 'read', $p, $sl, $w, $g, $m, $f)",
                    ("$r", id), ("$i", x.Imei), ("$s", goes ? "waiting" : "skipped"), ("$p", PartsOf(parts)[0]), ("$sl", Slot(x)),
                    ("$w", goes ? null : x.Result == "skip" ? x.Reason : "SIM not picked."), ("$g", x.Gsm), ("$m", x.Mcu), ("$f", goes ? null : Stamp(now)));
                if (goes) Event(id, x.Imei, "app", "start", "Added to the run.", now);
            }
            audit.Write(s.UserId, "firmware.start", null, $"run {id}: {parts} by {channel}, {go} of {check.Rows.Count} devices", now);
            return id;
        }
        finally { gate.Release(); }
    }

    public async Task<int> RetryAsync(Session s, int runId, string[]? imeis, DateTimeOffset now, bool older = false, string? olderFile = null)
    {
        Hook(); Lead(s);
        await gate.WaitAsync();
        try
        {
            var run = RunInfo(runId);
            if (ActiveId() is { } other && other != runId) throw new ClaimRefused("Another run is still going. Wait for it to finish or stop it.");
            var pick = Rows("run_id = $r", ("$r", runId)).Where(x => x.State is "failed" or "unconfirmed" or "review" or "skipped" && x.Reason != "Already on the target version." && (imeis is not { Length: > 0 } || imeis.Contains(x.Imei))).ToList();
            var busy = Busy();
            pick.RemoveAll(x => busy.Contains(x.Imei));
            if (pick.Count == 0) throw new ClaimRefused("There is nothing to retry.");
            if (older)
            {
                var first = FirstFile(true, olderFile);
                if (FirstError(first) is { } bad) throw new ClaimRefused(bad);
                Exec("UPDATE update_runs SET first_file = $f WHERE id = $i", ("$f", first), ("$i", runId));
            }
            foreach (var x in pick)
            {
                Save(x with { State = "waiting", Step = "read", Part = PartsOf(run.Parts)[0], Job = null, Asks = 0, StepAt = null, Reason = null, Files = null, Started = null, Finished = null, Attempts = x.Attempts + 1 });
                Event(runId, x.Imei, "app", "start", "Retry.", now);
                reads.Remove(x.Imei); targets.Remove((x.Imei, Fota)); targets.Remove((x.Imei, Mota));
            }
            Exec("UPDATE update_runs SET state = 'running', finished_at = NULL, user_id = $u WHERE id = $i", ("$u", s.UserId), ("$i", runId));
            audit.Write(s.UserId, "firmware.retry", null, $"run {runId}: {pick.Count} devices", now);
            return pick.Count;
        }
        finally { gate.Release(); }
    }

    public async Task StopAsync(Session s, int runId, DateTimeOffset now)
    {
        Lead(s);
        RunInfo(runId);
        Exec("UPDATE update_runs SET state = 'stopped' WHERE id = $i", ("$i", runId)); // at once: a tick in progress checks this before each send
        await gate.WaitAsync();
        try
        {
            Exec("UPDATE update_runs SET state = 'stopped' WHERE id = $i", ("$i", runId));
            sms.CancelRun(runId);
            foreach (var x in Rows("run_id = $r AND state IN ('waiting', 'running')", ("$r", runId)))
                if (x.Step != "confirm" || x.StepAt is null && JobState(x.Job)?.State is not ("handed" or "sent")) End(x, "skipped", "Stopped.", now); // one the phone already has is still watched
            audit.Write(s.UserId, "firmware.stop", null, "run " + runId, now);
        }
        finally { gate.Release(); }
    }

    // ---- the engine -------------------------------------------------------------------------------------------------------

    public async Task TickAsync(CancellationToken ct = default)
    {
        Hook();
        await gate.WaitAsync(ct);
        try
        {
            foreach (var id in Ids("SELECT id FROM update_runs WHERE state = 'running' UNION SELECT run_id FROM update_devices WHERE state = 'running'"))
                await RunTick(RunInfo(id), ct);
        }
        finally { gate.Release(); }
    }

    async Task RunTick(Info run, CancellationToken ct)
    {
        var now = clock(); var live = run.State == "running";
        var s = SessionOf(run.User);
        if (s is null) { Exec("UPDATE update_runs SET state = 'stopped' WHERE id = $i", ("$i", run.Id)); live = false; }
        var rows = Rows("run_id = $r AND state IN ('waiting', 'running') ORDER BY rowid", ("$r", run.Id));
        var active = rows.Count(x => x.State == "running");
        for (var i = 0; live && i < rows.Count && active < AtOnce; i++)
            if (rows[i].State == "waiting") { rows[i] = rows[i] with { State = "running", Started = now }; Save(rows[i]); active++; }
        rows.RemoveAll(x => x.State != "running");

        sms.Sweep(now);
        var due = rows.Where(x => !reads.TryGetValue(x.Imei, out var c) || now - c.At >= TimeSpan.FromSeconds(x.Step == "read" ? 60 : 120)).Select(x => x.Imei).ToList();
        if (due.Count > 0)
            foreach (var (imei, v) in await apm.ReadAsync(due, now, ct))
            {
                reads[imei] = (now, v.LastData);
                Store(imei, Fota, v.Gsm, v.GsmAt ?? now, "apm"); Store(imei, Mota, v.Mcu, v.McuAt ?? now, "apm");
            }

        foreach (var row in rows)
        {
            try { await Step(run, s, row, live && RunInfo(run.Id).State == "running", clock(), ct); }
            catch (ClaimRefused e) { End(row, "failed", e.Message, clock()); }
        }

        if (!Rows("run_id = $r AND state IN ('waiting', 'running')", ("$r", run.Id)).Any() && RunInfo(run.Id).State == "running")
        {
            Exec("UPDATE update_runs SET state = 'done', finished_at = $t WHERE id = $i", ("$t", Stamp(now)), ("$i", run.Id));
            var sum = Summary(run.Id);
            alerts.Raise(run.User, AlertKind.Sms, $"Firmware update {run.Id} finished: {sum.Updated} updated, {sum.Total - sum.Updated - sum.Skipped} not, {sum.Skipped} skipped.", at: now);
        }
    }

    async Task Step(Info run, Session? s, Row row, bool live, DateTimeOffset now, CancellationToken ct)
    {
        // Once sent, the file that went out is the target, whatever Settings say now.
        var file = row.Step == "confirm" ? row.Files!.Split(", ")[^1] : await TargetFileAsync(row.Imei, row.Part, now, ct);
        var target = SimFiles.VersionOf(file);
        if (target.Length == 0) { End(row, "failed", NoVersion(file), now); return; }
        var marker = Convert.ToInt64(Scalar("SELECT COALESCE(MAX(id), 0) FROM update_events WHERE run_id = $r AND imei = $i AND kind IN ('start', 'sent')", ("$r", run.Id), ("$i", row.Imei)));
        var replies = Replies(run.Id, row.Imei, marker);
        if (replies.Any(ReplyRules.Failed)) { End(row, "failed", "The device replied with an error.", now); return; }
        var version = Known(row.Imei, row.Part);
        var older = Older(version, target);
        var job = JobState(row.Job);

        if (row.Step == "confirm")
        {
            if (older == false) { PartDone(run, row, version!, now); return; }
            if (job is { State: "failed" or "expired" } && row.StepAt is null) { var cancelled = job.Value.Reply == "Cancelled."; End(row, cancelled ? "skipped" : "failed", cancelled ? "Stopped." : "SMS not sent: " + job.Value.Reply, now); return; }
            if (row.StepAt is null) { if (job is { State: "sent" }) Save(row with { StepAt = now }); return; }
            var age = now - row.StepAt.Value;
            if (age >= TimeSpan.FromMinutes(GiveUpAfter))
            {
                var answered = replies.Count > 0;
                End(row, answered ? "review" : "unconfirmed", answered ? "The device replied, but no new version is confirmed." : "No answer and no new version after 30 minutes.", now);
                return;
            }
            if (live && row.Asks < 2 && age >= TimeSpan.FromMinutes(row.Asks == 0 ? AskAfter : AskAgainAfter) && await AskAsync(run, s!, row, now, ct, smsFirst: true))
                Save(row with { Asks = row.Asks + 1 });
            return;
        }

        if (row.Step == "ask")
        {
            if (version is not null) { Save(row with { Step = "read" }); return; }
            if (now - row.StepAt!.Value < TimeSpan.FromMinutes(AskAfter)) return;
            var answered = replies.Count > 0;
            End(row, answered ? "review" : "unconfirmed", answered ? "The reply holds no version that can be read." : "Version unknown: APM has none and the device did not answer.", now);
            return;
        }

        // step 'read': decide what this device needs, on a reading no older than a minute
        if (!live) { End(row, "skipped", row.GsmAfter is null ? "Stopped." : "FOTA done. Stopped before MOTA.", now); return; }
        if (!reads.TryGetValue(row.Imei, out var read) || now - read.At >= TimeSpan.FromSeconds(60))
        {
            if ((row.StepAt ?? row.Started) is { } waiting && now - waiting >= TimeSpan.FromMinutes(GiveUpAfter)) End(row, "unconfirmed", "APM did not answer for this device for 30 minutes.", now);
            return;
        }
        if (older == false) { PartDone(run, row, version!, now); return; }
        // The first command by SMS goes even when APM shows the device offline. Anything after it waits: the device restarts after an update.
        // After the first step it must also have sent data since then, so the next file never goes to a device that has not come back.
        var sentBefore = !string.IsNullOrEmpty(row.Files);
        var between = run.First is not null && row.Part == Fota && row.Files == run.First;
        if ((run.Channel != "sms" || sentBefore) && (read.LastData is null || now - read.LastData > TimeSpan.FromMinutes(CommandService.OnlineMinutes) || between && read.LastData <= row.StepAt))
        {
            // After an update the device restarts and looks offline for a while: then wait for it.
            var on = between ? SimFiles.VersionOf(run.First!) + " is on" : null;
            if (!sentBefore) End(row, "skipped", "Offline.", now);
            else if (row.StepAt is { } since && now - since >= TimeSpan.FromMinutes(GiveUpAfter)) End(row, "unconfirmed", on is null ? "The device did not come back online." : on + ", but the device did not come back online. Retry carries on.", now);
            else if (row.Reason is null) Save(row with { Reason = on is null ? "Waiting for the device to come online." : on + ". Waiting for the device to come back online." });
            return;
        }
        if (older is null)
        {
            if (await AskAsync(run, s!, row, now, ct, smsFirst: false)) { var fresh = Get(run.Id, row.Imei); Save(fresh with { Step = "ask", StepAt = now, Reason = null }); }
            return;
        }
        await SendAsync(run, s!, row with { Reason = null }, version!, now, ct, row.Part == Fota && NeedsFirst(row.Imei, version, run.First) ? run.First : null);
    }

    /// <summary>The file a device would get now. Kept for 10 minutes: a Neoway file needs a SIM make lookup, and a step runs every few seconds.</summary>
    async Task<string> TargetFileAsync(string imei, string part, DateTimeOffset now, CancellationToken ct)
    {
        if (targets.TryGetValue((imei, part), out var c) && now - c.At < TimeSpan.FromMinutes(10)) return c.File;
        var file = (await commands.FileForAsync(part == Fota ? FotaText : MotaText, imei, ct)).File;
        targets[(imei, part)] = (now, file);
        return file;
    }

    async Task SendAsync(Info run, Session s, Row row, string version, DateTimeOffset now, CancellationToken ct, string? firstFile)
    {
        var cmd = (firstFile is not null ? store.WithFile(monitor.Read().Settings.FotaFirstCommand, firstFile) : Command(row.Part == Fota ? FotaText : MotaText))
            ?? throw new ClaimRefused("The firmware command is missing.");
        var file = firstFile ?? (await commands.FileForAsync(cmd.Text, row.Imei, ct)).File;
        var files = string.IsNullOrEmpty(row.Files) ? file : row.Files + ", " + file;
        var next = row with { Step = "confirm", Files = files, Asks = 0, StepAt = null, GsmBefore = row.Part == Fota && !(run.First is not null && row.Files == run.First) ? version : row.GsmBefore, McuBefore = row.Part == Mota ? version : row.McuBefore };
        if (RunInfo(run.Id).State != "running") return; // stopped while the file was being looked up
        if (run.Channel == "sms")
        {
            long job;
            try { job = await sms.QueueAsync(s, row.Imei, cmd.Id, now, row.Slot, ct, SmsQueue.RunBatch + run.Id); }
            catch (ClaimRefused e) when (e.Message.Contains("already waiting")) { Save(row with { Reason = "Waiting: another SMS command is waiting for this device." }); return; }
            Event(run.Id, row.Imei, "app", "sent", $"SET {row.Part} queued by SMS, file {file}.", now, job);
            Save(next with { Job = job });
            return;
        }
        SendResult r;
        try { r = await commands.SendOneAsync(s, row.Imei, cmd.Id, now, ct, auto: true); }
        catch (ClaimRefused e) when (e.Message == CommandService.Offline || e.Message.Contains("last minute") || e.Message.Contains("already being sent")) { return; } // next tick
        Event(run.Id, row.Imei, "app", "sent", $"SET {row.Part} sent through APM, file {file}.", now);
        Event(run.Id, row.Imei, "apm", r.Sent ? "reply" : "notsent", r.Message, now);
        // No reply in time is not a refusal: the command may still reach the device.
        if (!r.Sent && !r.Message.Contains("may still reach")) { End(next, "failed", r.Message, now); return; }
        Save(next with { Job = 0, StepAt = now });
    }

    /// <summary>Asks the device its version. SMS first for a confirmation (APM API only with no phone), otherwise by the run's channel.</summary>
    async Task<bool> AskAsync(Info run, Session s, Row row, DateTimeOffset now, CancellationToken ct, bool smsFirst)
    {
        var text = row.Part == Fota ? AskGsm : AskMcu;
        var cmd = Command(text) ?? throw new ClaimRefused($"The command {text} is missing.");
        var bySms = run.Channel == "sms" || smsFirst && sms.Phones(s, now).Any(x => x.Mine || x.Team) && (row.Slot is not null || sms.SimChoices(row.Imei).Clear);
        try
        {
            if (bySms)
            {
                var job = await sms.QueueAsync(s, row.Imei, cmd.Id, now, row.Slot, ct, SmsQueue.RunBatch + run.Id);
                Event(run.Id, row.Imei, "app", "ask-" + row.Part, $"{text} queued by SMS.", now, job);
                if (row.Step == "read") Save(row with { Job = job });
            }
            else
            {
                var r = await commands.SendOneAsync(s, row.Imei, cmd.Id, now, ct, auto: true);
                Event(run.Id, row.Imei, "app", "ask-" + row.Part, $"{text} sent through APM.", now);
                Event(run.Id, row.Imei, "apm", r.Sent ? "reply" : "notsent", r.Message, now);
                if (r.Sent && ReplyRules.Version(r.Message) is { } v) StoreAnswer(row.Imei, row.Part, v, now, "apm reply");
                if (row.Step == "read") Save(row with { Job = 0 });
            }
            return true;
        }
        catch (ClaimRefused e) when (e.Message.Contains("already waiting") || e.Message.Contains("last minute") || e.Message.Contains("already being sent") || e.Message == CommandService.Offline) { return false; }
    }

    void PartDone(Info run, Row row, string version, DateTimeOffset now)
    {
        row = row.Part == Fota ? row with { GsmAfter = version } : row with { McuAfter = version };
        if (row.Part == Fota && run.First is not null && row.Files == run.First)
        {
            Save(row with { Step = "read", Asks = 0, StepAt = now, Reason = null }); // the first step is on: the target goes next
            reads.Remove(row.Imei);
            return;
        }
        if (run.Parts == Both && row.Part == Fota)
        {
            Save(row with { Part = Mota, Step = "read", Asks = 0, StepAt = now, Reason = null });
            reads.Remove(row.Imei);
            return;
        }
        var sent = !string.IsNullOrEmpty(row.Files);
        End(row, sent ? "updated" : "skipped", sent ? null : "Already on the target version.", now);
    }

    void End(Row row, string state, string? reason, DateTimeOffset now)
    {
        Save(row with { State = state, Reason = reason, Finished = now });
        Event(row.Run, row.Imei, "app", "end", reason ?? "Updated: the new version is confirmed.", now);
    }

    /// <summary>A device's SMS answer, as the phone reports it. Only recorded here; the next tick reads it.</summary>
    void OnReply(long job, string imei, bool sent, string text, DateTimeOffset now)
    {
        if (text.Length == 0) return;
        try
        {
            if (sent && ReplyRules.Firmware(text) is { } gsm) Store(imei, Fota, gsm, now, "sms reply");
            int run = 0; string? kind = null;
            using (var c = db.Open()) using (var q = c.CreateCommand())
            {
                q.CommandText = "SELECT run_id, kind FROM update_events WHERE job_id = $j AND imei = $i LIMIT 1";
                q.Parameters.AddWithValue("$j", job); q.Parameters.AddWithValue("$i", imei);
                using var r = q.ExecuteReader(); if (r.Read()) (run, kind) = (r.GetInt32(0), r.GetString(1));
            }
            if (kind is null) return;
            Event(run, imei, "sms", sent ? "reply" : "notsent", text, now);
            if (ReplyRules.Firmware(text) is null && sent && kind.StartsWith("ask-", StringComparison.Ordinal) && ReplyRules.Version(text) is { } v) StoreAnswer(imei, kind[4..], v, now, "sms reply");
        }
        catch (SqliteException e) { IssueLog.Current?.Write("server/FirmwareRuns", "error", "A device reply could not be recorded", e.Message); }
    }

    // ---- versions ---------------------------------------------------------------------------------------------------------

    static bool Readable(string? v) => Regex.IsMatch(FollowupDeviceService.Clean(v) ?? "", @"^\d+\.\d+");

    /// <summary>null: the version or the target is not known.</summary>
    static bool? Older(string? version, string target) => Readable(version) && Readable(target) ? FollowupDeviceService.IsOlder(version, target) : null;

    /// <summary>A late answer to GETVDETAILS can arrive under a GETMCU job (and the other way): the other part's version is never taken for this one.</summary>
    void StoreAnswer(string imei, string part, string version, DateTimeOffset at, string source)
    {
        var other = part == Fota ? Mota : Fota; var clean = FollowupDeviceService.Clean(version);
        if (clean == Known(imei, other) || SimFiles.Configured(monitor.Read().Settings, DeviceType.Of(imei), other == Mota).Any(f => SimFiles.VersionOf(f) == clean)) return;
        Store(imei, part, version, at, source);
    }

    void Store(string imei, string part, string? version, DateTimeOffset at, string source)
    {
        if (!Readable(version)) return;
        Exec("INSERT INTO device_versions(imei, part, version, at, source) VALUES($i, $p, $v, $t, $s) ON CONFLICT(imei, part) DO UPDATE SET version = $v, at = $t, source = $s WHERE $t > at",
            ("$i", imei), ("$p", part), ("$v", FollowupDeviceService.Clean(version)), ("$t", Stamp(at)), ("$s", source));
    }

    /// <summary>The newest reading by time: what this run or APM recorded, the daily APM details, and for GSM the latest packet.</summary>
    public string? Known(string imei, string part)
    {
        var found = new List<(DateTimeOffset At, string Version)>();
        void Add(string? v, DateTimeOffset? at) { if (Readable(v) && at is { } t) found.Add((t, FollowupDeviceService.Clean(v)!)); }
        using (var c = db.Open()) using (var q = c.CreateCommand())
        {
            q.CommandText = "SELECT version, at FROM device_versions WHERE imei = $i AND part = $p";
            q.Parameters.AddWithValue("$i", imei); q.Parameters.AddWithValue("$p", part);
            using var r = q.ExecuteReader(); if (r.Read()) Add(r.GetString(0), Time(r.GetString(1)));
        }
        if (details.Read(imei) is { } saved)
        {
            var (gsm, gsmAt, mcu, mcuAt) = ApmVersionSource.Read(saved.Device, saved.At);
            if (part == Fota) Add(gsm, gsmAt); else Add(mcu, mcuAt);
        }
        if (part == Fota && monitor.Read().Latest(imei) is { } info) Add(info.Firmware, info.At);
        return found.Count == 0 ? null : found.MaxBy(x => x.At).Version;
    }

    // ---- views and report -------------------------------------------------------------------------------------------------

    public int? ActiveId() => Ids("SELECT id FROM update_runs WHERE state = 'running' UNION SELECT run_id FROM update_devices WHERE state = 'running'").Cast<int?>().FirstOrDefault();

    public object Overview(Session s)
    {
        Lead(s);
        return new { active = ActiveId(), makes = SimFiles.Makes(monitor.Read().Settings.FotaFilesBySimMake), olderFile = monitor.Read().Settings.FotaFirstFileQuicktel, runs = Ids("SELECT id FROM update_runs ORDER BY id DESC LIMIT 30").Select(Summary).ToList() };
    }

    public RunSummary Summary(int id)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT r.at, COALESCE(u.display_name, ''), r.kind, r.parts, r.channel, r.state, " +
            "COUNT(d.imei), SUM(d.state = 'updated'), SUM(d.state IN ('waiting', 'running')), SUM(d.state = 'failed'), SUM(d.state IN ('unconfirmed', 'review')), SUM(d.state = 'skipped') " +
            "FROM update_runs r LEFT JOIN users u ON u.id = r.user_id LEFT JOIN update_devices d ON d.run_id = r.id WHERE r.id = $i GROUP BY r.id";
        q.Parameters.AddWithValue("$i", id);
        using var x = q.ExecuteReader();
        if (!x.Read()) throw new ClaimRefused("No such run.");
        int N(int i) => x.IsDBNull(i) ? 0 : x.GetInt32(i);
        return new(id, x.GetString(0), x.GetString(1), x.GetString(2), x.GetString(3), x.GetString(4), x.GetString(5), N(6), N(7), N(8), N(9), N(10), N(11));
    }

    public RunView View(Session s, int id)
    {
        Lead(s);
        var run = RunInfo(id);
        var last = new Dictionary<string, string>(); var answered = new HashSet<string>(); var jobs = new Dictionary<long, string>();
        using (var c = db.Open())
        {
            using var q = c.CreateCommand();
            q.CommandText = "SELECT imei, kind, text FROM update_events WHERE run_id = $r ORDER BY id"; q.Parameters.AddWithValue("$r", id);
            using var r = q.ExecuteReader();
            while (r.Read())
                if (r.GetString(1) is "reply" or "notsent") { last[r.GetString(0)] = r.GetString(2); answered.Add(r.GetString(0)); }
                else if (r.GetString(1) is "start" or "sent") { answered.Remove(r.GetString(0)); if (r.GetString(1) == "start") last.Remove(r.GetString(0)); }
        }
        var all = Rows("run_id = $r ORDER BY rowid", ("$r", id));
        var cards = all.ToDictionary(x => x.Imei, x => makes.MainAsync(x.Imei, default, ask: false).GetAwaiter().GetResult()); // remembered only: completes at once
        var rows = all.Select(x =>
        {
            var (stage, p) = x.Step == "ask" ? ("Asked the device its version", 15) : x.Step == "read" ? ("Reading the version", 15)
                : x.StepAt is null ? ($"SET {x.Part} waiting for the phone", 30) : answered.Contains(x.Imei) ? ($"Device replied, confirming {x.Part}", 60)
                : x.Asks > 0 ? ($"Confirming {x.Part}: asked the device", 75) : ($"SET {x.Part} sent, waiting", 45);
            if (run.Parts == Both) p = (x.Part == Mota ? 50 : 0) + p / 2;
            if (x.State == "waiting") (stage, p) = ("Waiting its turn", 0);
            else if (x.State == "updated") (stage, p) = ("New version confirmed", 100);
            else if (x.State != "running") stage = x.Reason ?? x.State;
            else if (x.Reason is not null) stage = x.Reason;
            if (x.State == "running" && x.Reason is null && run.First is not null && x.Part == Fota && x.Files == run.First) stage = "Step 1 of 2 (" + SimFiles.VersionOf(run.First) + "): " + stage;
            return new RunRow(x.Imei, DeviceType.Name(x.Imei), x.State, x.Part, stage, p, x.Attempts, x.Reason, x.GsmBefore, x.GsmAfter, x.McuBefore, x.McuAfter, x.Files,
                last.GetValueOrDefault(x.Imei), x.Started is { } a ? Stamp(a) : null, x.Finished is { } b ? Stamp(b) : null, cards[x.Imei]);
        }).ToList();
        return new(Summary(id), rows);
    }

    public IReadOnlyList<RunEvent> Events(Session s, int id, string imei)
    {
        Lead(s);
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT at, source, kind, text FROM update_events WHERE run_id = $r AND imei = $i ORDER BY id"; q.Parameters.AddWithValue("$r", id); q.Parameters.AddWithValue("$i", imei);
        using var r = q.ExecuteReader(); var all = new List<RunEvent>();
        while (r.Read()) all.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)));
        return all;
    }

    public byte[] Report(Session s, int id)
    {
        var view = View(s, id); var run = view.Run;
        static string Ist(string? at) => at is null ? "" : Time(at).ToOffset(TimeSpan.FromMinutes(330)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var summary = new List<string[]>
        {
            new[] { "Firmware update run", run.Id.ToString(CultureInfo.InvariantCulture) }, new[] { "Started (IST)", Ist(run.At) }, new[] { "By", run.By },
            new[] { "Device type", run.Type }, new[] { "Update", run.Parts }, new[] { "Sent by", run.Channel == "sms" ? "SMS" : "APM API" }, new[] { "State", run.State },
            new[] { "Devices", $"{run.Total}" }, new[] { "Updated", $"{run.Updated}" }, new[] { "Running", $"{run.Running}" }, new[] { "Failed", $"{run.Failed}" },
            new[] { "Not confirmed or needs review", $"{run.Unconfirmed}" }, new[] { "Skipped", $"{run.Skipped}" },
        };
        var devices = new List<string[]> { new[] { "IMEI", "Type", "SIM make", "Status", "Reason", "GSM before", "GSM after", "MCU before", "MCU after", "Files", "Attempts", "Started (IST)", "Finished (IST)", "Replies" } };
        foreach (var x in view.Rows)
            devices.Add([x.Imei, x.Type, x.Make ?? "", x.State, x.Reason ?? "", x.GsmBefore ?? "", x.GsmAfter ?? "", x.McuBefore ?? "", x.McuAfter ?? "", x.Files ?? "", $"{x.Attempts}", Ist(x.StartedAt), Ist(x.FinishedAt),
                string.Join("\n---\n", Events(s, id, x.Imei).Where(e => e.Kind is "reply" or "notsent").Select(e => $"{Ist(e.At)} {e.Source}:\n{e.Text}"))]);
        return Xlsx.Build([("Summary", summary), ("Devices", devices)]);
    }

    // ---- small things -----------------------------------------------------------------------------------------------------

    static void Lead(Session s) { if (s.Role is not (Role.Lead or Role.Admin)) throw new ForbiddenException("Only a team lead or an admin can update firmware."); }

    static (string Kind, string Parts, string Channel) Choices(FirmwareRequest r)
    {
        var kind = r.Type is "Quicktel" or "Neoway" ? r.Type : "all";
        var parts = r.Parts is Fota or Mota or Both ? r.Parts : throw new ClaimRefused("Choose FOTA, MOTA or both.");
        var channel = r.Channel is "sms" or "apm" ? r.Channel : throw new ClaimRefused("Choose SMS or APM API.");
        return (kind, parts, channel);
    }

    static string[] PartsOf(string parts) => parts == Both ? [Fota, Mota] : [parts];

    AllowedCommand? Command(string text) => store.List(Role.Admin).FirstOrDefault(c => c.Text.Equals(text, StringComparison.OrdinalIgnoreCase));

    HashSet<string> Busy()
    {
        using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = "SELECT imei FROM update_devices WHERE state IN ('waiting', 'running')";
        using var r = q.ExecuteReader(); var all = new HashSet<string>(); while (r.Read()) all.Add(r.GetString(0)); return all;
    }

    Session? SessionOf(long user)
    {
        using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = "SELECT username, display_name, role FROM users WHERE id = $u AND active = 1 AND role >= 1";
        q.Parameters.AddWithValue("$u", user);
        using var r = q.ExecuteReader(); return r.Read() ? new Session(user, r.GetString(0), r.GetString(1), (Role)r.GetInt32(2), false) : null;
    }

    (string State, string Reply)? JobState(long? job)
    {
        if (job is not > 0) return null;
        using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = "SELECT state, COALESCE(reply, '') FROM sms_queue WHERE id = $i"; q.Parameters.AddWithValue("$i", job);
        using var r = q.ExecuteReader(); return r.Read() ? (r.GetString(0), r.GetString(1)) : null;
    }

    List<string> Replies(int run, string imei, long after)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT text FROM update_events WHERE run_id = $r AND imei = $i AND id > $a AND kind = 'reply'";
        q.Parameters.AddWithValue("$r", run); q.Parameters.AddWithValue("$i", imei); q.Parameters.AddWithValue("$a", after);
        using var x = q.ExecuteReader(); var all = new List<string>(); while (x.Read()) all.Add(x.GetString(0)); return all;
    }

    void Event(int run, string imei, string source, string kind, string text, DateTimeOffset at, long? job = null) =>
        Exec("INSERT INTO update_events(run_id, imei, at, source, kind, text, job_id) VALUES($r, $i, $t, $s, $k, $x, $j)",
            ("$r", run), ("$i", imei), ("$t", Stamp(at)), ("$s", source), ("$k", kind), ("$x", text), ("$j", job));

    Info RunInfo(int id)
    {
        using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = "SELECT user_id, kind, parts, channel, state, first_file FROM update_runs WHERE id = $i"; q.Parameters.AddWithValue("$i", id);
        using var r = q.ExecuteReader(); return r.Read() ? new(id, r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)) : throw new ClaimRefused("No such run.");
    }

    Row Get(int run, string imei) => Rows("run_id = $r AND imei = $i", ("$r", run), ("$i", imei))[0];

    List<Row> Rows(string where, params (string, object?)[] p)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT run_id, imei, state, step, part, slot, attempts, reason, gsm_before, gsm_after, mcu_before, mcu_after, files, job_id, asks, step_at, started_at, finished_at FROM update_devices WHERE " + where;
        foreach (var (n, v) in p) q.Parameters.AddWithValue(n, v ?? DBNull.Value);
        using var r = q.ExecuteReader(); var all = new List<Row>();
        string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
        DateTimeOffset? T(int i) => r.IsDBNull(i) ? null : Time(r.GetString(i));
        while (r.Read())
            all.Add(new(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetInt32(5), r.GetInt32(6), S(7), S(8), S(9), S(10), S(11), S(12),
                r.IsDBNull(13) ? null : r.GetInt64(13), r.GetInt32(14), T(15), T(16), T(17)));
        return all;
    }

    void Save(Row x) => Exec("UPDATE update_devices SET state = $s, step = $st, part = $p, slot = $sl, attempts = $a, reason = $w, gsm_before = $gb, gsm_after = $ga, mcu_before = $mb, mcu_after = $ma, " +
        "files = $f, job_id = $j, asks = $k, step_at = $sa, started_at = $b, finished_at = $e WHERE run_id = $r AND imei = $i",
        ("$s", x.State), ("$st", x.Step), ("$p", x.Part), ("$sl", x.Slot), ("$a", x.Attempts), ("$w", x.Reason), ("$gb", x.GsmBefore), ("$ga", x.GsmAfter), ("$mb", x.McuBefore), ("$ma", x.McuAfter),
        ("$f", x.Files), ("$j", x.Job), ("$k", x.Asks), ("$sa", x.StepAt is { } a ? Stamp(a) : null), ("$b", x.Started is { } b ? Stamp(b) : null), ("$e", x.Finished is { } e ? Stamp(e) : null),
        ("$r", x.Run), ("$i", x.Imei));

    List<int> Ids(string sql)
    {
        using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = sql;
        using var r = q.ExecuteReader(); var all = new List<int>(); while (r.Read()) all.Add(r.GetInt32(0)); return all;
    }

    object? Scalar(string sql, params (string, object?)[] p)
    {
        using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = sql;
        foreach (var (n, v) in p) q.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return q.ExecuteScalar();
    }

    void Exec(string sql, params (string, object?)[] p)
    {
        using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = sql;
        foreach (var (n, v) in p) q.Parameters.AddWithValue(n, v ?? DBNull.Value);
        q.ExecuteNonQuery();
    }

    static string Stamp(DateTimeOffset t) => FollowupDb.Stamp(t);
    static DateTimeOffset Time(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}
