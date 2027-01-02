using System.Text.RegularExpressions;

namespace ApmIa;

/// <summary>Who may call a route. Denied is for a route nobody listed: it is refused to everyone, admin included.</summary>
public enum Access { Public, Support, Lead, Admin, Denied }

/// <summary>The one permission table (follow-up spec, roles table). Every /api route the app maps must have a line here,
/// written with the same template text as its Map call; PermissionTests scans the source and fails if one is missing.</summary>
public static class Permissions
{
    static readonly (string Method, string Template, Access Access)[] Table =
    [
        // no session
        ("GET", "/api/health", Access.Public), ("GET", "/api/auth/state", Access.Public),
        ("POST", "/api/auth/setup", Access.Public), ("POST", "/api/auth/register", Access.Public), ("POST", "/api/auth/login", Access.Public),
        // the data API checks its own key (X-API-Key); no session
        ("GET", "/api/v1/devices", Access.Public), ("GET", "/api/v1/devices/{imei}", Access.Public), ("GET", "/api/v1/changes", Access.Public),
        ("GET", "/api/apikeys", Access.Admin), ("POST", "/api/apikeys", Access.Admin), ("POST", "/api/apikeys/{id}/remove", Access.Admin),
        // everyone logged in: live data and logs, read-only
        ("POST", "/api/auth/logout", Access.Support), ("POST", "/api/auth/password", Access.Support), ("GET", "/api/me", Access.Support),
        ("GET", "/api/status", Access.Support), ("GET", "/api/attention", Access.Support), ("GET", "/api/categories", Access.Support),
        ("GET", "/api/followup/contact/{imei}", Access.Support), ("GET", "/api/followup/simmake/{imei}", Access.Support), ("GET", "/api/followup/snapshots/{imei}", Access.Support), ("GET", "/api/devices", Access.Lead), ("GET", "/api/devices/{imei}", Access.Lead),
        ("GET", "/api/events", Access.Support), ("GET", "/api/events/{id}", Access.Support), ("GET", "/api/issues", Access.Lead),
        // follow-up work: everyone claims for themselves and hands over their own; assigning is for leads
        ("POST", "/api/followup/claim", Access.Support), ("POST", "/api/followup/claim-imeis", Access.Support), ("GET", "/api/followup/closed", Access.Support), ("GET", "/api/followup/lookup/{q}", Access.Support), ("POST", "/api/followup/handover", Access.Support), ("GET", "/api/followup/mine", Access.Support),
        ("GET", "/api/followup/pool", Access.Support), ("GET", "/api/followup/pulse", Access.Support), ("GET", "/api/followup/my-report.xlsx", Access.Support), ("GET", "/api/followup/commands", Access.Support), ("GET", "/api/followup/command/plan/{imei}/{id}", Access.Support), ("POST", "/api/followup/voice", Access.Support), ("POST", "/api/followup/voice/{id}/chunk", Access.Support), ("POST", "/api/followup/voice/{id}/finish", Access.Support), ("GET", "/api/followup/voice/install", Access.Admin), ("POST", "/api/followup/voice/install", Access.Admin), ("GET", "/api/followup/voice/{id}", Access.Support), ("POST", "/api/followup/command/send", Access.Support), ("POST", "/api/followup/command/preview", Access.Support), ("POST", "/api/followup/command/batch", Access.Support), ("GET", "/api/followup/command/batch/{id}", Access.Support), ("POST", "/api/followup/command/batch/{id}/stop", Access.Support), ("GET", "/api/followup/commands/all", Access.Lead), ("POST", "/api/followup/commands", Access.Lead), ("POST", "/api/followup/commands/custom", Access.Support), ("POST", "/api/followup/commands/{id}/delete", Access.Lead), ("POST", "/api/followup/commands/{id}/active", Access.Lead), ("GET", "/api/followup/device/{imei}", Access.Support), ("GET", "/api/followup/device/{imei}/raw", Access.Support), ("GET", "/api/followup/my-report", Access.Support), ("GET", "/api/followup/people", Access.Support), ("GET", "/api/followup/alerts", Access.Support),
        ("POST", "/api/followup/alerts/{id}/read", Access.Support),
        ("GET", "/api/followup/help", Access.Support), ("POST", "/api/followup/escalations/{id}/reply", Access.Support),
        ("GET", "/api/followup/sop", Access.Support), ("POST", "/api/followup/sop", Access.Admin), ("GET", "/api/followup/settings", Access.Admin), ("POST", "/api/followup/settings", Access.Admin),
        ("GET", "/api/followup/codes", Access.Support), ("POST", "/api/followup/options", Access.Support), ("GET", "/api/followup/options", Access.Lead), ("POST", "/api/followup/options/{id}/decide", Access.Lead), ("GET", "/api/followup/stopped", Access.Support), ("GET", "/api/followup/team", Access.Support), ("GET", "/api/followup/overview", Access.Support), ("GET", "/api/followup/performance", Access.Support), ("GET", "/api/followup/meeting", Access.Lead), ("GET", "/api/followup/dealers", Access.Lead), ("GET", "/api/followup/dealers/detail", Access.Lead), ("GET", "/api/followup/tracker", Access.Support), ("GET", "/api/followup/tracker.xlsx", Access.Lead), ("GET", "/api/followup/report.xlsx", Access.Lead), ("GET", "/api/followup/escalations", Access.Support), ("POST", "/api/followup/escalate", Access.Support), ("POST", "/api/followup/escalations/{id}/answer", Access.Support), ("POST", "/api/followup/{id}/outside", Access.Support), ("GET", "/api/followup/history/{imei}", Access.Support), ("GET", "/api/followup/{imei}", Access.Support), ("GET", "/api/followup/{id}/entries", Access.Support),
        ("POST", "/api/followup/{imei}/open", Access.Support), ("POST", "/api/followup/{id}/tick", Access.Support), ("POST", "/api/followup/{id}/leave", Access.Support),
        ("POST", "/api/followup/{imei}/check", Access.Support), ("GET", "/api/followup/check/{checkId}", Access.Support),
        ("POST", "/api/followup/{id}/entry", Access.Support), ("POST", "/api/followup/{imei}/confirm-category", Access.Lead), ("POST", "/api/followup/{id}/close", Access.Support),
        ("POST", "/api/followup/assign", Access.Lead), ("POST", "/api/followup/assign-device", Access.Lead),
        // commands by SMS through the company phone: everyone queues and pairs their own phone; the phone's own three routes check its token
        ("POST", "/api/followup/command/sms", Access.Support), ("POST", "/api/followup/command/sms/batch", Access.Support), ("GET", "/api/followup/command/sms/batch/{id}", Access.Support), ("GET", "/api/followup/command/sms/{imei}", Access.Support), ("GET", "/api/followup/command/sms/{imei}/sims", Access.Support), ("POST", "/api/followup/command/sms/{imei}/cancel", Access.Support), ("POST", "/api/followup/phone/code", Access.Support), ("GET", "/api/followup/phone", Access.Support),
        ("POST", "/api/followup/phone/{id}/remove", Access.Support), ("POST", "/api/followup/phone/team", Access.Lead), ("POST", "/api/followup/phone/pair", Access.Public), ("GET", "/api/followup/phone/next", Access.Public), ("POST", "/api/followup/phone/{id}/result", Access.Public),
        // bulk firmware update (lead and admin)
        ("GET", "/api/followup/firmware", Access.Lead), ("POST", "/api/followup/firmware/check", Access.Lead), ("POST", "/api/followup/firmware/start", Access.Lead),
        ("GET", "/api/followup/firmware/runs/{id}", Access.Lead), ("GET", "/api/followup/firmware/runs/{id}/events/{imei}", Access.Lead), ("GET", "/api/followup/firmware/runs/{id}/report.xlsx", Access.Lead),
        ("POST", "/api/followup/firmware/runs/{id}/retry", Access.Lead), ("POST", "/api/followup/firmware/runs/{id}/stop", Access.Lead),
        // team lead and admin: report downloads
        ("GET", "/api/reports/summary.xlsx", Access.Lead), ("GET", "/api/reports/categories.xlsx", Access.Lead), ("GET", "/api/reports/status-now.xlsx", Access.Lead), ("GET", "/api/reports/logs.zip", Access.Lead),
        // team lead and admin: people (AuthFlow keeps a lead to Support accounts)
        ("GET", "/api/users", Access.Lead), ("POST", "/api/users", Access.Lead),
        ("POST", "/api/users/{id}/approve", Access.Lead), ("POST", "/api/users/{id}/reject", Access.Lead), ("POST", "/api/users/{id}/reset", Access.Lead),
        // admin only
        ("POST", "/api/users/{id}/access", Access.Admin), ("POST", "/api/users/{id}/deactivate", Access.Admin),
        ("GET", "/api/settings", Access.Admin), ("POST", "/api/settings", Access.Admin),
        ("GET", "/api/credentials", Access.Admin), ("POST", "/api/credentials", Access.Admin), ("POST", "/api/credentials/test", Access.Admin),
        ("POST", "/api/portals/login", Access.Admin), ("GET", "/api/relay", Access.Admin), ("POST", "/api/categories/recalculate", Access.Admin), ("POST", "/api/relay", Access.Admin), ("POST", "/api/relay/takeover", Access.Admin),
        ("POST", "/api/monitor/start", Access.Admin), ("POST", "/api/monitor/stop", Access.Admin),
        ("POST", "/api/devices/import", Access.Admin), ("POST", "/api/devices/import-xlsx", Access.Admin), ("DELETE", "/api/devices/{imei}", Access.Admin),
        ("GET", "/api/devices/{imei}/apm", Access.Admin), ("POST", "/api/devices/{imei}/apm/refresh", Access.Admin), // holds the owner's data
        ("POST", "/api/tn-list/read", Access.Admin), ("POST", "/api/tn-report/check", Access.Admin), ("POST", "/api/tn-report/recheck", Access.Lead), ("GET", "/api/diagnostics.zip", Access.Admin), ("GET", "/api/storage", Access.Admin),
        ("POST", "/api/storage/cleanup", Access.Admin), ("POST", "/api/data/clear", Access.Admin), ("POST", "/api/app/exit", Access.Admin),
    ];

