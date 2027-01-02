namespace ApmIa;

/// <summary>Routes for claiming, assigning, handing over and alerts. The permission table decides who may call each one; the services check ownership.</summary>
public static class FollowupApi
{
    public sealed record ClaimBody(string? Category, int Count);
    public sealed record AssignBody(long AssigneeId, string? Category, int Count, int FromRow = 0, int ToRow = 0);
    public sealed record AssignDeviceBody(string? Imei, long AssigneeId);
    public sealed record SopStepBody(string Category, string Code, string Text, int Sort, string? Kind, bool Optional, string? Choices);
    public sealed record SettingsBody(int? ClaimLimit, int? WatchDays);
    public sealed record SopBody(List<SopStepBody>? Steps, string? Note);
    public sealed record TickBody(string? Step, bool Done, string? Note, string? Choice);
    public sealed record EntryBody(string? CallOutcome, string? CustomerSaid, string? DeviceStatus, string? PendingStatus, string? FinalStatus, string? Remarks, string? NextFollowup, string? SubCategory = null, string? Solution = null, string? ActionBucket = null, string? LetterStatus = null, string? LetterDate = null, string? VoiceEn = null, string? VoiceOrig = null, string? VoiceLang = null, string? TomorrowCategory = null, string? NextTime = null);
    public sealed record ConfirmBody(string? Category);
    public sealed record CommandBody(int? Id, string? Label, string? Text, int? Who, bool? TakesFile, bool? Active);
    public sealed record ActiveBody(bool On);
    public sealed record VoiceBegin(string? Imei, string? Lang);
    public sealed record VoiceChunk(int Index, string? Data);
    public sealed record VoiceFinish(int Count);
    public sealed record CustomBody(string? Text);
    public sealed record OptionBody(string? List, string? Value, string? Scope);
    public sealed record DecideBody(bool Approve);
    public sealed record SendBody(string? Imei, int CommandId);
    public sealed record TeamPhoneBody(bool On);
    public sealed record SmsBody(string? Imei, int CommandId, int? Slot);
    public sealed record PairBody(string? Code, string? Name);
    public sealed record PhoneResultBody(bool Ok, string? Reply);
    public sealed record ListBody(int CommandId, string[]? Imeis, string? Text, int ConfirmCount);
    public sealed record LeaveBody(string? Reason, DateTimeOffset RemindAt);
    public sealed record EscalateBody(string? Imei, long ToUserId, string? Cause, string? Message);
    public sealed record AnswerBody(string? Result);
    public sealed record OutsideBody(string? Who, string? Answer);
    public sealed record CloseBody(string? FinalStatus, string? NextFollowup, string? NextTime = null);
    public sealed record ClaimImeisBody(string[]? Imeis);
    public sealed record HandOverBody(string? Imei, long ToUserId, string? Reason);

    static Session Me(HttpContext c) => (Session)c.Items["session"]!;
    /// <summary>Where the device stands today: its main category now (null once cleared) and whether TN and APM are both live. The follow-up keeps the category it started in.</summary>
    public static object CurrentOf(AppState s, string imei)
    {
        var cats = s.Categories.GetValueOrDefault(imei); var main = cats is null ? null : Categories.MainCategory(cats.Keys);
        var st = s.Status.GetValueOrDefault(imei) ?? DeviceState.New(imei);
        return new { category = main, bothLive = CrossCounts.Box(st) == "both-live" };
    }

