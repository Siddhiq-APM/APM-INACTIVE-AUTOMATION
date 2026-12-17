using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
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

/// <summary>What a remote viewer may ask for: viewing and downloads only, GET/HEAD, exact paths.</summary>
public static partial class RelayRules
{
    static readonly HashSet<string> Exact = new(StringComparer.Ordinal)
    {
        "/", "/index.html", "/app.js", "/styles.css", "/favicon.ico",
        "/api/status", "/api/attention", "/api/categories", "/api/devices", "/api/events", "/api/health", "/api/issues",
        "/api/reports/summary.xlsx", "/api/reports/categories.xlsx", "/api/reports/logs.zip", "/api/diagnostics.zip",
    };

    [GeneratedRegex(@"^/api/devices/\d{15}$|^/api/events/[A-Za-z0-9-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    /// <summary>Response headers passed through to the viewer; nothing else is copied.</summary>
    public static readonly string[] Headers = ["Content-Type", "Content-Disposition", "Content-Security-Policy",
        "X-Content-Type-Options", "X-Frame-Options", "Referrer-Policy", "Cache-Control"];

    /// <param name="target">The raw request target (path and query) as the viewer sent it.</param>
    public static bool Allowed(string method, string target)
    {
        if (method is not ("GET" or "HEAD")) return false;
        var path = target.Split('?', 2)[0];
        if (path.Length == 0 || path.Contains('%') || path.Contains('\\') || path.Contains("//") || path.Contains("..")) return false;
        return Exact.Contains(path) || Pattern().IsMatch(path);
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
public sealed class RelayHub(string key, Action<string>? log = null)
{
    public const int MaxInFlight = 20;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(180);

    sealed record Head(int Status, Dictionary<string, string> Headers);
    sealed class Pending
    {
        public readonly TaskCompletionSource<Head> Head = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly Channel<byte[]> Body = Channel.CreateUnbounded<byte[]>();
    }
    sealed class Agent(WebSocket ws)
    {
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
        var me = new Agent(ws);
        await RelayRules.SendTextAsync(ws, me.Send, new { nonce }, ct);
        var answer = await RelayRules.ReceiveAsync(ws, 1024, ct);
        string? proof = null;
        try { if (answer is { Type: WebSocketMessageType.Text } a) proof = JsonDocument.Parse(a.Data).RootElement.GetProperty("proof").GetString(); }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
        var expected = Encoding.UTF8.GetBytes(RelayRules.Proof(key, nonce));
        if (proof is null || !CryptographicOperations.FixedTimeEquals(expected, Encoding.UTF8.GetBytes(proof)))
        {
            log?.Invoke($"monitoring PC rejected (wrong key) from {from}");
            await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "wrong key", ct);
            return;
        }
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
        var a = agent;
        if (a is null) { await Plain(ctx, 503, "The monitoring PC is offline. This page shows the APM Inactive Automation monitor when it is connected."); return; }
        if (Interlocked.Increment(ref inFlight) > MaxInFlight)
        {
            Interlocked.Decrement(ref inFlight);
            await Plain(ctx, 503, "Too many requests at once. Try again in a moment.");
            return;
        }
        var id = Interlocked.Increment(ref nextId);
        var p = new Pending();
        a.Pending[id] = p;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        cts.CancelAfter(Timeout);
        try
        {
            await RelayRules.SendTextAsync(a.Ws, a.Send, new { id, method, path = target }, cts.Token);
            var head = await p.Head.Task.WaitAsync(cts.Token);
            ctx.Response.StatusCode = head.Status;
            foreach (var h in RelayRules.Headers)
                if (head.Headers.TryGetValue(h, out var v)) ctx.Response.Headers[h] = v;
            await foreach (var chunk in p.Body.Reader.ReadAllAsync(cts.Token))
            {
                if (chunk.Length == 0) break;
                await ctx.Response.Body.WriteAsync(chunk, cts.Token);
            }
            log?.Invoke($"{method} {target.Split('?')[0]} {head.Status}");
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or WebSocketException or TimeoutException)
        {
            try { await RelayRules.SendTextAsync(a.Ws, a.Send, new { id, cancel = true }, CancellationToken.None); } catch { }
            if (!ctx.Response.HasStarted && !ctx.RequestAborted.IsCancellationRequested)
                await Plain(ctx, 504, "The monitoring PC did not answer in time or went offline. Try again.");
            else ctx.Abort(); // half-sent download: break it so the browser shows a failed download, not a short file
            log?.Invoke($"{method} {target.Split('?')[0]} failed: {e.GetType().Name}");
        }
        finally
        {
            a.Pending.TryRemove(id, out _);
            Interlocked.Decrement(ref inFlight);
        }
    }

    static async Task Plain(HttpContext ctx, int status, string text)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        await ctx.Response.WriteAsync(text);
    }
}

/// <summary>Monitoring-PC side: connects out to the relay and answers forwarded requests from the local app.</summary>
public static class RelayAgent
{
    public enum Outcome { Closed, WrongKey }

    /// <summary>Runs one connection until it closes. Throws on connect errors.</summary>
    public static async Task<Outcome> RunAsync(Uri server, string key, Uri local, HttpClient http, Action? connected, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        await ws.ConnectAsync(server, ct);
        var send = new SemaphoreSlim(1, 1);
        var hello = await RelayRules.ReceiveAsync(ws, 1024, ct) ?? throw new IOException("relay closed before the challenge");
        var nonce = JsonDocument.Parse(hello.Data).RootElement.GetProperty("nonce").GetString()!;
        await RelayRules.SendTextAsync(ws, send, new { proof = RelayRules.Proof(key, nonce) }, ct);
        var running = new ConcurrentDictionary<int, CancellationTokenSource>();
        var first = true;
        try
        {
            while (true)
            {
                var m = await RelayRules.ReceiveAsync(ws, 16 * 1024, ct);
                if (m is null) return ws.CloseStatus == WebSocketCloseStatus.PolicyViolation ? Outcome.WrongKey : Outcome.Closed;
                if (m.Value.Type != WebSocketMessageType.Text) continue;
                using var doc = JsonDocument.Parse(m.Value.Data);
                if (first && doc.RootElement.TryGetProperty("ok", out _)) { first = false; connected?.Invoke(); continue; }
                var id = doc.RootElement.GetProperty("id").GetInt32();
                if (doc.RootElement.TryGetProperty("cancel", out _)) { if (running.TryRemove(id, out var c)) Stop(c); continue; }
                var method = doc.RootElement.GetProperty("method").GetString() ?? "";
                var path = doc.RootElement.GetProperty("path").GetString() ?? "";
                var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                running[id] = cts;
                _ = Task.Run(async () =>
                {
                    try { await AnswerAsync(ws, send, id, method, path, local, http, cts.Token); }
                    catch { } // the viewer's request fails on the server side; this connection carries on
                    finally { running.TryRemove(id, out _); cts.Dispose(); }
                }, CancellationToken.None);
            }
        }
        finally { foreach (var c in running.Values) Stop(c); }

        // A request that finishes at this very moment has already disposed its source.
        static void Stop(CancellationTokenSource c) { try { c.Cancel(); } catch (ObjectDisposedException) { } }
    }

    static async Task AnswerAsync(WebSocket ws, SemaphoreSlim send, int id, string method, string path, Uri local, HttpClient http, CancellationToken ct)
    {
        if (!RelayRules.Allowed(method, path)) // second guard: never trust the server's filter alone
        {
            await RelayRules.SendTextAsync(ws, send, new { id, status = 404, headers = new Dictionary<string, string>() }, ct);
            await RelayRules.SendChunkAsync(ws, send, id, ReadOnlyMemory<byte>.Empty, ct);
            return;
        }
        using var req = new HttpRequestMessage(method == "HEAD" ? HttpMethod.Head : HttpMethod.Get, new Uri(local, path));
        req.Headers.Add("X-ApmIa-Remote", "1");
        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        var headers = new Dictionary<string, string>();
        foreach (var h in RelayRules.Headers)
            if (res.Headers.TryGetValues(h, out var v) || res.Content.Headers.TryGetValues(h, out v)) headers[h] = string.Join(", ", v);
        await RelayRules.SendTextAsync(ws, send, new { id, status = (int)res.StatusCode, headers }, ct);
        await using var body = await res.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[RelayRules.Chunk];
        int n;
        while ((n = await body.ReadAsync(buffer, ct)) > 0) await RelayRules.SendChunkAsync(ws, send, id, buffer.AsMemory(0, n), ct);
        await RelayRules.SendChunkAsync(ws, send, id, ReadOnlyMemory<byte>.Empty, ct);
    }
}
