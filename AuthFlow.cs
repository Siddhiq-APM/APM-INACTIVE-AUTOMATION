using System.Security.Cryptography;

namespace ApmIa;

/// <summary>An HTTP-shaped answer without HTTP: status, JSON body, and (login/setup only) the raw session token for the cookie.</summary>
public sealed record Outcome(int Status, object Body, string? Token = null);

/// <summary>What the login endpoints do, kept apart from routing so the rules can be tested directly (follow-up spec rules 14 and 15).</summary>
public sealed class AuthFlow(UserService users, SessionService sessions, Audit audit)
{
    static readonly object SetupLock = new();
    const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZabcdefghjkmnpqrstuvwxyz23456789"; // no 0/O, 1/l/I: read aloud or typed from paper
    const string WrongLogin = "Wrong user name or password.";

    public static bool PasswordOk(string username, string? password) =>
        password is { Length: >= 6 } && !password.Equals(username.Trim(), StringComparison.OrdinalIgnoreCase);
    static Outcome Bad(string message, int status = 400) => new(status, new { error = message });
    const string PolicyText = "Use at least 6 characters, and not the user name.";

    static readonly string? Version = typeof(AuthFlow).Assembly.GetName().Version?.ToString(3);

    public Outcome State(bool remote = false) => new(200, new { setupNeeded = !users.AnyAdmin(), canRegister = !remote, version = Version });

    /// <summary>Asked for on the monitoring PC only; the account does nothing until an admin approves it.</summary>
    public Outcome Register(string username, string displayName, string password, bool remote, DateTimeOffset now)
    {
        if (remote) return Bad("New accounts are made in the app on the monitoring PC.", 403);
        if (!users.AnyAdmin()) return Bad("Create the first admin first.", 409);
        if (!PasswordOk(username, password)) return Bad(PolicyText);
        try { users.Register(username, displayName, password); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return Bad(e.Message); }
        audit.Write(null, "user.register", null, username.Trim(), now);
        return new(200, new { waiting = true });
    }

    // The guard lets leads in; what a lead may touch is decided here, so a lead can never make or take over a lead or admin.
    static bool Beyond(Session by, Role role) => by.Role != Role.Admin && role != Role.Support;
    static Outcome SupportOnly() => Bad("Team leads manage Support accounts only. Ask an admin.", 403);

    public Outcome Approve(Session by, long id, string roleText)
    {
        var role = Enum.GetNames<Role>().FirstOrDefault(n => n.Equals(roleText, StringComparison.OrdinalIgnoreCase));
        if (role is null) return Bad("Role must be Support, Lead or Admin.");
        if (Beyond(by, Enum.Parse<Role>(role))) return SupportOnly();
        if (!users.Approve(id, Enum.Parse<Role>(role))) return Bad("That account is not waiting for approval.", 404);
        audit.Write(by.UserId, "user.approve", null, $"user {id} {role}");
        return new(200, new { id, role });
    }

    public Outcome Reject(Session by, long id)
    {
        if (!users.Reject(id)) return Bad("That account is not waiting for approval.", 404);
        audit.Write(by.UserId, "user.reject", null, $"user {id}");
        return new(200, new { id });
    }

    /// <summary>The very first admin. Refused from the relay, and once any admin exists.</summary>
    public Outcome Setup(string username, string displayName, string password, bool remote, DateTimeOffset now)
    {
        if (remote) return Bad("First-time setup is done on the monitoring PC itself.", 403);
        if (!PasswordOk(username, password)) return Bad(PolicyText);
        lock (SetupLock)
        {
            if (users.AnyAdmin()) return Bad("Setup is already done.", 409);
            User admin;
            try { admin = users.Create(username, displayName, Role.Admin, password); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return Bad(e.Message); }
            users.ChangePassword(admin.Id, password); // they chose it themselves, so nothing to change
            audit.Write(admin.Id, "setup", null, "first admin");
            return Signed(admin.Id, now);
        }
    }

    Outcome Signed(long userId, DateTimeOffset now)
    {
        var u = users.Get(userId)!;
        return new(200, new { username = u.Username, role = u.Role.ToString(), displayName = u.DisplayName, mustChange = u.MustChange }, sessions.Start(userId, now));
    }

