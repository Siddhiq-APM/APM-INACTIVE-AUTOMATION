using ApmIa;
using Microsoft.Extensions.Options;

/// <summary>The fresh check a person runs on one device while following it up (rules 6 and 7; call 6).</summary>
static class FreshCheckTests
{
    sealed class Apm(DateTimeOffset? data, bool ok = true) : IApmEvidenceSource
    {
        public int Calls;
        public Task<ApmResult> GetAsync(string imei, DateTimeOffset from, DateTimeOffset to, bool logs, CancellationToken ct)
        { Calls++; return Task.FromResult(new ApmResult(ok, ok ? 200 : 500, ok ? null : "down", data, [])); }
    }
    sealed class Sink : IReadingSink
    {
        public List<Reading> Got = [];
        public string? ApmSessionError { get; set; }
        public string? TnSessionError { get; set; }
        public bool Running => true;
        public Task OnReadingAsync(Reading r, CancellationToken ct) { lock (Got) Got.Add(r); return Task.CompletedTask; }
    }

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "fc-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        const string A = "860000000000001";
        await store.UpdateAsync(s => { s.Devices.Add(new Device(A, "V", now)); s.Categories[A] = new() { ["B4"] = new("B4", now.AddHours(-2), "") }; return 0; }, false, default);
        var me = new Session(1, "sam", "Sam", Role.Support, false); var you = new Session(2, "sid", "Sid", Role.Support, false);

        // TN answers as the scheduler would: it takes the Followup request, then stores a reading
        async Task TnAnswers(TnQueue q, Status tn, bool fail = false)
        {
            for (var i = 0; i < 200; i++)
            {
                if (q.Take(0, 1, DateTimeOffset.UtcNow, [], _ => null, TimeSpan.FromSeconds(300))?.Priority == TnPriority.Followup)
                {
                    await store.UpdateAsync(s => { var d = s.Status.GetValueOrDefault(A) ?? DeviceState.New(A); s.Status[A] = d with { Tn = d.Tn with { LastCheckedAt = DateTimeOffset.UtcNow, LastReading = fail ? Status.Unknown : tn, LastDataAt = tn == Status.Active ? DateTimeOffset.UtcNow : null } }; return 0; }, false, default);
                    q.Done(A); return;
                }
                await Task.Delay(10);
            }
        }

        // both live now, B4 before: result says live, changed (B4 no longer matches), reading written to history
        var q1 = new TnQueue(); var sink = new Sink();
        var svc = new FreshCheckService(new Apm(DateTimeOffset.UtcNow.AddMinutes(-1)), sink, q1, store, new JournalStore(store), TimeSpan.FromSeconds(5));
        var tn1 = TnAnswers(q1, Status.Active);
        var r = await svc.RunAsync(me, A, default); await tn1;
        T.Equal(Status.Active, r.Tn, "TN live"); T.Equal(Status.Active, r.Apm, "APM live");
        T.Equal("B4", r.MainBefore, "before"); T.True(r.CategoriesNow.Count == 0 && r.MainNow is null, "nothing matches now");
        T.True(r.Changed, "changed_when_main_category_differs");
        T.Equal("done", r.TnState, "TN finished");
        T.True(r.ApmLastDataAt is not null, "the check reports when APM last received data");
        T.True(sink.Got.Any(x => x.Imei == A && x.Server == Server.Apm && x.Status == Status.Active), "reading_written_to_history");
        T.Equal(r.At, svc.Latest(A)!.At, "the server remembers the latest check for closing");
        var saved = store.Read().LastChecks[A];
        T.Equal(r.At, saved.At, "last check is saved");
        T.True(saved.Tn == Status.Active && saved.Apm == Status.Active && saved.TnAnswered, "with both statuses");
        T.Equal(r.ApmLastDataAt, saved.ApmLastDataAt, "with the APM data time");
        T.True(saved.Categories.Count == 0, "with the category now");

        // TN fails: Unknown, never Inactive
        var q2 = new TnQueue();
        svc = new FreshCheckService(new Apm(DateTimeOffset.UtcNow.AddMinutes(-1)), new Sink(), q2, store, new JournalStore(store), TimeSpan.FromSeconds(5));
        var tn2 = TnAnswers(q2, Status.Inactive, fail: true);
        r = await svc.RunAsync(me, A, default); await tn2;
        T.Equal(Status.Unknown, r.Tn, "tn_failure_is_unknown_not_inactive"); T.Equal("failed", r.TnState, "says failed");
        T.False(r.CategoriesNow.Contains("A1"), "no A1 from a failed read");
        T.True(!store.Read().LastChecks[A].TnAnswered && store.Read().LastChecks[A].Tn == Status.Unknown, "a failed TN read is saved as no answer");
        await store.UpdateAsync(s => 0, false, default);
        T.True(store.Read().LastChecks.ContainsKey(A), "an unrelated update keeps it");

        // TN never answers: failed after the wait, still Unknown
        svc = new FreshCheckService(new Apm(DateTimeOffset.UtcNow.AddMinutes(-1)), new Sink(), new TnQueue(), store, new JournalStore(store), TimeSpan.FromMilliseconds(300));
        r = await svc.RunAsync(me, A, default);
        T.True(r.Tn == Status.Unknown && r.TnState == "failed", "no answer in time is a failure, not Inactive");

        // APM down: Unknown too
        svc = new FreshCheckService(new Apm(null, ok: false), new Sink(), new TnQueue(), store, new JournalStore(store), TimeSpan.FromMilliseconds(100));
        r = await svc.RunAsync(me, A, default);
        T.Equal(Status.Unknown, r.Apm, "APM failure is Unknown");

        // rate limit: one per device per person per 60 s
        var q3 = new TnQueue();
        svc = new FreshCheckService(new Apm(DateTimeOffset.UtcNow), new Sink(), q3, store, new JournalStore(store), TimeSpan.FromMilliseconds(200));
        var id = svc.Start(me, A, now);
        T.True(id.Length > 10, "start returns an id at once");
        var tooSoon = false; try { svc.Start(me, A, now.AddSeconds(59)); } catch (ClaimRefused) { tooSoon = true; }
        T.True(tooSoon, "rate_limit_per_device_per_person: same person, same device");
        T.True(svc.Start(you, A, now.AddSeconds(59)).Length > 10, "another person may");
        T.True(svc.Start(me, A, now.AddSeconds(61)).Length > 10, "and after 60 s so may the first");
        for (var i = 0; i < 100 && svc.Progress(id)?.Result is null; i++) await Task.Delay(50);
        T.NotNull(svc.Progress(id)?.Result, "progress eventually carries the result");
        T.Null(svc.Progress("nope"), "unknown id");
    }
}
