using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace ApmIa;

public enum Role { Support = 0, Lead = 1, Admin = 2 }

public sealed record User(long Id, string Username, string DisplayName, Role Role, bool Active, bool MustChange, string Grants = "", bool Pending = false);
public sealed record Session(long UserId, string Username, string DisplayName, Role Role, bool MustChange, string Grants = "")
{
    /// <summary>Lead and Admin open everything; a Support person opens the pages an admin granted.</summary>
    public bool Has(string grant) => Role >= Role.Lead || Grants.Split(',').Contains(grant);
}

public sealed class UserService(FollowupDb db)
{
    static readonly TimeSpan LockFor = TimeSpan.FromMinutes(15);
    const int MaxFailures = 5;
    // A hash to check against when the user does not exist, so an unknown name takes as long as a wrong password.
    static readonly string Decoy = PasswordHasher.Hash("decoy-password-never-used");
    readonly Audit audit = new(db);

    static string Name(string username) => username.Trim();

    public User Create(string username, string displayName, Role role, string oneTimePassword) => Insert(username, displayName, role, oneTimePassword, waiting: false);

    // One statement: a registration can never be left behind as a working account.
    User Insert(string username, string displayName, Role role, string oneTimePassword, bool waiting)
    {
        var name = Name(username);
        if (name.Length is 0 or > 50) throw new ArgumentException("User name must be 1 to 50 characters.");
        if (!Enum.IsDefined(role)) throw new ArgumentException("Unknown role.");
        if (oneTimePassword.Length == 0) throw new ArgumentException("A password is required.");
        using var c = db.Open();
        using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO users(username, display_name, role, active, must_change, pending, pw_hash, created_at) VALUES($u, $d, $r, $a, $a, $p, $h, $t) RETURNING id";
        q.Parameters.AddWithValue("$a", waiting ? 0 : 1); q.Parameters.AddWithValue("$p", waiting ? 1 : 0);
        q.Parameters.AddWithValue("$u", name); q.Parameters.AddWithValue("$d", displayName.Trim().Length > 0 ? displayName.Trim() : name);
        q.Parameters.AddWithValue("$r", (int)role); q.Parameters.AddWithValue("$h", PasswordHasher.Hash(oneTimePassword));
        q.Parameters.AddWithValue("$t", FollowupDb.Stamp(DateTimeOffset.UtcNow));
        long id;
        try { id = (long)q.ExecuteScalar()!; }
        catch (SqliteException e) when (e.SqliteErrorCode == 19) { throw new InvalidOperationException("That user name is already taken."); }
        audit.Write(null, "user.create", null, $"{name} {role}");
        return Get(id)!;
    }

    public const int MaxWaiting = 20;

    /// <summary>A person's own request for an account: inactive and waiting until an admin approves it.</summary>
    public void Register(string username, string displayName, string password)
    {
        if (Read("WHERE pending = 1", null).Count >= MaxWaiting) throw new InvalidOperationException("Too many accounts are already waiting. Ask the admin to approve or reject them first.");
        Insert(username, displayName, Role.Support, password, waiting: true);
    }

