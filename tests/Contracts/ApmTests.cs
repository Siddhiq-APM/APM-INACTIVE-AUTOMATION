using ApmIa;

static class ApmTests
{
    public static void Run()
    {
        var at = DateTimeOffset.Parse("2026-12-12T10:00:00Z");
        var info = Ais140.Info(at, ReasonTests.Pvt(battery: "3.9", gsm: "22"));
        T.NotNull(info, "pvt info parsed");
        T.Equal(22, info!.Csq, "csq"); T.Equal(12.4, info.MainVolts, "main volts"); T.Equal(3.9, info.BatteryVolts, "battery volts");
        T.Equal("Airtel", info.Sim, "sim"); T.Equal("V1.0", info.Firmware, "firmware");
        T.Null(Ais140.Info(at, "$HEL,APMG,1.6.4,861329084301192,079"), "non-pvt ignored");
        var sample = """
        {"success":true,"logs":[{"logAt":"2026-12-12T05:00:00Z","data":"a"},{"logAt":"2026-12-12T05:30:00Z","data":"b"}],
         "device":{"lastData":"0001-01-01T00:00:00"},"item1":{"deviceTime":"2026-12-12T05:20:00Z"}}
        """;
        var r = ApmClient.Parse(200, sample);
        T.True(r.Ok, "parse ok");
        T.Equal(DateTimeOffset.Parse("2026-12-12T00:00:00Z"), r.LatestDataAt!.Value, "latest: APM digits are India time, so 05:30 is 00:00 UTC");
        T.Equal(DateTimeOffset.Parse("2026-12-12T00:00:00Z"), r.Logs[0].LogAt, "newest first");
        var naive = ApmClient.Parse(200, """{"item1":{"deviceTime":"2026-12-12T05:20:00"}}""");
        T.Equal(DateTimeOffset.Parse("2026-12-11T23:50:00Z"), naive.LatestDataAt!.Value, "offset-less is India time");
        T.Equal(naive.LatestDataAt, ApmClient.Parse(200, """{"item1":{"deviceTime":"2026-12-12T05:20:00+00:00"}}""").LatestDataAt, "a +00:00 label does not change the digits");
        var none = ApmClient.Parse(200, """{"device":{"lastData":"0001-01-01T00:00:00"}}""");
        T.True(none.Ok && none.LatestDataAt is null, "no data");
        T.False(ApmClient.Parse(200, """{"success":false,"message":"bad"}""").Ok, "success false");
        T.False(ApmClient.Parse(200, "{}").Ok, "empty object");
        var quiet = ApmClient.Parse(200, """{"success":true,"device":{"lastData":"0001-01-01T00:00:00"}}""");
        T.True(quiet.Ok && quiet.LatestDataAt is null, "silent device ok");
        var a = ApmClient.Parse(401, "");
        T.False(a.Ok, "401 not ok"); T.Equal(401, a.HttpStatus!.Value, "401 status");
        T.False(ApmClient.Parse(200, "not json").Ok, "bad json");

        var now = DateTimeOffset.Parse("2026-12-12T06:00:00Z");
        string[] imeis = ["a", "b", "c", "d"];
        var none2 = new Dictionary<string, DateTimeOffset?>();
        var iv = TimeSpan.FromSeconds(300);
        T.Equal("a", string.Join(",", ApmSchedule.Due(imeis, none2, now, now, iv)), "due at start");
        T.Equal("a,b,c", string.Join(",", ApmSchedule.Due(imeis, none2, now.AddSeconds(151), now, iv)), "due at 151s");
        var lc = new Dictionary<string, DateTimeOffset?> { ["a"] = now.AddSeconds(151 - 299) };
        T.False(ApmSchedule.Due(imeis, lc, now.AddSeconds(151), now, iv).Contains("a"), "not due");
        // new devices first, and never more than a bound a tick
        var many = Enumerable.Range(0, 1000).Select(i => "d" + i).ToArray();
        var later = now.AddSeconds(400);
        T.Equal(400, ApmSchedule.Due(many, none2, later, now, iv).Count, "at most 400 a tick");
        var due = ApmSchedule.Due(many, none2, later, now, iv, new HashSet<string> { "d900", "d950" });
        T.Equal("d900,d950", string.Join(",", due.Take(2)), "the first set goes to the front");
        T.Equal(400, due.Count, "and the bound still holds");
        T.Equal(3, ApmSchedule.Due(imeis, none2, now.AddSeconds(151), now, iv, null, 3).Count, "a smaller bound");
        T.Equal("d950", ApmSchedule.Due(many, new Dictionary<string, DateTimeOffset?>(), later, now, iv, new HashSet<string> { "d950", "x-not-a-device" })[0], "a first IMEI that is not due is not invented");
    }
}
