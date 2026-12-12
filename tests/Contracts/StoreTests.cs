using ApmIa;
using Microsoft.Extensions.Options;

static class StoreTests
{
    static string Temp()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "store-" + Guid.NewGuid().ToString("N"));
        return Path.GetFullPath(dir);
    }
    static StateStore Make(string dir) => new(Options.Create(new MonitorOptions { DataDirectory = dir }), new TestEnv(dir));
    static MonitorEvent Ev(string id, DateTimeOffset confirmed) => new(id, "861329084271502", "V", Server.Tn, Status.Inactive,
        confirmed.AddHours(-3), "tn", confirmed.AddMinutes(-2), confirmed, null, null, "No data", [], "");

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        var dir = Temp();
        await using var store = Make(dir);
        await store.InitializeAsync(default);
        var j = new JournalStore(store);
        var at = new DateTimeOffset(2026, 12, 11, 19, 0, 0, TimeSpan.Zero);
        await j.AppendEventAsync(Ev("a", at), default);
        await j.AppendEventAsync(Ev("b", at), default);
        var file = Path.Combine(dir, "events", "2026-12-12.jsonl");
        T.True(File.Exists(file), "event stored in IST-day file");
        File.AppendAllText(file, "{\"id\":\"x");
        var events = await j.ReadEventsAsync(new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12), default);
        T.Equal(2, events.Count, "torn line ignored");
        T.Null(await j.ReadEvidenceAsync("../state.json", default), "traversal rejected");
        var rel = await j.WriteEvidenceAsync(events[0], new { ok = true }, default);
        T.Equal("logs/2026-12-12/861329084271502/a.json", rel, "evidence path");
        using (var doc = await j.ReadEvidenceAsync(rel, default)) T.NotNull(doc, "evidence readable");

        await store.UpdateAsync(s => { s.Running = true; return 0; }, true, default);
        // append after a torn tail must not lose the new row
        await j.AppendEventAsync(Ev("c", at), default);
        T.Equal(3, (await j.ReadEventsAsync(new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12), default)).Count, "append after torn line");

        await using var again = Make(dir);
        await again.InitializeAsync(default);
        T.True(again.Read().Running, "running survives restart");

        // debounced save is persisted by dispose
        await using (var deb = Make(dir))
        {
            await deb.InitializeAsync(default);
            await deb.UpdateAsync(s => { s.Settings = s.Settings with { GsmWeakBelow = 7 }; return 0; }, false, default);
        }
        await using var third = Make(dir);
        await third.InitializeAsync(default);
        T.Equal(7, third.Read().Settings.GsmWeakBelow, "debounced save flushed on dispose");

        // continuous non-flush updates must still hit the disk (no trailing-debounce starvation)
        var dir2 = Temp();
        await using (var busy = Make(dir2))
        {
            await busy.InitializeAsync(default);
            var end = DateTime.UtcNow.AddSeconds(3.2);
            var n = 0;
            while (DateTime.UtcNow < end)
            {
                n++;
                var k = n;
                await busy.UpdateAsync(s => { s.Settings = s.Settings with { GsmWeakBelow = k }; return 0; }, false, default);
                await Task.Delay(50);
            }
            var onDisk = System.Text.Json.JsonSerializer.Deserialize<AppState>(File.ReadAllText(Path.Combine(dir2, "state.json")), StateStore.Json)!;
            T.True(onDisk.Settings.GsmWeakBelow > 1, "debounce fires during continuous updates");
        }

        // a failed save must stay dirty and be retried
        var dir3 = Temp();
        await using (var flaky = Make(dir3))
        {
            await flaky.InitializeAsync(default);
            Directory.CreateDirectory(Path.Combine(dir3, "state.json.tmp")); // makes the tmp write fail
            await flaky.UpdateAsync(s => { s.Running = true; return 0; }, false, default);
            await Task.Delay(2600); // first save attempt fails and is swallowed
            Directory.Delete(Path.Combine(dir3, "state.json.tmp"));
            await Task.Delay(2600); // retry succeeds
            T.True(File.Exists(Path.Combine(dir3, "state.json")), "failed save retried");
        }
    }
}
