using System.Text;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace ApmIa;

public sealed record DeviceImportRequest(string? Text);
public sealed record XlsxImportRequest(string? ContentBase64);
public sealed record CredentialRequest(string? PortalId, string? Username, string? Password);
public sealed record PortalRequest(string? PortalId);
public sealed record CleanupRequest(int OlderThanDays);
public sealed record RelayRequest(string? Address, string? Key, bool? Off, bool? RemoteLogin = null, string? CertSha256 = null);
public sealed record ClearDataRequest(string? Confirm);

/// <summary>"Clear all data": start a new device set with its own reports. Every device, its status and its history
/// go; the history files and a copy of state.json are moved to data/backups/cleared-*, never deleted. Settings,
/// logins, Chrome profiles and the app's own health logs stay.</summary>
public static class DataReset
{
    public static string Clear(string dataDir, AppState s, DateTimeOffset now)
    {
        var backup = Path.Combine(dataDir, "backups", "cleared-" + now.ToOffset(TimeSpan.FromMinutes(330)).ToString("yyyy-MM-dd_HHmm", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(backup);
        var state = Path.Combine(dataDir, "state.json");
        if (File.Exists(state)) File.Copy(state, Path.Combine(backup, "state.json"), true);
        foreach (var (path, isDir, _) in Api.DayEntries(dataDir).ToList())
        {
            var target = Path.Combine(backup, Path.GetRelativePath(dataDir, path));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            try { if (isDir) Directory.Move(path, target); else File.Move(path, target, true); }
            catch (IOException) { } // a file being written this instant stays; it only holds rows for devices now gone
        }
        var details = Path.Combine(dataDir, ApmDetails.Folder);
        try { if (Directory.Exists(details)) Directory.Move(details, Path.Combine(backup, ApmDetails.Folder)); }
        catch (IOException) { } // as above
        s.Devices.Clear(); s.Status.Clear(); s.Info.Clear(); s.Live.Clear(); s.NotOnTn.Clear(); s.Categories.Clear(); s.LastChecks.Clear();
        s.Running = false; s.RunningSince = null;
        return backup;
    }
}

/// <summary>Local HTTP API (spec section 7). Every route value used in a path is pattern-validated first.</summary>
public static partial class Api
{
    const int PageSize = 25, MaxEvents = 500;
    [GeneratedRegex("^[0-9a-f]{32}$")] private static partial Regex HexId();
    static Process? loginProcess;

    static IResult Bad(string error) => Results.BadRequest(new { error });
    static bool TryDay(string? s, out DateOnly day) =>
        DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    /// <summary>Parses ?from=&to= (default today). Returns an error message, or null when from <= to and the span is at most 366 days.</summary>
    static string? ReportRange(HttpRequest req, out DateOnly from, out DateOnly to)
    {
        from = to = JournalStore.IstDay(DateTimeOffset.UtcNow);
        if (req.Query.ContainsKey("to") && !TryDay(req.Query["to"], out to)) return "to must be yyyy-MM-dd.";
        if (!req.Query.ContainsKey("from")) from = to;
        else if (!TryDay(req.Query["from"], out from)) return "from must be yyyy-MM-dd.";
        return to < from || to.DayNumber - from.DayNumber > 366 ? "The date range must be 1-367 days." : null;
    }

    /// <summary>Error message for invalid settings, else null. Timing minimums drop to 1 s in the Testing environment.</summary>
    /// <summary>The one answer to "is this device in this category" for the filter and the counts. A1 and A3 come from the statuses as they are now, so they equal the
    /// live monitor's boxes; the others are the confirmed categories, the same ones the reports and follow-up pages count.</summary>
    internal static bool HasCat(AppState s, DeviceState st, string code) =>
        code == Categories.Untagged ? st.Untagged : !st.Untagged && (Categories.StatusBased.Contains(code) ? CrossCounts.Box(st) == (code == "A1" ? "apm-only" : "tn-only") : s.Categories.GetValueOrDefault(st.Imei)?.ContainsKey(code) == true);
    // Confirmed categories, plus pending ones (seen on the last pass, confirmed on the next, within 60 s); pending ones are not counted yet.
    static IEnumerable<object> Cats(AppState s, string imei)
    {
        if (untaggedSets.GetValue(s, x => x.Devices.Where(d => d.Untagged).Select(d => d.Imei).ToHashSet()).Contains(imei))
        {
            var p = s.Categories.GetValueOrDefault(imei)?.GetValueOrDefault(Categories.Untagged);
            return [new { Code = Categories.Untagged, title = Categories.Title(Categories.Untagged), Since = p?.Since, Evidence = p?.Evidence ?? "TN's list shows it untagged", pending = false }];
        }
        var st = s.StateOf(imei, s.Devices.Count > 0 && offTnNow(s).Contains(imei));
        var open = s.Categories.GetValueOrDefault(imei) ?? [];
        var list = open.Values.Where(p => !Categories.StatusBased.Contains(p.Code) || HasCat(s, st, p.Code))
            .Select(p => new { p.Code, title = Categories.Title(p.Code), Since = (DateTimeOffset?)p.Since, p.Evidence, pending = false }).ToList();
        list.AddRange((CategoryService.LastPass.GetValueOrDefault(imei) ?? []).Where(kv => !open.ContainsKey(kv.Key) && !Categories.StatusBased.Contains(kv.Key))
            .Select(kv => new { Code = kv.Key, title = Categories.Title(kv.Key), Since = (DateTimeOffset?)null, Evidence = kv.Value, pending = true }));
        foreach (var (code, evidence) in Categories.Evaluate(st, null, st.TnGone, 0, s.Settings, DateTimeOffset.UtcNow, false))
            if (Categories.StatusBased.Contains(code) && !open.ContainsKey(code)) list.Add(new { Code = code, title = Categories.Title(code), Since = (DateTimeOffset?)null, Evidence = evidence, pending = false });
        return list.OrderBy(p => p.Code, StringComparer.Ordinal);
    }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AppState, HashSet<string>> untaggedSets = [];
    // The devices TN no longer lists, worked out once per state snapshot.
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AppState, HashSet<string>> offTnSets = [];
    static HashSet<string> offTnNow(AppState s) => offTnSets.GetValue(s, x => x.Devices.Where(d => d.OffTn).Select(d => d.Imei).ToHashSet());

    public static string? ValidateSettings(MonitorSettings s, bool testing)
    {
        if (s.TnCutoffHours is < 0.5 or > 24 || s.ApmCutoffHours is < 0.5 or > 24) return "Cut-off hours must be between 0.5 and 24.";
        if (s.ApmIntervalSeconds < (testing ? 1 : 60) || s.ApmIntervalSeconds > 3600) return "APM interval must be 60-3600 seconds.";
        if (s.TnMinRecheckSeconds < (testing ? 1 : 60) || s.TnMinRecheckSeconds > 3600) return "TN re-check must be 60-3600 seconds.";
        if (s.ConfirmDelaySeconds < (testing ? 1 : 30) || s.ConfirmDelaySeconds > 600) return "Confirm delay must be 30-600 seconds.";
        if (s.GsmWeakBelow is < 1 or > 31) return "GSM weak threshold must be 1-31.";
        if (s.BatteryLowVolts is < 2 or > 5) return "Battery low threshold must be 2-5 V.";
        if (s.WorkerCount is < 1 or > Workers.Max) return $"Chrome workers must be 1-{Workers.Max}.";
        if (s.CatOfflineDays is < 1 or > 90) return "Long-term offline must be 1-90 days.";
        if (s.CatBatteryHours is < 1 or > 72) return "Battery not charging must be 1-72 hours.";
        if (s.CatFlapCount is < 2 or > 20) return "Flapping count must be 2-20.";
        if (s.CatCsqBelow is < 1 or > 31) return "Category CSQ threshold must be 1-31.";
        if (s.CatSatsBelow is < 1 or > 40) return "Category satellite threshold must be 1-40.";
        if (s.CatMainVoltsBelow is < 1 or > 40) return "Category main power threshold must be 1-40 V.";
        if (FotaFileError(s.FotaFileNeoway) is { } e1) return "Neoway firmware file: " + e1;
        if (FotaFileError(s.FotaFileQuicktel) is { } e2) return "Quicktel firmware file: " + e2;
        if (FotaFileError(s.MotaFileNeoway) is { } e3) return "Neoway GPS firmware file: " + e3;
        if (FotaFileError(s.MotaFileQuicktel) is { } e4) return "Quicktel GPS firmware file: " + e4;
        if (s.FotaHost.Length > 200 || s.FotaHost.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch) || ch == ',')) return "FOTA server address cannot contain spaces or commas.";
        if (s.FotaPort is < 1 or > 65535) return "FOTA port must be 1-65535.";
        if (SimFiles.TableError(s.FotaFilesBySimMake) is { } e5) return e5;
        if (FotaFileError(s.FotaFirstFileQuicktel) is { } e6) return "First-step firmware file: " + e6;
        if (s.FotaFirstFileQuicktel.Length > 0 && SimFiles.VersionOf(s.FotaFirstFileQuicktel).Length == 0) return "First-step firmware file: put its version in the name, like QT_1.6.2.bin.";
        if (!s.FotaFirstCommand.StartsWith("SET FOTA ", StringComparison.Ordinal) || CommandText.Check(s.FotaFirstCommand, true) is not null) return "First-step command must start with SET FOTA and hold one {file}.";
        if (s.SimMakeUrl.Length > 200 || !Uri.TryCreate(s.SimMakeUrl, UriKind.Absolute, out var su) || su.Scheme is not ("http" or "https") || s.SimMakeUrl.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch))) return "SIM make address must be a web address starting with http:// or https://.";
        return null;
    }

    /// <summary>A firmware file name for the device: empty (not set yet), or a plain name ending .bin.</summary>
    public static string? FotaFileError(string name) =>
        name.Length == 0 ? null : name.Length > 80 || !name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) || name.Length == 4 || name.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch) || ch is '/' or '\\' or ',' or ':') || name.Contains("..")
            ? "use a plain file name ending in .bin, with no spaces or folders." : null;

    // Findings for events recorded before findings existed, worked out once from their evidence file.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Finding[]> OldFindings = new();

    static async Task<Finding[]?> FindingsFor(MonitorEvent e, JournalStore journal, MonitorSettings s, CancellationToken ct)
    {
        if (e.Findings is not null) return e.Findings;
        if (OldFindings.TryGetValue(e.Id, out var cached)) return cached;
        using var doc = await journal.ReadEvidenceAsync(e.EvidenceFile, ct);
        if (doc is null || !doc.RootElement.TryGetProperty("packets", out var arr) || arr.ValueKind != System.Text.Json.JsonValueKind.Array) return null;
        var packets = arr.EnumerateArray()
            .Where(p => p.TryGetProperty("logAt", out var t) && t.TryGetDateTimeOffset(out _) && p.TryGetProperty("raw", out _))
            .Select(p => Ais140.ToPacket(p.GetProperty("logAt").GetDateTimeOffset(), p.GetProperty("raw").GetString() ?? "")).ToList();
        return OldFindings[e.Id] = ReasonEngine.FindingsFromPackets(e, packets, s);
    }

    static async Task<List<MonitorEvent>> WithFindings(List<MonitorEvent> events, JournalStore journal, MonitorSettings s, CancellationToken ct)
    {
        var list = new List<MonitorEvent>(events.Count);
        foreach (var e in events) list.Add(e with { Findings = await FindingsFor(e, journal, s, ct) });
        return list;
    }

    static bool InTnList(Device d) => d.ListedByTn && d.TnMissed == 0;

    /// <summary>Why a device is down right now: server side first (one server still receives), then what its
    /// last APM packet shows. Order is the order the dashboard groups them in.</summary>
    /// <summary>Live monitor: a device TN now shows untagged is out of today's "went offline / came online" tiles and out of the live feed.
    /// Its history stays in the journal and in reports.</summary>
    public static IEnumerable<MonitorEvent> TaggedOnly(AppState s, IEnumerable<MonitorEvent> events)
    {
        var untagged = s.Devices.Where(d => d.Untagged).Select(d => d.Imei).ToHashSet();
        return events.Where(e => !untagged.Contains(e.Imei));
    }

    public static (string Key, string Label)? Cause(DeviceState st, DeviceInfo? i, MonitorSettings s)
    {
        bool tnOff = st.Tn.Confirmed == Status.Inactive, apmOff = st.Apm.Confirmed == Status.Inactive;
        if (!tnOff && !apmOff) return null;
        if (tnOff && st.Apm.Confirmed == Status.Active) return ("tn-server", "TN not receiving, APM is live");
        if (apmOff && st.Tn.Confirmed == Status.Active) return ("apm-server", "APM not receiving, TN is live");
        if (i?.MainVolts is < 7) return ("power", "Main power disconnected");
        if (i?.Csq is { } c && c < s.GsmWeakBelow) return ("signal", "Weak signal (CSQ below " + s.GsmWeakBelow + ")");
        if (i?.GpsFix == false) return ("gps", "GPS not fixed");
        if (i?.BatteryVolts is { } b && b < s.BatteryLowVolts) return ("battery", "Internal battery low");
        return ("no-data", "No data on any server (device off or no network)");
    }

    public static void Map(WebApplication app)
    {
        var env = app.Environment;
        var testing = env.IsEnvironment("Testing");
        var store = app.Services.GetRequiredService<StateStore>();
        var details = app.Services.GetRequiredService<ApmDetails>();
        var journal = app.Services.GetRequiredService<JournalStore>();
        var monitor = app.Services.GetRequiredService<MonitorService>();
        var options = app.Services.GetRequiredService<IOptions<MonitorOptions>>().Value;
        // Tests must never touch the real Startup folder.
        var startupFolder = testing ? Path.Combine(store.DirectoryPath, "startup") : null;
        var launch = "\"" + Path.Combine(env.ContentRootPath, "Start.cmd") + "\"";

        async Task<List<MonitorEvent>> TodayEvents(CancellationToken ct)
        {
            var today = JournalStore.IstDay(DateTimeOffset.UtcNow);
            return await journal.ReadEventsAsync(today, today, ct);
        }

        app.MapGet("/api/status", async (HttpRequest req, TnScheduler scheduler, WatchdogService watchdog, TnListService tnList, TnReportService tnReport, CancellationToken ct) =>
        {
            var now = DateTimeOffset.UtcNow;
            var s = store.Read();
            var states = s.Devices.Where(d => !d.Untagged).Select(s.StateOf).ToList(); // untagged devices are counted apart
            var today = TaggedOnly(s, await TodayEvents(ct)).ToList();
            var remote = req.Headers["X-ApmIa-Remote"] == "1"; // asked through the remote viewer relay: the page shows view only
            var onTn = s.Devices.Where(d => !d.OffTn && !d.Untagged).Select(s.StateOf).ToList(); // a device TN no longer lists is not a TN device
            var ages = onTn.Where(d => d.Tn.LastCheckedAt is not null).Select(d => (now - d.Tn.LastCheckedAt!.Value).TotalMinutes).ToList();
            return new
            {
                running = s.Running, runningSince = s.RunningSince, remote,
                workers = new { alive = scheduler.ReachableWorkers, configured = Workers.Count(store.Read().Settings) },
                tnSession = new { ok = monitor.TnSessionError is null, error = monitor.TnSessionError },
                apmSession = new { ok = monitor.ApmSessionError is null, error = monitor.ApmSessionError },
                tn = ServerCounts.Of(onTn, today, Server.Tn), apm = ServerCounts.Of(states, today, Server.Apm), cross = CrossCounts.Of(states),
                counts = new
                {
                    devices = states.Count, untagged = s.Devices.Count(d => d.Untagged),
                    tnActive = onTn.Count(d => d.Tn.Confirmed == Status.Active), tnInactive = onTn.Count(d => d.Tn.Confirmed == Status.Inactive),
                    apmActive = states.Count(d => d.Apm.Confirmed == Status.Active), apmInactive = states.Count(d => d.Apm.Confirmed == Status.Inactive),
                    unknown = states.Count(d => d.Tn.Confirmed == Status.Unknown || d.Apm.Confirmed == Status.Unknown),
                    notOnTn = s.Devices.Count(d => !d.OffTn && !d.Untagged && s.NotOnTn.ContainsKey(d.Imei)), tnDevices = onTn.Count,
                    tnNotChecked = onTn.Count(d => d.Tn.LastCheckedAt is null),
                    categories = Categories.All.ToDictionary(c => c.Code, c => c.Code == Categories.Untagged ? s.Devices.Count(d => d.Untagged) : states.Count(d => HasCat(s, d, c.Code))),
                    offlineToday = today.Where(e => e.Direction == Status.Inactive).Select(e => e.Imei).Distinct().Count(),
                    onlineToday = today.Where(e => e.Direction == Status.Active).Select(e => e.Imei).Distinct().Count()
                },
                tnList = new { on = s.Settings.UseTnList, at = s.TnListAt, total = s.TnListTotal, reading = tnList.Reading, last = tnList.Last, offTn = s.Devices.Count(d => d.OffTn && !d.Untagged), inList = s.Devices.Count(d => InTnList(d) && !d.Untagged), notInList = s.Devices.Count(d => !d.OffTn && !d.Untagged && !InTnList(d)) },
                tnReport = tnReport.View(s, now),
                tnRotationMinutes = ages.Count == 0 ? 0 : (int)Math.Round(ages.Average() * 2),
                tnPass = s.Running ? PassInfo(monitor.Passes, s, onTn, now) : null,
                apmApi = s.Running ? ApmHealth.Of(ReadingStats.Shared, s.Devices.Count(d => !d.Untagged), now) : null,
                categoryCheck = new { lastPassAt = CategoryService.Health.LastPassAt, error = CategoryService.Health.Error, devices = CategoryService.Health.Devices },
                alerts = watchdog.Current, settings = s.Settings, autoStart = AutoStart.IsSet(startupFolder)
            };
        });

        app.MapGet("/api/reports/status-now.xlsx", async (TnReportService report, IWebHostEnvironment hostEnv, CancellationToken ct) =>
        {
            var today = JournalStore.IstDay(DateTimeOffset.UtcNow); var from = report.Data is { } rd ? JournalStore.IstDay(rd.RefreshedAt) : today; // loops since TN's refresh
            var loops = await journal.ReadLoopsAsync(from, today, ct); var changes = await journal.ReadCategoryChangesAsync(from, today, ct);
            return Results.File(await StatusNow.RenderAsync(StatusNow.Build(store.Read(), report.Data, DateTimeOffset.UtcNow, loops, changes), options.PythonExecutable, hostEnv.ContentRootPath, ct), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                $"status-now_{DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(5.5)):yyyy-MM-dd_HHmm}.xlsx");
        });
        app.MapPost("/api/tn-report/recheck", (TnReportService report) =>
        {
            var n = report.Recheck(store.Read(), DateTimeOffset.UtcNow);
            return Results.Ok(new { message = n == 0 ? "Every device in TN's report was read in the last 30 minutes." : $"{n:N0} devices from TN's report are queued for a TN read, ahead of the normal rotation. APM already reads them every few minutes." });
        });
        app.MapPost("/api/tn-report/check", async (TnReportService report, CancellationToken ct) => Results.Ok(new { message = await report.CheckNowAsync(ct) }));

        app.MapPost("/api/tn-list/read", async (TnListService list, CancellationToken ct) =>
        {
            if (!store.Read().Settings.UseTnList) return Bad("Turn on \"Use TN's device list\" in Settings first.");
            return Results.Ok(await list.ReadNowAsync(ct));
        });

        app.MapPost("/api/monitor/start", async (CancellationToken ct) => { await monitor.StartAsync(ct); return new { running = monitor.Running }; });
        // Stop ends the checking only. The worker Chromes stay open and are kept signed in: closing one logs it out of TN.
        app.MapPost("/api/monitor/stop", async (CancellationToken ct) => { await monitor.StopAsync(ct); return new { running = monitor.Running }; });

        app.MapPost("/api/devices/import", async (DeviceImportRequest r, CancellationToken ct) =>
        {
            var result = await store.UpdateAsync(s => Imports.ApplyDevicePaste(s, r.Text ?? ""), true, ct);
            return result.IsSuccess ? Results.Ok(new { imported = result.Value }) : Bad(result.Error!);
        });

        // Adapted from APM-DIMS Program.cs (Excel import): the workbook is converted to CSV by a Python helper.
        app.MapPost("/api/devices/import-xlsx", async (XlsxImportRequest r, CancellationToken ct) =>
        {
            byte[] bytes;
            try { bytes = Convert.FromBase64String(r.ContentBase64 ?? ""); }
            catch (FormatException) { return Bad("The Excel file could not be read."); }
            if (bytes.Length > 2_000_000) return Bad("Excel file exceeds the 2 MB limit.");
            var input = Path.Combine(Path.GetTempPath(), $"apm-ia-{Guid.NewGuid():N}.xlsx");
            var output = Path.Combine(Path.GetTempPath(), $"apm-ia-{Guid.NewGuid():N}.csv");
            try
            {
                await File.WriteAllBytesAsync(input, bytes, ct);
                var start = new ProcessStartInfo(options.PythonExecutable)
                { WorkingDirectory = env.ContentRootPath, UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
                start.ArgumentList.Add(Path.Combine(env.ContentRootPath, "workers", "xlsx_to_csv.py")); start.ArgumentList.Add(input); start.ArgumentList.Add(output);
                using var process = Process.Start(start);
                if (process is null) return Bad("Excel import could not start.");
                _ = process.StandardOutput.ReadToEndAsync(CancellationToken.None); _ = process.StandardError.ReadToEndAsync(CancellationToken.None);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                try { await process.WaitForExitAsync(timeout.Token); }
                catch (OperationCanceledException) { try { process.Kill(true); } catch (Exception) { } throw; }
                if (process.ExitCode != 0 || !File.Exists(output)) return Bad("Excel import failed. Use a workbook with an IMEI column.");
                var text = await File.ReadAllTextAsync(output, ct);
                var result = await store.UpdateAsync(s => Imports.ApplyDevicePaste(s, text), true, ct);
                return result.IsSuccess ? Results.Ok(new { imported = result.Value }) : Bad(result.Error!);
            }
            finally { try { File.Delete(input); File.Delete(output); } catch (IOException) { } }
        });

        app.MapDelete("/api/devices/{imei}", async (string imei, AssignmentService assignments, CancellationToken ct) =>
        {
            if (!Imports.IsImei(imei)) return Bad("Invalid IMEI.");
            var removed = await store.UpdateAsync(s => { s.Status.Remove(imei); s.Info.Remove(imei); s.Live.Remove(imei); s.NotOnTn.Remove(imei); s.Categories.Remove(imei); s.LastChecks.Remove(imei); return s.Devices.RemoveAll(d => d.Imei == imei) > 0; }, true, ct);
            if (removed) { details.Delete(imei); try { app.Services.GetRequiredService<ContactStore>().Delete(imei); } catch (Microsoft.Data.Sqlite.SqliteException) { } try { assignments.ReleaseMissing(DateTimeOffset.UtcNow); } catch (Microsoft.Data.Sqlite.SqliteException) { } } // a removed device cannot stay assigned
            return removed ? Results.Ok(new { removed = true }) : Results.NotFound(new { error = "Device not found." });
        });

        // Everything APM sends about a device, owner included: this PC only (not on the relay's allow list).
        object Full(string imei) => details.Read(imei) is var d ? new { at = d?.At, device = d?.Device, live = store.Read().Live.GetValueOrDefault(imei) } : null!;
        bool Known(string imei) => Imports.IsImei(imei) && store.Read().Devices.Any(d => d.Imei == imei);
        app.MapGet("/api/devices/{imei}/apm", (string imei) => Known(imei) ? Results.Ok(Full(imei)) : Results.NotFound(new { error = "Device not found." }));
        app.MapPost("/api/devices/{imei}/apm/refresh", async (string imei, ApmClient apm, CancellationToken ct) =>
        {
            if (!Known(imei)) return Results.NotFound(new { error = "Device not found." });
            var now = DateTimeOffset.UtcNow;
            var r = (await apm.GetManyAsync([imei], now.AddMinutes(-30), now, false, true, ct))[imei];
            if (!r.Ok) return Bad(r.Error ?? "APM did not answer.");
            if (r.Json is null) return Bad("APM does not have this IMEI.");
            details.Save(imei, r.Json, now);
            if (r.Live is not null) await store.UpdateAsync(s => { if (s.Devices.Any(d => d.Imei == imei)) s.SetLive(imei, r.Live); return 0; }, false, ct);
            return Results.Ok(Full(imei));
        });

        app.MapGet("/api/devices", async (HttpRequest req, TnReportService tnRep, CancellationToken ct) =>
        {
            var filter = req.Query["filter"].ToString();
            var q = req.Query["q"].ToString().Trim();
            _ = int.TryParse(req.Query["page"], out var page);
            page = Math.Max(1, page);
            var s = store.Read();
            var inRep = filter.StartsWith("rep-", StringComparison.Ordinal) ? (tnRep.Data?.Rows.Select(r => r.Imei).ToHashSet() ?? []) : null;
            // Today's events are read once per request, not per row.
            var perDevice = (await TodayEvents(ct)).GroupBy(e => e.Imei).ToDictionary(g => g.Key, g => g.Count());
            var rows = s.Devices.Select(d => (Device: d, State: s.StateOf(d))).Where(x => filter switch
            {
                _ when inRep is not null => filter == "rep-quiet" ? !inRep.Contains(x.Device.Imei) && x.State.Tn.Confirmed == Status.Inactive : inRep.Contains(x.Device.Imei) && "rep-" + CrossCounts.Box(x.State) == filter, // TN's report, by today's box
                _ when CrossCounts.Matches(filter, x.State) is { } both => both,
                _ when ServerCounts.Matches(filter, x.State) is { } own => own && !(x.Device.OffTn && filter.StartsWith("tn-", StringComparison.Ordinal)), // the TN tiles count only devices TN still lists // tn-/apm- active, inactive, unknown: same rule as the tiles
                "unknown" when x.State.Untagged => false,
                "unknown" => x.State.Tn.Confirmed == Status.Unknown || x.State.Apm.Confirmed == Status.Unknown,
                "mismatch" => x.State.Tn.Confirmed != Status.Unknown && x.State.Apm.Confirmed != Status.Unknown && x.State.Tn.Confirmed != x.State.Apm.Confirmed,
                "suspected" => x.State.Tn.Suspected || x.State.Apm.Suspected,
                "not-on-tn" => !x.Device.OffTn && s.NotOnTn.ContainsKey(x.Device.Imei),
                "off-tn" => x.Device.OffTn,
                "not-in-list" => !x.Device.OffTn && !InTnList(x.Device),
                _ when filter.StartsWith("cat-", StringComparison.Ordinal) => HasCat(s, x.State, filter[4..]),
                _ => true
            }).Where(x => q.Length == 0 || x.Device.Imei.Contains(q, StringComparison.OrdinalIgnoreCase) || x.Device.Vehicle.Contains(q, StringComparison.OrdinalIgnoreCase))
                // Most recently updated first: the newer of TN and APM last data; never-seen devices last.
                .OrderByDescending(x => new[] { x.State.Tn.LastDataAt, x.State.Apm.LastDataAt }.Max() ?? DateTimeOffset.MinValue).ToList();
            return new
            {
                total = rows.Count, page,
                rows = rows.Skip((page - 1) * PageSize).Take(PageSize).Select(x => new
                { imei = x.Device.Imei, vehicle = x.Device.Vehicle, mcu = details.Mcu(x.Device.Imei), tn = x.State.Tn, apm = x.State.Apm, eventsToday = perDevice.GetValueOrDefault(x.Device.Imei), info = s.Latest(x.Device.Imei), notOnTn = s.NotOnTn.TryGetValue(x.Device.Imei, out var nt) ? nt : (DateTimeOffset?)null, cats = Cats(s, x.Device.Imei) })
            };
        });

        app.MapGet("/api/attention", () =>
        {
            var s = store.Read();
            return s.Devices.Select(d =>
            {
                var st = s.StateOf(d);
                var info = s.Latest(d.Imei);
                if (Cause(st, info, s.Settings) is not { } c) return null;
                var since = new[] { st.Tn.Confirmed == Status.Inactive ? st.Tn.LastDataAt ?? st.Tn.Since : null,
                    st.Apm.Confirmed == Status.Inactive ? st.Apm.LastDataAt ?? st.Apm.Since : null }.Where(t => t is not null).Min();
                return new { imei = d.Imei, vehicle = d.Vehicle, cause = c.Key, label = c.Label, since, tn = st.Tn, apm = st.Apm, info, cats = Cats(s, d.Imei) };
            }).Where(x => x is not null).OrderByDescending(x => x!.since).ToList();
        });

        app.MapGet("/api/devices/{imei}", async (string imei, CancellationToken ct) =>
        {
            if (!Imports.IsImei(imei)) return Bad("Invalid IMEI.");
            var s = store.Read();
            var device = s.Devices.FirstOrDefault(d => d.Imei == imei);
            if (device is null) return Results.NotFound(new { error = "Device not found." });
            var today = JournalStore.IstDay(DateTimeOffset.UtcNow);
            var events = (await journal.ReadEventsAsync(today.AddDays(-90), today, ct)).Where(e => e.Imei == imei).OrderByDescending(e => e.ConfirmedAt).ToList();
            var readings = (await journal.RecentReadingsAsync(imei, 20, ct)).AsEnumerable().Reverse().ToList();
            var catHistory = (await journal.ReadCategoryChangesAsync(today.AddDays(-90), today, ct)).Where(c => c.Imei == imei).OrderByDescending(c => c.At).ToList();
            return Results.Ok(new { device, state = s.StateOf(device), events, readings, info = s.Latest(imei), notOnTn = s.NotOnTn.TryGetValue(imei, out var nt) ? nt : (DateTimeOffset?)null, cats = Cats(s, imei), catHistory });
        });

        app.MapGet("/api/events", async (HttpRequest req, IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> json, CancellationToken ct) =>
        {
            var today = JournalStore.IstDay(DateTimeOffset.UtcNow);
            DateOnly from = today, to = today;
            if (req.Query.ContainsKey("to") && !TryDay(req.Query["to"], out to)) return Bad("to must be yyyy-MM-dd.");
            if (!req.Query.ContainsKey("from")) from = to;
            else if (!TryDay(req.Query["from"], out from)) return Bad("from must be yyyy-MM-dd.");
            if (to < from || to.DayNumber - from.DayNumber > 366) return Bad("The date range must be 1-367 days.");
            var serverText = req.Query["server"].ToString();
            var directionText = req.Query["direction"].ToString();
            Server? server = null; Status? direction = null;
            if (serverText.Length > 0) { if (!Enum.TryParse<Server>(serverText, true, out var sv) || !Enum.IsDefined(sv)) return Bad("Unknown server."); server = sv; }
            if (directionText.Length > 0) { if (!Enum.TryParse<Status>(directionText, true, out var di) || di == Status.Unknown || !Enum.IsDefined(di)) return Bad("Unknown direction."); direction = di; }
            DateTimeOffset? since = null;
            if (req.Query["since"].ToString() is { Length: > 0 } sinceText)
            { if (!DateTimeOffset.TryParse(sinceText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)) return Bad("since must be an ISO time."); since = t; }
            var events = await journal.ReadEventsAsync(from, to, ct);
            // Each event also carries the device's current TN and APM state, so the feed answers "what does the other server say now?".
            var snapshot = store.Read();
            // No dates asked: this is Live monitor's own feed. A dated request (Reports) keeps the full history.
            if (!req.Query.ContainsKey("from") && !req.Query.ContainsKey("to")) events = [.. TaggedOnly(snapshot, events)];
            var list = new List<System.Text.Json.Nodes.JsonObject>();
            foreach (var e in events.Where(e => (server is null || e.Server == server) && (direction is null || e.Direction == direction) && (since is null || e.ConfirmedAt > since))
                .OrderByDescending(e => e.ConfirmedAt).Take(MaxEvents))
            {
                var full = e with { Findings = await FindingsFor(e, journal, snapshot.Settings, ct) };
                var node = System.Text.Json.JsonSerializer.SerializeToNode(full, json.Value.SerializerOptions)!.AsObject();
                node["now"] = System.Text.Json.JsonSerializer.SerializeToNode(snapshot.StateOf(e.Imei, offTnNow(snapshot).Contains(e.Imei)), json.Value.SerializerOptions);
                node["info"] = System.Text.Json.JsonSerializer.SerializeToNode(snapshot.Latest(e.Imei), json.Value.SerializerOptions);
                list.Add(node);
            }
            return Results.Ok(list);
        });

        app.MapGet("/api/events/{id}", async (string id, HttpRequest req, CancellationToken ct) =>
        {
            if (!HexId().IsMatch(id) || !TryDay(req.Query["day"], out var day)) return Bad("Invalid event id or day.");
            // The evidence path comes from our own journal, never from the request.
            var ev = (await journal.ReadEventsAsync(day, day, ct)).FirstOrDefault(e => e.Id == id);
            if (ev is null || ev.EvidenceFile.Length == 0) return Results.NotFound(new { error = "Evidence not found." });
            using var doc = await journal.ReadEvidenceAsync(ev.EvidenceFile, ct);
            return doc is null ? Results.NotFound(new { error = "Evidence not found." }) : Results.Text(doc.RootElement.GetRawText(), "application/json");
        });

        // Category starts/clears in an IST day range (default today), newest first, with titles.
        // Admin: judge every device again now (twice, so a category seen is confirmed) instead of waiting for the next minute.
        app.MapPost("/api/categories/recalculate", async (CategoryService cats, CancellationToken ct) =>
        {
            await cats.PassAsync(DateTimeOffset.UtcNow, ct);
            await cats.PassAsync(DateTimeOffset.UtcNow, ct);
            return Results.Ok(new { at = CategoryService.Health.LastPassAt, devices = CategoryService.Health.Devices, changes = CategoryService.Health.Changes, error = CategoryService.Health.Error });
        });
        app.MapGet("/api/categories", async (HttpRequest req, CancellationToken ct) =>
        {
            if (ReportRange(req, out var from, out var to) is { } bad) return Bad(bad);
            var s = store.Read();
            var vehicles = s.Devices.ToDictionary(d => d.Imei, d => d.Vehicle);
            var rows = (await journal.ReadCategoryChangesAsync(from, to, ct)).OrderByDescending(c => c.At).Take(MaxEvents)
                .Select(c => new { c.Imei, vehicle = vehicles.GetValueOrDefault(c.Imei), c.Code, title = Categories.Title(c.Code), c.Change, c.At, c.Since, c.Evidence, cats = Cats(s, c.Imei) });
            return Results.Ok(rows);
        });

        // Summary report, and the separate category report built from the same data.
        async Task<IResult> Workbook(HttpRequest req, bool categoriesOnly, CancellationToken ct)
        {
            if (ReportRange(req, out var from, out var to) is { } bad) return Bad(bad);
            var today = JournalStore.IstDay(DateTimeOffset.UtcNow);
            var snapshot = store.Read();
            var range = await WithFindings(await journal.ReadEventsAsync(from, to, ct), journal, snapshot.Settings, ct);
            var history = await journal.ReadEventsAsync(from.AddDays(-30), today, ct);
            var catChanges = await journal.ReadCategoryChangesAsync(from, today, ct); // later clears show what was open at the period's end
            var loops = await journal.ReadLoopsAsync(from, to, ct); // ponytail: a 31-day report reads ~900 snapshots; summarise if ever slow
            var data = Reports.SummaryData(range, history, snapshot, from, to, today, catChanges, null, loops);
            if (categoriesOnly) data = Reports.CategoryData(data);
            data = Reports.ForDownload(data);
            if (!categoriesOnly) data = Reports.WithDeviceDetails(data, Reports.DetailRows(snapshot, details.Read));
            return Results.File(await Reports.RenderAsync(data, options.PythonExecutable, env.ContentRootPath, ct),
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"apm-ia-{(categoriesOnly ? "categories" : "summary")}_{from:yyyy-MM-dd}_to_{to:yyyy-MM-dd}.xlsx");
        }
        app.MapGet("/api/reports/summary.xlsx", (HttpRequest req, CancellationToken ct) => Workbook(req, false, ct));
        app.MapGet("/api/reports/categories.xlsx", (HttpRequest req, CancellationToken ct) => Workbook(req, true, ct));

        app.MapGet("/api/reports/logs.zip", async (HttpRequest req, CancellationToken ct) =>
        {
            if (ReportRange(req, out var from, out var to) is { } bad) return Bad(bad);
            var events = await WithFindings(await journal.ReadEventsAsync(from, to, ct), journal, store.Read().Settings, ct);
            return Results.Stream(async body =>
            {
                // ZipArchive writes synchronously, which Kestrel's response body forbids: build in a temp file, then copy.
                await using var temp = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
                await Reports.WriteLogsZipAsync(temp, events, journal, ct);
                temp.Position = 0;
                await temp.CopyToAsync(body, ct);
            }, "application/zip", $"apm-ia-logs_{from:yyyy-MM-dd}_to_{to:yyyy-MM-dd}.zip");
        });

        app.MapGet("/api/credentials", async (CredentialVault vault, CancellationToken ct) =>
            (await vault.ReadAsync(ct)).ToDictionary(x => x.Key, x => x.Value.Username));
        app.MapPost("/api/credentials", async (CredentialRequest r, CredentialVault vault, WatchdogService watchdog, CancellationToken ct) =>
        {
            if (r.PortalId is not ("tn-suraksha" or "apmconnect" or "fota-ftp") ||
                string.IsNullOrWhiteSpace(r.Username) || r.Username.Length > 200 ||
                string.IsNullOrWhiteSpace(r.Password) || r.Password.Length > 500)
                return Bad("Enter a username and password for a supported portal.");
            var saved = await vault.ReadAsync(ct);
            saved[r.PortalId] = new PortalCredential(r.Username.Trim(), r.Password);
            await vault.SaveAsync(saved, ct);
            if (r.PortalId == "apmconnect") monitor.ApmSessionError = null;
            else if (r.PortalId == "tn-suraksha") watchdog.RestartLoginMonitor(); // the login monitor gets credentials only through its start environment
            return Results.Ok(new { saved = true, portalId = r.PortalId });
        });

        app.MapPost("/api/credentials/test", async (PortalRequest r, ApmClient apm, TnScheduler tn, CancellationToken ct) =>
        {
            if (r.PortalId == "apmconnect")
            {
                var now = DateTimeOffset.UtcNow;
                var res = await apm.GetAsync(store.Read().Devices.FirstOrDefault()?.Imei ?? "000000000000000", now.AddMinutes(-30), now, false, ct);
                return Results.Ok(new { ok = res.Ok, message = res.Ok ? "APM login works." : res.Error });
            }
            if (r.PortalId == "tn-suraksha")
            {
                // Reloads an idle worker only: reloading one mid-check would turn that check into a false result.
                var ok = await tn.TestLoginAsync(ct);
                return Results.Ok(new { ok = ok == true, message = ok is null ? "All TN workers are busy; try again in a minute." : ok.Value ? "TN session is alive." : "TN session is not logged in." });
            }
            return Bad("Unsupported portal.");
        });

        app.MapPost("/api/portals/login", async (CredentialVault vault, CancellationToken ct) =>
        {
            if (loginProcess is { HasExited: false }) return Results.Ok(new { started = false, message = "A login window is already being prepared." });
            var start = new ProcessStartInfo(options.PythonExecutable) { WorkingDirectory = env.ContentRootPath, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in (string[])["-u", Path.Combine(env.ContentRootPath, "workers", "launch_login_browser.py"), "tn-suraksha", "both"]) start.ArgumentList.Add(a);
            // Credentials go only through the child's environment, never argv or logs.
            foreach (var (key, c) in await vault.ReadAsync(ct))
            {
                var name = key.Replace("-", "_", StringComparison.Ordinal).ToUpperInvariant();
                if (name == "TNSURAKSHA") name = "TN_SURAKSHA";
                start.Environment[$"APM_IA_{name}_USERNAME"] = c.Username;
                start.Environment[$"APM_IA_{name}_PASSWORD"] = c.Password;
            }
            start.Environment["APM_IA_PORTAL_WORKERS"] = Workers.Count(store.Read().Settings).ToString(CultureInfo.InvariantCulture);
            try { loginProcess = Process.Start(start); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return Bad("The login browser could not be started."); }
            return Results.Ok(new { started = loginProcess is not null });
        });

        app.MapGet("/api/settings", () => store.Read().Settings);
        // Remote viewer relay settings: set on this PC only (not on the relay's allowlist); the key is never returned.
        app.MapGet("/api/relay", (RelayConfig cfg, RelayAgentService agent) =>
        {
            RelaySettings? r = null;
            try { r = cfg.Read(); } catch (Exception e) when (e is IOException or System.Text.Json.JsonException or System.Security.SecurityException) { }
            return Results.Ok(new { address = r?.Address ?? "ws://78.46.190.117:50201/relay/connect", keySet = r is not null, state = agent.State, problem = agent.LastError, remoteLogin = r?.RemoteLogin ?? false, certSha256 = r?.CertSha256 ?? "" });
        });
        app.MapPost("/api/relay/takeover", (RelayAgentService agent) => { IssueLog.Current?.Write("relay", "info", "Remote viewer: this PC took over the relay"); agent.TakeOver(); return Results.Ok(new { state = "Connecting" }); });
        app.MapPost("/api/relay", (RelayRequest body, RelayConfig cfg, RelayAgentService agent) =>
        {
            RelaySettings? old = null;
            try { old = cfg.Read(); } catch (Exception e) when (e is IOException or System.Text.Json.JsonException or System.Security.SecurityException) { }
            if (body.Off == true) { cfg.Delete(); agent.Changed(); IssueLog.Current?.Write("relay", "info", "Remote viewer turned off"); return Results.Ok(new { state = "Off" }); }
            if (RelayConfig.Validate(body.Address, body.Key, old is not null) is { } error) return Bad(error);
            if (RelayConfig.ValidatePin(body.CertSha256) is { } badPin) return Bad(badPin);
            var pin = body.CertSha256 is null ? old?.CertSha256 ?? "" : RelayCert.Normalize(body.CertSha256); // null keeps it, empty clears it
            var remoteLogin = body.RemoteLogin ?? old?.RemoteLogin ?? false;
            if (RelayConfig.ValidateRemoteLogin(body.Address, remoteLogin) is { } gate)
            {
                if (body.RemoteLogin == true) return Bad(gate); // asked for it on a ws:// address: refuse
                remoteLogin = false;                            // address moved off wss://: the old switch cannot stay on
            }
            cfg.Save(new RelaySettings(body.Address!.Trim(), string.IsNullOrEmpty(body.Key) ? old!.Key : body.Key, remoteLogin, pin));
            agent.Changed();
            return Results.Ok(new { state = "Connecting" });
        });

        app.MapPost("/api/settings", async (MonitorSettings next, WatchdogService watchdog, CancellationToken ct) =>
        {
            if (ValidateSettings(next, testing) is { } error) return Bad(error);
            var before = Workers.Count(store.Read().Settings);
            await store.UpdateAsync(s => { s.Settings = next; return 0; }, true, ct);
            AutoStart.Set(next.AutoStart, launch, startupFolder);
            // More workers: the login monitor restarts and opens the missing Chromes. Fewer: close the extras.
            if (Workers.Count(next) != before) watchdog.WorkerCountChanged(before, Workers.Count(next));
            return Results.Ok(next);
        });

        app.MapPost("/api/app/exit", (IHostApplicationLifetime lifetime) =>
        {
            // The supervisor reads data\exit-requested to tell a deliberate exit from a crash.
            Directory.CreateDirectory(store.DirectoryPath);
            File.WriteAllText(Path.Combine(store.DirectoryPath, "exit-requested"), DateTimeOffset.UtcNow.ToString("O"));
            lifetime.StopApplication();
            return Results.Ok(new { exiting = true });
        });

        app.MapGet("/api/issues", (HttpRequest req, IssueLog issues) =>
            issues.Recent(int.TryParse(req.Query["limit"], out var n) ? Math.Clamp(n, 1, 200) : 50));

        app.MapGet("/api/diagnostics.zip", (IssueLog issues, WatchdogService watchdog) =>
        {
            var now = DateTimeOffset.UtcNow;
            var s = store.Read();
            var summary = new StringBuilder()
                .AppendLine($"APM Inactive Automation diagnostics, generated {now.ToOffset(TimeSpan.FromMinutes(330)):dd MMM yyyy HH:mm} IST")
                .AppendLine($"Version: {typeof(Api).Assembly.GetName().Version}")
                .AppendLine($"Monitoring: {(s.Running ? "running" : "stopped")}, devices: {s.Devices.Count}, Chrome workers configured: {Workers.Count(s.Settings)}")
                .AppendLine($"Windows: {Environment.OSVersion.VersionString}, memory in use: {Environment.WorkingSet / (1024 * 1024)} MB")
                .AppendLine().AppendLine("Alerts now:");
            foreach (var a in watchdog.Current) summary.AppendLine($"  [{a.Severity}] {a.Message}");
            {
                // Why devices are TN inactive: the laptop showed 0 TN active of 4705 while this PC shows most active.
                var tn = s.Devices.Select(d => s.Status.GetValueOrDefault(d.Imei)?.Tn).Where(t => t is not null).ToList();
                var inactive = tn.Where(t => t!.Confirmed == Status.Inactive).ToList();
                var seen = inactive.Where(t => t!.LastDataAt is not null).Select(t => t!.LastDataAt!.Value).ToList();
                summary.AppendLine().AppendLine($"TN results (cutoff TN {s.Settings.TnCutoffHours} h, APM {s.Settings.ApmCutoffHours} h):")
                    .AppendLine($"  active {tn.Count(t => t!.Confirmed == Status.Active)}, inactive {inactive.Count} ({inactive.Count - seen.Count} from TN 'no data' pop-up, {seen.Count} with an old last-seen time), unknown {tn.Count(t => t!.Confirmed == Status.Unknown)}")
                    .AppendLine($"  latest readings: active {tn.Count(t => t!.LastReading == Status.Active)}, inactive {tn.Count(t => t!.LastReading == Status.Inactive)}, unknown {tn.Count(t => t!.LastReading == Status.Unknown)}")
                    .AppendLine($"  newest last-seen among inactive: {(seen.Count == 0 ? "none" : seen.Max().ToOffset(TimeSpan.FromMinutes(330)).ToString("dd MMM yyyy HH:mm", CultureInfo.InvariantCulture))}");
            }
            var apm = ApmHealth.Of(ReadingStats.Shared, s.Devices.Count(d => !d.Untagged), now);
            summary.AppendLine().AppendLine($"APM API (last 5 minutes): {apm.State}, {apm.Total} checks, {apm.Errors} failed, {apm.PerMinute} a minute, full round about {apm.RoundMinutes} min");
            foreach (var (name, server) in new[] { ("TN", Server.Tn), ("APM", Server.Apm) })
            {
                var top = ReadingStats.Shared.TopErrors(server, DateTimeOffset.UtcNow.AddMinutes(-30));
                if (top.Count == 0) continue;
                summary.AppendLine().AppendLine($"Why {name} checks failed (last 30 minutes):");
                foreach (var t in top) summary.AppendLine("  " + t);
            }
            summary.AppendLine().AppendLine("Newest issues:");
            foreach (var i in issues.Recent(30)) summary.AppendLine($"  {i.At.ToOffset(TimeSpan.FromMinutes(330)):dd MMM HH:mm:ss} [{i.Severity}] {i.Source}: {i.Message}{(i.Repeats is { } r ? $" (+{r} repeats)" : "")}");
            return Results.Stream(async body =>
            {
                await using var temp = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
                Diagnostics.WriteZip(temp, store.DirectoryPath, summary.ToString());
                temp.Position = 0;
                await temp.CopyToAsync(body);
            }, "application/zip", $"apm-ia-diagnostics_{now.ToOffset(TimeSpan.FromMinutes(330)):yyyy-MM-dd_HHmm}.zip");
        });

        app.MapGet("/api/storage", () =>
        {
            long bytes = 0;
            DateOnly? oldest = null;
            foreach (var (path, isDir, day) in DayEntries(store.DirectoryPath))
            {
                bytes += isDir ? new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : new FileInfo(path).Length;
                if (oldest is null || day < oldest) oldest = day;
            }
            return new { bytes, oldestDay = oldest?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        });

        app.MapPost("/api/data/clear", async (ClearDataRequest r, CancellationToken ct) =>
        {
            if (r.Confirm != "CLEAR") return Bad("Type CLEAR to confirm.");
            await monitor.StopAsync(ct);
            await app.Services.GetRequiredService<WatchdogService>().CloseWorkersAsync(ct);
            var backup = await store.UpdateAsync(s => DataReset.Clear(store.DirectoryPath, s, DateTimeOffset.UtcNow), true, ct);
            details.Forget();
            try { app.Services.GetRequiredService<ContactStore>().Clear(); } catch (Microsoft.Data.Sqlite.SqliteException) { }
            IssueLog.Current?.Write("server", "info", "All device data cleared by the operator", "Backup: " + backup);
            return Results.Ok(new { backup });
        });

        app.MapPost("/api/storage/cleanup", (CleanupRequest r) =>
        {
            if (r.OlderThanDays < 7) return Bad("olderThanDays must be at least 7.");
            var cutoff = JournalStore.IstDay(DateTimeOffset.UtcNow).AddDays(-r.OlderThanDays);
            int deleted = 0;
            long freed = 0;
            foreach (var (path, isDir, _) in DayEntries(store.DirectoryPath).Where(e => e.Day < cutoff).ToList())
            {
                if (isDir) { freed += new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); Directory.Delete(path, true); }
                else { freed += new FileInfo(path).Length; File.Delete(path); }
                deleted++;
            }
            return Results.Ok(new { deleted, freedBytes = freed });
        });
    }

    /// <summary>Day files (events, readings: yyyy-MM-dd.jsonl) and day folders (logs: yyyy-MM-dd) directly under the three
    /// journal folders. Only names that parse as a date qualify, so state, credentials and profiles are never listed.</summary>
    static object PassInfo(TnPasses passes, AppState s, List<DeviceState> states, DateTimeOffset now)
    {
        var (done, chk) = passes.Update(s.RunningSince ?? now, [.. states.Select(d => d.Tn.LastCheckedAt)], now);
        return new { done, current = done + 1, @checked = chk, total = states.Count, minutesLeft = TnPasses.MinutesLeft(ReadingStats.Shared, states.Count - chk, now) };
    }

    internal static IEnumerable<(string Path, bool IsDir, DateOnly Day)> DayEntries(string dataDir)
    {
        foreach (var (folder, dirs) in new[] { ("events", false), ("readings", false), ("categories", false), ("loops", false), ("logs", true) })
        {
            var root = Path.Combine(dataDir, folder);
            if (!Directory.Exists(root)) continue;
            foreach (var entry in dirs ? Directory.EnumerateDirectories(root) : Directory.EnumerateFiles(root, "*.jsonl"))
            {
                if (new FileInfo(entry).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue; // never follow links out of the data folder
                if (TryDay(dirs ? Path.GetFileName(entry) : Path.GetFileNameWithoutExtension(entry), out var day)) yield return (entry, dirs, day);
            }
        }
    }
}
