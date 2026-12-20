namespace ApmIa;

/// <summary>Login, first-admin setup, password change and user management routes. The permission table (Permissions.cs) decides who may call each one.</summary>
public static class AuthApi
{
    public sealed record SetupBody(string? Username, string? DisplayName, string? Password);
    public sealed record LoginBody(string? Username, string? Password);
    public sealed record PasswordBody(string? Current, string? Next);
    public sealed record DeactivateBody(long? MoveTo);
    public sealed record NewUserBody(string? Username, string? DisplayName, string? Role);

    // The relay adds this header to every request it forwards, so the PC can tell a remote caller from one on the PC itself.
    static bool Remote(HttpContext c) => c.Request.Headers.ContainsKey("X-ApmIa-Remote");

    static IResult Send(HttpContext c, Outcome o)
    {
        if (o.Token is not null)
            c.Response.Cookies.Append(AuthGuard.Cookie, o.Token, new CookieOptions
            {
                HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true,
                Secure = c.Request.IsHttps, // plain http on the PC itself; the relay's https leg sets it for remote viewers
                MaxAge = TimeSpan.FromHours(12),
            });
        return Results.Json(o.Body, statusCode: o.Status);
    }

    // A locked or damaged follow-up database answers 503 with a message; it never reaches the page as a crash.
    internal static IResult Run(HttpContext c, Func<Outcome> f)
    {
        try { return Send(c, f()); }
        catch (ForbiddenException e)
        {
            try { c.RequestServices.GetService<Audit>()?.Write((c.Items["session"] as Session)?.UserId, "denied", null, $"{c.Request.Method} {c.Request.Path}: {e.Message}"); } catch (Microsoft.Data.Sqlite.SqliteException) { }
            return Send(c, new Outcome(403, new { error = e.Message }));
        }
        catch (ClaimRefused e) { return Send(c, new Outcome(400, new { error = e.Message })); }
        catch (Microsoft.Data.Sqlite.SqliteException) { return Send(c, new Outcome(503, new { error = AuthGuard.DatabaseDown })); }
    }

    /// <summary>Run for routes that wait on something (APM, the engine). Same refusals as Run.</summary>
    internal static async Task<IResult> RunAsync(HttpContext c, Func<Task<Outcome>> f)
    {
        try { return Send(c, await f()); }
        catch (ForbiddenException e) { return Send(c, new Outcome(403, new { error = e.Message })); }
        catch (ClaimRefused e) { return Send(c, new Outcome(400, new { error = e.Message })); }
        catch (Microsoft.Data.Sqlite.SqliteException) { return Send(c, new Outcome(503, new { error = AuthGuard.DatabaseDown })); }
    }

    static Session? Who(HttpContext c) => c.Items["session"] as Session;

    public static void Map(WebApplication app)
    {
        var flow = app.Services.GetRequiredService<AuthFlow>();
        var now = () => DateTimeOffset.UtcNow;

        app.MapGet("/api/auth/state", (HttpContext c) => Run(c, flow.State));
        app.MapPost("/api/auth/setup", (HttpContext c, SetupBody b) =>
            Run(c, () => flow.Setup(b.Username ?? "", b.DisplayName ?? "", b.Password ?? "", Remote(c), now())));
        app.MapPost("/api/auth/login", (HttpContext c, LoginBody b) => Run(c, () => flow.Login(b.Username ?? "", b.Password ?? "", now())));
        app.MapPost("/api/auth/logout", (HttpContext c) =>
        {
            c.Response.Cookies.Delete(AuthGuard.Cookie);
            return Run(c, () => { if (c.Request.Cookies[AuthGuard.Cookie] is { Length: > 0 } t) flow.Logout(t); return new Outcome(200, new { loggedOut = true }); });
        });
        app.MapPost("/api/auth/password", (HttpContext c, PasswordBody b) => Run(c, () => flow.ChangePassword(Who(c)!, b.Current ?? "", b.Next ?? "", now())));
        app.MapGet("/api/me", (HttpContext c) => Run(c, () => flow.Me(Who(c)!)));

        // Admin only (the guard); on top of that, never from the relay: accounts are managed on the PC.
        IResult? NotRemote(HttpContext c) => Remote(c) ? Results.Json(new { error = "User management is done on the monitoring PC." }, statusCode: 403) : null;
        app.MapGet("/api/users", (HttpContext c) => NotRemote(c) ?? Run(c, flow.List));
        app.MapPost("/api/users", (HttpContext c, NewUserBody b) => NotRemote(c) ?? Run(c, () => flow.CreateUser(Who(c)!, b.Username ?? "", b.DisplayName ?? "", b.Role ?? "")));
        app.MapPost("/api/users/{id:long}/reset", (HttpContext c, long id) => NotRemote(c) ?? Run(c, () => flow.ResetUser(Who(c)!, id)));
        app.MapPost("/api/users/{id:long}/deactivate", (HttpContext c, long id, DeactivateBody? b) => NotRemote(c) ?? Run(c, () => flow.DeactivateUser(Who(c)!, id, uid => c.RequestServices.GetRequiredService<AssignmentService>().MoveOpenWork(Who(c)!, uid, b?.MoveTo, now()))));
    }
}
