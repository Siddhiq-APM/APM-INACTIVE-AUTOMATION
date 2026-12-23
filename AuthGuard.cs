using Microsoft.AspNetCore.Http;

namespace ApmIa;

/// <summary>Checks every request against <see cref="Permissions"/>: 401 without a session, 428 while a password change is due,
/// 403 (audited) when the role is too low or the route is unlisted. The page hiding a button is not security; this is.</summary>
/// <summary>The desktop window's own key, written to shell.key in the data directory each time the server starts. It lets the native
/// window read status (for the TN-logout alert) and open the Chrome login without a person signing in. Nothing else, and never from the relay.</summary>
public sealed class ShellKey
{
    public string Value { get; }
    public ShellKey(string dataDirectory)
    {
        Value = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        Directory.CreateDirectory(dataDirectory);
        File.WriteAllText(Path.Combine(dataDirectory, "shell.key"), Value);
    }
    public bool Matches(string? given) => given is { Length: > 0 } &&
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(given), System.Text.Encoding.UTF8.GetBytes(Value));
}

public sealed class AuthGuard(SessionService sessions, Audit audit, ShellKey shell)
{
    public const string Cookie = "apm_session";
    public const string DatabaseDown = "The follow-up database is not available. Monitoring continues; ask the administrator.";

    /// <returns>True when the request may go on; otherwise the response is already written.</returns>
    public async Task<bool> HandleAsync(HttpContext ctx, DateTimeOffset now)
    {
        var path = ctx.Request.Path.Value ?? "/";
        var access = Permissions.For(ctx.Request.Method, path);
        if (access == Access.Public) return true;

        var method = ctx.Request.Method;
        var shellCall = (method == "GET" && path.Equals("/api/status", StringComparison.OrdinalIgnoreCase)) || (method == "POST" && path.Equals("/api/portals/login", StringComparison.OrdinalIgnoreCase));
        if (shellCall && !ctx.Request.Headers.ContainsKey("X-ApmIa-Remote") && shell.Matches(ctx.Request.Headers["X-ApmIa-Shell"].FirstOrDefault())) return true;

        var token = ctx.Request.Cookies[Cookie];
        Session? session;
        try { session = string.IsNullOrEmpty(token) ? null : sessions.Find(token, now); }
        catch (Microsoft.Data.Sqlite.SqliteException) { return await Refuse(ctx, 503, DatabaseDown); } // locked or damaged: closed, never open
        if (session is null) return await Refuse(ctx, 401, "Login required.");
        ctx.Items["session"] = session;

        var own = path.StartsWith("/api/auth/", StringComparison.OrdinalIgnoreCase) || path.TrimEnd('/').Equals("/api/me", StringComparison.OrdinalIgnoreCase);
        if (session.MustChange && !own) return await Refuse(ctx, 428, "Change your password first.");

        var allowed = access switch { Access.Support => true, Access.Lead => session.Role >= Role.Lead || (Permissions.GrantFor(method, path) is { } g && session.Has(g)), Access.Admin => session.Role >= Role.Admin, _ => false };
        if (!allowed)
        {
            audit.Write(session.UserId, "denied", null, $"{ctx.Request.Method} {path}"); // never the query string or the token
            return await Refuse(ctx, 403, "Not allowed for your role.");
        }
        return true;
    }

    static async Task<bool> Refuse(HttpContext ctx, int status, string message)
    {
        ctx.Response.StatusCode = status;
        await ctx.Response.WriteAsJsonAsync(new { error = message });
        return false;
    }
}
