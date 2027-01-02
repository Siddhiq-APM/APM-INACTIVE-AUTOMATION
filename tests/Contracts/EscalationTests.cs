using ApmIa;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

/// <summary>Raising a device to a named person in the app and getting an answer back (rule 11; call 4).</summary>
static class EscalationTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
    const string D = "860000000000001";

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "es-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        await store.UpdateAsync(s => { s.Devices.Add(new Device(D, "V", T0)); s.Categories[D] = new() { ["B4"] = new("B4", T0, "") }; return 0; }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        var sop = new SopService(db); sop.EnsureSeed();
        var svc = new FollowupService(db, assign, sop, alerts, store);
        var esc = new EscalationService(db, alerts, svc);
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var a = U("sam", Role.Support); var tech = U("tara", Role.Support); var other = U("omar", Role.Support); var lead = U("lena", Role.Lead); var admin = U("ann", Role.Admin);
        assign.Claim(a, "B4", 1, T0);
        var f = svc.Open(a, D, T0);

        var bad = false; try { esc.Raise(a, D, tech.UserId, "gossip", "x", T0); } catch (ClaimRefused) { bad = true; }
        T.True(bad, "the cause must be on the list");
        var gone = users.Create("gone", "gone", Role.Support, "Alpha-Bravo-1234"); users.Deactivate(gone.Id);
        var inactive = false; try { esc.Raise(a, D, gone.Id, "technical", "x", T0); } catch (ClaimRefused) { inactive = true; }
        T.True(inactive, "cannot_escalate_to_inactive_user");
        var noText = false; try { esc.Raise(a, D, tech.UserId, "technical", " ", T0); } catch (ClaimRefused) { noText = true; }
        T.True(noText, "a message is required");

        var id = esc.Raise(a, D, tech.UserId, "technical", "no TCP connection since Monday", T0.AddMinutes(1));
        T.True(alerts.For(tech.UserId, true).Any(x => x.Kind == AlertKind.Escalation && x.Imei == D && x.Subject.Contains("sam")), "receiver_alerted");
        T.False(alerts.For(a.UserId, true).Any(x => x.Kind == AlertKind.Escalation), "the raiser is not alerted about their own raising");

        // who sees it
        T.Equal(1, esc.Open(a).Count, "open_visible_to_the_right_people_only: raiser");
        T.Equal(1, esc.Open(tech).Count, "receiver"); T.Equal(1, esc.Open(lead).Count, "lead"); T.Equal(1, esc.Open(admin).Count, "admin");
        T.Equal(0, esc.Open(other).Count, "nobody else");

        // who may answer
        var denied = false; try { esc.Answer(other, id, "fixed", T0.AddMinutes(5)); } catch (ForbiddenException) { denied = true; }
        T.True(denied, "only_receiver_lead_admin_answer: a stranger cannot");
        var raiserDenied = false; try { esc.Answer(a, id, "fixed", T0.AddMinutes(5)); } catch (ForbiddenException) { raiserDenied = true; }
        T.True(raiserDenied, "nor can the raiser answer their own");
        var empty = false; try { esc.Answer(tech, id, "  ", T0.AddMinutes(5)); } catch (ClaimRefused) { empty = true; }
        T.True(empty, "an answer needs text");
        esc.Answer(tech, id, "listener restarted, device is sending again", T0.AddMinutes(6));
        T.True(alerts.For(a.UserId, true).Any(x => x.Kind == AlertKind.Answer && x.Subject.Contains("fixed")), "answer_appears_in_device_history_and_alerts_raiser: raiser alerted");
        T.True(svc.Entries(f.Id).Any(e => e.Entry.Remarks!.Contains("listener restarted") && e.ByName == "tara"), "the answer is an entry on the device, by the answerer");
        T.True(svc.History(D).Any(h => h.Action == "escalation.answer"), "and in the device history");
        T.Equal(0, esc.Open(a).Count, "an answered one is no longer open");
        var twice = false; try { esc.Answer(lead, id, "again", T0.AddMinutes(7)); } catch (ClaimRefused) { twice = true; }
        T.True(twice, "answered once only");

        // a lead may answer for someone else
        var id2 = esc.Raise(a, D, tech.UserId, "dealer", "needs a visit", T0.AddMinutes(10));
        esc.Answer(lead, id2, "dealer informed", T0.AddMinutes(11));
        T.Equal(0, esc.Open(admin).Count, "closed");

        // help from someone without an account: recorded by the owner as a note
        esc.RecordOutside(a, f.Id, "SIM vendor", "plan was expired, renewed", T0.AddMinutes(20));
        T.True(svc.Entries(f.Id).Any(e => e.Entry.Remarks!.Contains("SIM vendor") && e.Entry.Remarks.Contains("renewed")), "outside_answer_recorded");
        var notOwner = false; try { esc.RecordOutside(other, f.Id, "x", "y", T0); } catch (ForbiddenException) { notOwner = true; }
        T.True(notOwner, "only the owner (or a lead or admin) records it");
        // after a hand-over the new holder can ask for help, the old one no longer can
        assign.HandOver(a, D, other.UserId, "end of shift", T0.AddMinutes(15));
        T.True(esc.Raise(other, D, tech.UserId, "other", "taking over", T0.AddMinutes(16)) > 0, "the new holder can escalate");
        var oldOwner = false; try { esc.Raise(a, D, tech.UserId, "other", "no longer mine", T0.AddMinutes(17)); } catch (ForbiddenException) { oldOwner = true; }
        T.True(oldOwner, "the previous holder cannot");

        // ---- replies keep a request open, both sides are told, and it is all kept ----
        var id3 = esc.Raise(other, D, tech.UserId, "technical", "fota error", T0.AddMinutes(30));
        int Unread(Session s, string kind) => alerts.For(s.UserId, true).Count(x => x.Kind == kind);
        var before = Unread(other, AlertKind.Answer);
        esc.Reply(tech, id3, "send 1.6.2 first", T0.AddMinutes(31));
        T.Equal(before + 1, Unread(other, AlertKind.Answer), "the asker is told of a reply");
        var told = Unread(tech, AlertKind.Escalation);
        esc.Reply(other, id3, "sent, still failing", T0.AddMinutes(32));
        T.Equal(told + 1, Unread(tech, AlertKind.Escalation), "and the helper of the asker's reply");
        T.True(esc.Open(tech).Any(x => x.Id == id3), "a reply keeps it open");
        var stranger = false; try { esc.Reply(a, id3, "x", T0); } catch (ForbiddenException) { stranger = true; }
        T.True(stranger, "a stranger cannot reply");
        var item = esc.History(other).Single(x => x.Request.Id == id3);
        T.Equal("send 1.6.2 first|sent, still failing", string.Join('|', item.Replies.Select(r => r.Text)), "replies in order");
        T.True(item.Ended is null && esc.History(a).All(x => x.Request.Id != id3) && esc.History(lead).Any(x => x.Request.Id == id3), "who sees the history");
        esc.Answer(tech, id3, "fixed with 1.6.2", T0.AddMinutes(33));
        var done = esc.History(other).Single(x => x.Request.Id == id3);
        T.True(done.Ended == "fixed" && done.EndedBy == "tara" && done.Result == "fixed with 1.6.2", "marked fixed and kept");
        var late = false; try { esc.Reply(tech, id3, "more", T0.AddMinutes(34)); } catch (ClaimRefused) { late = true; }
        T.True(late, "no reply after it ended");

        // ---- closing the follow-up for good ends its request; closing only until a next date does not ----
        var id4 = esc.Raise(other, D, tech.UserId, "technical", "still there?", T0.AddMinutes(40));
        var open4 = svc.Get(D).Open!.Id;
        svc.Close(other, open4, "Unable to Contact", new DateOnly(2026, 12, 25), null, T0.AddMinutes(41));
        T.True(esc.Open(tech).Any(x => x.Id == id4), "waiting for a next date keeps the request");
        svc.Open(other, D, T0.AddDays(4));
        var heard = Unread(other, AlertKind.Answer);
        svc.Close(lead, svc.Get(D).Open!.Id, "Device Untagged", null, null, T0.AddDays(4).AddMinutes(1));
        T.False(esc.Open(tech).Any(x => x.Id == id4), "closing for good ends it");
        T.True(esc.History(tech).Single(x => x.Request.Id == id4).Ended == "closed" && Unread(other, AlertKind.Answer) == heard + 2, "and the asker is told about each of their two open requests");

        SqliteConnection.ClearAllPools();
    }
}
