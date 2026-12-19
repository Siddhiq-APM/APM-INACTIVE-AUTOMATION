using Microsoft.AspNetCore.Http;

namespace ApmIa;

/// <summary>Checks every request against <see cref="Permissions"/>: 401 without a session, 428 while a password change is due,
/// 403 (audited) when the role is too low or the route is unlisted. The page hiding a button is not security; this is.</summary>
public sealed class AuthGuard(SessionService sessions, Audit audit)
{
    public const string Cookie = "apm_session";

    /// <returns>True when the request may go on; otherwise the response is already written.</returns>
    public async Task<bool> HandleAsync(HttpContext ctx, DateTimeOffset now)
    {
        var path = ctx.Request.Path.Value ?? "/";
        var access = Permissions.For(ctx.Request.Method, path);
        if (access == Access.Public) return true;

        var token = ctx.Request.Cookies[Cookie];
        var session = string.IsNullOrEmpty(token) ? null : sessions.Find(token, now);
        if (session is null) return await Refuse(ctx, 401, "Login required.");
        ctx.Items["session"] = session;

        var own = path.StartsWith("/api/auth/", StringComparison.OrdinalIgnoreCase) || path.TrimEnd('/').Equals("/api/me", StringComparison.OrdinalIgnoreCase);
        if (session.MustChange && !own) return await Refuse(ctx, 428, "Change your password first.");

        var allowed = access switch { Access.Support => true, Access.Lead => session.Role >= Role.Lead, Access.Admin => session.Role >= Role.Admin, _ => false };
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
