using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using ApmIa;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

/// <summary>31 Dec: 13,041 devices, APM checks hours behind. Status checks must not wait for packet-log downloads,
/// and the screen must say how fast they run and whether the APM API answers.</summary>
static class ApmPollerTests
{
    public static void Run()
    {
        Health();
        ChecksDoNotWaitForLogs().GetAwaiter().GetResult();
    }

    static void Health()
    {
        var now = DateTimeOffset.Parse("2026-12-31T04:00:00Z");
        ApmHealth Of(int devices, params (int Count, string? Error)[] parts)
        {
            var stats = new ReadingStats();
            var total = parts.Sum(p => p.Count);
            var i = 0;
            foreach (var (count, error) in parts)
                for (var n = 0; n < count; n++, i++) stats.Add(now.AddMinutes(-4 + 4.0 * i / total), Server.Apm, error);
            return ApmHealth.Of(stats, devices, now);
        }
        var ok = Of(1200, (120, null));
        T.Equal("ok", ok.State, "all answered");
        T.Equal(30, ok.PerMinute, "120 checks over 4 minutes");
        T.Equal(40, ok.RoundMinutes, "1200 devices at 30 a minute");
        T.Equal("waiting", Of(1200).State, "nothing checked yet");
        T.Equal(0, Of(1200).RoundMinutes, "no rate yet");
        const string net = "APM details API request failed: HttpRequestException.";
        T.Equal("unreachable", Of(10, (8, net), (2, "APM details API request failed: TaskCanceledException.")).State, "no request got an answer");
        T.Equal("login", Of(10, (10, "APM details API returned HTTP 401.")).State, "refused login");
        T.Equal("login", Of(10, (10, "APM credentials not saved")).State, "no login saved");
        T.Equal("failing", Of(10, (10, "APM details API returned HTTP 502.")).State, "answers, but with errors");
        T.Equal("some", Of(100, (70, null), (30, net)).State, "3 in 10 failed");
        T.Equal("ok", Of(100, (95, null), (5, net)).State, "a few failures are normal");
    }

    sealed class Sink : IReadingSink
    {
        public readonly ConcurrentDictionary<string, bool> Seen = new();
        public bool Running => true;
        public string? ApmSessionError { get; set; }
        public Task OnReadingAsync(Reading r, CancellationToken ct) { Seen[r.Imei] = true; return Task.CompletedTask; }
    }

    /// <summary>Answers status checks at once; a packet-log request never finishes.</summary>
    sealed class SlowLogs : HttpMessageHandler
    {
        public int LogRequests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            using var d = JsonDocument.Parse(await r.Content!.ReadAsStringAsync(ct));
            if (d.RootElement.GetProperty("isLogNeeded").GetBoolean())
            {
                Interlocked.Increment(ref LogRequests);
                await Task.Delay(Timeout.Infinite, ct);
            }
            var at = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromMinutes(330)).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
            var devices = d.RootElement.GetProperty("imeis").EnumerateArray()
                .Select(i => $$$"""{"imei":"{{{i.GetString()}}}","found":true,"item1":{"deviceTime":"{{{at}}}"}}""");
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"devices\":[" + string.Join(",", devices) + "]}", Encoding.UTF8, "application/json") };
        }
    }

    static async Task ChecksDoNotWaitForLogs()
    {
        var dir = Directory.CreateTempSubdirectory("apmia-poll-").FullName;
        try
        {
            var options = Options.Create(new MonitorOptions { DataDirectory = dir });
            var vault = new CredentialVault(options, new TestEnv(dir));
            await vault.SaveAsync(new() { ["apmconnect"] = new("u", "p") }, default);
            await using var store = new StateStore(options, new TestEnv(dir));
            await store.UpdateAsync(s =>
            {
                s.Settings = s.Settings with { ApmIntervalSeconds = 1 };
                for (var i = 0; i < 40; i++) s.Devices.Add(new Device($"8613290859{i:00000}", "", DateTimeOffset.UtcNow));
                return 0;
            }, true, default);
            var sink = new Sink();
            var handler = new SlowLogs();
            using var http = new HttpClient(handler);
            using var poller = new ApmPoller(sink, store, new ApmClient(http, vault, options), new ApmDetails(dir), NullLogger<ApmPoller>.Instance);
            await poller.StartAsync(default);
            var until = DateTimeOffset.UtcNow.AddSeconds(25);
            while (sink.Seen.Count < 40 && DateTimeOffset.UtcNow < until) await Task.Delay(200);
            await poller.StopAsync(default);
            T.Equal(40, sink.Seen.Count, "every device is status-checked while log downloads hang");
            T.True(handler.LogRequests > 0, "logs are still asked for");
        }
        finally { Directory.Delete(dir, true); }
    }
}
