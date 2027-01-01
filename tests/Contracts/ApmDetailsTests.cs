using System.Text;
using ApmIa;

/// <summary>APM's full answer per device: kept on disk, refreshed daily, shown in the report without the owner.</summary>
static class ApmDetailsTests
{
    public static void Run()
    {
        const string imei = "860000000000001", other = "860000000000002";
        var body = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "apm-v2.json"));
        T.Null(ApmClient.ParseMany(200, body, [imei])[imei].Json, "a normal check keeps no raw answer");
        var r = ApmClient.ParseMany(200, body, [imei], keepJson: true)[imei];
        T.Equal(false, r.Live!.Ignition, "live ignition"); T.Equal(0.0, r.Live.Speed, "live speed"); T.Equal("Stopped", r.Live.VehicleStatus, "live vehicle status");
        T.True(r.Json!.Contains("CHASSIS0000000001"), "this device's part of the answer is kept");

        var dir = Directory.CreateTempSubdirectory("apmia-details-").FullName;
        try
        {
            var d = new ApmDetails(dir);
            var now = DateTimeOffset.UtcNow;
            T.True(d.Due(imei, now), "never read: due");
            d.Save(imei, r.Json, now);
            T.False(d.Due(imei, now.AddHours(23)), "read today: not due");
            T.True(d.Due(imei, now.AddHours(25)), "a day later: due");
            T.False(new ApmDetails(dir).Due(imei, now.AddHours(23)), "a restart does not read everything again");
            T.Equal("TN00XX0000", d.Read(imei)!.Device.GetProperty("device").GetProperty("plateNo").GetString(), "round trip");
            T.Null(d.Read(other), "nothing saved");
            d.Save(other, null, now);
            T.False(d.Due(other, now.AddHours(1)), "an IMEI APM does not know is not asked for details on every check");
            T.Null(d.Read("..\\state"), "only an IMEI can name a file");
            File.WriteAllText(Path.Combine(dir, "apm-details", other + ".json"), "{broken");
            T.Null(d.Read(other), "a damaged file reads as nothing");
            File.Delete(Path.Combine(dir, "apm-details", other + ".json"));

            var s = new AppState();
            s.Devices.Add(new Device(imei, "", DateTimeOffset.Parse("2026-12-14T06:00:00Z")));
            s.Devices.Add(new Device(other, "TN99", DateTimeOffset.Parse("2026-12-14T06:00:00Z")));
            var rows = Reports.DetailRows(s, d.Read);
            string Cell(int row, string col) => rows[row][Array.IndexOf(rows[0], col)];
            T.Equal(3, rows.Count, "one row per device");
            foreach (var (col, want) in new[] { ("IMEI", imei), ("Plate", "TN00XX0000"), ("Chassis", "CHASSIS0000000001"), ("Serial", "APM0000000001"), ("RTO", "RTO, Test"),
                ("Firmware", "1.6.4"), ("Firmware last seen (IST)", "17 Dec 2026 05:54"), ("MCU", "V0.1.5"), ("SIM 1 number", "1000000000001"), ("SIM 1 ICCID", "89910000000000000001"),
                ("SIM 1 operator", "Airtel"), ("SIM 3 ICCID", "8991000000000000003F"), ("Distributor", "TEST DISTRIBUTOR"), ("Sub-distributor", "TEST SUB"), ("Dealer", "TEST DEALER"),
                ("Purchased on", "23-10-2026"), ("Added to app (IST)", "14 Dec 2026 11:30") })
                T.Equal(want, Cell(1, col), "sheet: " + col);
            T.Equal("TN99", Cell(2, "Plate"), "no details yet: the uploaded vehicle"); T.Equal("Not read yet", Cell(2, "Details read at (IST)"), "says so");
            T.True(rows.All(x => x.Length == rows[0].Length), "every row is full width");
            T.False(rows.SelectMany(x => x).Any(v => v.Contains("OWNER") || v == "0000000000"), "no owner name or mobile in the report");

            // the versions APM gave sit beside each IMEI on the device timeline
            var both = Reports.WithDeviceDetails(new ReportData([("Device timeline", new List<string[]> { new[] { "IMEI", "Vehicle", "Why" }, new[] { imei, "", "x" }, new[] { other, "TN99", "y" } })], "t"), rows);
            T.Equal("IMEI,Vehicle,GSM version (APM),MCU version (APM),Why", string.Join(",", both.Sheets[0].Rows[0]), "version columns");
            T.Equal($"{imei},,1.6.4,V0.1.5,x|{other},TN99,,,y", string.Join("|", both.Sheets[0].Rows.Skip(1).Select(x => string.Join(",", x))), "versions by IMEI, blank when APM gave none");
            T.Equal("Device details", both.Sheets[^1].Name, "the details sheet is still added");

            using var zip = new MemoryStream();
            Diagnostics.WriteZip(zip, dir, "x");
            T.False(Encoding.Latin1.GetString(zip.ToArray()).Contains("apm-details"), "not in the diagnostics ZIP");
            T.False(RelayRules.Allowed("GET", $"/api/devices/{imei}/apm"), "not in the remote view");

            var backup = DataReset.Clear(dir, s, now);
            T.True(File.Exists(Path.Combine(backup, "apm-details", imei + ".json")) && !File.Exists(Path.Combine(dir, "apm-details", imei + ".json")), "Clear data moves the details to the backup");
            d.Forget();
            T.True(d.Due(imei, now), "after clearing: due");
            d.Save(imei, r.Json, now); d.Delete(imei);
            T.Null(d.Read(imei), "removed with its device"); T.True(d.Due(imei, now), "and due if added again");
        }
        finally { Directory.Delete(dir, true); }
    }
}