    public static void Map(WebApplication app)
    {
        var svc = app.Services.GetRequiredService<AssignmentService>();
        var alerts = app.Services.GetRequiredService<AlertService>();
        var users = app.Services.GetRequiredService<UserService>();
        var store = app.Services.GetRequiredService<StateStore>();
        var sop = app.Services.GetRequiredService<SopService>();
        var followups = app.Services.GetRequiredService<FollowupService>();
        var now = () => DateTimeOffset.UtcNow;
        static Outcome Ok(object o) => new(200, o);
        static object Show(Batch b) => new { id = b.Id, category = b.Category, mode = b.Mode, count = b.Imeis.Count, imeis = b.Imeis };

        // The overall search box: one match gives the popup's details at once, several give a short list to pick from.
        app.MapGet("/api/followup/lookup/{q}", (HttpContext c, string q) => AuthApi.Run(c, () =>
        {
            var state = store.Read(); var (count, shown) = DeviceLookup.Find(state, q);
            object? device = null;
            if (count == 1)
            {
                var d = shown[0]; var me = Me(c); var held = svc.OpenFor(d.Imei);
                DateTimeOffset? last = null;
                using (var conn = c.RequestServices.GetRequiredService<FollowupDb>().Open()) using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT MAX(e.at) FROM followup_entries e JOIN followups f ON f.id = e.followup_id WHERE f.imei = $i"; cmd.Parameters.AddWithValue("$i", d.Imei);
                    if (cmd.ExecuteScalar() is string at) last = DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture);
                }
                device = DeviceLookup.Detail(state, d, held is null ? null : users.Get(held.AssigneeId)?.DisplayName, last, true); // any signed-in person may look; changing it still needs the holder
            }
            return Ok(new { count, matches = shown.Select(d => new { imei = d.Imei, vehicle = d.Vehicle, dealer = d.Franchisee }), device });
        }));
        app.MapPost("/api/followup/claim", (HttpContext c, ClaimBody b) => AuthApi.Run(c, () => Ok(Show(svc.Claim(Me(c), b.Category ?? "", b.Count, now())))));
        app.MapPost("/api/followup/claim-imeis", (HttpContext c, ClaimImeisBody b) => AuthApi.Run(c, () =>
        {
            var list = (b.Imeis ?? []).Select(x => x.Trim()).Where(x => x.Length > 0).Distinct().ToList();
            if (list.Count is 0 or > 500) throw new ClaimRefused("Paste between 1 and 500 IMEIs.");
            if (list.FirstOrDefault(x => !Imports.IsImei(x)) is { } bad) throw new ClaimRefused($"\"{(bad.Length > 30 ? bad[..30] : bad)}\" is not an IMEI.");
            var (taken, refused) = svc.ClaimImeis(Me(c), list, now());
            return Ok(new { taken, refused = refused.Select(r => new { imei = r.Imei, why = r.Why }) });
        }));
        app.MapGet("/api/followup/closed", (HttpContext c) => AuthApi.Run(c, () =>
        {
            var today = JournalStore.IstDay(now()); var q = c.Request.Query;
            return Ok(followups.ClosedBy(Me(c).UserId, DateOnly.TryParse(q["from"], System.Globalization.CultureInfo.InvariantCulture, out var f) ? f : today.AddDays(-6),
                DateOnly.TryParse(q["to"], System.Globalization.CultureInfo.InvariantCulture, out var t) ? t : today));
        }));
        app.MapPost("/api/followup/assign", (HttpContext c, AssignBody b) => AuthApi.Run(c, () => Ok(Show(b.FromRow > 0 || b.ToRow > 0 ? svc.AssignRows(Me(c), b.AssigneeId, b.Category ?? "", b.FromRow, b.ToRow, now()) : svc.Assign(Me(c), b.AssigneeId, b.Category ?? "", b.Count, now())))));
        app.MapPost("/api/followup/assign-device", (HttpContext c, AssignDeviceBody b) => AuthApi.Run(c, () => { svc.AssignDevice(Me(c), b.Imei ?? "", b.AssigneeId, now()); return Ok(new { assigned = true }); }));
        app.MapPost("/api/followup/handover", (HttpContext c, HandOverBody b) => AuthApi.Run(c, () => { svc.HandOver(Me(c), b.Imei ?? "", b.ToUserId, b.Reason ?? "", now()); return Ok(new { handedOver = true }); }));
        app.MapGet("/api/followup/mine", (HttpContext c) => AuthApi.Run(c, () => { var sum = followups.NoteSummary(Me(c).UserId); var going = followups.InProgress(Me(c).UserId); return Ok(svc.OpenOf(Me(c).UserId).Select(a => new { notes = sum.TryGetValue(a.Imei, out var ns) ? ns.Notes : 0, outcome = sum.TryGetValue(a.Imei, out var no) ? no.Outcome : null, said = sum.TryGetValue(a.Imei, out var nd) ? nd.Said : null, bucket = sum.TryGetValue(a.Imei, out var nb) ? nb.Bucket : null, next = sum.TryGetValue(a.Imei, out var nx) ? nx.Next : null, imei = a.Imei, check = store.Read().LastChecks.GetValueOrDefault(a.Imei), category = (store.Read().Categories.TryGetValue(a.Imei, out var cs) ? Categories.MainCategory(cs.Keys) : null) ?? a.Category, claimed = a.Category, current = CurrentOf(store.Read(), a.Imei), since = a.AssignedAt, mode = a.Mode, holdUntil = a.HoldUntil, touched = going.TryGetValue(a.Imei, out var at) ? (DateTimeOffset?)at : null, data = FollowupDeviceService.Snapshot(store.Read(), a.Imei) })); }));
        // How many devices wait in each category's pile, so a person can choose where to start.
        app.MapGet("/api/followup/pool", (HttpContext c) => AuthApi.Run(c, () => Ok(Categories.All.Select(k => new { code = k.Code, title = k.Title, free = svc.Unassigned(k.Code, int.MaxValue).Count }))));
        // Names to pick from when handing over or assigning. No hashes, no more than the page needs.
        app.MapGet("/api/followup/people", (HttpContext c) => AuthApi.Run(c, () => Ok(users.List().Where(u => u.Active).Select(u => new { id = u.Id, name = u.DisplayName, role = u.Role.ToString() }))));
        // The checklist: everyone reads the current version; an admin publishes a new one (old versions are kept for follow-ups already started).
        app.MapGet("/api/followup/sop", (HttpContext c) => AuthApi.Run(c, () => { var v = sop.Current(); return Ok(new { version = v, steps = Categories.All.SelectMany(k => sop.Steps(k.Code, v)) }); }));
        app.MapPost("/api/followup/sop", (HttpContext c, SopBody b) => AuthApi.Run(c, () => Ok(new { version = sop.Publish(Me(c), (b.Steps ?? []).Select(s => new SopStep(s.Category, s.Code, s.Text, s.Sort, s.Kind ?? "tick", s.Optional, s.Choices)).ToList(), b.Note ?? "") })));
        // Admin: how many open devices one person may claim, and how many days a recovered device is watched.
        var fdb = app.Services.GetRequiredService<FollowupDb>();
        app.MapGet("/api/followup/settings", (HttpContext c) => AuthApi.Run(c, () => Ok(new { claimLimit = int.Parse(fdb.Setting("ClaimLimit", "100")), watchDays = int.Parse(fdb.Setting("WatchDays", "7")) })));
        app.MapPost("/api/followup/settings", (HttpContext c, SettingsBody b) => AuthApi.Run(c, () =>
        {
            if (b.ClaimLimit is not (null or (>= 1 and <= 1000))) throw new ClaimRefused("The claim limit must be between 1 and 1000.");
            if (b.WatchDays is not (null or (>= 1 and <= 60))) throw new ClaimRefused("Watch days must be between 1 and 60.");
            if (b.ClaimLimit is { } l) fdb.SetSetting("ClaimLimit", l.ToString());
            if (b.WatchDays is { } w) fdb.SetSetting("WatchDays", w.ToString());
            return Ok(new { saved = true });
        }));
        var options = new DropdownOptions(fdb, app.Services.GetRequiredService<Audit>());
        app.MapPost("/api/followup/options", (HttpContext c, OptionBody b) => AuthApi.Run(c, () => Ok(new { live = options.Add(Me(c), b.List, b.Value, b.Scope, now()) })));
        app.MapGet("/api/followup/options", (HttpContext c) => AuthApi.Run(c, () => Ok(options.All())));
        app.MapPost("/api/followup/options/{id:long}/decide", (HttpContext c, long id, DecideBody b) => AuthApi.Run(c, () => { options.Decide(Me(c), id, b.Approve); return Ok(new { id }); }));
        string[] With(string list, IEnumerable<string> builtIn) => [.. builtIn, .. DropdownOptions.Approved(fdb, list)];
        Dictionary<string, string[]> Scoped(string list, IReadOnlyDictionary<string, string[]> d) => d.ToDictionary(k => k.Key, k => (string[])[.. k.Value, .. DropdownOptions.Approved(fdb, list, k.Key)]);
        app.MapGet("/api/followup/codes", (HttpContext c) => AuthApi.Run(c, () => Ok(new
        {
            actions = FollowupLists.Actions.ToDictionary(k => k.Key, k => new { action = k.Value.Action, rule = k.Value.Rule }), actionBuckets = With("actionBucket", FollowupService.ActionBuckets), letterStatuses = With("letterStatus", FollowupService.LetterStatuses), subCategories = Scoped("subCategory", FollowupLists.Subs), solutions = Scoped("solution", FollowupLists.Solutions), callOutcomes = FollowupCodes.CallOutcomes.Concat(DropdownOptions.Approved(fdb, "callOutcome").Select(v => (Code: v, Title: v))).Select(x => new { code = x.Code, title = x.Title }), customerSaid = FollowupCodes.CustomerSaid.Concat(DropdownOptions.Approved(fdb, "customerSaid").Select(v => (Code: v, Title: v))).Select(x => new { code = x.Code, title = x.Title }),
            deviceStatus = With("deviceStatus", FollowupCodes.DeviceStatus), pendingStatus = With("pendingStatus", FollowupCodes.PendingStatus), finalStatus = With("finalStatus", FollowupCodes.FinalStatus),
            categories = Categories.All.Select(x => new { code = x.Code, title = x.Title }),
        })));
        // Notes, voice text and command results are for the person who holds the device (a lead or admin may read any).
        bool MayRead(HttpContext c, string imei) => Me(c).Role is Role.Lead or Role.Admin || svc.OpenFor(imei)?.AssigneeId == Me(c).UserId;
        static DateOnly? Day(string? s) => string.IsNullOrWhiteSpace(s) ? null : DateOnly.TryParseExact(s, "yyyy-MM-dd", out var d) ? d : throw new ClaimRefused("Dates look like 2026-12-31.");
        static TimeOnly? Time(string? s) => string.IsNullOrWhiteSpace(s) ? null : TimeOnly.TryParseExact(s, "HH:mm", out var t) ? t : throw new ClaimRefused("Times look like 14:30.");
        static object Entry(EntryView e) => new { id = e.Id, at = e.At, by = e.ByName, callOutcome = e.Entry.CallOutcome, customerSaid = e.Entry.CustomerSaid, deviceStatus = e.Entry.DeviceStatus, pendingStatus = e.Entry.PendingStatus, finalStatus = e.Entry.FinalStatus, remarks = e.Entry.Remarks, subCategory = e.Entry.SubCategory, solution = e.Entry.Solution, actionBucket = e.Entry.ActionBucket, letterStatus = e.Entry.LetterStatus, letterDate = e.Entry.LetterDate, voiceEn = e.Entry.VoiceEn, voiceOrig = e.Entry.VoiceOrig, voiceLang = e.Entry.VoiceLang, tomorrowCategory = e.Entry.TomorrowCategory, nextFollowup = e.Entry.NextFollowup };
        // Everyone may read a device's follow-up and its history; only the owner (or a lead or admin) changes it.
        app.MapGet("/api/followup/{imei}", (HttpContext c, string imei) => AuthApi.Run(c, () =>
        {
            if (!Imports.IsImei(imei)) throw new ClaimRefused("Invalid IMEI.");
            var v = followups.Get(imei); var mine = MayRead(c, imei);
            return Ok(new
            {
                open = v.Open is null ? null : new { id = v.Open.Id, category = v.Open.Category, categories = v.Open.Categories, sopVersion = v.Open.SopVersion, openedAt = v.Open.OpenedAt, assigneeId = v.Open.AssigneeId },
                current = CurrentOf(store.Read(), imei), holder = svc.OpenFor(imei) is { } h ? users.Get(h.AssigneeId)?.DisplayName : null, mine, percent = v.Percent, steps = v.Steps, confirmedCategory = followups.ConfirmedCategory(imei), firstInactiveAt = followups.FirstSeen(imei),
                entries = v.Open is null || !mine ? [] : followups.Entries(v.Open.Id).Select(Entry),
                history = v.History.Select(h => new { id = h.Id, openedAt = h.OpenedAt, closedAt = h.ClosedAt, finalStatus = h.FinalStatus, category = h.Category, nextFollowup = h.NextFollowup }),
            });
        }));
        // Who to call: APM's and TN's details of the device's owner and dealer. The service decides who may see which device and audits each view.
        app.MapGet("/api/followup/simmake/{imei}", async (HttpContext c, string imei, CancellationToken ct) => await AuthApi.RunAsync(c, async () => Ok(new { makes = await c.RequestServices.GetRequiredService<SimMakes>().OfAsync(imei, ct) })));
        app.MapGet("/api/followup/contact/{imei}", (HttpContext c, string imei) => AuthApi.Run(c, () => Ok(c.RequestServices.GetRequiredService<ContactService>().Card(Me(c), imei, now()))));
        app.MapGet("/api/followup/history/{imei}", (HttpContext c, string imei) => AuthApi.Run(c, () =>
        {
            if (!Imports.IsImei(imei)) throw new ClaimRefused("Invalid IMEI.");
            if (!MayRead(c, imei)) return Ok(Array.Empty<object>());
            return Ok(followups.History(imei).Select(h => new { at = h.At, by = h.ByName, action = h.Action, detail = h.Detail }));
        }));
        app.MapGet("/api/followup/{id:long}/entries", (HttpContext c, long id) => AuthApi.Run(c, () => { if (followups.ImeiOf(id) is not { } im || !MayRead(c, im)) throw new ForbiddenException("Notes are shown for the devices you hold."); return Ok(followups.Entries(id).Select(Entry)); }));
        app.MapPost("/api/followup/{imei}/open", (HttpContext c, string imei) => AuthApi.Run(c, () =>
        {
            if (!Imports.IsImei(imei)) throw new ClaimRefused("Invalid IMEI.");
            var f = followups.Open(Me(c), imei, now()); return Ok(new { id = f.Id, category = f.Category });
        }));
        app.MapPost("/api/followup/{id:long}/tick", (HttpContext c, long id, TickBody b) => AuthApi.Run(c, () => { followups.Tick(Me(c), id, b.Step ?? "", b.Done, b.Note, b.Choice, now()); return Ok(new { ticked = true }); }));
        app.MapPost("/api/followup/{imei}/confirm-category", (HttpContext c, string imei, ConfirmBody b) => AuthApi.Run(c, () => { followups.ConfirmCategory(Me(c), imei, b.Category ?? "", now()); return Ok(new { confirmed = b.Category }); }));
        app.MapPost("/api/followup/{id:long}/entry", (HttpContext c, long id, EntryBody b) => AuthApi.Run(c, () =>
            Ok(new { id = followups.AddEntry(Me(c), id, new(b.CallOutcome, b.CustomerSaid, b.DeviceStatus, b.PendingStatus, b.FinalStatus, b.Remarks, Day(b.NextFollowup), b.SubCategory, b.Solution, b.ActionBucket, b.LetterStatus, Day(b.LetterDate), b.VoiceEn, b.VoiceOrig, b.VoiceLang, b.TomorrowCategory, Time(b.NextTime)), now(), c.RequestServices.GetRequiredService<FreshCheckService>().Latest(followups.ImeiOf(id) ?? "")) })));
        // The fresh check is looked up on the server (never trusted from the page); until it exists a live close is refused.
        app.MapPost("/api/followup/{imei}/check", (HttpContext c, string imei) => AuthApi.Run(c, () =>
        {
            if (!Imports.IsImei(imei)) throw new ClaimRefused("Invalid IMEI.");
            var by = Me(c);
            if (store.Read().Devices.All(d => d.Imei != imei)) throw new ClaimRefused("Device not found.");
            return Ok(new { checkId = c.RequestServices.GetRequiredService<FreshCheckService>().Start(by, imei, now()) });
        }));
        app.MapGet("/api/followup/check/{checkId}", (HttpContext c, string checkId) => AuthApi.Run(c, () =>
            c.RequestServices.GetRequiredService<FreshCheckService>().Progress(checkId) is { } p ? Ok(new { stage = p.Stage, result = p.Result, error = p.Error }) : throw new ClaimRefused("No such check.")));
        // Opening My work asks this: it also raises the once-a-day "you left work" alert.
        app.MapGet("/api/followup/stopped", (HttpContext c) => AuthApi.Run(c, () =>
        {
            var st = c.RequestServices.GetRequiredService<StoppedService>(); var me = Me(c); var t = now();
            st.RaiseDaily(me.UserId, t); var v = st.Get(me.UserId, t);
            return Ok(new { batches = v.Batches, items = v.Items, pending = v.Pending });
        }));
        static DateOnly D(string? s, DateOnly dflt) => DateOnly.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : dflt;
        app.MapGet("/api/followup/performance", (HttpContext c) => AuthApi.Run(c, () =>
        {
            var today = JournalStore.IstDay(now()); var q = c.Request.Query;
            return Ok(c.RequestServices.GetRequiredService<TeamService>().Performance(Me(c), D(q["from"], today.AddDays(-6)), D(q["to"], today), q["category"], now()));
        }));
        app.MapGet("/api/followup/my-report", (HttpContext c) => AuthApi.Run(c, () =>
        {
            var today = JournalStore.IstDay(now()); var q = c.Request.Query;
            return Ok(c.RequestServices.GetRequiredService<MyReports>().Build(Me(c), D(q["from"], today), D(q["to"], today), long.TryParse(q["person"], out var p) ? p : null));
        }));
        app.MapGet("/api/followup/my-report.xlsx", (HttpContext c) =>
        {
            var today = JournalStore.IstDay(now()); var q = c.Request.Query;
            try
            {
                DateOnly f = D(q["from"], today), to = D(q["to"], today); if (to < f) (f, to) = (to, f);
                var (bytes, who) = c.RequestServices.GetRequiredService<MyReports>().Workbook(Me(c), f, to, long.TryParse(q["person"], out var p) ? p : null, c.RequestServices.GetRequiredService<StateStore>().Read());
                var slug = System.Text.RegularExpressions.Regex.Replace(who, @"[^A-Za-z0-9]+", "_").Trim('_');
                return Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"{(slug.Length == 0 ? "Report" : slug)}_followup_{f:yyyy-MM-dd}{(f == to ? "" : $"_to_{to:yyyy-MM-dd}")}.xlsx");
            }
            catch (ForbiddenException e) { return Results.Json(new { error = e.Message }, statusCode: 403); }
            catch (Microsoft.Data.Sqlite.SqliteException) { return Results.Json(new { error = AuthGuard.DatabaseDown }, statusCode: 503); }
        });
        app.MapGet("/api/followup/meeting", (HttpContext c) => AuthApi.Run(c, () =>
            Ok(new { text = c.RequestServices.GetRequiredService<TeamService>().MeetingText(Me(c), D(c.Request.Query["day"], JournalStore.IstDay(now())), now()) })));
        app.MapGet("/api/followup/dealers", (HttpContext c) => AuthApi.Run(c, () => Ok(c.RequestServices.GetRequiredService<DealerService>().List(now()))));
        app.MapGet("/api/followup/dealers/detail", (HttpContext c) => AuthApi.Run(c, () => Ok(c.RequestServices.GetRequiredService<DealerService>().Detail(c.Request.Query["name"].ToString(), now()))));
        app.MapGet("/api/followup/overview", (HttpContext c) => AuthApi.Run(c, () => Ok(c.RequestServices.GetRequiredService<OverviewService>().Get(now()))));
        static TrackerQuery Query(HttpContext c)
        {
            var q = c.Request.Query;
            long? owner = long.TryParse(q["owner"], out var o) ? o : null;
            return new() { Category = q["category"], Owner = owner, Status = q["status"], Q = q["q"], Dealer = q["dealer"], Outcome = q["outcome"], Said = q["said"], Bucket = q["bucket"], Page = int.TryParse(q["page"], out var p) ? p : 1, PageSize = int.TryParse(q["size"], out var s) ? s : 50 };
        }
        app.MapGet("/api/followup/tracker", (HttpContext c) => AuthApi.Run(c, () => Ok(c.RequestServices.GetRequiredService<TrackerService>().Get(Me(c), Query(c), now()))));
        app.MapGet("/api/followup/tracker.xlsx", (HttpContext c) =>
        {
            try
            {
                var rows = c.RequestServices.GetRequiredService<TrackerService>().All(Me(c), Query(c), now());
                return Results.File(FollowupReport.BuildTracker(rows), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"apm-ia-tracker_{JournalStore.IstDay(now()):yyyy-MM-dd}.xlsx");
            }
            catch (Microsoft.Data.Sqlite.SqliteException) { return Results.Json(new { error = AuthGuard.DatabaseDown }, statusCode: 503); }
        });
        app.MapGet("/api/followup/team", (HttpContext c) => AuthApi.Run(c, () => Ok(c.RequestServices.GetRequiredService<TeamService>().Get(Me(c), now()))));
        app.MapGet("/api/followup/report.xlsx", (HttpContext c) =>
        {
            var team = c.RequestServices.GetRequiredService<TeamService>();
            try { return Results.File(FollowupReport.Build(team.Get(Me(c), now())), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"apm-ia-followup_{JournalStore.IstDay(now()):yyyy-MM-dd}.xlsx"); }
            catch (Microsoft.Data.Sqlite.SqliteException) { return Results.Json(new { error = AuthGuard.DatabaseDown }, statusCode: 503); }
        });
        app.MapGet("/api/followup/escalations", (HttpContext c) => AuthApi.Run(c, () => Ok(new
        {
            causes = EscalationService.Causes,
            open = c.RequestServices.GetRequiredService<EscalationService>().Open(Me(c)).Select(e => new { id = e.Id, imei = e.Imei, raisedBy = e.RaisedByName, to = e.ToName, toId = e.ToUserId, mine = e.ToUserId == Me(c).UserId, cause = e.Cause, message = e.Message, at = e.At }),
        })));
        app.MapGet("/api/followup/help", (HttpContext c) => AuthApi.Run(c, () => Ok(c.RequestServices.GetRequiredService<EscalationService>().History(Me(c)).Select(h => new
        {
            id = h.Request.Id, imei = h.Request.Imei, raisedBy = h.Request.RaisedByName, to = h.Request.ToName, mine = h.Request.ToUserId == Me(c).UserId, asked = h.Request.RaisedBy == Me(c).UserId,
            cause = h.Request.Cause, message = h.Request.Message, at = h.Request.At, endedAt = h.EndedAt, endedBy = h.EndedBy, result = h.Result, ended = h.Ended,
            replies = h.Replies.Select(r => new { by = r.By, at = r.At, text = r.Text }),
        }))));
        app.MapPost("/api/followup/escalations/{id:long}/reply", (HttpContext c, long id, AnswerBody b) => AuthApi.Run(c, () => { c.RequestServices.GetRequiredService<EscalationService>().Reply(Me(c), id, b.Result ?? "", now()); return Ok(new { replied = true }); }));
        app.MapPost("/api/followup/escalate", (HttpContext c, EscalateBody b) => AuthApi.Run(c, () => Ok(new { id = c.RequestServices.GetRequiredService<EscalationService>().Raise(Me(c), b.Imei ?? "", b.ToUserId, b.Cause ?? "", b.Message ?? "", now()) })));
        app.MapPost("/api/followup/escalations/{id:long}/answer", (HttpContext c, long id, AnswerBody b) => AuthApi.Run(c, () => { c.RequestServices.GetRequiredService<EscalationService>().Answer(Me(c), id, b.Result ?? "", now()); return Ok(new { answered = true }); }));
        app.MapPost("/api/followup/{id:long}/outside", (HttpContext c, long id, OutsideBody b) => AuthApi.Run(c, () => { c.RequestServices.GetRequiredService<EscalationService>().RecordOutside(Me(c), id, b.Who ?? "", b.Answer ?? "", now()); return Ok(new { recorded = true }); }));
        app.MapPost("/api/followup/{id:long}/leave", (HttpContext c, long id, LeaveBody b) => AuthApi.Run(c, () => { var p = followups.Leave(Me(c), id, b.Reason ?? "", b.RemindAt, now()); return Ok(new { left = true, remindAt = p.RemindAt }); }));
        app.MapPost("/api/followup/{id:long}/close", (HttpContext c, long id, CloseBody b) => AuthApi.Run(c, () => { var by = Me(c); var imei = followups.ImeiOf(id) ?? throw new ClaimRefused("No such follow-up."); followups.Close(by, id, b.FinalStatus ?? "", Day(b.NextFollowup), c.RequestServices.GetRequiredService<FreshCheckService>().Latest(imei), now(), Time(b.NextTime)); return Ok(new { closed = true }); }));
        // Support's only poll: three numbers for the top bar, nothing about any device (20 Dec 2026).
        app.MapGet("/api/followup/device/{imei}", (HttpContext c, string imei) => AuthApi.Run(c, () => Ok(c.RequestServices.GetRequiredService<FollowupDeviceService>().Data(Me(c), imei, now()))));
        app.MapGet("/api/followup/snapshots/{imei}", (HttpContext c, string imei) => AuthApi.Run(c, () => Ok(c.RequestServices.GetRequiredService<FollowupDeviceService>().Snapshots(Me(c), imei, now()))));
        app.MapGet("/api/followup/device/{imei}/raw", async (HttpContext c, string imei, CancellationToken ct) => await AuthApi.RunAsync(c, async () => Ok(await c.RequestServices.GetRequiredService<FollowupDeviceService>().RawAsync(Me(c), imei, int.TryParse(c.Request.Query["minutes"], out var m) ? m : 120, now(), ct))));
        var commands = app.Services.GetRequiredService<CommandStore>();
        // Support sees the label only: the command text stays with the people who manage the list.
        app.MapGet("/api/followup/commands", (HttpContext c) => AuthApi.Run(c, () => Ok(commands.List(Me(c).Role, true).Select(x => new { id = x.Id, label = x.Label, takesFile = x.TakesFile, restart = CommandText.IsRestart(x.Text) }))));
        app.MapGet("/api/followup/commands/all", (HttpContext c) => AuthApi.Run(c, () => Ok(commands.List(Me(c).Role))));
        app.MapPost("/api/followup/commands", (HttpContext c, CommandBody b) => AuthApi.Run(c, () => Ok(commands.Save(Me(c), new(b.Id ?? 0, b.Label ?? "", b.Text ?? "", b.Who ?? 0, b.TakesFile ?? false, b.Active ?? false)))));
        app.MapPost("/api/followup/commands/custom", (HttpContext c, CustomBody b) => AuthApi.Run(c, () => Ok(new { id = commands.SaveCustom(Me(c), b.Text).Id })));
        app.MapPost("/api/followup/commands/{id:int}/delete", (HttpContext c, int id) => AuthApi.Run(c, () => { commands.Delete(Me(c), id); return Ok(new { deleted = true }); }));
        app.MapPost("/api/followup/commands/{id:int}/active", (HttpContext c, int id, ActiveBody b) => AuthApi.Run(c, () => { commands.SetActive(Me(c), id, b.On); return Ok(new { id, active = b.On }); }));
        var cmdSvc = app.Services.GetRequiredService<CommandService>();
        app.MapPost("/api/followup/command/send", async (HttpContext c, SendBody b, CancellationToken ct) => await AuthApi.RunAsync(c, async () => { var r = await cmdSvc.SendOneAsync(Me(c), b.Imei ?? "", b.CommandId, now(), ct); return Ok(new { sent = r.Sent, message = r.Message }); }));
        app.MapGet("/api/followup/command/plan/{imei}/{id:int}", async (HttpContext c, string imei, int id, CancellationToken ct) => await AuthApi.RunAsync(c, async () => Ok(await cmdSvc.PlanAsync(Me(c), imei, id, ct))));
        var smsq = app.Services.GetRequiredService<SmsQueue>();
        app.MapPost("/api/followup/command/sms", async (HttpContext c, SmsBody b, CancellationToken ct) => await AuthApi.RunAsync(c, async () => Ok(new { id = await smsq.QueueAsync(Me(c), b.Imei ?? "", b.CommandId, now(), b.Slot, ct) })));
        app.MapGet("/api/followup/command/sms/{imei}", (HttpContext c, string imei) => AuthApi.Run(c, () => Ok(smsq.Recent(imei))));
        app.MapPost("/api/followup/command/sms/{imei}/cancel", (HttpContext c, string imei) => AuthApi.Run(c, () => Ok(new { cancelled = smsq.Cancel(Me(c), imei, now()) })));
        app.MapGet("/api/followup/command/sms/{imei}/sims", (HttpContext c, string imei) => AuthApi.Run(c, () => { Me(c); return Ok(smsq.Sims(imei)); }));
        var relayCfg = app.Services.GetRequiredService<RelayConfig>();
        app.MapPost("/api/followup/phone/code", (HttpContext c) => AuthApi.Run(c, () =>
        {
            var code = smsq.NewCode(Me(c), now()); string? link = null;
            try { link = PairingLink.Build(relayCfg.Read(), code); } catch (Exception) { } // no relay saved or unreadable: the code alone still works
            return Ok(new { code, minutes = SmsQueue.CodeMinutes, link });
        }));
        app.MapGet("/api/followup/phone", (HttpContext c) => AuthApi.Run(c, () => Ok(smsq.Phones(Me(c)))));
        app.MapPost("/api/followup/phone/team", (HttpContext c, TeamPhoneBody b) => AuthApi.Run(c, () => { smsq.SetTeam(Me(c), b.On, now()); return Ok(new { team = b.On }); }));
        app.MapPost("/api/followup/phone/{id:long}/remove", (HttpContext c, long id) => AuthApi.Run(c, () => { smsq.Remove(Me(c), id); return Ok(new { removed = true }); }));
        // The phone has no session: it sends its own token as the apm_session cookie (the relay already carries that one cookie) and these three routes check it themselves.
        async Task<Outcome> Phone(HttpContext c, Func<long, Task<Outcome>> f) => smsq.PhoneFor(c.Request.Cookies[AuthGuard.Cookie], now()) is { } pid ? await f(pid) : new(401, new { error = "This phone is not paired." });
        app.MapPost("/api/followup/phone/pair", (HttpContext c, PairBody b) => AuthApi.Run(c, () => { var (_, token) = smsq.Pair(b.Code, b.Name, now()); return Ok(new { token }); }));
        app.MapGet("/api/followup/phone/next", async (HttpContext c, CancellationToken ct) => await AuthApi.RunAsync(c, () => Phone(c, async pid => Ok(new { job = await smsq.NextAsync(pid, now(), ct), notices = smsq.Notices(pid) }))));
        app.MapPost("/api/followup/phone/{id:long}/result", async (HttpContext c, long id, PhoneResultBody b, CancellationToken ct) => await AuthApi.RunAsync(c, () => Phone(c, async pid => { await smsq.ResultAsync(pid, id, b.Ok, b.Reply, now(), ct); return Ok(new { saved = true }); })));
        static IReadOnlyList<string> Imeis(ListBody b) { var l = b.Imeis is { Length: > 0 } ? [.. b.Imeis.Where(x => Imports.IsImei(x)).Distinct()] : ImeiList.Parse(b.Text).Valid; return l; }
        app.MapPost("/api/followup/command/preview", (HttpContext c, ListBody b) => AuthApi.Run(c, () =>
        {
            var parsed = b.Imeis is { Length: > 0 } ? (Valid: Imeis(b).ToList(), Bad: new List<string>()) : ImeiList.Parse(b.Text);
            return Ok(new { rows = cmdSvc.Preview(Me(c), b.CommandId, parsed.Valid, now()), bad = parsed.Bad });
        }));
        app.MapPost("/api/followup/command/batch", (HttpContext c, ListBody b) => AuthApi.Run(c, () => Ok(cmdSvc.StartBatch(Me(c), b.CommandId, Imeis(b), b.ConfirmCount, now()))));
        app.MapGet("/api/followup/command/batch/{id:int}", (HttpContext c, int id) => AuthApi.Run(c, () => Ok(cmdSvc.Batch(Me(c), id))));
        app.MapPost("/api/followup/command/sms/batch", async (HttpContext c, ListBody b, CancellationToken ct) => await AuthApi.RunAsync(c, async () =>
        {
            var list = Imeis(b);
            if (b.ConfirmCount != list.Count) throw new ClaimRefused($"The list has {list.Count} devices, not {b.ConfirmCount}. Check it again.");
            return Ok(await smsq.QueueBatchAsync(Me(c), list, b.CommandId, now(), ct));
        }));
        app.MapGet("/api/followup/command/sms/batch/{id}", (HttpContext c, string id) => AuthApi.Run(c, () => { Me(c); return Ok(smsq.Batch(id)); }));
        app.MapPost("/api/followup/command/batch/{id:int}/stop", (HttpContext c, int id) => AuthApi.Run(c, () => { cmdSvc.StopBatch(Me(c), id); return Ok(cmdSvc.Batch(Me(c), id)); }));
        // Bulk firmware update page (lead and admin; spec 2026-12-30).
        var fw = app.Services.GetRequiredService<FirmwareRuns>();
        app.MapGet("/api/followup/firmware", (HttpContext c) => AuthApi.Run(c, () => Ok(fw.Overview(Me(c)))));
        app.MapPost("/api/followup/firmware/check", async (HttpContext c, FirmwareRequest b, CancellationToken ct) => await AuthApi.RunAsync(c, async () => Ok(await fw.CheckAsync(Me(c), b, now(), ct))));
        app.MapPost("/api/followup/firmware/start", async (HttpContext c, FirmwareRequest b, CancellationToken ct) => await AuthApi.RunAsync(c, async () => Ok(new { id = await fw.StartAsync(Me(c), b, now(), ct) })));
        app.MapGet("/api/followup/firmware/runs/{id:int}", (HttpContext c, int id) => AuthApi.Run(c, () => Ok(fw.View(Me(c), id))));
        app.MapGet("/api/followup/firmware/runs/{id:int}/events/{imei}", (HttpContext c, int id, string imei) => AuthApi.Run(c, () => Ok(fw.Events(Me(c), id, imei))));
        app.MapPost("/api/followup/firmware/runs/{id:int}/retry", async (HttpContext c, int id, FirmwareRetry b) => await AuthApi.RunAsync(c, async () => Ok(new { retried = await fw.RetryAsync(Me(c), id, b.Imeis, now(), b.Older, b.OlderFile) })));
        app.MapPost("/api/followup/firmware/runs/{id:int}/stop", async (HttpContext c, int id) => await AuthApi.RunAsync(c, async () => { await fw.StopAsync(Me(c), id, now()); return Ok(new { stopped = true }); }));
        app.MapGet("/api/followup/firmware/runs/{id:int}/report.xlsx", (HttpContext c, int id) =>
        {
            try { return Results.File(fw.Report(Me(c), id), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"apm-ia-firmware-run-{id}.xlsx"); }
            catch (ClaimRefused e) { return Results.Json(new { error = e.Message }, statusCode: 404); }
            catch (ForbiddenException e) { return Results.Json(new { error = e.Message }, statusCode: 403); }
        });
        var voice = app.Services.GetRequiredService<VoiceService>(); var installer = app.Services.GetRequiredService<VoiceInstaller>();
        app.MapPost("/api/followup/voice", (HttpContext c, VoiceBegin b) => AuthApi.Run(c, () => Ok(new { id = voice.Begin(Me(c), b.Imei ?? "", b.Lang ?? "") })));
        app.MapPost("/api/followup/voice/{id}/chunk", (HttpContext c, string id, VoiceChunk b) => AuthApi.Run(c, () =>
        {
            byte[] data; try { data = Convert.FromBase64String(b.Data ?? ""); } catch (FormatException) { throw new ClaimRefused("That part of the recording is not valid."); }
            voice.Chunk(Me(c), id, b.Index, data); return Ok(new { index = b.Index });
        }));
        app.MapPost("/api/followup/voice/{id}/finish", (HttpContext c, string id, VoiceFinish b) => AuthApi.Run(c, () => { voice.Finish(Me(c), id, b.Count); return Ok(voice.State(Me(c), id)); }));
        app.MapGet("/api/followup/voice/install", (HttpContext c) => AuthApi.Run(c, () => Ok(new { state = installer.State, bytes = installer.TotalBytes, parts = VoiceInstaller.Default.Select(p => new { name = p.Name, bytes = p.Bytes }) })));
        app.MapPost("/api/followup/voice/install", (HttpContext c) => AuthApi.Run(c, () => { installer.Start(); return Ok(new { state = installer.State }); }));
        app.MapGet("/api/followup/voice/{id}", (HttpContext c, string id) => AuthApi.Run(c, () => Ok(voice.State(Me(c), id))));
        app.MapGet("/api/followup/pulse", (HttpContext c) => AuthApi.Run(c, () => Ok(new { monitoring = store.Read().Running, myOpen = svc.OpenOf(Me(c).UserId).Count, alerts = AlertService.ForRole(alerts.For(Me(c).UserId, true), Me(c).Role).Count() })));
        app.MapGet("/api/followup/alerts", (HttpContext c) => AuthApi.Run(c, () => Ok(AlertService.ForRole(alerts.For(Me(c).UserId, c.Request.Query["unread"] == "1"), Me(c).Role).Select(a => new { id = a.Id, kind = a.Kind, subject = AlertService.FullImei(a.Subject, a.Imei), imei = a.Imei, at = a.CreatedAt, dueAt = a.DueAt, read = a.ReadAt != null }))));
        app.MapPost("/api/followup/alerts/{id:long}/read", (HttpContext c, long id) => AuthApi.Run(c, () => { alerts.MarkRead(Me(c).UserId, id); return Ok(new { read = true }); }));
    }
}
