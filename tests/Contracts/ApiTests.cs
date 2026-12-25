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
            T.True(Api.ValidateSettings(new MonitorSettings(FotaFileNeoway: "NEO_1.6.3.bin", FotaFileQuicktel: "qt162.BIN"), false) is null, "plain .bin names are fine");
            foreach (var badFile in new[] { "fw", "my fw.bin", "..\\fw.bin", "a/b.bin", "a\\b.bin", "x,y.bin", ".bin" })
                T.True(Api.ValidateSettings(new MonitorSettings(FotaFileNeoway: badFile), false) is not null, "refused firmware file: " + badFile);
            T.True(Api.ValidateSettings(new MonitorSettings(FotaHost: "10.0.0.1 "), false) is not null, "host with a space refused");
            T.True(Api.ValidateSettings(new MonitorSettings(), false) is null, "the shipped SIM make table and address are valid");
            foreach (var bad in new[] { "IDEMIA3P", "IDEMIA3P=", "A B=x.bin", "A=x.txt", "A=x.bin\nA=y.bin", "A=../x.bin" })
                T.True(Api.ValidateSettings(new MonitorSettings(FotaFilesBySimMake: bad), false) is not null, "SIM make table refused: " + bad.Replace("\n", "|"));
            T.True(Api.ValidateSettings(new MonitorSettings(FotaFilesBySimMake: ""), false) is null, "an empty table means the old per-type file");
            foreach (var bad in new[] { "", "ftp://x/", "78.46.190.117:50001/api", "http://a b/" })
                T.True(Api.ValidateSettings(new MonitorSettings(SimMakeUrl: bad), false) is not null, "SIM make address refused: " + bad);
            using (var d = System.Text.Json.JsonDocument.Parse("{\"deviceInfo\":{\"sims\":[{\"slot\":3,\"iccid\":\"8991000000000000003F\"},{\"slot\":2,\"iccid\":\"x/../y\"},{\"slot\":2,\"iccid\":\"89910000000000000002\"}]}}"))
                T.Equal("89910000000000000002", SimFiles.IccidOf(d.RootElement), "lowest slot with a plain ICCID; a odd value is never put in the address");
            using (var d = System.Text.Json.JsonDocument.Parse("{\"deviceInfo\":{}}")) T.True(SimFiles.IccidOf(d.RootElement) is null, "no SIMs, no ICCID");
            T.True(Api.ValidateSettings(new MonitorSettings(FotaPort: 0), false) is not null, "port 0 refused");
            T.True(Api.ValidateSettings(new MonitorSettings(WorkerCount: 15), false) is null, "15 workers allowed");
            T.True(Api.ValidateSettings(new MonitorSettings(WorkerCount: 16), false) is not null, "16 workers rejected");
            T.True(Api.ValidateSettings(new MonitorSettings(WorkerCount: 0), false) is not null, "0 workers rejected");
            T.Equal(10, Workers.Count(new MonitorSettings()), "default 10 workers");
            T.Equal(10, Workers.Count(System.Text.Json.JsonSerializer.Deserialize<MonitorSettings>("{}")!), "old state.json keeps 10");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
