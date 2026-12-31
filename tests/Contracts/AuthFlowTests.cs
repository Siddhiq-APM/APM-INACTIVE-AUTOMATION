using ApmIa;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

/// <summary>The rules behind the login endpoints: first admin once, generic errors, lockout, password policy, user management limits.</summary>
static class AuthFlowTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 20, 6, 0, 0, TimeSpan.Zero);
    const string Good = "Cedar-Lantern-8841";   // invented

    static (AuthFlow Flow, UserService Users, SessionService Sessions, FollowupDb Db) Make()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "flow-" + Guid.NewGuid().ToString("N")));
        var db = new FollowupDb(Options.Create(new MonitorOptions { DataDirectory = dir }), new TestEnv(dir)); db.Migrate();
        var users = new UserService(db); var sessions = new SessionService(db);
        return (new AuthFlow(users, sessions, new Audit(db)), users, sessions, db);
    }
    static string Err(Outcome o) => (string)o.Body.GetType().GetProperty("error")!.GetValue(o.Body)!;
    static T Prop<T>(object body, string name) => (T)body.GetType().GetProperty(name)!.GetValue(body)!;

    /// <summary>A new person picks their own user name and password on the PC, then waits: no access until an admin approves them with a role.</summary>
    static void Registration()
    {
        var (flow, users, sessions, _) = Make();
        T.Equal(409, flow.Register("asha", "Asha", Good, false, T0).Status, "nobody registers before the first admin exists");
        var root = sessions.Find(flow.Setup("root", "Root", Good, false, T0).Token!, T0)!;
        T.Equal(403, flow.Register("asha", "Asha", Good, remote: true, T0).Status, "never from the remote website");
        T.False(Prop<bool>(flow.State(remote: true).Body, "canRegister"), "the remote sign-in page does not offer it");
        T.True(Prop<bool>(flow.State().Body, "canRegister"), "the PC does");
        T.Equal(400, flow.Register("asha", "Asha", "abc", false, T0).Status, "same password rule");
        var reg = flow.Register("asha", "Asha", Good, false, T0);
        T.Equal(200, reg.Status, "registered"); T.Null(reg.Token, "but not signed in");
        T.Equal(400, flow.Register("ASHA", "Asha 2", Good, false, T0).Status, "a user name is used once");
        var wait = flow.Login("asha", Good, T0);
        T.Equal(403, wait.Status, "no access while waiting"); T.True(Err(wait).Contains("approve"), "and they are told why"); T.Null(wait.Token, "no session");
        T.Equal(401, flow.Login("asha", "not-the-password", T0).Status, "a wrong password learns nothing about the account");
        for (var i = 0; i < 6; i++) flow.Login("asha", Good, T0);
        var id = users.List().Single(u => u.Username == "asha").Id;
        T.True(users.Get(id)!.Pending && !users.Get(id)!.Active, "waiting, not active");
        T.Equal(400, flow.Approve(root, id, "Boss").Status, "the role must be a real one");
        T.Equal(200, flow.Approve(root, id, "Lead").Status, "the admin approves and picks the role");
        var in1 = flow.Login("asha", Good, T0.AddMinutes(1));
        T.Equal(200, in1.Status, "signs in with their own password"); T.False(Prop<bool>(in1.Body, "mustChange"), "no forced change");
        T.Equal(Role.Lead, sessions.Find(in1.Token!, T0.AddMinutes(1))!.Role, "with the given role");
        T.Equal(404, flow.Approve(root, id, "Admin").Status, "approving is only for someone waiting");
        T.Equal(404, flow.Reject(root, id).Status, "an approved person cannot be rejected away");
        flow.Register("spam", "Spam", Good, false, T0);
        var spam = users.List().Single(u => u.Username == "spam").Id;
        T.Equal(200, flow.Reject(root, spam).Status, "rejected"); T.Null(users.Get(spam), "and gone, so the name is free again");
        for (var i = 0; i < UserService.MaxWaiting; i++) flow.Register("w" + i, "W", Good, false, T0);
        T.Equal(400, flow.Register("onemore", "W", Good, false, T0).Status, "the waiting list has a limit");
    }

    /// <summary>A team lead may add and help Support people only; a reset also lifts the lock a forgetful person ran into.</summary>
    static void TeamLead()
    {
        var (flow, users, sessions, _) = Make();
        var boss = users.Get(sessions.Find(flow.Setup("root", "Root", Good, false, T0).Token!, T0)!.UserId)!;
        var lee = users.Create("lee", "Lee", Role.Lead, Good);
        var lead = new Session(lee.Id, "lee", "Lee", Role.Lead, false);

        var made = flow.CreateUser(lead, "ravi", "Ravi", "Support");
        T.Equal(200, made.Status, "a lead creates a Support person");
        foreach (var role in new[] { "Lead", "Admin" }) T.Equal(403, flow.CreateUser(lead, "x" + role, "X", role).Status, "a lead cannot create " + role);
        T.Equal(2, users.List().Count(u => u.Role != Role.Support), "and nothing was made");

        var ravi = users.List().Single(u => u.Username == "ravi");
        for (var i = 0; i < 5; i++) flow.Login("ravi", "forgot-" + i, T0.AddSeconds(i));
        T.Equal(429, flow.Login("ravi", Prop<string>(made.Body, "oneTimePassword"), T0.AddMinutes(1)).Status, "locked after forgetting");
        var reset = flow.ResetUser(lead, ravi.Id);
        T.Equal(200, reset.Status, "a lead resets a Support person");
        var in1 = flow.Login("ravi", Prop<string>(reset.Body, "oneTimePassword"), T0.AddMinutes(1));
        T.Equal(200, in1.Status, "the reset lifts the lock"); T.True(Prop<bool>(in1.Body, "mustChange"), "and they choose their own");
        foreach (var id in new[] { boss.Id, lee.Id }) T.Equal(403, flow.ResetUser(lead, id).Status, "a lead cannot reset a lead or an admin");
        T.Equal(200, flow.Login("root", Good, T0.AddMinutes(2)).Status, "whose password is untouched");

        flow.Register("asha", "Asha", Good, false, T0);
        var asha = users.List().Single(u => u.Username == "asha").Id;
        T.Equal(403, flow.Approve(lead, asha, "Lead").Status, "a lead approves as Support only");
        T.Equal(200, flow.Approve(lead, asha, "Support").Status, "approved");
        flow.Register("spam", "Spam", Good, false, T0);
        T.Equal(200, flow.Reject(lead, users.List().Single(u => u.Username == "spam").Id).Status, "a lead rejects a request");
        SqliteConnection.ClearAllPools();
    }

    public static void Run()
    {
        TeamLead();
        Registration();
        var (flow, users, sessions, db) = Make();

        // state and first-admin setup
        T.True(Prop<bool>(flow.State().Body, "setupNeeded"), "setup is needed on an empty database");
        T.True(Version.TryParse(Prop<string>(flow.State().Body, "version"), out _), "the sign-in screen can show the version");
        T.Equal(400, flow.Setup("root", "Root", "short", false, T0).Status, "setup_password_policy: too short");
        T.True(AuthFlow.PasswordOk("root", "abcdef") && !AuthFlow.PasswordOk("root", "abcde") && !AuthFlow.PasswordOk("abcdef", "ABCDEF"), "the minimum is 6 characters, and never the user name");
        T.Equal(400, flow.Setup("rootrootroot", "Root", "rootrootroot", false, T0).Status, "setup_password_policy: same as the user name");
        T.Equal(403, flow.Setup("root", "Root", Good, remote: true, T0).Status, "setup_refused_when_remote");
        var first = flow.Setup("root", "Root", Good, false, T0);
        T.Equal(200, first.Status, "setup creates the first admin"); T.NotNull(first.Token, "and logs them in");
        T.Equal(Role.Admin, sessions.Find(first.Token!, T0)!.Role, "as admin");
        T.False(sessions.Find(first.Token!, T0)!.MustChange, "who chose their own password");
        T.Equal(409, flow.Setup("again", "Again", Good, false, T0).Status, "setup_works_once_then_409");
        T.False(Prop<bool>(flow.State().Body, "setupNeeded"), "setup no longer needed");

        // login: generic errors, lockout, cookie token
        var ok = flow.Login("ROOT", Good, T0);
        T.Equal(200, ok.Status, "login works, any case"); T.NotNull(ok.Token, "returns a token for the cookie");
        T.Equal("Admin", Prop<string>(ok.Body, "role"), "returns the role");
        var wrongPw = flow.Login("root", "nope-nope-nope", T0.AddSeconds(1)); var noUser = flow.Login("ghost", "nope-nope-nope", T0.AddSeconds(1));
        T.Equal(401, wrongPw.Status, "wrong password is 401"); T.Equal(401, noUser.Status, "unknown user is 401");
        T.Equal(Err(wrongPw), Err(noUser), "login_error_is_generic: same text for both");
        T.True(wrongPw.Token is null, "no token on failure");
        for (var i = 0; i < 4; i++) flow.Login("root", "bad-" + i, T0.AddSeconds(2 + i));
        T.Equal(429, flow.Login("root", Good, T0.AddMinutes(1)).Status, "locked after five failures: 429 even with the right password");
        T.Equal(200, flow.Login("root", Good, T0.AddMinutes(20)).Status, "and open again after 15 minutes");

        // logout
        var tok = flow.Login("root", Good, T0.AddMinutes(21)).Token!;
        flow.Logout(tok); T.Null(sessions.Find(tok, T0.AddMinutes(22)), "logout ends the session");

        // user management: admin only is enforced by the guard; the limits are enforced here
        var admin = sessions.Find(flow.Login("root", Good, T0.AddMinutes(23)).Token!, T0.AddMinutes(23))!;
        var made = flow.CreateUser(admin, "ravi", "Ravi", "Support");
        T.Equal(200, made.Status, "an admin creates a user");
        var once = Prop<string>(made.Body, "oneTimePassword");
        T.Equal(8, once.Length, "a one-time password is generated, short enough to read out");
        T.False(db.Setting("x", "").Contains(once), "(sanity)");
        T.True(flow.Login("ravi", once, T0.AddMinutes(24)).Status == 200 && Prop<bool>(flow.Login("ravi", once, T0.AddMinutes(24)).Body, "mustChange"), "the one-time password works and forces a change");
        T.Equal(400, flow.CreateUser(admin, "ravi", "Dup", "Support").Status, "a duplicate name is refused");
        T.Equal(400, flow.CreateUser(admin, "bad", "Bad", "Emperor").Status, "an unknown role is refused");
        var ravi = users.List().First(u => u.Username == "ravi");
        var reset = flow.ResetUser(admin, ravi.Id);
        T.Equal(200, reset.Status, "an admin resets a password");
        T.True(Prop<string>(reset.Body, "oneTimePassword") != once, "with a new one-time password");
        T.Equal(404, flow.ResetUser(admin, 9999).Status, "reset of a missing user is 404");
        T.Equal(400, flow.DeactivateUser(admin, admin.UserId).Status, "you cannot deactivate yourself");
        var other = users.Create("olga", "Olga", Role.Admin, Good);
        T.Equal(200, flow.DeactivateUser(admin, other.Id).Status, "another admin can be deactivated while one remains");
        users.Deactivate(users.List().First(u => u.Username == "ravi").Id);
        var onlyAdmin = users.List().Count(u => u.Role == Role.Admin && u.Active);
        T.Equal(1, onlyAdmin, "one active admin left");
        var ghost = users.Create("zed", "Zed", Role.Admin, Good);
        flow.DeactivateUser(admin, ghost.Id);
        var asZed = new Session(ghost.Id, "zed", "Zed", Role.Admin, false);
        T.Equal(400, flow.DeactivateUser(asZed, admin.UserId).Status, "the last active admin cannot be deactivated");

        // password change needs the current password and the policy
        var sup = users.Create("sia", "Sia", Role.Support, Good); users.ChangePassword(sup.Id, Good);
        var s1 = sessions.Find(flow.Login("sia", Good, T0.AddHours(1)).Token!, T0.AddHours(1))!;
        T.Equal(401, flow.ChangePassword(s1, "wrong-current", "Brand-New-Pass-77", T0.AddHours(1)).Status, "the current password must be right");
        T.Equal(400, flow.ChangePassword(s1, Good, "short", T0.AddHours(1)).Status, "the policy applies to the new one");
        T.Equal(200, flow.ChangePassword(s1, Good, "Brand-New-Pass-77", T0.AddHours(1)).Status, "a good change works");
        T.Equal(200, flow.Login("sia", "Brand-New-Pass-77", T0.AddHours(2)).Status, "and the new password logs in");
        T.Equal("sia", Prop<string>(flow.Me(s1).Body, "username"), "me returns the signed-in user");
        SqliteConnection.ClearAllPools();
    }
}
