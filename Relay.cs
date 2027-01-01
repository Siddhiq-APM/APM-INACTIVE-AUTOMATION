using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace ApmIa;

// Remote viewer relay (spec 2026-12-15). This one file is compiled into the app (the agent) and linked into the relay
// server (relay/ApmIa.Relay.csproj), so both sides share the allowlist and the frame format.
// Frames on one WebSocket: server -> agent text {"id","method","path"} or {"id","cancel":true};
// agent -> server text {"id","status","headers"} then binary [id:4 bytes big-endian][chunk], an empty chunk ending the body.

/// <summary>What a remote viewer may ask for: viewing and downloads (GET/HEAD, exact paths), signing in and out, and the follow-up routes.</summary>
public static partial class RelayRules
{
    static readonly HashSet<string> Exact = new(StringComparer.Ordinal)
    {
        "/", "/index.html", "/app.js", "/login.js", "/followup.js", "/qr.js", "/styles.css", "/inter.woff2", "/logo.png", "/favicon.ico", "/api/me", "/api/auth/state",
        "/api/status", "/api/attention", "/api/categories", "/api/devices", "/api/events", "/api/health", "/api/issues",
        "/api/reports/summary.xlsx", "/api/reports/categories.xlsx", "/api/reports/status-now.xlsx", "/api/reports/logs.zip", "/api/diagnostics.zip", "/api/users",
    };

