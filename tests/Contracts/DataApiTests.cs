using System.Net;
using System.Text.Json;
using ApmIa;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>The read-only data API for another team: keys, limits, what each answer holds, and the way through the relay.</summary>
static class DataApiTests
{
    static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-31T04:00:00Z");
    const string A = "860000000000001", B = "860000000000002", C = "860000000000003";

    public static void Run()
    {
        Keys();
        Limit();
        Devices();
        Changes();
        ThroughRelay().GetAwaiter().GetResult();
        CannotBeKnockedOver().GetAwaiter().GetResult();
    }

    static void Keys()
    {
        var dir = Directory.CreateTempSubdirectory("apmia-key-").FullName;
        var db = new FollowupDb(Options.Create(new MonitorOptions { DataDirectory = dir }), new TestEnv(dir)); db.Migrate();
        var keys = new ApiKeys(db);
        var (id, key) = keys.Create("Billing team", null, T0);
        T.True(key.StartsWith("apmia_") && key.Length > 40, "a long random key");
        T.Equal<long?>(id, keys.Find(key, T0.AddMinutes(5)), "the key is found");
        T.Null(keys.Find(key + "x", T0), "a wrong key is not");
        T.Null(keys.Find("", T0), "no key");
        var listed = keys.List().Single();
        T.Equal("Billing team", listed.Name, "name");
        T.Equal<DateTimeOffset?>(T0.AddMinutes(5), listed.LastUsed, "last used is kept");
        using (var c = db.Open())
        using (var q = c.CreateCommand())
        {
            q.CommandText = "SELECT key_hash FROM api_keys";
            T.False(((string)q.ExecuteScalar()!).Contains(key), "only a hash is stored");
        }
        T.True(keys.Remove(id), "cancelled");
        T.Null(keys.Find(key, T0), "a cancelled key stops working");
        T.Equal(0, keys.List().Count, "and leaves the list");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(dir, true);
    }

    static void Limit()
    {
        var limit = new ApiLimit();
        for (var i = 0; i < 60; i++) T.Equal(0, limit.Wait(1, T0.AddSeconds(i * 0.5)), "60 calls in a minute pass");
        T.Equal(30, limit.Wait(1, T0.AddSeconds(30)), "the 61st waits until the first is a minute old");
        T.Equal(0, limit.Wait(2, T0.AddSeconds(30)), "each key has its own count");
        T.Equal(0, limit.Wait(1, T0.AddSeconds(61)), "and it frees up");
    }

    static AppState Sample()
    {
        var s = new AppState();
        s.Devices.Add(new Device(B, "TN00AB0002", T0, "", "TN02", "", "", "Beta"));
        s.Devices.Add(new Device(A, "TN00AB0001", T0, "CH1", "TN01", "Goods", "", "Alpha"));
        s.Devices.Add(new Device(C, "TN00AB0003", T0, TnMissed: 5));
        ServerState St(Status v) => ServerState.New() with { Confirmed = v, Since = T0, LastDataAt = T0, LastCheckedAt = T0.AddMinutes(1), LastReading = v };
        s.Status[A] = new(A, St(Status.Inactive), St(Status.Active));
        s.Status[B] = new(B, St(Status.Active), St(Status.Active));
        s.Status[C] = new(C, St(Status.Active), St(Status.Inactive));
        s.Info[A] = new DeviceInfo(T0, 16, 12.1, 4.1, "VI", "1.6.4", true, Ignition: false, Speed: 0);
        return s;
    }

    static JsonElement Json(ApiAnswer a) => JsonSerializer.SerializeToElement(a.Body);

