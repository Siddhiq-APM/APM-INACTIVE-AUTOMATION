using ApmIa;

static class DataResetTests
{
    public static void Run()
    {
        var dir = Path.Combine(Path.GetTempPath(), "apm-ia-reset-" + Guid.NewGuid().ToString("N"));
        try
        {
            void Put(string rel) { var p = Path.Combine(dir, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, "x"); }
            Put("events/2026-12-14.jsonl"); Put("readings/2026-12-14.jsonl"); Put("categories/2026-12-13.jsonl"); Put("loops/2026-12-14.jsonl");
            Put("logs/2026-12-14/861329083048075/e1.json");
            Put("logs/issues/2026-12-14.jsonl"); Put("logs/server/server-1.out.log"); Put("credentials.dpapi");
            Put("profiles/unified_profile/login_status.json"); Put("state.json");

            var s = new AppState { Settings = new MonitorSettings(TnCutoffHours: 3), Running = true };
            s.Devices.Add(new Device("861329083048075", "TN01", DateTimeOffset.UtcNow));
            s.Status["861329083048075"] = DeviceState.New("861329083048075");
            s.NotOnTn["861329083048075"] = DateTimeOffset.UtcNow;
            s.Categories["861329083048075"] = [];

            var backup = DataReset.Clear(dir, s, new DateTimeOffset(2026, 12, 14, 11, 5, 0, TimeSpan.Zero));
            T.Equal(Path.Combine(dir, "backups", "cleared-2026-12-14_1635"), backup, "backup folder named in IST");
            T.Equal(0, s.Devices.Count + s.Status.Count + s.NotOnTn.Count + s.Categories.Count + s.Info.Count, "devices and their state cleared");
            T.Equal(3.0, s.Settings.TnCutoffHours, "settings kept");
            T.False(s.Running, "monitoring stopped");
            foreach (var moved in new[] { "events/2026-12-14.jsonl", "readings/2026-12-14.jsonl", "categories/2026-12-13.jsonl", "loops/2026-12-14.jsonl", "logs/2026-12-14/861329083048075/e1.json", "state.json" })
                T.True(File.Exists(Path.Combine(backup, moved)), "backed up: " + moved);
            foreach (var gone in new[] { "events/2026-12-14.jsonl", "readings/2026-12-14.jsonl", "logs/2026-12-14" })
                T.False(Path.Exists(Path.Combine(dir, gone)), "cleared: " + gone);
            foreach (var kept in new[] { "logs/issues/2026-12-14.jsonl", "logs/server/server-1.out.log", "credentials.dpapi", "profiles/unified_profile/login_status.json", "state.json" })
                T.True(File.Exists(Path.Combine(dir, kept)), "kept: " + kept);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