    public Outcome Login(string username, string password, DateTimeOffset now)
    {
        if (users.IsLocked(username, now)) return Bad("Too many wrong attempts. Try again in 15 minutes.", 429);
        if (users.IsWaiting(username, password)) return Bad("Your account is waiting for an admin to approve it.", 403);
        var user = users.Authenticate(username, password, now);
        if (user is null) return Bad(WrongLogin, 401); // the same words for an unknown name and a wrong password
        audit.Write(user.Id, "login", null, null, now);
        return Signed(user.Id, now);
    }

    public void Logout(string token)
    {
        var now = DateTimeOffset.UtcNow;
        if (sessions.Find(token, now) is { } s) audit.Write(s.UserId, "logout", null, null, now); // the follow-up report uses it as the sign-out time
        sessions.End(token);
    }

    public Outcome Me(Session s) => new(200, new { username = s.Username, role = s.Role.ToString(), displayName = s.DisplayName, mustChange = s.MustChange, grants = s.Grants.Split(',', StringSplitOptions.RemoveEmptyEntries), version = Version });

    public Outcome ChangePassword(Session s, string current, string next, DateTimeOffset now)
    {
        if (users.Authenticate(s.Username, current, now) is null) return Bad("The current password is not right.", 401);
        if (!PasswordOk(s.Username, next)) return Bad(PolicyText);
        users.ChangePassword(s.UserId, next);
        return new(200, new { changed = true });
    }

    public Outcome List() => new(200, users.List().Select(u => new { id = u.Id, username = u.Username, displayName = u.DisplayName, role = u.Role.ToString(), active = u.Active, mustChange = u.MustChange, pending = u.Pending, grants = u.Grants.Split(',', StringSplitOptions.RemoveEmptyEntries) }).ToList());

    // Short enough to read out: it must be changed at first sign-in, and five wrong tries lock the name.
    static string OneTime() => RandomNumberGenerator.GetString(Alphabet, 8);

    public Outcome CreateUser(Session by, string username, string displayName, string roleText)
    {
        var role = Enum.GetNames<Role>().FirstOrDefault(n => n.Equals(roleText, StringComparison.OrdinalIgnoreCase));
        if (role is null) return Bad("Role must be Support, Lead or Admin.");
        if (Beyond(by, Enum.Parse<Role>(role))) return SupportOnly();
        var once = OneTime();
        try
        {
            var u = users.Create(username, displayName, Enum.Parse<Role>(role), once);
            audit.Write(by.UserId, "user.created_by", null, $"user {u.Id}");
            return new(200, new { id = u.Id, username = u.Username, oneTimePassword = once });
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return Bad(e.Message); }
    }

    /// <summary>Which pages a Support person may open. Lead and Admin already open everything.</summary>
    public Outcome SetAccess(Session admin, long id, IEnumerable<string>? grants)
    {
        var target = users.Get(id);
        if (target is null) return Bad("No such user.", 404);
        if (target.Role != Role.Support) return Bad("Team leads and admins already open every page.");
        var keep = Permissions.Grants.Select(g => g.Key).Where(k => grants?.Contains(k) == true).ToList();
        users.SetAccess(id, string.Join(',', keep));
        audit.Write(admin.UserId, "user.access_by", null, $"user {id}: {(keep.Count == 0 ? "none" : string.Join(',', keep))}");
        return new(200, new { id, grants = keep });
    }

    public Outcome ResetUser(Session by, long id)
    {
        if (users.Get(id) is not { } target) return Bad("No such user.", 404);
        if (Beyond(by, target.Role)) return SupportOnly();
        var once = OneTime();
        users.ResetPassword(id, once);
        audit.Write(by.UserId, "user.reset_by", null, $"user {id}");
        return new(200, new { id, oneTimePassword = once });
    }

    /// <param name="beforeDeactivate">Runs after the checks and before the account is switched off (open work is moved here).</param>
    public Outcome DeactivateUser(Session admin, long id, Action<long>? beforeDeactivate = null)
    {
        if (id == admin.UserId) return Bad("You cannot deactivate yourself.");
        var target = users.Get(id);
        if (target is null) return Bad("No such user.", 404);
        if (target.Active && target.Role == Role.Admin && users.List().Count(u => u.Role == Role.Admin && u.Active) <= 1) return Bad("That is the last active admin.");
        beforeDeactivate?.Invoke(id);
        users.Deactivate(id);
        audit.Write(admin.UserId, "user.deactivated_by", null, $"user {id}");
        return new(200, new { id, active = false });
    }
}
