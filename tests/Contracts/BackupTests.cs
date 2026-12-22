using ApmIa;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>Nightly copy of the follow-up database, and what happens when the file is damaged (Review Focus: fail closed, monitoring runs on).</summary>
static class BackupTests
{
    static readonly DateTimeOffset Day1 = new(2026, 12, 20, 2, 0, 0, TimeSpan.Zero); // 07:30 IST

    static string Temp() => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "bak-" + Guid.NewGuid().ToString("N")));
    static FollowupDb Db(string dir) => new(Options.Create(new MonitorOptions { DataDirectory = dir }), new TestEnv(dir));
    static long Users(string file)
    {
        using var c = new SqliteConnection($"Data Source={file};Mode=ReadOnly"); c.Open();
        using var q = c.CreateCommand(); q.CommandText = "SELECT COUNT(*) FROM users";
        var n = (long)q.ExecuteScalar()!; SqliteConnection.ClearAllPools(); return n;
    }

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Temp(); var db = Db(dir); db.Migrate();
        var users = new UserService(db); users.Create("a", "A", Role.Admin, "Alpha-Bravo-1234"); users.Create("b", "B", Role.Support, "Alpha-Bravo-1234");
        var backup = new FollowupBackup(db, new IssueLog(dir));

        T.True(backup.RunOnce(Day1), "the first run of the day writes a backup");
        var file = Path.Combine(dir, "backups", "followup-2026-12-20.db");
        T.True(File.Exists(file), "named by the IST day");
        T.Equal(2L, Users(file), "backup_is_consistent_copy: same users as the original");
        users.Create("c", "C", Role.Lead, "Alpha-Bravo-1234");
        var before = File.ReadAllBytes(file);
        T.False(backup.RunOnce(Day1.AddHours(3)), "a second run the same day does not overwrite");
        T.True(File.ReadAllBytes(file).AsSpan().SequenceEqual(before), "the day's backup is untouched");
        T.True(backup.RunOnce(new DateTimeOffset(2026, 12, 20, 19, 0, 0, TimeSpan.Zero)), "01:30 IST on the 21st is a new day");

        // 14 kept, newest first
        for (var d = 2; d <= 20; d++) backup.RunOnce(Day1.AddDays(d));
        var kept = Directory.GetFiles(Path.Combine(dir, "backups"), "followup-*.db").Select(Path.GetFileName).OrderBy(x => x).ToList();
        T.Equal(14, kept.Count, "keeps_fourteen");
        T.Equal("followup-2027-01-09.db", kept[^1], "the newest day is kept");
        T.False(kept.Contains("followup-2026-12-20.db"), "the oldest are pruned");
        SqliteConnection.ClearAllPools();

        // a damaged file: nothing throws, the file is left exactly as it is, no backup of garbage, older backups stay
        var bad = Temp(); Directory.CreateDirectory(bad);
        var junk = System.Text.Encoding.ASCII.GetBytes("this is not a database, it is garbage that is long enough to be read as a header ......");
        File.WriteAllBytes(Path.Combine(bad, "followup.db"), junk);
        var badDb = Db(bad);
        T.False(badDb.TryMigrate(), "locked_or_corrupt_database_fails_closed: TryMigrate says no");
        T.True(badDb.Problem is { Length: > 20 } && badDb.Problem.Contains("backups"), "with a plain message that points at the backups folder: " + badDb.Problem);
        T.True(File.ReadAllBytes(Path.Combine(bad, "followup.db")).AsSpan().SequenceEqual(junk), "the damaged file is left alone for a person to deal with");
        T.False(new FollowupBackup(badDb, new IssueLog(bad)).RunOnce(Day1), "no backup is made of a damaged file");
        T.False(Directory.Exists(Path.Combine(bad, "backups")) && Directory.GetFiles(Path.Combine(bad, "backups")).Length > 0, "and none appears");
        SqliteConnection.ClearAllPools();

        // the guard and the login routes answer 503 instead of throwing
        var guard = new AuthGuard(new SessionService(badDb), new Audit(badDb), new ShellKey(bad));
        var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext(); ctx.Request.Method = "GET"; ctx.Request.Path = "/api/status"; ctx.Request.Headers.Cookie = "apm_session=abc";
        T.False(await guard.HandleAsync(ctx, Day1), "a protected route is refused while the database is down");
        T.Equal(503, ctx.Response.StatusCode, "with 503, not a crash");
        var shell = new Microsoft.AspNetCore.Http.DefaultHttpContext(); shell.Request.Method = "GET"; shell.Request.Path = "/api/status"; shell.Request.Headers["X-ApmIa-Shell"] = File.ReadAllText(Path.Combine(bad, "shell.key"));
        T.True(await guard.HandleAsync(shell, Day1), "the desktop window still reads status: monitoring and its alerts do not depend on the database");

        var b = WebApplication.CreateSlimBuilder(); b.Logging.ClearProviders(); b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Services.AddSingleton(new UserService(badDb)).AddSingleton(new SessionService(badDb)).AddSingleton(new Audit(badDb)).AddSingleton<AuthFlow>();
        var app = b.Build(); AuthApi.Map(app); await app.StartAsync();
        try
        {
            var url = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
            using var http = new HttpClient { BaseAddress = url };
            var state = await http.GetAsync("/api/auth/state");
            T.Equal(503, (int)state.StatusCode, "the login page's state call answers 503");
            T.True((await state.Content.ReadAsStringAsync()).Contains("follow-up database"), "with a message the page can show");
            var login = await http.PostAsJsonAsync("/api/auth/login", new { username = "a", password = "x" });
            T.Equal(503, (int)login.StatusCode, "login answers 503 too");
        }
        finally { await app.StopAsync(); SqliteConnection.ClearAllPools(); }
    }
}