    [GeneratedRegex(@"^/api/devices/\d{15}$|^/api/events/[A-Za-z0-9-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    // Sign in, out and change password: POST only. Everything under /api/followup/ takes any method; the PC checks the session and role.
    static readonly HashSet<string> AuthPosts = new(StringComparer.Ordinal) { "/api/auth/login", "/api/auth/logout", "/api/auth/password" };
    [GeneratedRegex(@"^/api/followup/[A-Za-z0-9._/-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex FollowupPattern();
    // Admin user management (add, new one-time password, deactivate): the PC still checks the session and the Admin role.
    [GeneratedRegex(@"^/api/users/\d{1,9}/(reset|deactivate|access|approve|reject)$", RegexOptions.CultureInvariant)]
    private static partial Regex UserPattern();
    // The data API for other teams: these three reads only. A call carries a key instead of a session.
    [GeneratedRegex(@"^/api/v1/(devices(/\d{15})?|changes)$", RegexOptions.CultureInvariant)]
    private static partial Regex DataPattern();
    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,200}$", RegexOptions.CultureInvariant)]
    private static partial Regex ApiKeyValue();

    public static bool IsDataApi(string target) => target.StartsWith("/api/v1/", StringComparison.Ordinal);
    public static string? ApiKey(string? header) => header is not null && ApiKeyValue().IsMatch(header) ? header : null;
    /// <summary>A data API error, in the same shape the app itself sends.</summary>
    public static string ApiError(string code, string message) => JsonSerializer.Serialize(new { error = new { code, message } });

    [GeneratedRegex(@"^apm_session=[A-Za-z0-9_-]{1,200}$", RegexOptions.CultureInvariant)]
    private static partial Regex SessionPair();

    /// <summary>Request bodies ride inside one text frame, so they are small: logins and follow-up saves are a few hundred bytes.</summary>
    public const int MaxBody = 8 * 1024;
    public const int MaxTarget = 2048;
    /// <summary>The largest request frame the PC takes. JSON writes some characters as six ('&amp;', '+'), so the longest
    /// address and body allowed can come to about 80 KB; a frame over the limit drops the whole link.</summary>
    public const int MaxRequestFrame = 128 * 1024;
    public const string SessionCookieName = "apm_session";

    /// <summary>These two carry a password: refused unless the viewer's connection is https and the PC has remote login switched on.</summary>
    public static bool IsCredentialPost(string method, string target) => method == "POST" && (target.Split('?', 2)[0] is "/api/auth/login" or "/api/auth/password" or "/api/users" || UserPattern().IsMatch(target.Split('?', 2)[0]));

    /// <summary>Of a viewer's Cookie header, only <c>apm_session=value</c> goes on; everything else is dropped.</summary>
    public static string? SessionCookie(string? header)
    {
        foreach (var part in (header ?? "").Split(';'))
            if (part.Trim() is var p && p.StartsWith(SessionCookieName + "=", StringComparison.Ordinal) && SessionPair().IsMatch(p)) return p;
        return null;
    }

    /// <summary>Of the PC's Set-Cookie answers, only the session cookie comes back, rebuilt with our own flags (the PC's attributes are not trusted).</summary>
    public static string? NormalizeSetCookie(string raw, bool secure)
    {
        var pair = raw.Split(';', 2)[0].Trim();
        if (!pair.StartsWith(SessionCookieName + "=", StringComparison.Ordinal)) return null;
        var value = pair[(SessionCookieName.Length + 1)..];
        if (value.Length > 0 && !SessionPair().IsMatch(pair)) return null;
        var flags = "; Path=/; HttpOnly; SameSite=Strict" + (secure ? "; Secure" : "");
        return value.Length == 0 ? pair + flags + "; Max-Age=0" : pair + flags + "; Max-Age=31536000";
    }

    /// <summary>Response headers passed through to the viewer; nothing else is copied.</summary>
    public static readonly string[] Headers = ["Content-Type", "Content-Disposition", "Content-Security-Policy",
        "X-Content-Type-Options", "X-Frame-Options", "Referrer-Policy", "Cache-Control", "Content-Encoding", "Vary", "Retry-After"];

    /// <param name="target">The raw request target (path and query) as the viewer sent it.</param>
    public static bool Allowed(string method, string target)
    {
        var path = target.Split('?', 2)[0];
        if (path.Length == 0 || target.Length > MaxTarget || path.Contains('%') || path.Contains('\\') || path.Contains("//") || path.Contains("..")) return false;
        if (method is "GET" or "HEAD") return DataPattern().IsMatch(path) || Exact.Contains(path) || Pattern().IsMatch(path) || FollowupPattern().IsMatch(path);
        if (method is "POST" or "PUT" or "PATCH" or "DELETE") return (method == "POST" && (AuthPosts.Contains(path) || path == "/api/users" || UserPattern().IsMatch(path))) || FollowupPattern().IsMatch(path);
        return false;
    }

    public static string Proof(string key, string nonceBase64) =>
        Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Convert.FromBase64String(nonceBase64)));

    internal const int Chunk = 64 * 1024;

    internal static async Task SendTextAsync(WebSocket ws, SemaphoreSlim gate, object frame, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
        await gate.WaitAsync(ct);
        try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct); }
        finally { gate.Release(); }
    }

    internal static async Task SendChunkAsync(WebSocket ws, SemaphoreSlim gate, int id, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var frame = new byte[4 + data.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, id);
        data.CopyTo(frame.AsMemory(4));
        await gate.WaitAsync(ct);
        try { await ws.SendAsync(frame, WebSocketMessageType.Binary, true, ct); }
        finally { gate.Release(); }
    }

    /// <summary>One whole message, or null when the socket closed. Messages over <paramref name="max"/> bytes close it.</summary>
    internal static async Task<(WebSocketMessageType Type, byte[] Data)?> ReceiveAsync(WebSocket ws, int max, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await ws.ReceiveAsync(buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, r.Count);
            if (ms.Length > max) { await ws.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "too big", ct); return null; }
            if (r.EndOfMessage) return (r.MessageType, ms.ToArray());
        }
    }
}

/// <summary>Server side: holds the monitoring PC's connection and forwards allowed viewer requests through it.</summary>
public sealed class RelayHub(string key, Action<string>? log = null, Func<HttpContext, bool>? isSecure = null)
{
    readonly Func<HttpContext, bool> secure = isSecure ?? (c => c.Request.IsHttps);
    public const int MaxInFlight = 20;
    /// <summary>Data API calls are counted apart, so a slow or noisy program can never take the places staff need.</summary>
    public const int MaxDataInFlight = 5;
    int dataInFlight;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(180);

    sealed record Head(int Status, Dictionary<string, string> Headers);
    sealed class Pending
    {
        public readonly TaskCompletionSource<Head> Head = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly Channel<byte[]> Body = Channel.CreateUnbounded<byte[]>();
    }
    sealed class Agent(WebSocket ws)
    {
        public string? PcId;
        public readonly WebSocket Ws = ws;
        public readonly SemaphoreSlim Send = new(1, 1);
        public readonly ConcurrentDictionary<int, Pending> Pending = new();
    }

    volatile Agent? agent;
    int nextId, inFlight;
    public bool Connected => agent is not null;