    static void Devices()
    {
        var s = Sample();
        ApiAnswer List(params (string K, string V)[] q) => DataApi.List(s, q.ToDictionary(x => x.K, x => x.V), T0);
        var all = Json(List());
        T.Equal(3, all.GetProperty("total").GetInt32(), "all devices");
        T.Equal(1000, all.GetProperty("pageSize").GetInt32(), "page size");
        T.Equal("2026-12-31T09:30:00+05:30", all.GetProperty("generatedAt").GetString(), "times are India time");
        var d = all.GetProperty("devices")[0];
        T.Equal(A, d.GetProperty("imei").GetString(), "ordered by IMEI");
        T.Equal("Goods", d.GetProperty("vehicleClass").GetString(), "class");
        T.Equal("inactive", d.GetProperty("tn").GetProperty("status").GetString(), "TN status");
        T.Equal("active", d.GetProperty("apm").GetProperty("status").GetString(), "APM status");
        T.Equal("2026-12-31T09:31:00+05:30", d.GetProperty("apm").GetProperty("lastCheckedAt").GetString(), "last checked");
        T.Equal("A1", d.GetProperty("categories")[0].GetProperty("code").GetString(), "category");
        T.Equal(12.1, d.GetProperty("health").GetProperty("mainVolts").GetDouble(), "health");
        T.Equal(16, d.GetProperty("health").GetProperty("gsmSignal").GetInt32(), "signal");
        var second = all.GetProperty("devices")[1];
        T.Equal(JsonValueKind.Null, second.GetProperty("health").ValueKind, "no health is null");
        T.Equal(JsonValueKind.Null, second.GetProperty("chassis").ValueKind, "an empty text is null");
        var gone = all.GetProperty("devices")[2];
        T.True(gone.GetProperty("notOnTn").GetBoolean(), "not on TN is said");
        T.Equal("unknown", gone.GetProperty("tn").GetProperty("status").GetString(), "and has no TN status");
        var keys = string.Join(",", d.EnumerateObject().Select(p => p.Name));
        T.Equal("imei,vehicle,chassis,rto,vehicleClass,franchisee,untagged,notOnTn,tn,apm,categories,health", keys, "exactly these fields: no owner, mobile or address");

        int Total(params (string K, string V)[] q) => Json(List(q)).GetProperty("total").GetInt32();
        T.Equal(1, Total(("franchisee", "alpha")), "franchisee filter");
        T.Equal(1, Total(("rto", "TN02")), "rto filter");
        T.Equal(1, Total(("tn", "inactive"), ("apm", "active")), "status filters combine");
        T.Equal(1, Total(("category", "a1")), "category filter");
        var page = Json(List(("pageSize", "2"), ("page", "2")));
        T.Equal(C, page.GetProperty("devices")[0].GetProperty("imei").GetString(), "page 2");
        foreach (var (k, v) in new[] { ("page", "0"), ("page", "x"), ("pageSize", "1001"), ("tn", "maybe"), ("category", "Z9") })
            T.Equal(400, List((k, v)).Status, "refused: " + k + "=" + v);
        T.Equal(200, DataApi.One(s, B, T0).Status, "one device");
        T.Equal(B, Json(DataApi.One(s, B, T0)).GetProperty("imei").GetString(), "the right one");
        T.Equal(404, DataApi.One(s, "860000000000009", T0).Status, "unknown imei");
        T.Equal(404, DataApi.One(s, "abc", T0).Status, "not an imei");
    }

