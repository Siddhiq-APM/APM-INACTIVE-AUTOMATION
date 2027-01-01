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
        foreach (var p in new[] { "/", "/index.html", "/app.js", "/styles.css", "/inter.woff2", "/logo.png", "/api/status", "/api/attention", "/api/categories",
            "/api/devices", "/api/devices/861329081155377", "/api/events", "/api/events/a1b2-c3", "/api/health", "/api/issues",
            "/api/reports/summary.xlsx", "/api/reports/categories.xlsx", "/api/reports/logs.zip", "/api/diagnostics.zip" })
        {
            T.True(RelayRules.Allowed("GET", p), "allowed " + p);
            T.True(RelayRules.Allowed("HEAD", p), "head " + p);
        }
        // Every script the sign-in page adds must reach a remote viewer too (qr.js was missing: no QR code on the website).
        var repo = new DirectoryInfo(AppContext.BaseDirectory); while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "Relay.cs"))) repo = repo.Parent;
        // Screen files asked for with ?v= are kept by the browser for a day, so every tag must be this release's
        // version: an unchanged tag left the old screens running on a new server (the Data API tab never appeared).
        var release = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(Path.Combine(repo!.FullName, "ApmIa.csproj")), "<Version>(.+)</Version>").Groups[1].Value;
        foreach (var page in new[] { "index.html", "login.js" })
            foreach (System.Text.RegularExpressions.Match tag in System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(Path.Combine(repo.FullName, "wwwroot", page)), @"\?v=([\w.-]+)"))
                T.Equal(release, tag.Groups[1].Value, "release tag in " + page);
        var scripts = System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(Path.Combine(repo!.FullName, "wwwroot", "login.js")), @"'(/[\w.-]+\.js)\?v=");
        T.True(scripts.Count >= 3, "found the scripts login.js loads");
        foreach (System.Text.RegularExpressions.Match m in scripts) T.True(RelayRules.Allowed("GET", m.Groups[1].Value + "?v=1"), "allowed " + m.Groups[1].Value);
        T.False(RelayRules.Allowed("POST", "/api/auth/register"), "nobody registers through the relay");
        T.True(RelayRules.Allowed("POST", "/api/users/5/approve") && RelayRules.IsCredentialPost("POST", "/api/users/5/reject"), "an admin approves remotely, over https only");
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
        // Login and follow-up routes (follow-up spec, relay): POST only for the three auth routes, any method for /api/followup/**
        T.True(RelayRules.Allowed("POST", "/api/auth/login") && RelayRules.Allowed("POST", "/api/auth/logout") && RelayRules.Allowed("POST", "/api/auth/password"), "login_route_allowed_for_post");
        T.False(RelayRules.Allowed("GET", "/api/auth/login"), "login_route_allowed_for_post_only: GET");
        T.False(RelayRules.Allowed("PUT", "/api/auth/login"), "login_route_allowed_for_post_only: PUT");
        T.True(RelayRules.Allowed("GET", "/api/me") && RelayRules.Allowed("GET", "/api/auth/state") && RelayRules.Allowed("GET", "/login.js") && RelayRules.Allowed("GET", "/followup.js"), "the page can ask who is signed in and load its login script");
        foreach (var m in new[] { "GET", "POST", "PUT", "PATCH", "DELETE" }) T.True(RelayRules.Allowed(m, "/api/followup/queue/today"), "followup_routes_allowed " + m);
        foreach (var p in new[] { "/api/followup", "/api/followup/", "/api/followup/../settings", "/api/followupx/a", "/api/followup/a%2f..%2fsettings" }) T.False(RelayRules.Allowed("POST", p), "followup path refused " + p);
        foreach (var (m, p) in new[] { ("POST", "/api/auth/setup"), ("POST", "/api/users/5/other"), ("POST", "/api/users/x/reset"), ("PUT", "/api/users"), ("DELETE", "/api/users/5/reset"),
                     ("GET", "/api/settings"), ("POST", "/api/settings"), ("GET", "/api/credentials"), ("POST", "/api/credentials"), ("POST", "/api/relay"), ("POST", "/api/monitor/start") })
            T.False(RelayRules.Allowed(m, p), "settings_and_credentials_still_blocked_on_relay: " + m + " " + p);
        foreach (var (m, p) in new[] { ("POST", "/api/users"), ("GET", "/api/users"), ("POST", "/api/users/5/reset"), ("POST", "/api/users/5/deactivate"), ("POST", "/api/users/5/access") }) T.True(RelayRules.Allowed(m, p), "user_management_allowed_on_relay: " + m + " " + p);
        foreach (var p in new[] { "/api/users", "/api/users/5/reset", "/api/users/5/deactivate" }) T.True(RelayRules.IsCredentialPost("POST", p), "user_posts_need_https: " + p);
        T.True(RelayRules.NormalizeSetCookie("apm_session=abc; Path=/", true)!.Contains("Max-Age=31536000"), "the cookie lasts a year; the PC ends the session after 30 idle days");
        T.True(RelayRules.Allowed("GET", "/api/followup/lookup/TN40P5779") && RelayRules.Allowed("GET", "/api/followup/lookup/861850061716680"), "the overall search passes the relay as it is");
        T.Equal("apm_session=x", RelayRules.SessionCookie("a=1; apm_session=x; b=2"), "only_session_cookie_forwarded");
        T.Null(RelayRules.SessionCookie("a=1; b=2"), "no session cookie, nothing forwarded");
        T.Null(RelayRules.SessionCookie("apm_session=bad value;x"), "a malformed token is dropped");
        T.Null(RelayRules.NormalizeSetCookie("other=1; Path=/", true), "set_cookie_other_than_session_dropped");
        var sc = RelayRules.NormalizeSetCookie("apm_session=abc-_9; path=/; httponly; samesite=lax; domain=evil.test", true)!;
        T.True(sc.StartsWith("apm_session=abc-_9;") && sc.Contains("HttpOnly") && sc.Contains("SameSite=Strict") && sc.Contains("Secure") && !sc.Contains("evil") && !sc.Contains("Lax"), "session cookie is rebuilt with our own flags: " + sc);
        T.False(RelayRules.NormalizeSetCookie("apm_session=abc; path=/", false)!.Contains("Secure"), "no Secure flag on a plain-http leg");
        T.True(RelayRules.NormalizeSetCookie("apm_session=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/", true)!.Contains("Max-Age=0"), "logout clears the cookie");
        T.True(RelayConfig.ValidateRemoteLogin("ws://78.46.190.117:50201/relay/connect", true) is not null, "remote_login_refused_on_plain_ws");
        T.True(RelayConfig.ValidateRemoteLogin("wss://relay.example.test/relay/connect", true) is null, "remote login allowed on wss");
        T.True(RelayConfig.ValidateRemoteLogin("ws://78.46.190.117:50201/relay/connect", false) is null, "switching it off is always fine");
        T.False(System.Text.Json.JsonSerializer.Deserialize<RelaySettings>("{\"Address\":\"wss://r.test/relay/connect\",\"Key\":\"0123456789abcdef\"}")!.RemoteLogin, "settings saved before this feature load with remote login off");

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
        await NoSharedCookie();
        await RetryOnDrop();
        await SecondPc();
        await OwnCertificate();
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

    /// <summary>A relay with its own certificate: the PC connects only to the exact fingerprint, and a viewer's sign-in counts as https.</summary>
    static async Task Refused(Func<Task> connect, string what)
    {
        var failed = false; try { await connect(); } catch (Exception e) when (e is System.Net.WebSockets.WebSocketException or HttpRequestException or IOException) { failed = true; }
        T.True(failed, what);
    }

    static async Task OwnCertificate()
    {
        var dir = Path.Combine(Path.GetTempPath(), "apm-ia-cert-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var cert = RelayCert.LoadOrCreate(dir, "127.0.0.1");
            var pin = RelayCert.Fingerprint(cert);
            T.Equal(64, pin.Length, "SHA-256 fingerprint");
            T.True(File.Exists(Path.Combine(dir, "relay-cert.cer")) && File.Exists(Path.Combine(dir, "relay-cert.pfx")), "files written");
            using (var again = RelayCert.LoadOrCreate(dir, "127.0.0.1")) T.Equal(pin, RelayCert.Fingerprint(again), "the same certificate is loaded next time");
            using (var other = RelayCert.LoadOrCreate(dir, "10.1.2.3")) T.True(RelayCert.Fingerprint(other) != pin, "a new host makes a new certificate");
            using var back = RelayCert.LoadOrCreate(dir, "127.0.0.1"); pin = RelayCert.Fingerprint(back);
            T.Equal("AB12", RelayCert.Normalize("ab:12 "), "fingerprint text is normalised");
            T.True(RelayConfig.ValidatePin("") is null && RelayConfig.ValidatePin(RelayCert.Pretty(pin)) is null && RelayConfig.ValidatePin("12:34") is not null, "pin must be 64 hex digits or empty");

            var (local, localUrl) = await Start(app => app.MapGet("/api/status", () => Results.Json(new { ok = true })));
            var b = WebApplication.CreateSlimBuilder(); b.Logging.ClearProviders();
            b.WebHost.UseKestrelHttpsConfiguration(); b.WebHost.UseUrls("https://127.0.0.1:0"); b.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(h => h.ServerCertificate = back));
            var relay = b.Build(); RelayCert.MapDownload(relay, back);
            var hub = new RelayHub("test-key-0123456789"); hub.Map(relay);
            await relay.StartAsync();
            try
            {
                var url = new Uri(relay.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
                var ws = new Uri(url.ToString().Replace("https://", "wss://") + "relay/connect");
                using var http = new HttpClient();
                await Refused(() => RelayAgent.RunAsync(ws, "test-key-0123456789", localUrl, http, null, default), "no pin: a self-made certificate is refused");
                await Refused(() => RelayAgent.RunAsync(ws, "test-key-0123456789", localUrl, http, null, default, null, new string('A', 64)), "the wrong fingerprint is refused");
                using var stop = new CancellationTokenSource(); var said = new TaskCompletionSource();
                var agent = Task.Run(() => RelayAgent.RunAsync(ws, "test-key-0123456789", localUrl, http, () => said.TrySetResult(), stop.Token, null, RelayCert.Pretty(pin)));
                for (var i = 0; i < 100 && !hub.Connected; i++) await Task.Delay(50);
                T.True(hub.Connected, "the right fingerprint connects");
                using var viewer = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, c, _, _) => c is not null && RelayCert.Fingerprint(c) == pin }) { BaseAddress = url };
                T.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/status")).StatusCode, "a viewer reaches the PC over https");
                var download = await viewer.GetByteArrayAsync("/relay-certificate.cer");
                T.Equal(pin, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(download)), "the certificate download matches the fingerprint");
                stop.Cancel(); try { await agent; } catch (OperationCanceledException) { }
            }
            finally { await relay.StopAsync(); await local.StopAsync(); }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    /// <summary>The PC link drops while a plain read is waiting: the relay waits for the PC to come back and asks once more.</summary>
    static async Task RetryOnDrop()
    {
        var calls = 0; var hang = new TaskCompletionSource();
        var (local, localUrl) = await Start(app => app.MapGet("/api/followup/flaky", async (CancellationToken ct) => { if (Interlocked.Increment(ref calls) == 1) await hang.Task.WaitAsync(ct); return "second time"; }));
        var hub = new RelayHub("test-key-0123456789", null, _ => true);
        var (relay, relayUrl) = await Start(hub.Map);
        var ws = new Uri(relayUrl.ToString().Replace("http://", "ws://") + "relay/connect");
        using var viewer = new HttpClient { BaseAddress = relayUrl, Timeout = TimeSpan.FromSeconds(30) };
        using var http = new HttpClient();
        try
        {
            using var stop1 = new CancellationTokenSource();
            var a1 = Task.Run(() => RelayAgent.RunAsync(ws, "test-key-0123456789", localUrl, http, null, stop1.Token));
            for (var i = 0; i < 100 && !hub.Connected; i++) await Task.Delay(50);
            var pending = viewer.GetStringAsync("/api/followup/flaky");
            for (var i = 0; i < 100 && calls < 1; i++) await Task.Delay(50);
            stop1.Cancel(); try { await a1; } catch (OperationCanceledException) { }
            using var stop2 = new CancellationTokenSource();
            var a2 = Task.Run(() => RelayAgent.RunAsync(ws, "test-key-0123456789", localUrl, http, null, stop2.Token));
            T.Equal("second time", await pending, "a read that lost the PC link is answered once the PC is back");
            T.Equal(2, calls, "it was asked exactly twice");
            stop2.Cancel(); try { await a2; } catch (OperationCanceledException) { }
        }
        finally { hang.TrySetResult(); await relay.StopAsync(); await local.StopAsync(); }
    }

    /// <summary>The PC's own link to the app never keeps a viewer's login: one person's cookie must not answer the next caller (a phone, or nobody).</summary>
    static async Task NoSharedCookie()
    {
        var (local, localUrl) = await Start(app =>
        {
            app.MapPost("/api/auth/login", (HttpResponse r) => { r.Cookies.Append("apm_session", "WEBUSER", new CookieOptions { Path = "/", HttpOnly = true }); return "in"; });
            app.MapGet("/api/followup/who", (HttpRequest r) => "[" + r.Headers.Cookie.ToString() + "]");
        });
        var hub = new RelayHub("test-key-0123456789", null, _ => true);
        var (relay, relayUrl) = await Start(hub.Map);
        var ws = new Uri(relayUrl.ToString().Replace("http://", "ws://") + "relay/connect");
        using var viewer = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = relayUrl, Timeout = TimeSpan.FromSeconds(30) };
        using var http = RelayAgent.LocalClient();
        try
        {
            using var stop = new CancellationTokenSource();
            var agent = Task.Run(() => RelayAgent.RunAsync(ws, "test-key-0123456789", localUrl, http, null, stop.Token, () => true));
            for (var i = 0; i < 100 && !hub.Connected; i++) await Task.Delay(50);
            var login = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login"); login.Headers.Add("X-APM-Request", "local");
            (await viewer.SendAsync(login)).EnsureSuccessStatusCode();
            T.Equal("[]", await viewer.GetStringAsync("/api/followup/who"), "a visitor with no cookie is not the last person who signed in");
            var phone = new HttpRequestMessage(HttpMethod.Get, "/api/followup/who"); phone.Headers.Add("Cookie", "apm_session=PHONE");
            T.Equal("[apm_session=PHONE]", await (await viewer.SendAsync(phone)).Content.ReadAsStringAsync(), "the phone's own token goes alone");
            stop.Cancel(); try { await agent; } catch (OperationCanceledException) { }
        }
        finally { await relay.StopAsync(); await local.StopAsync(); }
    }

    /// <summary>A second PC does not push the first one off the relay unless it says so.</summary>
    static async Task SecondPc()
    {
        var (local, localUrl) = await Start(app => app.MapGet("/api/status", () => "ok"));
        var hub = new RelayHub("test-key-0123456789", null, _ => true);
        var (relay, relayUrl) = await Start(hub.Map);
        var ws = new Uri(relayUrl.ToString().Replace("http://", "ws://") + "relay/connect");
        using var http = new HttpClient();
        try
        {
            using var stopA = new CancellationTokenSource();
            var a = Task.Run(() => RelayAgent.RunAsync(ws, "test-key-0123456789", localUrl, http, null, stopA.Token, null, null, "pc-A", false));
            for (var i = 0; i < 100 && !hub.Connected; i++) await Task.Delay(50);
            T.True(hub.Connected, "first PC connects");
            T.Equal(RelayAgent.Outcome.Busy, await RelayAgent.RunAsync(ws, "test-key-0123456789", localUrl, http, null, default, null, null, "pc-B", false), "a second PC is told the relay is busy");
            T.False(a.IsCompleted, "and the first PC stays connected");
            using var stopA2 = new CancellationTokenSource();
            var a2 = Task.Run(() => RelayAgent.RunAsync(ws, "test-key-0123456789", localUrl, http, null, stopA2.Token, null, null, "pc-A", false));
            await Task.Delay(500);
            T.True(hub.Connected, "the same PC reconnecting replaces its own old connection");
            using var stopB = new CancellationTokenSource();
            var b = Task.Run(() => RelayAgent.RunAsync(ws, "test-key-0123456789", localUrl, http, null, stopB.Token, null, null, "pc-B", true));
            for (var i = 0; i < 100 && !a2.IsCompleted; i++) await Task.Delay(50);
            T.True(a2.IsCompleted || a.IsCompleted, "a PC that says take over pushes the other one off");
            stopA.Cancel(); stopA2.Cancel(); stopB.Cancel();
        }
        finally { await relay.StopAsync(); await local.StopAsync(); }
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
            app.MapGet("/api/followup/zipped", async (HttpRequest r, HttpResponse res) =>
            {
                if (!r.Headers.AcceptEncoding.ToString().Contains("gzip")) { await res.WriteAsync("plain"); return; }
                res.Headers.ContentEncoding = "gzip"; res.Headers.Vary = "Accept-Encoding"; res.ContentType = "text/plain";
                await using var gz = new System.IO.Compression.GZipStream(res.Body, System.IO.Compression.CompressionMode.Compress, true); await gz.WriteAsync("hello zipped"u8.ToArray());
            });
            app.MapGet("/api/followup/lost", (HttpContext c) => c.Abort());
            app.MapPost("/api/auth/login", async (HttpRequest r, HttpResponse res) =>
            {
                var body = await new StreamReader(r.Body).ReadToEndAsync();
                res.Headers.Append("Set-Cookie", "apm_session=tok123; path=/; httponly; domain=evil.test");
                res.Headers.Append("Set-Cookie", "other=bad; path=/");
                return Results.Json(new { cookie = r.Headers.Cookie.ToString(), body, remote = r.Headers["X-ApmIa-Remote"].ToString(), local = r.Headers["X-APM-Request"].ToString(), type = r.ContentType });
            });
            app.MapMethods("/api/followup/echo", ["PUT"], async (HttpRequest r) => Results.Json(new { body = await new StreamReader(r.Body).ReadToEndAsync() }));
            app.MapGet("/api/reports/summary.xlsx", (HttpResponse r) => { r.Headers.ContentDisposition = "attachment; filename=report.xlsx"; return Results.Bytes(big, "application/octet-stream"); });
            app.MapGet("/api/diagnostics.zip", async (HttpResponse r, CancellationToken ct) =>
            {
                await r.Body.WriteAsync(big.AsMemory(0, 1024 * 1024), ct);
                await r.Body.FlushAsync(ct);
                await hang.Task.WaitAsync(ct); // stays mid-download until the agent goes away
            });
        });
        var secure = true; var loginOn = true; // the viewer's https leg and the PC's own switch, flipped below
        var hub = new RelayHub("test-key-0123456789", null, _ => secure);
        var (relay, relayUrl) = await Start(hub.Map);
        var ws = new Uri(relayUrl.ToString().Replace("http://", "ws://") + "relay/connect");
        using var viewer = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = relayUrl, Timeout = TimeSpan.FromSeconds(30) };
        using var http = new HttpClient();
        try
        {
            T.Equal(HttpStatusCode.ServiceUnavailable, (await viewer.GetAsync("/api/status")).StatusCode, "no PC: offline page");
            T.Equal(RelayAgent.Outcome.WrongKey, await RelayAgent.RunAsync(ws, "wrong-key-000000000", localUrl, http, null, default), "wrong key rejected");
            T.False(hub.Connected, "wrong key never connects");

            using var stop = new CancellationTokenSource();
            var said = new TaskCompletionSource();
            var agent = Task.Run(() => RelayAgent.RunAsync(ws, "test-key-0123456789", localUrl, http, () => said.TrySetResult(), stop.Token, () => loginOn));
            for (var i = 0; i < 100 && !hub.Connected; i++) await Task.Delay(50);
            T.True(hub.Connected, "agent connected");
            T.True(await Task.WhenAny(said.Task, Task.Delay(5000)) == said.Task, "the PC learns it is connected before any viewer asks");

            using (var z = await viewer.GetAsync("/api/followup/zipped"))
            {
                T.True(z.Content.Headers.ContentEncoding.Contains("gzip"), "the PC's gzip reaches the browser: " + z.StatusCode + " " + string.Join(";", z.Headers.Concat(z.Content.Headers).Select(h => h.Key + "=" + string.Join(",", h.Value))));
                await using var gs = new System.IO.Compression.GZipStream(await z.Content.ReadAsStreamAsync(), System.IO.Compression.CompressionMode.Decompress);
                T.Equal("hello zipped", await new StreamReader(gs).ReadToEndAsync(), "and it unpacks");
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            T.Equal(HttpStatusCode.BadGateway, (await viewer.GetAsync("/api/followup/lost")).StatusCode, "an app that drops the request gives 502, not a 3-minute wait");
            T.True(sw.Elapsed < TimeSpan.FromSeconds(10), "and quickly");
            var st = await viewer.GetStringAsync("/api/status");
            T.True(st.Contains("\"remote\":\"1\""), "remote header reaches the app: " + st);
            T.Equal(HttpStatusCode.MethodNotAllowed, (await viewer.PostAsync("/api/monitor/stop", null)).StatusCode, "POST refused");
            T.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync("/api/settings")).StatusCode, "settings refused");
            T.Equal(0, settingsCalls, "refused requests never reach the PC");

            // login through the relay: body and the session cookie only go in, only the session cookie comes back (rebuilt with our flags)
            HttpRequestMessage Login(string body, string cookie = "a=1; apm_session=x; b=2", bool header = true)
            {
                var m = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login") { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
                if (header) m.Headers.Add("X-APM-Request", "local");
                if (cookie.Length > 0) m.Headers.Add("Cookie", cookie);
                return m;
            }
            using (var ok = await viewer.SendAsync(Login("{\"username\":\"u\"}")))
            {
                var j = System.Text.Json.JsonDocument.Parse(await ok.Content.ReadAsStringAsync()).RootElement;
                T.Equal(HttpStatusCode.OK, ok.StatusCode, "login POST reaches the PC through the relay");
                T.Equal("apm_session=x", j.GetProperty("cookie").GetString(), "only the session cookie reaches the PC");
                T.Equal("{\"username\":\"u\"}", j.GetProperty("body").GetString(), "the body arrives intact");
                T.Equal("1", j.GetProperty("remote").GetString(), "and the PC knows the call came through the relay");
                T.Equal("local", j.GetProperty("local").GetString(), "with the local-request header the PC requires");
                var cookies = ok.Headers.GetValues("Set-Cookie").ToList();
                T.Equal(1, cookies.Count, "only one Set-Cookie comes back (the other cookie is dropped)");
                T.True(cookies[0].StartsWith("apm_session=tok123;") && cookies[0].Contains("Secure") && cookies[0].Contains("HttpOnly") && cookies[0].Contains("SameSite=Strict") && !cookies[0].Contains("evil"), "rebuilt cookie: " + cookies[0]);
            }
            T.Equal(HttpStatusCode.Forbidden, (await viewer.SendAsync(Login("{}", header: false))).StatusCode, "a POST without the X-APM-Request header is refused at the relay");
            T.Equal(HttpStatusCode.RequestEntityTooLarge, (await viewer.SendAsync(Login("{\"p\":\"" + new string('a', 9000) + "\"}"))).StatusCode, "body over 8 KB is refused");
            using (var put = await viewer.SendAsync(new HttpRequestMessage(HttpMethod.Put, "/api/followup/echo") { Content = new StringContent("{\"n\":1}", System.Text.Encoding.UTF8, "application/json"), Headers = { { "X-APM-Request", "local" } } }))
                T.True((await put.Content.ReadAsStringAsync()).Contains("{\\\"n\\\":1}"), "follow-up routes pass any method with their body");
            secure = false;
            using (var plain = await viewer.SendAsync(Login("{}")))
            {
                T.Equal(HttpStatusCode.Forbidden, plain.StatusCode, "remote_login_refused_on_plain_ws: a password never travels over plain http");
                T.True((await plain.Content.ReadAsStringAsync()).Contains("remote login not enabled"), "with the stated reason");
            }
            secure = true; loginOn = false;
            using (var off = await viewer.SendAsync(Login("{}")))
            {
                T.Equal(HttpStatusCode.Forbidden, off.StatusCode, "the PC's own switch refuses logins too");
                T.True((await off.Content.ReadAsStringAsync()).Contains("remote login not enabled"), "with the same reason");
            }
            T.True((await viewer.GetStringAsync("/api/status")).Contains("remote"), "viewing still works while login is off");
            loginOn = true;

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