    /// <summary>Maps the agent endpoint and the viewer fallback onto <paramref name="app"/>.</summary>
    public void Map(WebApplication app)
    {
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
        // Middleware branches, not endpoints: the viewer fallback below is terminal and runs before endpoint routing.
        ((IApplicationBuilder)app).Map(new PathString("/relay/connect"), branch => branch.Run(async ctx =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest || ctx.Request.Path.HasValue && ctx.Request.Path != "/") { ctx.Response.StatusCode = 400; return; }
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await AcceptAgentAsync(ws, ctx.Connection.RemoteIpAddress?.ToString() ?? "?", ctx.RequestAborted);
        }));
        app.Run(ForwardAsync);
    }

    public async Task AcceptAgentAsync(WebSocket ws, string from, CancellationToken ct)
    {
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        string? pc = null; var take = false;
        var me = new Agent(ws);
        await RelayRules.SendTextAsync(ws, me.Send, new { nonce }, ct);
        var answer = await RelayRules.ReceiveAsync(ws, 1024, ct);
        string? proof = null;
        try
        {
            if (answer is { Type: WebSocketMessageType.Text } a)
            {
                var root = JsonDocument.Parse(a.Data).RootElement; proof = root.GetProperty("proof").GetString();
                if (root.TryGetProperty("pc", out var pv) && pv.ValueKind == JsonValueKind.String) pc = pv.GetString() is { Length: <= 64 } x ? x : null;
                take = root.TryGetProperty("take", out var tv) && tv.ValueKind == JsonValueKind.True;
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
        var expected = Encoding.UTF8.GetBytes(RelayRules.Proof(key, nonce));
        if (proof is null || !CryptographicOperations.FixedTimeEquals(expected, Encoding.UTF8.GetBytes(proof)))
        {
            log?.Invoke($"monitoring PC rejected (wrong key) from {from}");
            await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "wrong key", ct);
            return;
        }
        // One monitoring PC at a time: a different PC waits (and says so) unless it asks to take over. The same PC reconnecting always replaces its own old link.
        if (agent is { } cur && cur.Ws.State == WebSocketState.Open && cur.PcId != pc && !take)
        {
            log?.Invoke($"second monitoring PC refused from {from} (another PC is connected)");
            await ws.CloseAsync(WebSocketCloseStatus.EndpointUnavailable, "busy", ct);
            return;
        }
        me.PcId = pc;
        var old = Interlocked.Exchange(ref agent, me);
        if (old is not null) { Fail(old); try { old.Ws.Abort(); } catch { } }
        log?.Invoke($"monitoring PC connected from {from}");
        await RelayRules.SendTextAsync(ws, me.Send, new { ok = true }, ct); // tells the PC it is in, before any viewer asks
        try
        {
            while (await RelayRules.ReceiveAsync(ws, RelayRules.Chunk + 4096, ct) is { } m)
            {
                if (m.Type == WebSocketMessageType.Text)
                {
                    using var doc = JsonDocument.Parse(m.Data);
                    var id = doc.RootElement.GetProperty("id").GetInt32();
                    if (!me.Pending.TryGetValue(id, out var p)) continue;
                    var headers = doc.RootElement.GetProperty("headers").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetString() ?? "");
                    p.Head.TrySetResult(new Head(doc.RootElement.GetProperty("status").GetInt32(), headers));
                }
                else if (m.Data.Length >= 4 && me.Pending.TryGetValue(BinaryPrimitives.ReadInt32BigEndian(m.Data), out var p))
                    p.Body.Writer.TryWrite(m.Data[4..]);
            }
        }
        catch (Exception e) when (e is WebSocketException or JsonException or KeyNotFoundException or InvalidOperationException or OperationCanceledException) { }
        finally
        {
            Interlocked.CompareExchange(ref agent, null, me);
            Fail(me);
            log?.Invoke("monitoring PC disconnected");
        }
    }

    static void Fail(Agent a)
    {
        foreach (var p in a.Pending.Values) { p.Head.TrySetException(new IOException("monitoring PC disconnected")); p.Body.Writer.TryComplete(new IOException("monitoring PC disconnected")); }
    }

    public async Task ForwardAsync(HttpContext ctx)
    {
        var target = ctx.Features.Get<IHttpRequestFeature>()?.RawTarget ?? ctx.Request.Path + ctx.Request.QueryString;
        var method = ctx.Request.Method;
        if (!RelayRules.Allowed(method, target))
        {
            ctx.Response.StatusCode = method is "GET" or "HEAD" ? 404 : 405;
            log?.Invoke($"{method} {target.Split('?')[0]} {ctx.Response.StatusCode}");
            return;
        }
        var data = RelayRules.IsDataApi(target);
        if (data && !secure(ctx)) { await ApiFail(ctx, 403, "https_required", "Use https."); return; }
        string? body = null;
        if (method is not ("GET" or "HEAD"))
        {
            // A custom header cannot be sent by another site's form or image, so this is the cross-site request check.
            if (!ctx.Request.Headers.ContainsKey("X-APM-Request")) { await Json(ctx, 403, "Request not allowed."); return; }
            if (RelayRules.IsCredentialPost(method, target) && !secure(ctx)) { await Json(ctx, 403, "remote login not enabled"); return; }
            if (ctx.Request.ContentLength > RelayRules.MaxBody) { await Json(ctx, 413, "Request too large."); return; }
            var buf = new byte[RelayRules.MaxBody + 1]; var n = 0; int r;
            while (n < buf.Length && (r = await ctx.Request.Body.ReadAsync(buf.AsMemory(n), ctx.RequestAborted)) > 0) n += r;
            if (n > RelayRules.MaxBody) { await Json(ctx, 413, "Request too large."); return; }
            if (n > 0)
            {
                if (ctx.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true) { await Json(ctx, 415, "JSON only."); return; }
                body = Convert.ToBase64String(buf, 0, n);
            }
        }
        for (var attempt = 0; attempt < 2; attempt++)
        {
        // The PC reconnects within seconds when its link blips: wait for it instead of failing at once.
        for (var w = 0; agent is null && w < 32 && !ctx.RequestAborted.IsCancellationRequested; w++) await Task.Delay(250);
        var a = agent;
        if (a is null)
        {
            if (data) await ApiFail(ctx, 503, "monitor_offline", "The monitoring PC is not reachable. Try again in a few minutes.");
            else await Plain(ctx, 503, "The monitoring PC is offline. This page shows the APM Inactive Automation monitor when it is connected.");
            return;
        }
        if (data ? Interlocked.Increment(ref dataInFlight) > MaxDataInFlight : Interlocked.Increment(ref inFlight) > MaxInFlight)
        {
            if (data) Interlocked.Decrement(ref dataInFlight); else Interlocked.Decrement(ref inFlight);
            if (data) { ctx.Response.Headers.RetryAfter = "5"; await ApiFail(ctx, 429, "rate_limited", "Too many requests at once. Try again in a moment."); }
            else await Plain(ctx, 503, "Too many requests at once. Try again in a moment.");
            return;
        }
        var id = Interlocked.Increment(ref nextId);
        var p = new Pending();
        a.Pending[id] = p;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        cts.CancelAfter(Timeout);
        try
        {
            await RelayRules.SendTextAsync(a.Ws, a.Send, new { id, method, path = target, cookie = data ? null : RelayRules.SessionCookie(ctx.Request.Headers.Cookie.ToString()), body,
                apiKey = data ? RelayRules.ApiKey(ctx.Request.Headers["X-API-Key"].ToString()) : null, gzip = ctx.Request.Headers.AcceptEncoding.ToString().Contains("gzip") }, cts.Token);
            var head = await p.Head.Task.WaitAsync(cts.Token);
            ctx.Response.StatusCode = head.Status;
            foreach (var h in RelayRules.Headers)
                if (head.Headers.TryGetValue(h, out var v)) ctx.Response.Headers[h] = v;
            if (head.Headers.TryGetValue("Set-Cookie", out var setCookie) && RelayRules.NormalizeSetCookie(setCookie, secure(ctx)) is { } ours) ctx.Response.Headers.SetCookie = ours;
            await foreach (var chunk in p.Body.Reader.ReadAllAsync(cts.Token))
            {
                if (chunk.Length == 0) break;
                await ctx.Response.Body.WriteAsync(chunk, cts.Token);
            }
            log?.Invoke($"{method} {target.Split('?')[0]} {head.Status}");
            return;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or WebSocketException or TimeoutException)
        {
            try { await RelayRules.SendTextAsync(a.Ws, a.Send, new { id, cancel = true }, CancellationToken.None); } catch { }
            // A plain read that lost the PC link before any answer is asked once more (writes never are: they may have been done).
            if (attempt == 0 && method == "GET" && e is IOException or WebSocketException && !ctx.Response.HasStarted && !ctx.RequestAborted.IsCancellationRequested)
            { log?.Invoke($"{method} {target.Split('?')[0]} retry after {e.GetType().Name}"); continue; }
            if (!ctx.Response.HasStarted && !ctx.RequestAborted.IsCancellationRequested)
            {
                if (data) await ApiFail(ctx, 503, "monitor_offline", "The monitoring PC did not answer. Try again in a few minutes.");
                else await Plain(ctx, 504, "The monitoring PC did not answer in time or went offline. Try again.");
            }
            else ctx.Abort(); // half-sent download: break it so the browser shows a failed download, not a short file
            log?.Invoke($"{method} {target.Split('?')[0]} failed: {e.GetType().Name}");
        }
        finally
        {
            a.Pending.TryRemove(id, out _);
            if (data) Interlocked.Decrement(ref dataInFlight); else Interlocked.Decrement(ref inFlight);
        }
        return;
        }
    }

    static Task Json(HttpContext ctx, int status, string error) { ctx.Response.StatusCode = status; return ctx.Response.WriteAsJsonAsync(new { error }); }

    static Task ApiFail(HttpContext ctx, int status, string code, string message)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        return ctx.Response.WriteAsync(RelayRules.ApiError(code, message));
    }

    static async Task Plain(HttpContext ctx, int status, string text)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        await ctx.Response.WriteAsync(text);
    }
}

