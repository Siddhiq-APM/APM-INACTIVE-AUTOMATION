using System.Net;
using System.Text;
using System.Text.Json;
using ApmIa;
using Microsoft.Extensions.Options;

/// <summary>The 17 Dec APM API: devices[] answers, several IMEIs per request, live values on every check.</summary>
static class ApmV2Tests
{
    sealed class Fake(Func<string[], string, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        public readonly List<string[]> Asked = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            using var d = JsonDocument.Parse(await r.Content!.ReadAsStringAsync(ct));
            var imeis = d.RootElement.GetProperty("imeis").EnumerateArray().Select(x => x.GetString()!).ToArray();
            Asked.Add(imeis);
            var (code, body) = answer(imeis, d.RootElement.GetProperty("imei").GetString()!);
            return new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    static string Device(string imei) => $$$"""{"imei":"{{{imei}}}","found":true,"item1":{"deviceTime":"2026-12-17T06:00:00Z"}}""";

    public static void Run()
    {
        var v2 = ApmClient.ParseMany(200, File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "apm-v2.json")), ["860000000000001"])["860000000000001"];
        T.True(v2.Ok, "v2 ok");
        T.Equal(DateTimeOffset.Parse("2026-12-17T06:15:28Z"), v2.LatestDataAt!.Value, "v2 device time");
        T.Equal(DateTimeOffset.Parse("2026-12-17T06:15:28Z"), v2.Live!.At, "live time");
        T.Equal(12.7, v2.Live.MainVolts, "live main"); T.Equal(4.1, v2.Live.BatteryVolts, "live battery");
        T.Equal(31, v2.Live.Csq, "live csq"); T.Equal(true, v2.Live.GpsFix, "live gps");
        T.Null(v2.Live.Sats, "satellites are not trusted");

        var two = ApmClient.ParseMany(200, """{"success":true,"devices":[{"imei":"b","found":true,"item1":{"deviceTime":"2026-12-17T06:00:00Z"}},{"imei":"a","found":false}]}""", ["a", "b", "c"]);
        T.True(two["b"].Ok, "matched by imei");
        T.True(two["a"].Ok && two["a"].LatestDataAt is null, "not found: no data (Unknown), not a failed check");
        T.Equal(ApmClient.LeftOut, two["c"].Error, "missing");
        T.False(ApmClient.ParseMany(200, """{"success":false}""", ["a"])["a"].Ok, "failure reaches the imei");
        T.True(ApmClient.ParseMany(200, """{"device":{"lastData":"2026-12-17T06:00:00Z"}}""", ["a"])["a"].Ok, "old layout, one imei");
        var old = ApmClient.ParseMany(200, """{"device":{"imei":"b","lastData":"2026-12-17T06:00:00Z"}}""", ["a", "b"]);
        T.True(old["b"].Ok && old["a"].Error == ApmClient.LeftOut, "old layout belongs only to the device it names");

        ApmResult One(string device) => ApmClient.ParseMany(200, "{\"devices\":[{\"imei\":\"a\",\"found\":true," + device + "}]}", ["a"])["a"];
        T.Equal(DateTimeOffset.Parse("2026-12-16T20:00:00Z"), One("\"item1\":{\"deviceTime\":\"2026-12-16T20:00:00Z\"},\"item2\":{\"deviceDate\":\"2026-12-17T00:00:00Z\"}").LatestDataAt!.Value, "a bare date never beats a real time");
        ApmResult Day(DateTimeOffset d) => One("\"item2\":{\"deviceDate\":\"" + d.ToString("yyyy-MM-dd") + "T00:00:00Z\"}");
        T.Equal(DateTimeOffset.Parse("2026-10-11T00:00:00Z"), Day(DateTimeOffset.Parse("2026-10-11T00:00:00Z")).LatestDataAt!.Value, "a long past day is used when it is all there is");
        T.True(Day(DateTimeOffset.UtcNow) is { Ok: true, LatestDataAt: null }, "today without a time says nothing: Unknown, not Inactive");
        T.True(Day(DateTimeOffset.UtcNow.AddDays(-1)).LatestDataAt is null, "yesterday without a time: could still be recent");
        T.Null(One("\"item1\":{\"deviceTime\":\"2026-12-17T06:00:00Z\",\"mainPowerStatus\":1e999}").Live!.MainVolts, "a number that cannot be saved is dropped");
        var blank = One("\"item1\":{\"deviceTime\":\"2026-12-17T06:00:00Z\",\"mainPowerStatus\":0,\"internalBatteryVoltage\":0}").Live!;
        T.True(blank.MainVolts is null && blank.BatteryVolts is null, "0 V on both is not filled in, not a power cut");
        T.Equal(0.0, One("\"item1\":{\"deviceTime\":\"2026-12-17T06:00:00Z\",\"mainPowerStatus\":0,\"internalBatteryVoltage\":3.9}").Live!.MainVolts, "real power cut kept");
        T.Null(One("\"item1\":null").Live, "no item1, no live values");

