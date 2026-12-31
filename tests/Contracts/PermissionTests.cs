using System.Text.RegularExpressions;
using ApmIa;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

/// <summary>Rules 1, 2, 14: one permission table, default deny, checked on every request by the guard.</summary>
static class PermissionTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 20, 6, 0, 0, TimeSpan.Zero);

    static string RepoRoot()
    {
        var d = AppContext.BaseDirectory;
        while (d is not null && !File.Exists(Path.Combine(d, "ApmIa.csproj"))) d = Path.GetDirectoryName(d);
        return d!;
    }

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        // every route the app maps has an explicit entry, so a new route without a policy fails here (Review: default deny is not a substitute)
        var routes = new List<(string Method, string Path, string File)>();
        foreach (var f in Directory.GetFiles(RepoRoot(), "*.cs"))
            foreach (Match m in Regex.Matches(File.ReadAllText(f), "Map(Get|Post|Put|Patch|Delete)\\(\"(/api[^\"]*)\""))
                routes.Add((m.Groups[1].Value.ToUpperInvariant(), m.Groups[2].Value, Path.GetFileName(f)));
        T.True(routes.Count >= 30, "the scan finds the app's routes (found " + routes.Count + ")");
        var missing = routes.Where(r => !Permissions.IsListed(r.Method, r.Path)).Select(r => $"{r.Method} {r.Path} ({r.File})").ToList();
        T.Equal(0, missing.Count, "every_route_has_a_policy, missing: " + string.Join("; ", missing));

        // pages an admin may give a Support person: the grant opens the Lead route, nothing else
        T.Equal("reports", Permissions.GrantFor("GET", "/api/reports/status-now.xlsx"), "reports grant");
        T.Equal("devices", Permissions.GrantFor("GET", "/api/devices/123456789012345"), "devices grant (read)");
        T.Null(Permissions.GrantFor("DELETE", "/api/devices/123456789012345"), "no grant removes a device");
        T.Null(Permissions.GrantFor("POST", "/api/settings"), "no grant opens settings");
        T.Equal("dealers", Permissions.GrantFor("GET", "/api/followup/dealers/detail"), "dealers grant");
        var grantee = new Session(1, "s", "S", Role.Support, false, "reports,devices");
        T.True(grantee.Has("reports") && grantee.Has("devices") && !grantee.Has("dealers"), "a Support person has only what was granted");
        T.True(new Session(2, "l", "L", Role.Lead, false).Has("dealers"), "a lead has every page");

        // the design's roles table
        void Is(Access want, string method, string path) => T.Equal(want, Permissions.For(method, path), $"{method} {path}");
        Is(Access.Public, "GET", "/api/health"); Is(Access.Public, "POST", "/api/auth/login"); Is(Access.Public, "GET", "/index.html");
        Is(Access.Public, "GET", "/app.js");
        foreach (var p in new[] { "/api/status", "/api/attention", "/api/categories", "/api/events", "/api/events/abc-1" })
            Is(Access.Support, "GET", p); // Support sees the live monitor, read-only (21 Dec 2026)
        foreach (var p in new[] { "/api/devices", "/api/devices/861329084271502", "/api/issues" })
            Is(Access.Lead, "GET", p); // the device list and the health log stay with leads
        foreach (var p in new[] { "/api/reports/summary.xlsx", "/api/reports/categories.xlsx", "/api/reports/logs.zip" }) Is(Access.Lead, "GET", p);
        foreach (var (m, p) in new[] { ("POST", "/api/settings"), ("GET", "/api/settings"), ("GET", "/api/credentials"), ("POST", "/api/credentials"), ("POST", "/api/monitor/start"),
                     ("POST", "/api/monitor/stop"), ("POST", "/api/data/clear"), ("GET", "/api/diagnostics.zip"), ("POST", "/api/devices/import"), ("DELETE", "/api/devices/861329084271502"),
                     ("GET", "/api/devices/861329084271502/apm"), ("POST", "/api/relay"), ("GET", "/api/storage"), ("POST", "/api/tn-list/read"), ("POST", "/api/app/exit") })
            Is(Access.Admin, m, p);
        foreach (var (m, p) in new[] { ("GET", "/api/users"), ("POST", "/api/users"), ("POST", "/api/users/5/reset"), ("POST", "/api/users/5/approve"), ("POST", "/api/users/5/reject") })
            Is(Access.Lead, m, p); // leads add and help Support people (AuthFlow limits them to Support)
        foreach (var p in new[] { "/api/users/5/deactivate", "/api/users/5/access" }) Is(Access.Admin, "POST", p);
        Is(Access.Support, "HEAD", "/api/status");                       // HEAD follows GET
        Is(Access.Support, "GET", "/API/Status/");                       // case and a trailing slash do not slip past
        Is(Access.Denied, "GET", "/api/zzz");                            // unlisted_route_is_denied (to everyone)
        Is(Access.Denied, "PUT", "/api/status");                         // a method the route does not have
        Is(Access.Denied, "DELETE", "/api/events");

        // the guard on a real database
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "perm-" + Guid.NewGuid().ToString("N")));
        PasswordHasher.Iterations = 1_000;
        var db = new FollowupDb(Options.Create(new MonitorOptions { DataDirectory = dir }), new TestEnv(dir)); db.Migrate();
        var users = new UserService(db); var sessions = new SessionService(db);
        var shellKey = new ShellKey(dir);
        var guard = new AuthGuard(sessions, new Audit(db), shellKey);
        var sup = users.Create("sam", "Sam", Role.Support, "Sam-Pass-123456"); users.ChangePassword(sup.Id, "Sam-Pass-123456");
        var lead = users.Create("lee", "Lee", Role.Lead, "Lee-Pass-123456"); users.ChangePassword(lead.Id, "Lee-Pass-123456");
        var adm = users.Create("ann", "Ann", Role.Admin, "Ann-Pass-123456"); users.ChangePassword(adm.Id, "Ann-Pass-123456");
        var fresh = users.Create("new", "New", Role.Support, "New-Pass-123456"); // must change
        async Task<int> Call(string method, string path, string? token)
        {
            var ctx = new DefaultHttpContext(); ctx.Request.Method = method; ctx.Request.Path = path;
            if (token is not null) ctx.Request.Headers.Cookie = "apm_session=" + token;
            var ok = await guard.HandleAsync(ctx, T0.AddMinutes(1));
            return ok ? 200 : ctx.Response.StatusCode;
        }
        // the desktop window's own key: only the two native calls, never from the relay, never with a wrong key
        async Task<int> Shell(string method, string path, string? key, bool remote = false)
        {
            var ctx = new DefaultHttpContext(); ctx.Request.Method = method; ctx.Request.Path = path;
            if (key is not null) ctx.Request.Headers["X-ApmIa-Shell"] = key;
            if (remote) ctx.Request.Headers["X-ApmIa-Remote"] = "1";
            return await guard.HandleAsync(ctx, T0) ? 200 : ctx.Response.StatusCode;
        }
        var saved = File.ReadAllText(Path.Combine(dir, "shell.key")).Trim();
        T.Equal(shellKey.Value, saved, "shell_key_is_written_for_the_desktop_window");
        T.Equal(200, await Shell("GET", "/api/status", saved), "the shell key reads status");
        T.Equal(200, await Shell("POST", "/api/portals/login", saved), "and opens the Chrome login");
        T.Equal(401, await Shell("POST", "/api/monitor/start", saved), "but nothing else: it is not an admin, it is not even a session (401)");
        T.Equal(401, await Shell("GET", "/api/devices", saved), "no data routes either (401)");
        T.Equal(401, await Shell("GET", "/api/status", "wrong-key"), "a wrong key is just no session");
        T.Equal(401, await Shell("GET", "/api/status", saved, remote: true), "shell_key_refused_when_remote");
        var tSup = sessions.Start(sup.Id, T0); var tLead = sessions.Start(lead.Id, T0); var tAdm = sessions.Start(adm.Id, T0); var tNew = sessions.Start(fresh.Id, T0);

        T.Equal(401, await Call("GET", "/api/status", null), "no_session_is_401");
        T.Equal(401, await Call("GET", "/api/status", "not-a-token"), "a bad token is 401");
        T.Equal(200, await Call("GET", "/api/health", null), "health needs no session");
        T.Equal(200, await Call("GET", "/", null), "pages need no session");
        T.Equal(403, await Call("GET", "/api/devices", tSup), "support cannot read the device list");
        T.Equal(200, await Call("GET", "/api/status", tSup), "support reads the monitor status");
        T.Equal(200, await Call("GET", "/api/events", tSup), "support reads live events");
        T.Equal(200, await Call("GET", "/api/devices", tLead), "lead reads devices");
        T.Equal(403, await Call("POST", "/api/settings", tSup), "support cannot change settings");
        T.Equal(403, await Call("GET", "/api/reports/summary.xlsx", tSup), "support cannot download reports");
        T.Equal(403, await Call("POST", "/api/monitor/start", tLead), "lead cannot start the monitor");
        T.Equal(200, await Call("GET", "/api/reports/summary.xlsx", tLead), "lead downloads reports");
        T.Equal(200, await Call("POST", "/api/monitor/start", tAdm), "admin starts the monitor");
        T.Equal(403, await Call("GET", "/api/zzz", tAdm), "unlisted_route_is_denied even for admin");
        T.Equal(428, await Call("GET", "/api/status", tNew), "must_change_blocks_everything_else_428");
        T.Equal(200, await Call("POST", "/api/auth/password", tNew), "but the password change itself is allowed");
        T.Equal(200, await Call("GET", "/api/me", tNew), "and so is /api/me");

        // denied is audited, with who, what and no secret
        using (var c = db.Open())
        {
            using var q = c.CreateCommand(); q.CommandText = "SELECT user_id, detail FROM audit WHERE action = 'denied' ORDER BY id";
            using var r = q.ExecuteReader(); var rows = new List<(long, string)>(); while (r.Read()) rows.Add((r.GetInt64(0), r.GetString(1)));
            T.True(rows.Any(x => x.Item1 == sup.Id && x.Item2.Contains("POST /api/settings")), "denied_is_audited: support on settings");
            T.True(rows.Any(x => x.Item1 == lead.Id && x.Item2.Contains("POST /api/monitor/start")), "denied_is_audited: lead on monitor start");
            T.False(rows.Any(x => x.Item2.Contains(tSup)), "the token is never written to the audit");
        }
        SqliteConnection.ClearAllPools();
    }
}
