using ApmIa;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

/// <summary>Rules 3 and 4: hand-over keeps work moving, a deactivated person's work is never left behind.</summary>
static class HandoverTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 20, 6, 0, 0, TimeSpan.Zero);
    static string Imei(int i) => "8600000000" + i.ToString("D5");

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "hand-" + Guid.NewGuid().ToString("N")));
        var db = new FollowupDb(Options.Create(new MonitorOptions { DataDirectory = dir }), new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(Options.Create(new MonitorOptions { DataDirectory = dir }), new TestEnv(dir));
        await store.InitializeAsync(default);
        await store.UpdateAsync(s => { for (var i = 0; i < 20; i++) { s.Devices.Add(new Device(Imei(i), "V", T0)); s.Categories[Imei(i)] = new() { ["B4"] = new("B4", T0.AddMinutes(i), "") }; } return 0; }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var svc = new AssignmentService(db, store, alerts);
        var sessions = new SessionService(db); var flow = new AuthFlow(users, sessions, new Audit(db));
        Session S(string name, Role r) { var u = users.Create(name, name, r, "Alpha-Bravo-1234"); users.ChangePassword(u.Id, "Alpha-Bravo-1234"); return new Session(u.Id, name, name, r, false); }
        var lead = S("lena", Role.Lead); var admin = S("ann", Role.Admin); var a = S("sam", Role.Support); var b = S("sid", Role.Support); var c = S("sue", Role.Support);

        svc.Claim(a, "B4", 6, T0);                      // a holds devices 0..5
        svc.Claim(b, "B4", 2, T0);                      // b holds 6..7
        // hand over: own work only, with a reason
        var other = false; try { svc.HandOver(b, Imei(0), c.UserId, "going home", T0); } catch (ForbiddenException) { other = true; }
        T.True(other, "support_hands_over_own_only: b cannot hand over a's device");
        var noReason = false; try { svc.HandOver(a, Imei(0), b.UserId, "  ", T0); } catch (ClaimRefused) { noReason = true; }
        T.True(noReason, "handover_needs_reason");
        users.Create("gone", "Gone", Role.Support, "Alpha-Bravo-1234"); var goneId = users.List().First(u => u.Username == "gone").Id; users.Deactivate(goneId);
        var toInactive = false; try { svc.HandOver(a, Imei(0), goneId, "x", T0); } catch (ClaimRefused) { toInactive = true; }
        T.True(toInactive, "cannot_hand_to_inactive_user");
        var toSelf = false; try { svc.HandOver(a, Imei(0), a.UserId, "x", T0); } catch (ClaimRefused) { toSelf = true; }
        T.True(toSelf, "and not to yourself");
        var unassigned = false; try { svc.HandOver(a, Imei(15), b.UserId, "x", T0); } catch (ClaimRefused) { unassigned = true; }
        T.True(unassigned, "a device nobody holds cannot be handed over");

        svc.HandOver(a, Imei(0), b.UserId, "end of shift", T0);
        T.Equal(b.UserId, svc.OpenFor(Imei(0))!.AssigneeId, "the receiver holds it now");
        T.Equal("handover", svc.OpenFor(Imei(0))!.Mode, "recorded as a hand-over");
        T.True(alerts.For(b.UserId, true).Any(x => x.Kind == AlertKind.HandOver && x.Imei == Imei(0) && x.Subject.Contains("end of shift")), "the receiver is told, with the reason");
        T.True(alerts.For(lead.UserId, true).Any(x => x.Kind == AlertKind.HandOver), "receiver_lead_admin_alerted: lead");
        T.True(alerts.For(admin.UserId, true).Any(x => x.Kind == AlertKind.HandOver), "receiver_lead_admin_alerted: admin");
        T.False(alerts.For(a.UserId, true).Any(x => x.Kind == AlertKind.HandOver), "not the sender");
        svc.HandOver(lead, Imei(1), c.UserId, "balancing", T0);
        T.Equal(c.UserId, svc.OpenFor(Imei(1))!.AssigneeId, "a lead may hand over anyone's device");

        // alerts are private
        var mine = alerts.For(b.UserId, true).First();
        alerts.MarkRead(c.UserId, mine.Id);
        T.True(alerts.For(b.UserId, true).Any(x => x.Id == mine.Id), "alerts_readable_by_owner_only: someone else cannot mark it read");
        alerts.MarkRead(b.UserId, mine.Id);
        T.False(alerts.For(b.UserId, true).Any(x => x.Id == mine.Id), "the owner can");
        T.True(alerts.For(b.UserId, false).Any(x => x.Id == mine.Id && x.ReadAt is not null), "and it stays in the full list, marked read");

        // deactivation moves the work (through the same route the admin uses)
        T.Equal(0, svc.OpenFor(Imei(15)) is null ? 0 : 1, "(sanity) pool device still free");
        var held = Enumerable.Range(0, 20).Count(i => svc.OpenFor(Imei(i))?.AssigneeId == b.UserId);
        T.True(held >= 2, "b holds work: " + held);
        var moved = flow.DeactivateUser(admin, b.UserId, id => svc.MoveOpenWork(admin, id, c.UserId, T0));
        T.Equal(200, moved.Status, "deactivate with a receiver");
        T.Equal(0, Enumerable.Range(0, 20).Count(i => svc.OpenFor(Imei(i))?.AssigneeId == b.UserId), "deactivate_moves_all_open_work: nothing left with b");
        T.Equal(held, Enumerable.Range(0, 20).Count(i => svc.OpenFor(Imei(i))?.AssigneeId == c.UserId) - 1, "all of it went to c (c also had one of its own)");
        T.True(alerts.For(c.UserId, true).Any(x => x.Subject.Contains("moved to you")), "the receiver is told");
        T.True(alerts.For(lead.UserId, true).Any(x => x.Subject.Contains("deactivated")), "leads and admins are told");
        T.Null(users.Authenticate("sid", "Alpha-Bravo-1234", T0), "b can no longer sign in");

        var toGone = false; try { svc.MoveOpenWork(admin, a.UserId, goneId, T0); } catch (ClaimRefused) { toGone = true; }
        T.True(toGone, "work cannot be moved to an inactive person");
        var notAdmin = false; try { svc.MoveOpenWork(lead, a.UserId, c.UserId, T0); } catch (ForbiddenException) { notAdmin = true; }
        T.True(notAdmin, "only an admin moves a deactivated person's work");

        var aHeld = Enumerable.Range(0, 20).Count(i => svc.OpenFor(Imei(i))?.AssigneeId == a.UserId);
        var poolBefore = svc.Unassigned("B4", 100).Count;
        T.Equal(200, flow.DeactivateUser(admin, a.UserId, id => svc.MoveOpenWork(admin, id, null, T0)).Status, "deactivate with no receiver");
        T.Equal(poolBefore + aHeld, svc.Unassigned("B4", 100).Count, "deactivate_without_target_returns_to_pool: all of a's devices are free again");
        SqliteConnection.ClearAllPools();
    }
}