/// <summary>Monitoring-PC side: connects out to the relay and answers forwarded requests from the local app.</summary>
/// <summary>The relay's own certificate for an internal setup with no domain: made once for the server's IP, kept in a folder, and checked
/// by the monitoring PC through its SHA-256 fingerprint (the PC trusts that one certificate and nothing else).</summary>
public static class RelayCert
{
    /// <summary>Loads relay-cert.pfx from <paramref name="dir"/>, or makes it (valid 10 years) when missing or made for another host.
    /// Also writes relay-cert.cer (the public part, for staff to install) next to it.</summary>
    public static X509Certificate2 LoadOrCreate(string dir, string host)
    {
        Directory.CreateDirectory(dir);
        var pfx = Path.Combine(dir, "relay-cert.pfx"); var hostFile = Path.Combine(dir, "relay-cert.host"); var cer = Path.Combine(dir, "relay-cert.cer");
        if (File.Exists(pfx) && File.Exists(hostFile) && File.ReadAllText(hostFile).Trim() == host)
        {
            try { return X509CertificateLoader.LoadPkcs12(File.ReadAllBytes(pfx), null, X509KeyStorageFlags.DefaultKeySet); }
            catch (CryptographicException) { } // damaged: make a new one below
        }
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=APM IA relay", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var san = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(host, out var ip)) san.AddIpAddress(ip); else san.AddDnsName(host);
        san.AddIpAddress(IPAddress.Loopback); san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        var now = DateTimeOffset.UtcNow;
        using var made = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        var bytes = made.Export(X509ContentType.Pfx);
        File.WriteAllBytes(pfx, bytes);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(pfx, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllText(hostFile, host);
        File.WriteAllBytes(cer, made.Export(X509ContentType.Cert));
        return X509CertificateLoader.LoadPkcs12(bytes, null, X509KeyStorageFlags.DefaultKeySet);
    }

    /// <summary>64 hex digits, upper case, no separators: the form compared and saved.</summary>
    public static string Normalize(string? fingerprint) => new string((fingerprint ?? "").Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
    /// <summary>The same with a colon between bytes, for showing to people.</summary>
    public static string Pretty(string normalized) => string.Join(':', Enumerable.Range(0, normalized.Length / 2).Select(i => normalized.Substring(i * 2, 2)));
    public static string Fingerprint(X509Certificate c) => Convert.ToHexString(SHA256.HashData(c.GetRawCertData()));
    public static bool IsValidPin(string? pin) => Normalize(pin).Length == 64;

    /// <summary>Public download of the certificate (not secret) at /relay-certificate.cer, so staff can install it. Call before RelayHub.Map.</summary>
    public static void MapDownload(WebApplication app, X509Certificate2 cert)
    {
        var der = cert.Export(X509ContentType.Cert);
        ((IApplicationBuilder)app).Map(new PathString("/relay-certificate.cer"), b => b.Run(async ctx =>
        {
            ctx.Response.ContentType = "application/x-x509-ca-cert";
            ctx.Response.Headers.ContentDisposition = "attachment; filename=apm-ia-relay.cer";
            await ctx.Response.Body.WriteAsync(der, ctx.RequestAborted);
        }));
    }
}

public static class RelayAgent
{
    public enum Outcome { Closed, WrongKey, Busy }

    /// <summary>The client the agent asks this PC's own app with. No cookie jar: every request carries only its own caller's session,
    /// so one person's sign-in can never answer a phone or a visitor who has none.</summary>
    public static HttpClient LocalClient() => new(new SocketsHttpHandler { UseCookies = false, UseProxy = false, AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>Runs one connection until it closes. Throws on connect errors.</summary>
    /// <param name="remoteLogin">Whether this PC allows people to sign in through the relay (only ever true on a wss:// relay address).</param>
    public static async Task<Outcome> RunAsync(Uri server, string key, Uri local, HttpClient http, Action? connected, CancellationToken ct, Func<bool>? remoteLogin = null, string? pin = null, string? pcId = null, bool take = false)
    {
        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        // With a saved fingerprint the relay is trusted if, and only if, its certificate has exactly that fingerprint. Without one, normal validation.
        var want = RelayCert.Normalize(pin);
        if (want.Length > 0) ws.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && RelayCert.Fingerprint(cert) == want;
        await ws.ConnectAsync(server, ct);
        var send = new SemaphoreSlim(1, 1);
        var hello = await RelayRules.ReceiveAsync(ws, 1024, ct) ?? throw new IOException("relay closed before the challenge");
        var nonce = JsonDocument.Parse(hello.Data).RootElement.GetProperty("nonce").GetString()!;
        await RelayRules.SendTextAsync(ws, send, new { proof = RelayRules.Proof(key, nonce), pc = pcId, take }, ct);
        var running = new ConcurrentDictionary<int, CancellationTokenSource>();
        var first = true;
        try
        {
            while (true)
            {
                var m = await RelayRules.ReceiveAsync(ws, RelayRules.MaxRequestFrame, ct);
                if (m is null) return ws.CloseStatus == WebSocketCloseStatus.PolicyViolation ? Outcome.WrongKey : ws.CloseStatus == WebSocketCloseStatus.EndpointUnavailable ? Outcome.Busy : Outcome.Closed;
                if (m.Value.Type != WebSocketMessageType.Text) continue;
                using var doc = JsonDocument.Parse(m.Value.Data);
                if (first && doc.RootElement.TryGetProperty("ok", out _)) { first = false; connected?.Invoke(); continue; }
                var id = doc.RootElement.GetProperty("id").GetInt32();
                if (doc.RootElement.TryGetProperty("cancel", out _)) { if (running.TryRemove(id, out var c)) Stop(c); continue; }
                var method = doc.RootElement.GetProperty("method").GetString() ?? "";
                var path = doc.RootElement.GetProperty("path").GetString() ?? "";
                var cookie = doc.RootElement.TryGetProperty("cookie", out var ck) ? ck.GetString() : null;
                var body = doc.RootElement.TryGetProperty("body", out var bd) && bd.ValueKind == JsonValueKind.String ? Convert.FromBase64String(bd.GetString()!) : null;
                var apiKey = doc.RootElement.TryGetProperty("apiKey", out var ak) && ak.ValueKind == JsonValueKind.String ? ak.GetString() : null;
                var gzip = doc.RootElement.TryGetProperty("gzip", out var gz) && gz.ValueKind == JsonValueKind.True;
                var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                running[id] = cts;
                _ = Task.Run(async () =>
                {
                    var sent = new System.Runtime.CompilerServices.StrongBox<bool>();
                    try { await AnswerAsync(ws, send, id, method, path, cookie, body, apiKey, gzip, local, http, remoteLogin?.Invoke() ?? false, cts.Token, sent); }
                    catch
                    {
                        // The app on this PC failed to answer (restarting, busy, crashed): say so at once instead of leaving the viewer to wait out the 180 s limit.
                        if (!sent.Value && !cts.IsCancellationRequested)
                            try { await RelayRules.SendTextAsync(ws, send, new { id, status = 502, headers = new Dictionary<string, string> { ["Content-Type"] = "text/plain" } }, CancellationToken.None); await RelayRules.SendChunkAsync(ws, send, id, Encoding.UTF8.GetBytes("The monitor on the PC did not answer. Try again."), CancellationToken.None); await RelayRules.SendChunkAsync(ws, send, id, ReadOnlyMemory<byte>.Empty, CancellationToken.None); } catch { }
                    } // the viewer's request fails on the server side; this connection carries on
                    finally { running.TryRemove(id, out _); cts.Dispose(); }
                }, CancellationToken.None);
            }
        }
        finally { foreach (var c in running.Values) Stop(c); }

        // A request that finishes at this very moment has already disposed its source.
        static void Stop(CancellationTokenSource c) { try { c.Cancel(); } catch (ObjectDisposedException) { } }
    }

    static async Task AnswerAsync(WebSocket ws, SemaphoreSlim send, int id, string method, string path, string? cookie, byte[]? body, string? apiKey, bool gzip, Uri local, HttpClient http, bool remoteLogin, CancellationToken ct, System.Runtime.CompilerServices.StrongBox<bool> sent)
    {
        if (!RelayRules.Allowed(method, path)) // second guard: never trust the server's filter alone
        {
            await RelayRules.SendTextAsync(ws, send, new { id, status = 404, headers = new Dictionary<string, string>() }, ct);
            await RelayRules.SendChunkAsync(ws, send, id, ReadOnlyMemory<byte>.Empty, ct);
            return;
        }
        var write = method is not ("GET" or "HEAD");
        var data = RelayRules.IsDataApi(path);
        if (data && !remoteLogin) // a key must not travel unless the PC's own link is wss:// and remote access is on
        {
            await RelayRules.SendTextAsync(ws, send, new { id, status = 403, headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" } }, ct);
            await RelayRules.SendChunkAsync(ws, send, id, Encoding.UTF8.GetBytes(RelayRules.ApiError("remote_off", "Remote access is switched off on the monitoring PC.")), ct);
            await RelayRules.SendChunkAsync(ws, send, id, ReadOnlyMemory<byte>.Empty, ct);
            return;
        }
        if (write && !remoteLogin) // this PC has not switched on remote sign-in (or its relay address is not wss://)
        {
            await RelayRules.SendTextAsync(ws, send, new { id, status = 403, headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" } }, ct);
            await RelayRules.SendChunkAsync(ws, send, id, Encoding.UTF8.GetBytes("{\"error\":\"remote login not enabled\"}"), ct);
            await RelayRules.SendChunkAsync(ws, send, id, ReadOnlyMemory<byte>.Empty, ct);
            return;
        }
        using var req = new HttpRequestMessage(new HttpMethod(method), new Uri(local, path));
        req.Headers.Add("X-ApmIa-Remote", "1");
        if (!write && (!data || gzip)) req.Headers.Add("Accept-Encoding", "gzip"); // the PC compresses scripts and lists; every browser reads gzip, a program only if it says so
        if (data && RelayRules.ApiKey(apiKey) is { } k) req.Headers.Add("X-API-Key", k);
        if (write) req.Headers.Add("X-APM-Request", "local"); // the relay already required the viewer to send its own
        if (RelayRules.SessionCookie(cookie) is { } session) req.Headers.Add("Cookie", session);
        if (body is { Length: > 0 and <= RelayRules.MaxBody }) { req.Content = new ByteArrayContent(body); req.Content.Headers.ContentType = new("application/json"); }
        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        var headers = new Dictionary<string, string>();
        foreach (var h in RelayRules.Headers)
            if (res.Headers.TryGetValues(h, out var v) || res.Content.Headers.TryGetValues(h, out v)) headers[h] = string.Join(", ", v);
        if (res.Headers.TryGetValues("Set-Cookie", out var cookies))
            foreach (var raw in cookies) if (RelayRules.NormalizeSetCookie(raw, false) is { } kept) { headers["Set-Cookie"] = kept; break; }
        sent.Value = true;
        await RelayRules.SendTextAsync(ws, send, new { id, status = (int)res.StatusCode, headers }, ct);
        await using var answer = await res.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[RelayRules.Chunk];
        int n;
        while ((n = await answer.ReadAsync(buffer, ct)) > 0) await RelayRules.SendChunkAsync(ws, send, id, buffer.AsMemory(0, n), ct);
        await RelayRules.SendChunkAsync(ws, send, id, ReadOnlyMemory<byte>.Empty, ct);
    }
}
