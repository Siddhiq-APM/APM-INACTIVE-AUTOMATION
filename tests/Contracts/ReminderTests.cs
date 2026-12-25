using ApmIa;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

/// <summary>Leaving a device unfinished: a reason, a reminder, and a late alert to the lead (rule 8).</summary>
static class ReminderTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
    static string Imei(int i) => "8600000000" + i.ToString("D5");

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "rm-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        await store.UpdateAsync(s => { for (var i = 0; i < 5; i++) { s.Devices.Add(new Device(Imei(i), "V", T0)); s.Categories[Imei(i)] = new() { ["B4"] = new("B4", T0, "") }; } return 0; }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        var sop = new SopService(db); sop.EnsureSeed();
        var svc = new FollowupService(db, assign, sop, alerts, store);
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var lead = U("lena", Role.Lead); var a = U("sam", Role.Support);
        assign.Claim(a, "B4", 3, T0);
        var f0 = svc.Open(a, Imei(0), T0);

        // leaving needs a reason and a sensible time
        foreach (var (reason, at) in new (string, DateTimeOffset)[] { ("", T0.AddMinutes(15)), ("  ", T0.AddMinutes(15)), ("dealer busy", T0), ("dealer busy", T0.AddMinutes(-5)), ("dealer busy", T0.AddDays(8)) })
        {
            var refused = false; try { svc.Leave(a, f0.Id, reason, at, T0); } catch (ClaimRefused) { refused = true; }
            T.True(refused, "leave_needs_reason_and_time: " + reason + " " + at);
        }
        var lonely = false; try { svc.Leave(U("sid", Role.Support), f0.Id, "x", T0.AddMinutes(15), T0); } catch (ForbiddenException) { lonely = true; }
        T.True(lonely, "only the owner can leave a follow-up");

        // another device while this one has unticked steps: only through Leave
        var blocked = false; try { svc.Open(a, Imei(1), T0); } catch (ClaimRefused e) { blocked = e.Message.Contains("Leave"); }
        T.True(blocked, "open_other_device_requires_leave_first");
        T.Equal(f0.Id, svc.Open(a, Imei(0), T0).Id, "opening the same device again is fine");
        svc.Leave(a, f0.Id, "dealer will call back", T0.AddMinutes(15), T0);
        var f1 = svc.Open(a, Imei(1), T0.AddMinutes(1));
        T.True(f1.Id != f0.Id, "after leaving, another device opens");

        // reminders: nothing before due, one alert when due, never repeated
        var rem = new ReminderService(db, alerts, users);
        await rem.TickAsync(T0.AddMinutes(14));
        T.Equal(0, alerts.For(a.UserId, false).Count(x => x.Kind == AlertKind.Reminder), "reminder_fires_once_when_due: not yet");
        await rem.TickAsync(T0.AddMinutes(15));
        var due = alerts.For(a.UserId, false).Where(x => x.Kind == AlertKind.Reminder).ToList();
        T.Equal(1, due.Count, "fires when due"); T.Equal(Imei(0), due[0].Imei, "for that device"); T.True(due[0].Subject.Contains("dealer will call back"), "with the reason");
        await rem.TickAsync(T0.AddMinutes(20)); await rem.TickAsync(T0.AddMinutes(25));
        T.Equal(1, alerts.For(a.UserId, false).Count(x => x.Kind == AlertKind.Reminder), "no repeat");
        T.Equal(0, alerts.For(lead.UserId, false).Count(x => x.Kind == AlertKind.Late), "not late yet");

        // late: more than 2 hours after due, the lead is told once
        await rem.TickAsync(T0.AddMinutes(15).AddHours(2));
        T.Equal(0, alerts.For(lead.UserId, false).Count(x => x.Kind == AlertKind.Late), "exactly 2 hours is not yet late");
        await rem.TickAsync(T0.AddMinutes(15).AddHours(2).AddSeconds(1));
        var late = alerts.For(lead.UserId, false).Where(x => x.Kind == AlertKind.Late).ToList();
        T.Equal(1, late.Count, "late_two_hours_alerts_lead_once");
        T.True(late[0].Subject.Contains("sam"), "names the owner");
        await rem.TickAsync(T0.AddDays(1));
        T.Equal(1, alerts.For(lead.UserId, false).Count(x => x.Kind == AlertKind.Late), "once only");
        T.Equal(0, alerts.For(a.UserId, false).Count(x => x.Kind == AlertKind.Late), "the owner is not sent the lead's alert");
        {
            var n = DateTimeOffset.UtcNow; Alert A(long id, string kind) => new(id, 1, kind, "x", null, n, null, null);
            var mix = new[] { A(1, AlertKind.Claim), A(2, AlertKind.Late), A(3, AlertKind.Stopped), A(4, AlertKind.Stopped), A(5, AlertKind.Assigned) };
            T.False(AlertService.ForRole(mix, Role.Support).Any(x => x.Kind is AlertKind.Claim or AlertKind.Late), "support sees no team alerts");
            T.True(AlertService.ForRole(mix, Role.Support).Any(x => x.Id == 4) && AlertService.ForRole(mix, Role.Support).All(x => x.Id != 3), "only the newest stopped notice");
            T.Equal(2, AlertService.ForRole(mix, Role.Support).Count(x => x.Kind is AlertKind.Stopped or AlertKind.Assigned), "support keeps the newest stopped and the assigned");
            T.Equal(4, AlertService.ForRole(mix, Role.Lead).Count(), "a lead sees the team alerts too");
        }

        // survives a restart: a new service over the same database fires what was pending and repeats nothing
        svc.Leave(a, f1.Id, "waiting for customer", T0.AddMinutes(61), T0.AddMinutes(1));
        var db2 = new FollowupDb(opts, new TestEnv(dir)); db2.Migrate();
        var rem2 = new ReminderService(db2, new AlertService(db2), new UserService(db2));
        await rem2.TickAsync(T0.AddMinutes(61));
        T.Equal(1, alerts.For(a.UserId, false).Count(x => x.Kind == AlertKind.Reminder && x.Imei == Imei(1)), "reminders_survive_restart: fires after a restart");
        await rem.TickAsync(T0.AddMinutes(62)); await rem2.TickAsync(T0.AddMinutes(63));
        T.Equal(1, alerts.For(a.UserId, false).Count(x => x.Kind == AlertKind.Reminder && x.Imei == Imei(1)), "and does not repeat");
        T.Equal(1, alerts.For(a.UserId, false).Count(x => x.Kind == AlertKind.Reminder && x.Imei == Imei(0)), "the earlier one was not repeated either");

        // a reminder at 00:00 IST is due at that instant, not a minute before
        var f2 = svc.Open(a, Imei(2), T0.AddMinutes(70));
        var midnight = new DateTimeOffset(2026, 12, 21, 18, 30, 0, TimeSpan.Zero); // 00:00 IST on the 22nd
        svc.Leave(a, f2.Id, "customer travelling", midnight, T0.AddMinutes(71));
        await rem.TickAsync(midnight.AddSeconds(-1));
        T.Equal(0, alerts.For(a.UserId, false).Count(x => x.Kind == AlertKind.Reminder && x.Imei == Imei(2)), "ist_midnight_reminder: not before 00:00 IST");
        await rem.TickAsync(midnight);
        T.Equal(1, alerts.For(a.UserId, false).Count(x => x.Kind == AlertKind.Reminder && x.Imei == Imei(2)), "ist_midnight_reminder: at 00:00 IST");

        // resuming closes the pause, and a resumed pause never alerts
        var later = midnight.AddHours(10);
        svc.Leave(a, f2.Id, "again", later.AddHours(3), later);
        var pauses = svc.Pauses(f2.Id);
        T.True(pauses.Count == 2 && pauses[0].ResumedAt is not null && pauses[1].ResumedAt is null, "a new leave closes the earlier pause");
        svc.Open(a, Imei(2), later.AddHours(1));
        T.True(svc.Pauses(f2.Id).All(x => x.ResumedAt is not null), "resuming_closes_the_pause");
        await rem.TickAsync(later.AddHours(5));
        T.Equal(1, alerts.For(a.UserId, false).Count(x => x.Kind == AlertKind.Reminder && x.Imei == Imei(2)), "no reminder for a resumed pause");
        SqliteConnection.ClearAllPools();
        {
            var dbL = new FollowupDb(Microsoft.Extensions.Options.Options.Create(new MonitorOptions { DataDirectory = Path.Combine(Path.GetTempPath(), "apmia-" + Guid.NewGuid().ToString("N")) }), new TestEnv(Path.GetTempPath())); dbL.Migrate();
            var uL = new UserService(dbL); var aL = new AlertService(dbL);
            var (s1, l1, a1) = (uL.Create("s", "s", Role.Support, "Alpha-Bravo-1234").Id, uL.Create("l", "l", Role.Lead, "Alpha-Bravo-1234").Id, uL.Create("a", "a", Role.Admin, "Alpha-Bravo-1234").Id);
            aL.TnLoggedOut(uL.List(), 2); aL.TnLoggedOut(uL.List(), 2);
            T.Equal(1, aL.For(l1, true).Count(x => x.Kind == AlertKind.TnLogin && x.Subject.Contains("worker 3")), "a lead is told which worker, once while unread");
            T.Equal(1, aL.For(a1, true).Count, "so is an admin"); T.Equal(0, aL.For(s1, true).Count, "a Support user is not");
        }
        T.Equal("Device 861329081190358 is due for follow-up today.", AlertService.FullImei("Device 190358 is due for follow-up today.", "861329081190358"), "an old alert that names the last digits shows the whole IMEI");
        T.Equal("Device 861329081190358 is due", AlertService.FullImei("Device 861329081190358 is due", "861329081190358"), "a full IMEI is left alone");
    }
}