        Latest();
        Requests().GetAwaiter().GetResult();
    }

    static void Latest()
    {
        var t = DateTimeOffset.Parse("2026-12-17T00:00:00Z");
        var s = new AppState();
        T.Null(s.Latest("a"), "nothing known");
        s.Info["a"] = new DeviceInfo(t, 10, 0, 3.4, "Airtel", "1.6.4", false, 9, t.AddHours(-8), t.AddHours(-1));
        T.Equal(0.0, s.Latest("a")!.MainVolts, "packet only");
        void Live(double hours, double? main, double? battery) => s.SetLive("a", new DeviceInfo(t.AddHours(hours), 25, main, battery, null, null, true));
        Live(-2, 12.7, 4.1);
        T.Equal(0.0, s.Latest("a")!.MainVolts, "older live values lose");
        Live(0.5, 12.7, 3.4);
        T.Equal(t.AddHours(-8), s.Latest("a")!.BatteryLowSince, "still low: start time kept");
        T.Equal(9, s.Latest("a")!.Sats, "satellites kept from a recent packet");
        Live(2, 12.7, 4.1);
        var l = s.Latest("a")!;
        T.Equal(t.AddHours(2), l.At, "newer live values win");
        T.Equal(12.7, l.MainVolts, "power"); T.Equal(4.1, l.BatteryVolts, "battery"); T.Equal(25, l.Csq, "csq"); T.Equal(true, l.GpsFix, "gps");
        T.Equal("Airtel", l.Sim, "sim kept"); T.Equal(t.AddHours(-1), l.OtaAt, "ota kept");
        T.Null(l.Sats, "satellites from an old packet are not shown as now");
        T.Null(l.BatteryLowSince, "battery recovered");
        Live(3, 12.7, 3.4);
        T.Equal(t.AddHours(3), s.Latest("a")!.BatteryLowSince, "low again: a new start, not the old one");
        Live(9.5, 12.7, 3.4);
        T.Equal(t.AddHours(3), s.Latest("a")!.BatteryLowSince, "live values alone track a battery that stays low");
        Live(10, null, null);
        T.Equal(0.0, s.Latest("a")!.MainVolts, "live without power: the packet is shown"); T.Equal(t, s.Latest("a")!.At, "with the packet's own time");
        s.Info.Remove("a"); Live(11, 0, 3.9);
        T.Equal(0.0, s.Latest("a")!.MainVolts, "live only");

        var st = DeviceState.New("a");
        st = st with { Apm = st.Apm with { Confirmed = Status.Inactive, LastDataAt = t.AddHours(11), LastCheckedAt = t.AddHours(14) }, Tn = st.Tn with { Confirmed = Status.Inactive } };
        var cats = Categories.Evaluate(st, s.Latest("a"), false, 0, s.Settings, t.AddHours(14), hasPackets: false);
        T.True(cats.ContainsKey("B1") && cats.ContainsKey("B4"), "live power cut is B1 even with no packets, and B4 stays");
        cats = Categories.Evaluate(st, s.Latest("a")! with { MainVolts = 12.7 }, false, 0, s.Settings, t.AddHours(14), hasPackets: false);
        T.False(cats.ContainsKey("B5"), "B5 needs a packet");
    }

    static async Task Requests()
    {
        var dir = Directory.CreateTempSubdirectory("apmia-v2-").FullName;
        try
        {
            var options = Options.Create(new MonitorOptions { DataDirectory = dir });
            var vault = new CredentialVault(options, new TestEnv(dir));
            await vault.SaveAsync(new() { ["apmconnect"] = new("u", "p\"\\w") }, default);
            string[] four = ["a", "b", "c", "d"];
            var now = DateTimeOffset.UtcNow;
            async Task<(IReadOnlyDictionary<string, ApmResult> R, Fake F)> Ask(Func<string[], string, (HttpStatusCode, string)> answer)
            {
                var f = new Fake(answer);
                using var http = new HttpClient(f);
                return (await new ApmClient(http, vault, options).GetManyAsync(four, now.AddMinutes(-30), now, false, true, default), f);
            }
            var (r, f) = await Ask((i, _) => (HttpStatusCode.OK, "{\"success\":true,\"devices\":[" + string.Join(",", i.Reverse().Select(Device)) + "]}"));
            T.Equal(1, f.Asked.Count, "one request"); T.Equal(4, f.Asked[0].Length, "four imeis in it");
            T.True(four.All(i => r[i].Ok), "all four ok");
            (r, f) = await Ask((_, one) => (HttpStatusCode.OK, "{\"success\":true,\"devices\":[" + Device(one) + "]}"));
            T.Equal(4, f.Asked.Count, "three left out, asked alone"); T.True(four.All(i => r[i].Ok), "all four ok after asking alone");
            (r, f) = await Ask((i, _) => i.Contains("c") ? (HttpStatusCode.BadRequest, "") : (HttpStatusCode.OK, "{\"devices\":[" + string.Join(",", i.Select(Device)) + "]}"));
            T.True(r["a"].Ok && r["b"].Ok && r["d"].Ok && !r["c"].Ok, "one bad imei does not fail the others");
            (r, f) = await Ask((_, _) => (HttpStatusCode.InternalServerError, ""));
            T.Equal(1, f.Asked.Count, "a server error is not repeated per imei"); T.True(four.All(i => r[i].HttpStatus == 500), "all four failed");
            (r, f) = await Ask((_, _) => (HttpStatusCode.Unauthorized, ""));
            T.Equal(1, f.Asked.Count, "a refused login is not repeated");
        }
        finally { Directory.Delete(dir, true); }
    }
}
