using ApmIa;

static class IssueLogTests
{
    public static void Run()
    {
        var dir = Path.Combine(Path.GetTempPath(), "apm-ia-issues-" + Guid.NewGuid().ToString("N"));
        try
        {
            var now = new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
            var log = new IssueLog(dir, () => now);
            log.Write("worker/tn", "warning", "TN worker failed: timeout", "trace 1");
            now = now.AddMinutes(5);
            log.Write("worker/tn", "warning", "TN worker failed: timeout", "trace 2");
            T.Equal(1, log.Recent(50).Count, "repeat inside 10 min is throttled");
            now = now.AddMinutes(6);
            log.Write("worker/tn", "warning", "TN worker failed: timeout", "trace 3");
            var r = log.Recent(50);
            T.Equal(2, r.Count, "written again after 10 min");
            T.Equal(1, r[0].Repeats, "suppressed count carried");
            T.Equal("trace 3", r[0].Detail, "newest first");
            log.Write("server", "info", "Server started");
            T.Equal(3, log.Recent(50).Count, "other message not throttled");

            // 18:31 UTC is 00:01 IST next day.
            now = new DateTimeOffset(2026, 12, 14, 18, 31, 0, TimeSpan.Zero);
            log.Write("server", "info", "after midnight");
            T.True(File.Exists(Path.Combine(log.Directory, "2026-12-15.jsonl")), "IST day file");

            File.WriteAllText(Path.Combine(log.Directory, "2026-11-13.jsonl"), "");
            File.WriteAllText(Path.Combine(log.Directory, "2026-11-16.jsonl"), "");
            File.WriteAllText(Path.Combine(log.Directory, "notes.txt"), "");
            log.Prune(30); // today IST = 2026-12-15
            T.False(File.Exists(Path.Combine(log.Directory, "2026-11-13.jsonl")), "32 days old pruned");
            T.True(File.Exists(Path.Combine(log.Directory, "2026-11-16.jsonl")), "29 days old kept");
            T.True(File.Exists(Path.Combine(log.Directory, "notes.txt")), "non-day file untouched");

            // An unwritable log never throws to the caller.
            var blocked = Path.Combine(dir, "blocked");
            File.WriteAllText(blocked, "a file where the folder should be");
            new IssueLog(blocked, () => now).Write("x", "warning", "y");

            T.False(IssueLog.StartupMarker(dir), "first start is clean");
            T.True(IssueLog.StartupMarker(dir), "marker left behind = unclean shutdown");
            IssueLog.ClearMarker(dir);
            T.False(IssueLog.StartupMarker(dir), "cleared marker = clean");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}

static class DiagnosticsTests
{
    public static void Run()
    {
        var dir = Path.Combine(Path.GetTempPath(), "apm-ia-diag-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var (rel, text) in new[] {
                ("logs/issues/2026-12-14.jsonl", "{}"), ("watchdog/watchdog.jsonl", "{}"), ("logs/server/server-1.out.log", "ok"),
                ("credentials.dpapi", "secret"), ("state.json", "{}"), ("profiles/unified_profile/Cookies", "c"), ("readings/2026-12-14.jsonl", "{}") })
            {
                var p = Path.Combine(dir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                File.WriteAllText(p, text);
            }
            using var ms = new MemoryStream();
            Diagnostics.WriteZip(ms, dir, "summary text");
            ms.Position = 0;
            using var zip = new System.IO.Compression.ZipArchive(ms);
            var names = zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ToHashSet();
            T.True(names.Contains("issues/2026-12-14.jsonl"), "issue log included");
            T.True(names.Contains("watchdog/watchdog.jsonl"), "watchdog log included");
            T.True(names.Contains("server/server-1.out.log"), "server log included");
            T.True(names.Contains("summary.txt"), "summary included");
            T.False(names.Any(n => n.Contains("credentials") || n.Contains("state.json") || n.Contains("profiles") || n.Contains("Cookies")), "no secrets or profiles");
            T.Equal(4, names.Count, "only named folders");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}

static class WorkerIssueTests
{
    public static void Run()
    {
        var dir = Path.Combine(Path.GetTempPath(), "apm-ia-wk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var before = IssueLog.Current;
        try
        {
            var script = Path.Combine(dir, "tn_check.py");
            File.WriteAllText(script, "import sys\nsys.stderr.write('Traceback: worker blew up\\n')\nsys.exit(3)\n");
            var log = IssueLog.Current = new IssueLog(dir);
            var runner = new TnRunner(Microsoft.Extensions.Options.Options.Create(new MonitorOptions { TnWorkerScript = script }), new TestEnv(dir));
            var raw = runner.CheckAsync("861329081114630", 0, CancellationToken.None).GetAwaiter().GetResult();
            T.False(raw.Ok, "failed worker reported as not ok");
            var e = log.Recent(5).Single();
            T.Equal("worker/tn_check", e.Source, "worker source");
            T.True(e.Message.Contains("exit code 3"), "exit code in message: " + e.Message);
            T.True(e.Detail?.Contains("worker blew up") == true, "stderr kept");
        }
        finally { IssueLog.Current = before; try { Directory.Delete(dir, true); } catch { } }
    }
}