    /// <summary>The pages an admin can give a Support person (the Access page). Lead-level routes check the grant instead of the role.</summary>
    public static readonly (string Key, string Label)[] Grants =
        [("devices", "Devices page"), ("reports", "Reports page and downloads"), ("dealers", "Dealers page"), ("overview", "Overview page")];

    public static string? GrantFor(string method, string path) =>
        path.StartsWith("/api/reports/", StringComparison.OrdinalIgnoreCase) || path.Equals("/api/followup/tracker.xlsx", StringComparison.OrdinalIgnoreCase) ? "reports"
        : path.StartsWith("/api/followup/dealers", StringComparison.OrdinalIgnoreCase) ? "dealers"
        : method is "GET" or "HEAD" && (path.StartsWith("/api/devices", StringComparison.OrdinalIgnoreCase) || path.Equals("/api/issues", StringComparison.OrdinalIgnoreCase)) ? "devices" : null;

    // Literal routes are tried before templates, so /api/devices/import is never read as /api/devices/{imei}.
    static readonly (string Method, Regex Pattern, Access Access)[] Compiled = [.. Table
        .OrderBy(t => t.Template.Contains('{') ? 1 : 0)
        .Select(t => (t.Method, new Regex("^" + Regex.Replace(Regex.Escape(t.Template), @"\\\{[^}]+\}", "[^/]+") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), t.Access))];

    /// <summary>Route constraints such as {id:long} are not part of the table's text.</summary>
    public static bool IsListed(string method, string template) { template = Regex.Replace(template, @"\{(\w+):[^}]+\}", "{$1}"); return Table.Any(t => t.Method == method && t.Template == template); }

    public static Access For(string method, string path)
    {
        if (path != "/api" && !path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)) return Access.Public; // pages and scripts carry no data
        if (path.Length > 1) path = path.TrimEnd('/');
        var m = method.Equals("HEAD", StringComparison.OrdinalIgnoreCase) ? "GET" : method.ToUpperInvariant();
        foreach (var (verb, pattern, access) in Compiled)
            if (verb == m && pattern.IsMatch(path)) return access;
        return Access.Denied;
    }
}
