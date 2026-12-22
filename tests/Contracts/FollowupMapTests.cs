using ApmIa;
using Microsoft.Extensions.Options;

/// <summary>Customer categories C and Z, and the map between a sub-category and what the customer said / the call outcome (workbook v5, handover).</summary>
static class FollowupMapTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
    static string Imei(int i) => "8600000000" + i.ToString("D5");
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        T.Equal(11, FollowupLists.Subs["C"].Length, "C.1 to C.11"); T.Equal(3, FollowupLists.Subs["Z"].Length, "Z.1 to Z.3");
        T.Equal("C.8 Call not answering", FollowupLists.Subs["C"][7], "C.8 is named as in the workbook");
        T.Equal("Z.2 Waiting for raw data / logs", FollowupLists.Subs["Z"][1], "Z.2 is named as in the workbook");
        T.True(FollowupLists.Solutions["C"].Contains("Call back scheduled") && FollowupLists.Solutions["Z"].Contains("Assigned for diagnosis"), "solutions for C and Z");

        T.Equal((null, "V6"), FollowupMap.FromSub("C.1 Vehicle under service"), "C.1 means the customer said vehicle under service");
        T.Equal(("C2", null), FollowupMap.FromSub("C.8 Call not answering"), "C.8 is a call that was not answered");
        T.Equal(("C7", null), FollowupMap.FromSub("C.6 Wrong number"), "C.6 is a wrong number");
        T.Equal(("C4", null), FollowupMap.FromSub("C.7 Call back requested"), "C.7 is a call back");
        T.Equal((null, "V3"), FollowupMap.FromSub("C.9 Already live"), "C.9 is device working");
        T.Equal((null, "V10"), FollowupMap.FromSub("B6.b Vehicle sold – new owner not traceable"), "B6.b says vehicle sold");
        T.Equal(("C5", null), FollowupMap.FromSub("B6.d Customer not reachable – letter needed"), "B6.d is not reachable");
        T.Equal((null, "V12"), FollowupMap.FromSub("C.11 Customer login ID not issued"), "C.11 is V12");
        T.Equal((null, null), FollowupMap.FromSub("B1.a Main power 0V – wire disconnected / removed"), "a power sub-category says nothing about the call");
        T.Equal((null, null), FollowupMap.FromSub(null), "no sub-category");
        T.Equal("C.2 Vehicle sold", FollowupMap.SubFor(null, "V10"), "reverse: sold");
        T.Equal("C.8 Call not answering", FollowupMap.SubFor("C2", null), "reverse: not answered");
        T.Null(FollowupMap.SubFor("C1", "V4"), "nothing to suggest");

        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "fmap-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        await store.UpdateAsync(s => { for (var i = 0; i < 3; i++) { s.Devices.Add(new Device(Imei(i), "V", T0)); s.Categories[Imei(i)] = new() { ["B4"] = new("B4", T0.AddMinutes(i), "") }; } s.Devices.Add(new Device(Imei(9), "V", T0)); s.Categories[Imei(9)] = new() { ["B6"] = new("B6", T0, "") }; return 0; }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        var sop = new SopService(db); sop.EnsureSeed(); var svc = new FollowupService(db, assign, sop, alerts, store);
        var u = users.Create("sam", "sam", Role.Support, "Alpha-Bravo-1234"); var a = new Session(u.Id, "sam", "sam", Role.Support, false);
        assign.Claim(a, "B4", 1, T0); var f = svc.Open(a, assign.OpenOf(a.UserId)[0].Imei, T0);

        (string? Outcome, string? Said, string? Sub) Row(long id)
        {
            using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = "SELECT call_outcome, customer_said, sub_category FROM followup_entries WHERE id = $i"; q.Parameters.AddWithValue("$i", id);
            using var r = q.ExecuteReader(); r.Read(); return (r.IsDBNull(0) ? null : r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2));
        }
        FollowupEntry E(string? outcome, string? said, string? sub) => new(outcome, said, "Inactive", "Pending – Customer", null, "spoke", null, sub, null);
        T.Equal(("C2", null, "C.8 Call not answering"), Row(svc.AddEntry(a, f.Id, E(null, null, "C.8 Call not answering"), T0.AddMinutes(1))), "a C sub-category is allowed on a B4 device and fills the outcome");
        T.Equal(("C1", "V10", "C.2 Vehicle sold"), Row(svc.AddEntry(a, f.Id, E("C1", null, "C.2 Vehicle sold"), T0.AddMinutes(2))), "what the person chose is kept; the blank is filled");
        T.Equal(("C1", "V2", "C.2 Vehicle sold"), Row(svc.AddEntry(a, f.Id, E("C1", "V2", "C.2 Vehicle sold"), T0.AddMinutes(3))), "nothing the person chose is overwritten");
        T.Equal((null, null, "Z.1 Not yet diagnosed"), Row(svc.AddEntry(a, f.Id, E(null, null, "Z.1 Not yet diagnosed"), T0.AddMinutes(4))), "Z is allowed too");
        var bad = false; try { svc.AddEntry(a, f.Id, E(null, null, "B1.a Main power 0V – wire disconnected / removed"), T0); } catch (ClaimRefused) { bad = true; }
        T.True(bad, "another automatic category's sub-category is still refused");
        var badSol = false; try { svc.AddEntry(a, f.Id, new(null, null, "Inactive", "Pending – Customer", null, "x", null, null, "Internal battery replaced"), T0); } catch (ClaimRefused) { badSol = true; }
        T.True(badSol, "and another category's solution");
        svc.AddEntry(a, f.Id, new(null, null, "Inactive", "Pending – Customer", null, "x", null, null, "Call back scheduled"), T0.AddMinutes(5));

        // ---- action bucket, letter status (B6 only), confirmed category ----
        FollowupEntry B(string? bucket, string? letter = null, DateOnly? letterDate = null) => new(null, null, "Inactive", "Pending – Customer", null, "x", null, null, null, bucket, letter, letterDate);
        var badBucket = false; try { svc.AddEntry(a, f.Id, B("Send flowers"), T0); } catch (ClaimRefused) { badBucket = true; }
        T.True(badBucket, "an action bucket outside the list is refused");
        svc.AddEntry(a, f.Id, B("SMS Commands"), T0.AddMinutes(6));
        var noLetter = false; try { svc.AddEntry(a, f.Id, B(null, "prepared"), T0); } catch (ClaimRefused) { noLetter = true; }
        T.True(noLetter, "a letter status is only for a B6 device");
        var u2 = users.Create("sue", "sue", Role.Support, "Alpha-Bravo-1234"); var b2 = new Session(u2.Id, "sue", "sue", Role.Support, false);
        assign.AssignDevice(new Session(users.Create("lena", "lena", Role.Lead, "Alpha-Bravo-1234").Id, "lena", "lena", Role.Lead, false), Imei(9), b2.UserId, T0);
        var f6 = svc.Open(b2, Imei(9), T0); T.Equal("B6", f6.Category, "a B6 device");
        var badLetter = false; try { svc.AddEntry(b2, f6.Id, B(null, "posted"), T0); } catch (ClaimRefused) { badLetter = true; }
        T.True(badLetter, "an unknown letter status is refused");
        var future = false; try { svc.AddEntry(b2, f6.Id, B(null, "sent", new DateOnly(2027, 1, 5)), T0); } catch (ClaimRefused) { future = true; }
        T.True(future, "a letter cannot be sent in the future");
        svc.AddEntry(b2, f6.Id, B("Letter to Person", "sent", new DateOnly(2026, 12, 21)), T0.AddMinutes(7));
        var ents = svc.Entries(f6.Id); T.Equal("Letter to Person", ents[0].Entry.ActionBucket, "bucket saved"); T.Equal("sent", ents[0].Entry.LetterStatus, "letter status saved"); T.Equal(new DateOnly(2026, 12, 21), ents[0].Entry.LetterDate, "letter date saved");

        // ---- voice text saved with the note; never in exports ----
        svc.AddEntry(b2, f6.Id, new(null, null, "Inactive", "Pending – Customer", null, "spoke", null, null, null, null, null, null, "English words", "Tamil words", "ta"), T0.AddMinutes(8));
        var vn = svc.Entries(f6.Id).Last().Entry; T.Equal("English words", vn.VoiceEn, "English voice text saved"); T.Equal("Tamil words", vn.VoiceOrig, "original voice text saved"); T.Equal("ta", vn.VoiceLang, "language saved");
        var badLang = false; try { svc.AddEntry(b2, f6.Id, new(null, null, "Inactive", "Pending – Customer", null, "x", null, null, null, null, null, null, "a", "b", "xx"), T0); } catch (ClaimRefused) { badLang = true; }
        T.True(badLang, "an unknown voice language is refused");
        var srcRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var leaks = Directory.GetFiles(srcRoot, "*.cs").Where(f => !new[] { "Followups.cs", "FollowupDb.cs", "FollowupApi.cs", "Voice.cs" }.Contains(Path.GetFileName(f)) && File.ReadAllText(f).Contains("voice_en")).Select(Path.GetFileName).ToList();
        T.Equal(0, leaks.Count, "the voice text is not read by any export or report: " + string.Join(",", leaks));

        var lead = new Session(users.List().First(x => x.Username == "lena").Id, "lena", "lena", Role.Lead, false);
        T.Null(svc.ConfirmedCategory(Imei(0)), "nothing confirmed yet");
        var denied = false; try { svc.ConfirmCategory(a, Imei(0), "B1", T0); } catch (ForbiddenException) { denied = true; }
        T.True(denied, "support cannot confirm a category");
        var weird = false; try { svc.ConfirmCategory(lead, Imei(0), "C", T0); } catch (ClaimRefused) { weird = true; }
        T.True(weird, "only A1 to B6 can be confirmed");
        svc.ConfirmCategory(lead, Imei(0), "B1", T0); T.Equal("B1", svc.ConfirmedCategory(Imei(0)), "a lead confirms");
        svc.ConfirmCategory(lead, Imei(0), "B2", T0.AddMinutes(1)); T.Equal("B2", svc.ConfirmedCategory(Imei(0)), "a later confirmation replaces it");

        // ---- a note with a next follow-up date closes the follow-up for now; the device stays with the person, pending ----
        var openNow = svc.Get(Imei(9)).Open;
        if (openNow is not null)
        {
            svc.AddEntry(b2, openNow.Id, new(null, null, "Inactive", "Pending – Customer", null, "call again", JournalStore.IstDay(T0).AddDays(2)), T0.AddMinutes(30));
            T.True(svc.Get(Imei(9)).Open is null, "a note with a next date closes the follow-up for now");
            T.True(assign.OpenOf(b2.UserId).Any(x => x.Imei == Imei(9) && x.HoldUntil is not null), "and the device stays with the person, on hold until that day");
        }
        else T.True(false, "the B6 follow-up should still be open for this check");

        // ---- a note with a final status (and no date) closes the follow-up and frees the device; "live on TN" needs a fresh TN-live check ----
        var f7 = svc.Open(b2, Imei(9), T0.AddHours(2));
        var closedNo = false; try { svc.AddEntry(b2, f7.Id, new(null, null, null, "No Pending – Closed", null, "x", null), T0.AddHours(2)); } catch (ClaimRefused) { closedNo = true; }
        T.True(closedNo && svc.Get(Imei(9)).Open is not null, "'No Pending – Closed' without a final status is refused and the follow-up stays open");
        var needCheck = false; try { svc.AddEntry(b2, f7.Id, new(null, null, null, null, FollowupCodes.SolvedLiveTn, "x", null), T0.AddHours(2)); } catch (ClaimRefused) { needCheck = true; }
        T.True(needCheck && svc.Get(Imei(9)).Open is not null, "closing as live on TN without a fresh check is refused");
        var tnLive = new FreshCheckResult(T0.AddHours(2), Status.Active, Status.Inactive, [], [], null, null, false, "done");
        svc.AddEntry(b2, f7.Id, new(null, null, "Active / Live", null, FollowupCodes.SolvedLiveTn, "live on TN", null), T0.AddHours(2).AddMinutes(1), tnLive);
        T.True(svc.Get(Imei(9)).Open is null && !assign.OpenOf(b2.UserId).Any(x => x.Imei == Imei(9)), "a note with a final status closes the follow-up and releases the device");
    }
}
