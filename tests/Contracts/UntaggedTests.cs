using ApmIa;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

/// <summary>TN "Franchisee Untagged": category C1 alone, out of every count, follow-up closed and never claimable. And what command errors mean.</summary>
static class UntaggedTests
{
    sealed class Sink : IReadingSink
    {
        public bool Running => true;
        public Task OnReadingAsync(Reading reading, CancellationToken ct) => Task.CompletedTask;
        public string? ApmSessionError { get; set; }
    }
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        const string D = "861850061495087";
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "untag-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        var now = DateTimeOffset.UtcNow;
        await store.UpdateAsync(s => { s.Devices.Add(new Device(D, "TN97U8086", now)); s.Categories[D] = new() { ["B4"] = new("B4", now, "") };
            s.Status[D] = DeviceState.New(D) with { Apm = ServerState.New() with { Confirmed = Status.Active, LastDataAt = now, LastCheckedAt = now } }; return 0; }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        var sop = new SopService(db); sop.EnsureSeed(); var fu = new FollowupService(db, assign, sop, alerts, store);
        Session U(string n, Role r) => new(users.Create(n, n, r, "Alpha-Bravo-1234").Id, n, n, r, false);
        var sup = U("sam", Role.Support); var lead = U("lena", Role.Lead);
        void Refused(Action a, string what) { var no = false; try { a(); } catch (ClaimRefused) { no = true; } T.True(no, what); }
        assign.AssignDevice(lead, D, sup.UserId, now);
        var id = fu.Open(sup, D, now).Id;

        await store.UpdateAsync(s => { s.Devices[0] = s.Devices[0] with { TnStatus = "Franchisee Untagged" }; return 0; }, false, default);
        var snap = store.Read(); var st = snap.StateOf(snap.Devices[0]);
        T.True(st.Untagged && st.Apm.Confirmed == Status.Unknown, "an untagged device has no server status");
        T.Equal("untagged", CrossCounts.Box(st), "and is in none of the five boxes");
        T.Equal(0, ServerCounts.Of([st], [], Server.Apm).Unknown, "nor in a server's counts");
        var ev = new MonitorEvent("a1", D, "TN97U8086", Server.Apm, Status.Inactive, now, "apm", now, now, null, null, "x", [], "");
        T.Equal("860000000000009", string.Join(",", Api.TaggedOnly(snap, [ev, ev with { Imei = "860000000000009" }]).Select(e => e.Imei)),
            "Live monitor: an untagged device's events are left out of today's tiles and feed");

        var svc = new CategoryService(new Sink(), store, new JournalStore(store), NullLogger<CategoryService>.Instance, fu);
        await svc.PassAsync(now, default);
        T.Equal("C1", string.Join(",", store.Read().Categories[D].Keys), "C1 alone, at once: the other categories are cleared");
        T.True(assign.OpenFor(D) is null && fu.Get(D).Open is null, "it leaves its holder and the follow-up closes");
        T.True(alerts.For(sup.UserId, true).Any(a => a.Subject.Contains("untagged")), "the holder is told");
        using (var c = db.Open()) using (var q = c.CreateCommand()) { q.CommandText = $"SELECT final_status FROM followups WHERE id = {id}"; T.Equal("Device Untagged", (string)q.ExecuteScalar()!, "closed as Device Untagged"); }
        T.Equal(0, assign.Unassigned("C1", 10).Count, "not claimable");
        Refused(() => assign.Claim(sup, "C1", 1, now), "a claim is refused");
        Refused(() => assign.AssignDevice(lead, D, sup.UserId, now), "it cannot be given to anyone");
        assign.AssignDevice(lead, D, lead.UserId, now);
        T.True(assign.OpenFor(D) is not null, "a lead may still open it, to check or send a command");

        await store.UpdateAsync(s => { s.Devices[0] = s.Devices[0] with { TnStatus = "VAHAN Uploaded" }; return 0; }, false, default);
        await svc.PassAsync(now.AddMinutes(1), default);
        T.False(store.Read().Categories.GetValueOrDefault(D)?.ContainsKey("C1") == true, "tagged again: C1 goes at once");

        T.True(ApmCommandApi.Meaning(new TaskCanceledException()).Contains("may still reach the device"), "a time-out says the command may still arrive");
        T.True(ApmCommandApi.Meaning(new HttpRequestException()).Contains("internet"), "no connection is explained");
    }
}