    static void Changes()
    {
        MonitorEvent E(string id, double hours) => new(id, A, "TN00AB0001", Server.Tn, Status.Inactive, T0, "tn", T0.AddHours(hours), T0.AddHours(hours), null, null, "", [], "");
        var events = new List<MonitorEvent> { E("b", 2), E("a", 1), E("old", -1) };
        var until = T0.AddHours(3);
        var (range, error) = DataApi.Range(new Dictionary<string, string> { ["since"] = "2026-12-31T09:30:00+05:30" }, until);
        T.True(error is null && range.Since == T0 && range.Until == until, "until is now unless given");
        var body = Json(DataApi.Changes(events, range));
        T.Equal(2, body.GetProperty("total").GetInt32(), "only after since");
        T.Equal("a", body.GetProperty("changes")[0].GetProperty("id").GetString(), "oldest first");
        var c = body.GetProperty("changes")[0];
        T.Equal("tn", c.GetProperty("server").GetString(), "server");
        T.Equal("inactive", c.GetProperty("status").GetString(), "status");
        T.Equal("2026-12-31T10:30:00+05:30", c.GetProperty("confirmedAt").GetString(), "time");
        int Bad(params (string K, string V)[] q) => DataApi.Range(q.ToDictionary(x => x.K, x => x.V), until).Error!.Status;
        T.Equal(400, Bad(), "since is needed");
        T.Equal(400, Bad(("since", "yesterday")), "a time is needed");
        T.Equal(400, Bad(("since", "2026-12-01T00:00:00Z")), "more than 7 days");
        T.Equal(400, Bad(("since", "2026-12-31T00:00:00Z"), ("until", "2026-12-30T00:00:00Z")), "backwards");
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

    /// <summary>Found in review: an outsider with no key or login must not be able to drop the PC's link or use up the
    /// places that staff need.</summary>
    static async Task CannotBeKnockedOver()
    {
        var release = new TaskCompletionSource();
        var (local, localUrl) = await Start(app =>
        {
            app.MapGet("/api/status", () => "ok");
            app.MapPost("/api/followup/x", () => "ok");
            app.MapGet("/api/v1/devices", async () => { await release.Task; return "done"; });
        });
        var hub = new RelayHub("test-key-0123456789", null, _ => true);
        var (relay, relayUrl) = await Start(hub.Map);
        using var viewer = new HttpClient { BaseAddress = relayUrl, Timeout = TimeSpan.FromSeconds(30) };
        using var http = RelayAgent.LocalClient();
        using var stop = new CancellationTokenSource();
        var runs = 0;
        try
        {
            var agent = Task.Run(async () => { runs++; await RelayAgent.RunAsync(new Uri(relayUrl.ToString().Replace("http://", "ws://") + "relay/connect"), "test-key-0123456789", localUrl, http, null, stop.Token, () => true); });
            for (var i = 0; i < 100 && !hub.Connected; i++) await Task.Delay(50);
            T.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync("/api/status?" + new string('&', 6000))).StatusCode, "a very long address is refused at the relay");
            // 8 KB of bytes whose base64 is all '+', which the frame's JSON writes as six characters each
            var bytes = new byte[8 * 1024 - 2];
            for (var i = 0; i < bytes.Length; i++) bytes[i] = (i % 3) switch { 0 => 0xFB, 1 => 0xEF, _ => 0xBE };
            using var post = new HttpRequestMessage(HttpMethod.Post, "/api/followup/x") { Content = new ByteArrayContent(bytes) };
            post.Content.Headers.ContentType = new("application/json");
            post.Headers.Add("X-APM-Request", "local");
            T.Equal(HttpStatusCode.OK, (await viewer.SendAsync(post)).StatusCode, "the largest allowed body goes through");
            T.True(hub.Connected && !agent.IsCompleted, "and the PC stays connected");

            var slow = Enumerable.Range(0, RelayHub.MaxDataInFlight).Select(_ => viewer.GetAsync("/api/v1/devices")).ToList();
            await Task.Delay(1000);
            var over = await viewer.GetAsync("/api/v1/devices");
            T.Equal(HttpStatusCode.TooManyRequests, over.StatusCode, "data calls have their own, smaller number of places");
            T.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/status")).StatusCode, "so staff are still served");
            release.SetResult();
            foreach (var r in await Task.WhenAll(slow)) T.Equal(HttpStatusCode.OK, r.StatusCode, "the waiting calls finish");
        }
        finally
        {
            release.TrySetResult(); stop.Cancel();
            await relay.DisposeAsync(); await local.DisposeAsync();
        }
    }

    static async Task ThroughRelay()
    {
        T.True(RelayRules.Allowed("GET", "/api/v1/devices?page=2"), "list");
        T.True(RelayRules.Allowed("GET", "/api/v1/devices/860000000000001"), "one");
        T.True(RelayRules.Allowed("GET", "/api/v1/changes?since=2026-12-31T00%3A00%3A00Z"), "changes");
        T.False(RelayRules.Allowed("POST", "/api/v1/devices"), "read only");
        T.False(RelayRules.Allowed("GET", "/api/v1/other"), "nothing else");
        T.False(RelayRules.Allowed("GET", "/api/apikeys"), "keys are managed on the PC only");

        var (local, localUrl) = await Start(app => app.MapGet("/api/v1/devices", (HttpRequest r, HttpResponse res) =>
        {
            res.Headers.RetryAfter = "7";
            return Results.Json(new { key = r.Headers["X-API-Key"].ToString(), cookie = r.Headers.Cookie.ToString(), gzip = r.Headers.AcceptEncoding.ToString() });
        }));
        var secure = true; var allowed = true;
        var hub = new RelayHub("test-key-0123456789", null, _ => secure);
        var (relay, relayUrl) = await Start(hub.Map);
        using var viewer = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = relayUrl, Timeout = TimeSpan.FromSeconds(30) };
        using var http = RelayAgent.LocalClient();
        using var stop = new CancellationTokenSource();
        async Task<(HttpStatusCode Status, string Body, HttpResponseMessage Raw)> Get()
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/devices");
            req.Headers.Add("X-API-Key", "apmia_abc-DEF_123"); req.Headers.Add("Cookie", "apm_session=tok");
            var res = await viewer.SendAsync(req);
            return (res.StatusCode, await res.Content.ReadAsStringAsync(), res);
        }
        try
        {
            var off = await Get();
            T.Equal(HttpStatusCode.ServiceUnavailable, off.Status, "PC off");
            T.True(off.Body.Contains("\"monitor_offline\""), "says so in the API's own form: " + off.Body);
            var agent = Task.Run(() => RelayAgent.RunAsync(new Uri(relayUrl.ToString().Replace("http://", "ws://") + "relay/connect"), "test-key-0123456789", localUrl, http, null, stop.Token, () => allowed));
            for (var i = 0; i < 100 && !hub.Connected; i++) await Task.Delay(50);
            var ok = await Get();
            T.Equal(HttpStatusCode.OK, ok.Status, "through: " + ok.Body);
            T.True(ok.Body.Contains("apmia_abc-DEF_123"), "the key reaches the PC");
            T.True(ok.Body.Contains("\"cookie\":\"\""), "no session goes with an API call: " + ok.Body);
            T.True(ok.Body.Contains("\"gzip\":\"\""), "a caller that did not ask for gzip does not get it: " + ok.Body);
            T.Equal("7", ok.Raw.Headers.GetValues("Retry-After").Single(), "Retry-After comes back");
            secure = false;
            var plain = await Get();
            T.True(plain.Status == HttpStatusCode.Forbidden && plain.Body.Contains("\"https_required\""), "never over plain http: " + plain.Body);
            secure = true; allowed = false;
            var closed = await Get();
            T.True(closed.Status == HttpStatusCode.Forbidden && closed.Body.Contains("\"remote_off\""), "the PC's own switch: " + closed.Body);
        }
        finally
        {
            stop.Cancel();
            await relay.DisposeAsync(); await local.DisposeAsync();
        }
    }
}
