using ApmIa;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

/// <summary>The follow-up record: ownership, ticks, entries, closing rules (rules 6, 7, 10, 14; calls 1 to 3).</summary>
static class FollowupTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 20, 6, 0, 0, TimeSpan.Zero); // 11:30 IST on the 20th
    static string Imei(int i) => "8600000000" + i.ToString("D5");
    static FollowupEntry E(string? final = null, DateOnly? next = null, string? remarks = "spoke to dealer") => new("C1", "V3", "Inactive", "Pending – Dealer", final, remarks, next);
    static FreshCheckResult Fresh(DateTimeOffset at, Status tn = Status.Active, Status apm = Status.Active) => new(at, tn, apm, ["B4"], ["B4"], "B4", "B4", false, "done");

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "fu-" + Guid.NewGuid().ToString("N")));
        var db = new FollowupDb(Options.Create(new MonitorOptions { DataDirectory = dir }), new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(Options.Create(new MonitorOptions { DataDirectory = dir }), new TestEnv(dir));
        await store.InitializeAsync(default);
        await store.UpdateAsync(s => { for (var i = 0; i < 10; i++) { s.Devices.Add(new Device(Imei(i), "V", T0)); s.Categories[Imei(i)] = new() { ["B4"] = new("B4", T0.AddMinutes(i), "") }; } return 0; }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        var sop = new SopService(db); sop.EnsureSeed();
        var svc = new FollowupService(db, assign, sop, alerts, store);
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var lead = U("lena", Role.Lead); var admin = U("ann", Role.Admin); var a = U("sam", Role.Support); var b = U("sid", Role.Support);
        assign.Claim(a, "B4", 3, T0); // a holds 0..2

        // opening: owner only (others refused), nothing held refused for support
        var other = false; try { svc.Open(b, Imei(0), T0); } catch (ForbiddenException) { other = true; }
        T.True(other, "support_cannot_open_others_device");
        // Take by IMEI: free ones are taken, a held or unknown one is refused with the reason; the holding limit counts
        var (got, no) = assign.ClaimImeis(b, [Imei(6), Imei(0), "111111111111111"], T0);
        T.Equal(Imei(6), got.Single(), "only the free one is taken"); T.Equal(2, no.Count, "held and unknown are refused");
        db.SetSetting("ClaimLimit", "1");
        T.True(assign.ClaimImeis(b, [Imei(7)], T0).Refused.Single().Why.Contains("limit is 1"), "the holding limit applies");
        var full = false; try { svc.Open(b, Imei(7), T0); } catch (ClaimRefused) { full = true; }
        T.True(full, "starting a free device cannot pass the limit");
        db.SetSetting("ClaimLimit", "100");
        assign.Release(Imei(6), "test", T0);
        // a next follow-up may carry a time: the device is held until that moment, and a time already past is refused
        var timed = svc.Open(b, Imei(8), T0);
        var ist = T0.ToOffset(TimeSpan.FromHours(5.5)); var day = DateOnly.FromDateTime(ist.AddDays(1).DateTime);
        var tooEarly = false; try { svc.Close(b, timed.Id, "Follow-up in Progress", DateOnly.FromDateTime(ist.DateTime), null, T0, new TimeOnly(0, 0)); } catch (ClaimRefused) { tooEarly = true; }
        T.True(tooEarly, "a follow-up time in the past is refused");
        svc.Close(b, timed.Id, "Follow-up in Progress", day, null, T0, new TimeOnly(14, 30));
        T.Equal(new DateTimeOffset(day.ToDateTime(new TimeOnly(14, 30)), TimeSpan.FromHours(5.5)), assign.OpenFor(Imei(8))!.HoldUntil!.Value, "held until the chosen time");
        T.True(svc.ClosedBy(b.UserId, DateOnly.FromDateTime(ist.DateTime), DateOnly.FromDateTime(ist.DateTime)).Any(x => x.Imei == Imei(8)), "listed as closed by them");
        assign.Release(Imei(8), "test", T0);
        var f = svc.Open(a, Imei(0), T0);
        T.Equal(Imei(0), f.Imei, "opened"); T.Equal("B4", f.Category, "under its main category"); T.Equal(1, f.SopVersion, "with the checklist version of the moment");
        T.Equal(f.Id, svc.Open(a, Imei(0), T0).Id, "one_open_followup_per_device: opening again gives the same follow-up");
        using (var c = db.Open())
        {
            using var q = c.CreateCommand(); q.CommandText = "INSERT INTO followups(imei, assignee_id, category, categories, sop_version, opened_by, opened_at) VALUES($i, 1, 'B4', 'B4', 1, 1, 'x')"; q.Parameters.AddWithValue("$i", Imei(0));
            var dup = false; try { q.ExecuteNonQuery(); } catch (SqliteException) { dup = true; }
            T.True(dup, "the database itself refuses a second open follow-up");
        }

        // lead takes over (calls 3): owner alerted, follow-up and assignment move
        var taken = svc.Open(lead, Imei(0), T0.AddMinutes(1));
        T.Equal(f.Id, taken.Id, "lead_open_takes_over_device_and_alerts_owner: same follow-up");
        T.Equal(lead.UserId, assign.OpenFor(Imei(0))!.AssigneeId, "the lead now holds the device");
        T.Equal(lead.UserId, svc.Get(Imei(0)).Open!.AssigneeId, "and the follow-up");
        T.True(alerts.For(a.UserId, true).Any(x => x.Subject.Contains("took over") && x.Imei == Imei(0)), "the previous owner is told");
        T.False(alerts.For(lead.UserId, true).Any(x => x.Subject.Contains("assigned you")), "the lead is not told about their own action");
        svc.Open(admin, Imei(5), T0); // unassigned, main B4: admin may open and holds it
        T.Equal(admin.UserId, assign.OpenFor(Imei(5))!.AssigneeId, "a lead or admin may open a device nobody holds");
        var back = svc.Open(a, Imei(1), T0);

        // ticks: who and when, only own (or lead), only real steps, percent counts required steps
        var tf = back;
        svc.Tick(a, tf.Id, "B4.1", true, "asked software team", null, T0.AddMinutes(5));
        var v = svc.Get(Imei(1));
        var s1 = v.Steps.First(s => s.Code == "B4.1");
        T.True(s1.Done && s1.ByName == "sam" && s1.At == T0.AddMinutes(5) && s1.Note == "asked software team", "tick_records_who_and_when");
        T.Equal(0.0, SopService.Percent(0, 3), "(sanity)");
        T.Equal(33.0, v.Percent, "percent_from_ticks: B4 has 3 required steps (the SMS step is optional), 1 done");
        svc.Tick(a, tf.Id, "B4.2", true, null, null, T0.AddMinutes(6));
        T.Equal(33.0, svc.Get(Imei(1)).Percent, "an optional step does not move the percentage");
        svc.Tick(a, tf.Id, "B4.1", false, null, null, T0.AddMinutes(7));
        T.Equal(0.0, svc.Get(Imei(1)).Percent, "unticking takes it back");
        var nostep = false; try { svc.Tick(a, tf.Id, "ZZ.9", true, null, null, T0); } catch (ClaimRefused) { nostep = true; }
        T.True(nostep, "a step that is not on the checklist is refused");
        var notMine = false; try { svc.Tick(b, tf.Id, "B4.1", true, null, null, T0); } catch (ForbiddenException) { notMine = true; }
        T.True(notMine, "someone else cannot tick");
        T.True(svc.Get(Imei(1)).Steps.All(s => s.Version == 1), "steps carry the version they started with");

        // entries: append only, lists enforced, next date not in the past
        var id1 = svc.AddEntry(a, tf.Id, E(), T0.AddMinutes(8));
        T.True(id1 > 0 && svc.Entries(tf.Id).Count == 1, "an entry is saved");
        T.Equal("sam", svc.Entries(tf.Id)[0].ByName, "with who wrote it");
        using (var c = db.Open())
            foreach (var sql in new[] { "UPDATE followup_entries SET remarks = 'x'", "DELETE FROM followup_entries" })
            {
                using var q = c.CreateCommand(); q.CommandText = sql; var blocked = false;
                try { q.ExecuteNonQuery(); } catch (SqliteException) { blocked = true; }
                T.True(blocked, "entries_are_append_only: " + sql);
            }
        var past = false; try { svc.AddEntry(a, tf.Id, E(next: new DateOnly(2026, 12, 19)), T0); } catch (ClaimRefused) { past = true; }
        T.True(past, "next_followup_date_in_past_rejected (today in IST is the 20th)");
        svc.AddEntry(a, tf.Id, E(next: new DateOnly(2026, 12, 20)), T0); // today is fine
        foreach (var bad in new[] { E() with { CallOutcome = "C9" }, E() with { CustomerSaid = "V16" }, E() with { DeviceStatus = "Great" }, E() with { PendingStatus = "Soon" }, E(final: "Done-ish"), E(remarks: new string('x', 1500)) })
        {
            var refused = false; try { svc.AddEntry(a, tf.Id, bad, T0); } catch (ClaimRefused) { refused = true; }
            T.True(refused, "an entry outside the code lists or too long is refused");
        }
        T.True(svc.AddEntry(a, tf.Id, new FollowupEntry(null, null, null, null, null, "just a note", null), T0) > 0, "every field is optional");

        // closing
        var liveNeedsCheck = false; try { svc.Close(a, tf.Id, "Solved – Device Live", null, null, T0.AddMinutes(9)); } catch (ClaimRefused) { liveNeedsCheck = true; }
        T.True(liveNeedsCheck, "live_close_needs_fresh_check: none given");
        foreach (var weak in new[] { Fresh(T0.AddMinutes(9) - TimeSpan.FromMinutes(11)), Fresh(T0.AddMinutes(8), Status.Inactive), Fresh(T0.AddMinutes(8), apm: Status.Unknown) })
        {
            var refused = false; try { svc.Close(a, tf.Id, "Solved – Device Live", null, weak, T0.AddMinutes(9)); } catch (ClaimRefused) { refused = true; }
            T.True(refused, "a stale check, or one with TN or APM not live, cannot close as live");
        }
        var badStatus = false; try { svc.Close(a, tf.Id, "Whatever", null, null, T0); } catch (ClaimRefused) { badStatus = true; }
        T.True(badStatus, "the final status must be on the list");
        svc.Close(a, tf.Id, "Solved – Device Live", null, Fresh(T0.AddMinutes(5)), T0.AddMinutes(9));
        T.Null(svc.Get(Imei(1)).Open, "closed");
        T.Null(assign.OpenFor(Imei(1)), "closed_with_nothing_pending_releases the device");
        T.Equal("Solved – Device Live", svc.Get(Imei(1)).History[0].FinalStatus, "the history keeps how it ended");
        T.True(svc.Entries(tf.Id).Any(x => x.FinalStatus == "Solved – Device Live"), "and a closing entry");
        var late = false; try { svc.Tick(a, tf.Id, "B4.1", true, null, null, T0); } catch (ClaimRefused) { late = true; }
        T.True(late, "a closed follow-up cannot be ticked");
        T.Equal(f.Id, svc.Open(lead, Imei(0), T0).Id, "(the lead's follow-up on device 0 is still the same one)");

        // next follow-up date: stays with the owner, on hold, out of the pile (calls 2)
        var hold = svc.Open(a, Imei(2), T0);
        svc.Close(a, hold.Id, "Follow-up in Progress", new DateOnly(2026, 12, 23), null, T0.AddMinutes(20));
        var held = assign.OpenFor(Imei(2))!;
        T.Equal(a.UserId, held.AssigneeId, "stays with its owner");
        T.True(held.HoldUntil is { } h && h == new DateTimeOffset(2026, 12, 22, 18, 30, 0, TimeSpan.Zero), "on hold until 00:00 IST on the 23rd");
        T.False(assign.Unassigned("B4", 100).Contains(Imei(2)), "and out of the pile");
        T.True(svc.Get(Imei(2)).Open is null && svc.Get(Imei(2)).History.Count == 1, "the follow-up itself is closed");
        var pastClose = false; try { var x = svc.Open(a, Imei(2), T0.AddDays(4)); svc.Close(a, x.Id, "Need to Call", new DateOnly(2026, 12, 20), null, T0.AddDays(4)); } catch (ClaimRefused) { pastClose = true; }
        T.True(pastClose, "a next date in the past is refused when closing too");

        // main category change keeps the ticks and adds the new category's steps (calls 1), and tells the owner
        var m = svc.Open(a, Imei(2), T0.AddDays(5)); // reopened by its owner (hold cleared)
        T.Null(assign.OpenFor(Imei(2))!.HoldUntil, "opening early clears the hold");
        svc.Tick(a, m.Id, "B4.1", true, null, null, T0.AddDays(5));
        await store.UpdateAsync(s => { s.Categories[Imei(2)]["B1"] = new("B1", T0, ""); return 0; }, false, default);
        svc.OnCategoryChange(Imei(2), T0.AddDays(5));
        var mv = svc.Get(Imei(2));
        T.Equal("B4", mv.Open!.Category, "B4 still comes first (handover order), so the main is unchanged");
        await store.UpdateAsync(s => { s.Categories[Imei(2)]["A1"] = new("A1", T0, ""); return 0; }, false, default);
        svc.OnCategoryChange(Imei(2), T0.AddDays(5));
        mv = svc.Get(Imei(2));
        T.Equal("A1", mv.Open!.Category, "main_category_change_alerts_and_keeps_steps: A1 now outranks B4");
        T.True(mv.Steps.Any(s => s.Code == "B4.1" && s.Done), "the ticks made under B4 are kept");
        T.True(mv.Steps.Any(s => s.Code == "A1.2" && !s.Done), "and the A1 steps are added");
        T.True(alerts.For(a.UserId, true).Any(x => x.Subject.Contains("now A1") && x.Imei == Imei(2)), "the owner is told");
        var count = alerts.For(a.UserId, false).Count(x => x.Subject.Contains("now A1"));
        svc.OnCategoryChange(Imei(2), T0.AddDays(5));
        T.Equal(count, alerts.For(a.UserId, false).Count(x => x.Subject.Contains("now A1")), "no second alert for the same change");

        // review fixes: a lead who works someone else's device takes it over; a failed open changes nothing; a missing database is not recreated
        var sidU = U("sue", Role.Support);
        var theirs = assign.Claim(sidU, "B4", 1, T0.AddDays(6)).Imeis[0];
        var theirF = svc.Open(sidU, theirs, T0.AddDays(6));
        var refusedOpen = false; try { svc.Open(lead, theirs, T0.AddDays(6)); } catch (ClaimRefused) { refusedOpen = true; }
        T.True(refusedOpen, "the lead still has an unfinished device, so opening another is refused");
        T.Equal(sidU.UserId, assign.OpenFor(theirs)!.AssigneeId, "and the refused open did not move the device");
        // free the lead's own unfinished work first
        svc.Leave(lead, svc.Get(Imei(0)).Open!.Id, "other work", T0.AddDays(6).AddMinutes(30), T0.AddDays(6));
        svc.Tick(lead, theirF.Id, "B4.1", true, null, null, T0.AddDays(6).AddMinutes(1));
        T.Equal(lead.UserId, assign.OpenFor(theirs)!.AssigneeId, "lead_ticks_take_over: working a device takes it over");
        T.True(alerts.For(sidU.UserId, true).Any(x => x.Subject.Contains("took over") && x.Imei == theirs), "and the owner is told");
        var gone = Path.Combine(dir + "-gone"); Directory.CreateDirectory(Path.Combine(gone, "backups")); File.WriteAllText(Path.Combine(gone, "backups", "followup-2026-12-20.db"), "x");
        var db2 = new FollowupDb(Options.Create(new MonitorOptions { DataDirectory = gone }), new TestEnv(gone));
        T.False(db2.TryMigrate(), "missing_db_with_backups_is_a_problem");
        T.False(File.Exists(Path.Combine(gone, "followup.db")), "and no empty database is created");
        T.True(db2.Problem!.Contains("backup"), "the message mentions the backups");
        var fresh = Path.Combine(dir + "-fresh"); var db3 = new FollowupDb(Options.Create(new MonitorOptions { DataDirectory = fresh }), new TestEnv(fresh));
        T.True(db3.TryMigrate(), "a first start with no backups creates the database");
        SqliteConnection.ClearAllPools();
        File.Delete(Path.Combine(fresh, "followup.db")); foreach (var x in Directory.GetFiles(fresh, "followup.db*")) File.Delete(x);
        SqliteConnection.ClearAllPools();
        var recreated = false; try { db3.Open().Dispose(); recreated = File.Exists(Path.Combine(fresh, "followup.db")); } catch (SqliteException) { }
        T.False(recreated, "a database deleted while running is not silently recreated");

        // reading is for everyone
        T.NotNull(svc.Get(Imei(2)).Open, "get needs no ownership");
        SqliteConnection.ClearAllPools();
    }
}