    /// <summary>True only for the right password of an account still waiting, so nobody else learns that it exists.</summary>
    public bool IsWaiting(string username, string password)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT pw_hash FROM users WHERE username = $u AND pending = 1"; q.Parameters.AddWithValue("$u", Name(username));
        return q.ExecuteScalar() is string stored && PasswordHasher.Verify(password, stored);
    }

    public bool Approve(long id, Role role) => Waiting("UPDATE users SET active = 1, pending = 0, role = $r WHERE id = $id AND pending = 1", id, (int)role);
    public bool Reject(long id) => Waiting("DELETE FROM users WHERE id = $id AND pending = 1", id, 0);
    bool Waiting(string sql, long id, int role)
    {
        using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = sql;
        q.Parameters.AddWithValue("$id", id); q.Parameters.AddWithValue("$r", role);
        return q.ExecuteNonQuery() == 1;
    }

    public User? Get(long id) => Read("WHERE id = $v", id).FirstOrDefault();
    public IReadOnlyList<User> List() => Read("ORDER BY username", null);
    public void SetAccess(long id, string grants)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "UPDATE users SET access = $a WHERE id = $id"; q.Parameters.AddWithValue("$a", grants); q.Parameters.AddWithValue("$id", id);
        q.ExecuteNonQuery();
    }
    public bool AnyAdmin() => Read("WHERE role = 2 AND active = 1", null).Count > 0;

    IReadOnlyList<User> Read(string tail, long? param)
    {
        using var c = db.Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT id, username, display_name, role, active, must_change, access, pending FROM users " + tail;
        if (param is { } v) q.Parameters.AddWithValue("$v", v);
        using var r = q.ExecuteReader();
        var all = new List<User>();
        while (r.Read()) all.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), (Role)r.GetInt32(3), r.GetInt64(4) == 1, r.GetInt64(5) == 1, r.GetString(6), r.GetInt64(7) == 1));
        return all;
    }

    /// <summary>The user if the name and password match, the account is active and it is not locked; else null (never says which).</summary>
    public User? Authenticate(string username, string password, DateTimeOffset now)
    {
        var name = Name(username);
        using var c = db.Open();
        if (Failures(c, name, now) >= MaxFailures) return null; // locked: the attempt is not counted, so it cannot extend the lock
        using var q = c.CreateCommand();
        q.CommandText = "SELECT id, pw_hash, active FROM users WHERE username = $u";
        q.Parameters.AddWithValue("$u", name);
        long id = 0; string stored = Decoy; var active = false;
        using (var r = q.ExecuteReader())
            if (r.Read()) { id = r.GetInt64(0); stored = r.GetString(1); active = r.GetInt64(2) == 1; }
        var ok = PasswordHasher.Verify(password, stored) && id != 0 && active;
        using var log = c.CreateCommand();
        log.CommandText = "INSERT INTO login_attempts(username, at, ok) VALUES($u, $t, $ok)";
        log.Parameters.AddWithValue("$u", name); log.Parameters.AddWithValue("$t", FollowupDb.Stamp(now)); log.Parameters.AddWithValue("$ok", ok ? 1 : 0);
        log.ExecuteNonQuery();
        return ok ? Get(id) : null;
    }

    public bool IsLocked(string username, DateTimeOffset now) { using var c = db.Open(); return Failures(c, Name(username), now) >= MaxFailures; }

    static long Failures(SqliteConnection c, string name, DateTimeOffset now)
    {
        using var q = c.CreateCommand();
        q.CommandText = """
            SELECT COUNT(*) FROM login_attempts WHERE username = $u AND ok = 0 AND at > $since
              AND at > COALESCE((SELECT MAX(at) FROM login_attempts WHERE username = $u AND ok = 1), '')
            """;
        q.Parameters.AddWithValue("$u", name); q.Parameters.AddWithValue("$since", FollowupDb.Stamp(now - LockFor));
        return (long)q.ExecuteScalar()!;
    }

    public void ChangePassword(long id, string newPassword) => SetPassword(id, newPassword, mustChange: false, "user.password");

    /// <summary>A reset by a lead or admin: the one-time password must be changed at the next login, the user's sessions end and a lock is lifted.</summary>
    public void ResetPassword(long id, string oneTimePassword)
    {
        SetPassword(id, oneTimePassword, mustChange: true, "user.reset");
        EndSessions(id);
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "DELETE FROM login_attempts WHERE ok = 0 AND username = (SELECT username FROM users WHERE id = $id)"; q.Parameters.AddWithValue("$id", id);
        q.ExecuteNonQuery();
    }

    void SetPassword(long id, string password, bool mustChange, string action)
    {
        if (password.Length == 0) throw new ArgumentException("A password is required.");
        using var c = db.Open();
        using var q = c.CreateCommand();
        q.CommandText = "UPDATE users SET pw_hash = $h, must_change = $m WHERE id = $id";
        q.Parameters.AddWithValue("$h", PasswordHasher.Hash(password)); q.Parameters.AddWithValue("$m", mustChange ? 1 : 0); q.Parameters.AddWithValue("$id", id);
        if (q.ExecuteNonQuery() == 0) throw new KeyNotFoundException("No such user.");
        audit.Write(null, action, null, $"user {id}");
    }

    public void Deactivate(long id)
    {
        using (var c = db.Open())
        {
            using var q = c.CreateCommand();
            q.CommandText = "UPDATE users SET active = 0 WHERE id = $id"; q.Parameters.AddWithValue("$id", id);
            if (q.ExecuteNonQuery() == 0) throw new KeyNotFoundException("No such user.");
        }
        EndSessions(id);
        audit.Write(null, "user.deactivate", null, $"user {id}");
    }

    void EndSessions(long id)
    {
        using var c = db.Open();
        using var q = c.CreateCommand(); q.CommandText = "DELETE FROM sessions WHERE user_id = $id"; q.Parameters.AddWithValue("$id", id);
        q.ExecuteNonQuery();
    }
}

