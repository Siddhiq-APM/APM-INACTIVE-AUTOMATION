using ApmIa;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

/// <summary>Rules 13 to 15: salted slow hashes, nothing secret on disk, lockout, session expiry, append-only audit.</summary>
static class AuthTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 20, 6, 0, 0, TimeSpan.Zero);
    const string Pw = "Violet-Harbor-4721";   // invented test value

    static string Temp() => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "auth-" + Guid.NewGuid().ToString("N")));
    static FollowupDb Make(string dir) { var d = new FollowupDb(Options.Create(new MonitorOptions { DataDirectory = dir }), new TestEnv(dir)); d.Migrate(); return d; }
    static bool FilesContain(string dir, string text)
    {
        SqliteConnection.ClearAllPools();
        var needle = System.Text.Encoding.UTF8.GetBytes(text);
        foreach (var f in Directory.GetFiles(dir, "followup.db*"))
        {
            var bytes = File.ReadAllBytes(f);
            for (var i = 0; i + needle.Length <= bytes.Length; i++)
                if (bytes.AsSpan(i, needle.Length).SequenceEqual(needle)) return true;
        }
        return false;
    }

    public static void Run()
    {
        T.True(PasswordHasher.Iterations >= 600_000, "default iterations follow the current OWASP figure");
        PasswordHasher.Iterations = 1_000; // the stored string carries its own count, so tests can be fast

        // hashing
        var h1 = PasswordHasher.Hash(Pw); var h2 = PasswordHasher.Hash(Pw);
        T.True(h1 != h2, "hash_is_salted: same password, different strings");
        T.True(PasswordHasher.Verify(Pw, h1) && PasswordHasher.Verify(Pw, h2), "both verify");
        T.False(PasswordHasher.Verify(Pw + "x", h1), "a wrong password fails");
        T.False(PasswordHasher.Verify(Pw, "garbage"), "a malformed stored string fails without throwing");
        T.False(PasswordHasher.Verify(Pw, ""), "an empty stored string fails");
        T.False(h1.Contains(Pw), "the hash does not contain the password");

        var dir = Temp();
        var db = Make(dir);
        var users = new UserService(db);
        var sessions = new SessionService(db);
        var admin = users.Create("asha", "Asha", Role.Admin, Pw);
        T.True(admin.MustChange, "a one-time password forces a change");
        T.False(FilesContain(dir, Pw), "password_never_stored_in_clear");
        T.NotNull(users.Authenticate("ASHA", Pw, T0), "user names are not case sensitive");
        T.Null(users.Authenticate("asha", Pw + "!", T0), "wrong password");
        T.Null(users.Authenticate("nobody", Pw, T0), "unknown user");

        // lockout: 5 wrong passwords lock the account for 15 minutes, even for the right password
        var lk = users.Create("lena", "Lena", Role.Support, Pw);
        for (var i = 0; i < 5; i++) T.Null(users.Authenticate("lena", "wrong-" + i, T0.AddSeconds(i)), "wrong " + i);
        T.Null(users.Authenticate("lena", Pw, T0.AddMinutes(5)), "locked after five failures");
        T.NotNull(users.Authenticate("lena", Pw, T0.AddMinutes(16)), "unlocked after 15 minutes");
        T.NotNull(users.Authenticate("lena", Pw, T0.AddMinutes(17)), "a success clears the count");

        // sessions: idle 30 days (sliding), absolute 365 days, token stored hashed
        var token = sessions.Start(lk.Id, T0);
        T.False(FilesContain(dir, token), "token_stored_hashed");
        T.NotNull(sessions.Find(token, T0.AddHours(7).AddMinutes(59)), "7 h 59 m idle is still valid");
        T.NotNull(sessions.Find(sessions.Start(lk.Id, T0), T0.AddHours(13)), "stays signed in past the old 12 h limit");
        var idle = sessions.Start(lk.Id, T0);
        T.NotNull(sessions.Find(idle, T0.AddHours(8).AddMinutes(1)), "8 h idle no longer ends the session");
        T.Null(sessions.Find(sessions.Start(lk.Id, T0), T0.AddDays(30).AddMinutes(1)), "30 days idle is gone");
        T.Null(sessions.Find(token[..^1] + (token[^1] == 'A' ? 'B' : 'A'), T0), "a changed token finds nothing");
        var busy = sessions.Start(lk.Id, T0);
        for (var h = 1; h <= 11; h++) T.NotNull(sessions.Find(busy, T0.AddHours(h)), "active hourly, hour " + h);
        T.NotNull(sessions.Find(busy, T0.AddHours(12).AddMinutes(1)), "active past 12 h stays signed in");
        var year = sessions.Start(lk.Id, T0); for (var d = 20; d <= 360; d += 20) T.NotNull(sessions.Find(year, T0.AddDays(d)), "active every 20 days, day " + d);
        T.Null(sessions.Find(year, T0.AddDays(366)), "dies after 365 days even when active");
        var ended = sessions.Start(lk.Id, T0); sessions.End(ended);
        T.Null(sessions.Find(ended, T0), "logout ends the session");

        // deactivation kills sessions at once (rule 14, Review Focus 1)
        var live = sessions.Start(lk.Id, T0.AddHours(1));
        users.Deactivate(lk.Id);
        T.Null(sessions.Find(live, T0.AddHours(1)), "deactivate_kills_sessions");
        T.Null(users.Authenticate("lena", Pw, T0.AddHours(2)), "an inactive user cannot log in");

        // reset forces a change; a change clears it
        var again = users.Create("omar", "Omar", Role.Lead, Pw);
        users.ChangePassword(again.Id, "Teal-Mountain-9083");
        T.False(users.List().First(u => u.Id == again.Id).MustChange, "a chosen password clears the flag");
        users.ResetPassword(again.Id, "One-Time-Pass-5521");
        T.True(users.Authenticate("omar", "One-Time-Pass-5521", T0)!.MustChange, "reset_forces_change");
        T.Null(users.Authenticate("omar", "Teal-Mountain-9083", T0), "the old password stopped working");
        T.True(users.AnyAdmin(), "an active admin exists");

        // names must be unique
        var dup = false; try { users.Create("ASHA", "Other", Role.Support, Pw); } catch (InvalidOperationException) { dup = true; }
        T.True(dup, "a second user with the same name (any case) is refused");

        // audit: written, free of secrets, and append-only
        using (var c = db.Open())
        {
            using var count = c.CreateCommand(); count.CommandText = "SELECT COUNT(*) FROM audit WHERE action = 'user.create'";
            T.True((long)count.ExecuteScalar()! >= 3, "user creation is audited");
            foreach (var sql in new[] { "UPDATE audit SET detail = 'x'", "DELETE FROM audit" })
            {
                using var cmd = c.CreateCommand(); cmd.CommandText = sql;
                var blocked = false; try { cmd.ExecuteNonQuery(); } catch (SqliteException) { blocked = true; }
                T.True(blocked, "audit_is_append_only: " + sql);
            }
        }
        T.False(FilesContain(dir, "Violet-Harbor"), "no password text anywhere in the database files, audit included");
        T.Equal("7", db.Setting("ClaimLimit", "7"), "a missing setting gives its default");
        db.SetSetting("ClaimLimit", "50"); T.Equal("50", db.Setting("ClaimLimit", "100"), "a saved setting wins");
        SqliteConnection.ClearAllPools();
    }
}
