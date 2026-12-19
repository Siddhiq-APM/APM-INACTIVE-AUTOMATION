using ApmIa;

static class TnListTests
{
    const string A = "860000000000001", B = "860000000000002", Uploaded = "860000000000009";
    static readonly DateTimeOffset Now = new(2026, 12, 18, 6, 0, 0, TimeSpan.Zero);

    static TnTable Table(params string[] imeis) => new(true, false, null, imeis.Length, null,
        [.. imeis.Select((i, n) => new TnTableRow(i, "TN00XX000" + (n + 1), "CH" + i[^4..], "RTO, Test", "Goods Carrier", "VAHAN Uploaded", "TEST DEALER"))]);

    public static void Run()
    {
        var s = new AppState();
        Imports.ApplyDevicePaste(s, Uploaded);
        Device Dev(string imei) => s.Devices.First(d => d.Imei == imei);

        T.Equal((2, 0, 0), TnList.Apply(s, Table(A, B), Now), "new devices added");
        T.Equal("TN00XX0001", Dev(A).Vehicle, "vehicle from TN");
        T.Equal("VAHAN Uploaded", Dev(A).TnStatus, "TN status kept");
        T.True(s.Status.ContainsKey(B), "a new device starts with a status");
        T.Equal(Now, s.TnListAt, "the complete read is stamped");
        T.Equal(2, s.TnListTotal, "and its total");

        TnList.Apply(s, Table(A), Now); T.False(Dev(B).OffTn, "missing once: kept");
        TnList.Apply(s, Table(A) with { Total = 2 }, Now); T.Equal(1, Dev(B).TnMissed, "an incomplete read never counts as missing");
        T.Equal(Now, s.TnListAt, "and is not stamped");
        T.Equal((0, 1, 0), TnList.Apply(s, Table(A), Now), "missing from two complete reads");
        T.True(Dev(B).OffTn, "off TN");
        T.Equal((0, 0, 1), TnList.Apply(s, Table(A, B), Now), "back on TN");
        T.False(Dev(B).OffTn, "listed again");
        T.Equal(0, Dev(Uploaded).TnMissed, "an uploaded device TN never listed is not 'gone'");

        T.Equal((0, 0, 0), TnList.Apply(s, new TnTable(false, false, "x", 0, null, []), Now), "a failed read changes nothing");
        var more = Table(A, B, "860000000000003") with { Total = 5 };
        T.Equal(1, TnList.Apply(s, more, Now).Added, "an incomplete read still adds the devices it found");
        T.Equal(4, s.Devices.Count, "four devices");
        T.True(new Device(A, "", Now).TnMissed == 0 && !new Device(A, "", Now).OffTn, "plain Device is unchanged for old state files");
        var old = System.Text.Json.JsonSerializer.Deserialize<AppState>("{\"devices\":[{\"imei\":\"" + A + "\",\"vehicle\":\"V\",\"addedAt\":\"2026-12-01T00:00:00+00:00\"}]}", StateStore.Json)!;
        T.Equal("", old.Devices[0].Franchisee, "an old state file loads");
        T.False(old.Settings.UseTnList, "the TN list is off by default");
    }
}