public sealed class SessionService(FollowupDb db)
{
    static readonly TimeSpan Idle = TimeSpan.FromDays(30), Absolute = TimeSpan.FromDays(365); // 30 days since last use, so people stay signed in

    static string Digest(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>Starts a session and returns the raw token (given to the browser once; only its SHA-256 is stored).</summary>
    public string Start(long userId, DateTimeOffset now)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        using var c = db.Open();
        using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO sessions(token_hash, user_id, created_at, last_seen_at) VALUES($h, $u, $t, $t)";
        q.Parameters.AddWithValue("$h", Digest(token)); q.Parameters.AddWithValue("$u", userId); q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now));
        q.ExecuteNonQuery();
        return token;
    }

    public Session? Find(string token, DateTimeOffset now)
    {
        if (token.Length is 0 or > 200) return null;
        var hash = Digest(token);
        using var c = db.Open();
        using var q = c.CreateCommand();
        q.CommandText = """
            SELECT s.created_at, s.last_seen_at, u.id, u.username, u.display_name, u.role, u.must_change, u.active, u.access
            FROM sessions s JOIN users u ON u.id = s.user_id WHERE s.token_hash = $h
            """;
        q.Parameters.AddWithValue("$h", hash);
        DateTimeOffset created, seen; Session? found = null; var active = false;
        using (var r = q.ExecuteReader())
        {
            if (!r.Read()) return null;
            created = DateTimeOffset.Parse(r.GetString(0), System.Globalization.CultureInfo.InvariantCulture);
            seen = DateTimeOffset.Parse(r.GetString(1), System.Globalization.CultureInfo.InvariantCulture);
            active = r.GetInt64(7) == 1;
            found = new Session(r.GetInt64(2), r.GetString(3), r.GetString(4), (Role)r.GetInt32(5), r.GetInt64(6) == 1, r.GetString(8));
        }
        if (!active || now - created >= Absolute || now - seen >= Idle) { End(token); return null; }
        using var slide = c.CreateCommand();
        slide.CommandText = "UPDATE sessions SET last_seen_at = $t WHERE token_hash = $h";
        slide.Parameters.AddWithValue("$t", FollowupDb.Stamp(now)); slide.Parameters.AddWithValue("$h", hash);
        slide.ExecuteNonQuery();
        return found;
    }

    public void End(string token)
    {
        using var c = db.Open();
        using var q = c.CreateCommand(); q.CommandText = "DELETE FROM sessions WHERE token_hash = $h"; q.Parameters.AddWithValue("$h", Digest(token));
        q.ExecuteNonQuery();
    }
}
