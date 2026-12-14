using System.Net;
using ApmIa;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

static class RelayTests
{
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        // Only viewing and downloads reach the monitoring PC.
        foreach (var p in new[] { "/", "/index.html", "/app.js", "/styles.css", "/api/status", "/api/attention", "/api/categories",
            "/api/devices", "/api/devices/861329081155377", "/api/events", "/api/events/a1b2-c3", "/api/health", "/api/issues",
            "/api/reports/summary.xlsx", "/api/reports/categories.xlsx", "/api/reports/logs.zip", "/api/diagnostics.zip" })
        {
            T.True(RelayRules.Allowed("GET", p), "allowed " + p);
            T.True(RelayRules.Allowed("HEAD", p), "head " + p);
        }
        foreach (var p in new[] { "/api/settings", "/api/credentials", "/api/storage", "/api/monitor/stop", "/api/data/clear",
            "/api/../api/settings", "/api/%2e%2e/settings", "//api/settings", "/API/SETTINGS", "/api/status/", "/api/devices/x/../../settings",
            "/api/devices/86132908115537a", "/api\\settings", "/relay/connect", "/app.js/", "/data/state.json", "" })
            T.False(RelayRules.Allowed("GET", p), "refused " + p);
        foreach (var m in new[] { "POST", "PUT", "DELETE", "PATCH", "OPTIONS" })
            T.False(RelayRules.Allowed(m, "/api/status"), "method " + m);

        // The key never travels: the PC answers a nonce with an HMAC.
        T.Equal("BC3yX50ZgYZt/KuLzm9ONyEWhhawoC2UqHnCnp9xC1g=", RelayRules.Proof("secret", "bm9uY2U="), "HMAC-SHA256 proof");
        T.False(RelayRules.Proof("secret", "bm9uY2U=") == RelayRules.Proof("other", "bm9uY2U="), "proof depends on the key");
        // Settings on the monitoring PC: address + key, key DPAPI-encrypted and never handed back.
        var dir = Path.Combine(Path.GetTempPath(), "apmia-relay-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cfg = new RelayConfig(dir);
            T.True(cfg.Read() is null, "nothing saved: off");
            T.True(RelayConfig.Validate("http://78.46.190.117:50201", "0123456789abcdef", false) is not null, "address must be ws:// or wss://");
            T.True(RelayConfig.Validate("ws://78.46.190.117:50201/relay/connect", "short", false) is not null, "key at least 16 characters");
            T.True(RelayConfig.Validate("ws://78.46.190.117:50201/relay/connect", "", false) is not null, "first save needs a key");
            T.True(RelayConfig.Validate("ws://78.46.190.117:50201/relay/connect", "", true) is null, "later saves may keep the stored key");
            T.True(RelayConfig.Validate("ws://78.46.190.117:50201/relay/connect", "0123456789abcdef", false) is null, "valid");
            cfg.Save(new RelaySettings("ws://78.46.190.117:50201/relay/connect", "0123456789abcdef"));
            T.Equal("0123456789abcdef", cfg.Read()?.Key, "round trip");
            T.False(File.ReadAllText(Path.Combine(dir, "relay.dpapi")).Contains("0123456789abcdef"), "key encrypted on disk");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }

        await EndToEnd();
    }

    static async Task<(WebApplication App, Uri Url)> Start(Action<WebApplication> map)
    {
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        var app = b.Build();
        map(app);
        await app.StartAsync();
        return (app, new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()));
    }

    static async Task EndToEnd()
    {
        var big = Enumerable.Range(0, 5 * 1024 * 1024).Select(i => (byte)(i * 31)).ToArray();
        var settingsCalls = 0;
        var hang = new TaskCompletionSource();
        var (local, localUrl) = await Start(app =>
        {
            app.MapGet("/api/status", (HttpRequest r) => Results.Json(new { remote = r.Headers["X-ApmIa-Remote"].ToString() }));
            app.MapGet("/api/settings", () => { settingsCalls++; return "secret settings"; });
            app.MapGet("/api/reports/summary.xlsx", (HttpResponse r) => { r.Headers.ContentDisposition = "attachment; filename=report.xlsx"; return Results.Bytes(big, "application/octet-stream"); });
            app.MapGet("/api/diagnostics.zip", async (HttpResponse r, CancellationToken ct) =>
            {
                await r.Body.WriteAsync(big.AsMemory(0, 1024 * 1024), ct);
                await r.Body.FlushAsync(ct);
                await hang.Task.WaitAsync(ct); // stays mid-download until the agent goes away
            });
        });
        var hub = new RelayHub("test-key-0123456789");
        var (relay, relayUrl) = await Start(hub.Map);
        var ws = new Uri(relayUrl.ToString().Replace("http://", "ws://") + "relay/connect");
        using var viewer = new HttpClient { BaseAddress = relayUrl, Timeout = TimeSpan.FromSeconds(30) };
        using var http = new HttpClient();
        try
        {
            T.Equal(HttpStatusCode.ServiceUnavailable, (await viewer.GetAsync("/api/status")).StatusCode, "no PC: offline page");
            T.Equal(RelayAgent.Outcome.WrongKey, await RelayAgent.RunAsync(ws, "wrong-key-000000000", localUrl, http, null, default), "wrong key rejected");
            T.False(hub.Connected, "wrong key never connects");

            using var stop = new CancellationTokenSource();
            var said = new TaskCompletionSource();
            var agent = Task.Run(() => RelayAgent.RunAsync(ws, "test-key-0123456789", localUrl, http, () => said.TrySetResult(), stop.Token));
            for (var i = 0; i < 100 && !hub.Connected; i++) await Task.Delay(50);
            T.True(hub.Connected, "agent connected");
            T.True(await Task.WhenAny(said.Task, Task.Delay(5000)) == said.Task, "the PC learns it is connected before any viewer asks");

            var st = await viewer.GetStringAsync("/api/status");
            T.True(st.Contains("\"remote\":\"1\""), "remote header reaches the app: " + st);
            T.Equal(HttpStatusCode.MethodNotAllowed, (await viewer.PostAsync("/api/monitor/stop", null)).StatusCode, "POST refused");
            T.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync("/api/settings")).StatusCode, "settings refused");
            T.Equal(0, settingsCalls, "refused requests never reach the PC");

            using var rep = await viewer.GetAsync("/api/reports/summary.xlsx");
            T.True((await rep.Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(big), "5 MB report intact");
            T.Equal("attachment; filename=report.xlsx", rep.Content.Headers.ContentDisposition?.ToString(), "download name passes");

            using var dl = await viewer.GetAsync("/api/diagnostics.zip", HttpCompletionOption.ResponseHeadersRead);
            var s = await dl.Content.ReadAsStreamAsync();
            var got = 0; var buf = new byte[65536];
            while (got < 512 * 1024) got += await s.ReadAsync(buf);
            stop.Cancel(); // the PC goes away mid-download
            var broke = false;
            try { while (await s.ReadAsync(buf) > 0) { } } catch (Exception e) when (e is IOException or HttpRequestException) { broke = true; }
            T.True(broke, "half-sent download fails instead of ending short");
            try { await agent; } catch (OperationCanceledException) { }
            for (var i = 0; i < 100 && hub.Connected; i++) await Task.Delay(50);
            T.Equal(HttpStatusCode.ServiceUnavailable, (await viewer.GetAsync("/api/status")).StatusCode, "PC gone: offline page again");
        }
        finally
        {
            hang.TrySetResult();
            await relay.StopAsync(); await local.StopAsync();
        }
    }
}
