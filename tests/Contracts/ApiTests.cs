using ApmIa;
using Microsoft.Extensions.Options;

static class ApiTests
{
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        // The API passes a pre-quoted launch path containing spaces; the .cmd must round-trip it unchanged.
        var dir = Path.Combine(Path.GetTempPath(), "apmia-api-" + Guid.NewGuid().ToString("N"));
        try
        {
            var launch = "\"" + Path.Combine(dir, "with space", "Start.cmd") + "\"";
            AutoStart.Set(true, launch, Path.Combine(dir, "startup"));
            T.True(AutoStart.IsSet(Path.Combine(dir, "startup")), "autostart set");
            T.Equal($"start \"\" {launch}\r\n", File.ReadAllText(Directory.GetFiles(Path.Combine(dir, "startup"))[0]), "quoted path round-trips");
            AutoStart.Set(false, launch, Path.Combine(dir, "never-created"));
            T.False(AutoStart.IsSet(Path.Combine(dir, "never-created")), "disable without folder is a no-op");

            // The vault lives under MonitorOptions.DataDirectory, never ContentRootPath.
            var data = Path.Combine(dir, "data");
            var vault = new CredentialVault(Options.Create(new MonitorOptions { DataDirectory = data }), new TestEnv(Path.Combine(dir, "root")));
            await vault.SaveAsync(new() { ["apmconnect"] = new PortalCredential("u", "p") }, default);
            T.True(File.Exists(Path.Combine(data, "credentials.dpapi")), "vault under DataDirectory");
            T.False(Directory.Exists(Path.Combine(dir, "root")), "nothing under content root");
            T.Equal("u", (await vault.ReadAsync(default))["apmconnect"].Username, "vault round-trip");

            T.True(Api.ValidateSettings(new MonitorSettings(ApmIntervalSeconds: 1), true) is null, "Testing allows 1 s");
            T.True(Api.ValidateSettings(new MonitorSettings(ApmIntervalSeconds: 1), false) is not null, "production rejects 1 s");
            T.True(Api.ValidateSettings(new MonitorSettings(TnCutoffHours: 100), true) is not null, "cutoff 100 rejected");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
