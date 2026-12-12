using System.IO.Compression;
using System.Xml.Linq;
using ApmIa;
using Microsoft.Extensions.Options;

static class ReportTests
{
    static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    static DateTimeOffset At(int d, int h, int m) => new DateTimeOffset(2026, 12, d, h, m, 0, Ist);
    static MonitorEvent Ev(string id, string imei, Server s, Status dir, DateTimeOffset t, TimeSpan? was = null, string file = "") =>
        new(id, imei, "TN01", s, dir, t.AddHours(-3), s == Server.Tn ? "tn" : "apm", t, t, null, was, "No data", ["Weak GSM"], file);

    static List<string[]> Sheet(byte[] xlsx, int n)
    {
        using var zip = new ZipArchive(new MemoryStream(xlsx));
        using var s = zip.GetEntry($"xl/worksheets/sheet{n}.xml")!.Open();
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        return [.. XDocument.Load(s).Descendants(ns + "row").Select(r => r.Descendants(ns + "t").Select(t => t.Value).ToArray())];
    }
    static string Cell(byte[] xlsx, int sheet, string label) => Sheet(xlsx, sheet).First(r => r[0] == label)[1];
    static AppState State() => new() { Devices = [new Device("861329084271502", "TN01", default)] };

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        // Xlsx: both sheets named, formula text stays inline text.
        var x = Xlsx.Build([("A", [new[] { "h" }, new[] { "=HYPERLINK(\"x\")" }]), ("B", [new[] { "a&b" }])]);
        using (var zip = new ZipArchive(new MemoryStream(x)))
        {
            string Read(string n) { using var r = new StreamReader(zip.GetEntry(n)!.Open()); return r.ReadToEnd(); }
            var wb = Read("xl/workbook.xml");
            T.True(wb.Contains("name=\"A\"") && wb.Contains("name=\"B\""), "sheet names");
            var s1 = Read("xl/worksheets/sheet1.xml");
            T.True(s1.Contains("=HYPERLINK(\"x\")") || s1.Contains("=HYPERLINK(&quot;x&quot;)"), "formula text kept as text");
            T.True(s1.Contains("t=\"inlineStr\""), "inline string");
            T.True(zip.Entries.All(e => !Read(e.FullName).Contains("<f>") && !Read(e.FullName).Contains("<f ")), "no formula elements");
            T.True(Read("xl/worksheets/sheet2.xml").Contains("a&amp;b"), "xml escaped");
        }

        // Summary counts distinct devices.
        var a = "861329084271502"; var b = "861329084271503";
        var evs = new List<MonitorEvent>
        {
            Ev("1", a, Server.Tn, Status.Inactive, At(12, 10, 0)), Ev("2", b, Server.Tn, Status.Inactive, At(12, 11, 0)),
            Ev("3", a, Server.Tn, Status.Active, At(12, 13, 12))
        };
        var wbk = Reports.Summary(evs, evs, State(), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13));
        T.Equal("2", Cell(wbk, 1, "TN went offline"), "TN offline count");
        T.Equal("1", Cell(wbk, 1, "TN came online"), "TN online count");
        T.Equal("12 Dec 2026", Cell(wbk, 1, "Period"), "period");
        var same = new List<MonitorEvent> { Ev("1", a, Server.Tn, Status.Inactive, At(12, 10, 0)), Ev("2", a, Server.Tn, Status.Inactive, At(12, 11, 0)) };
        T.Equal("1", Cell(Reports.Summary(same, same, State(), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13)), 1, "TN went offline"), "same IMEI counts once");

        // Stayed offline for.
        var off = Sheet(wbk, 2);
        T.Equal("3h 12m", off.First(r => r[1] == a)[^1], "stayed offline");
        T.Equal("Still offline", off.First(r => r[1] == b)[^1], "still offline");

        // Review Focus 4: duration comes from history when the range holds only the active event.
        var inactive = Ev("1", a, Server.Tn, Status.Inactive, At(11, 22, 0));
        var active = Ev("2", a, Server.Tn, Status.Active, At(12, 1, 30));
        var r4 = Reports.Summary([active], [inactive, active], State(), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13));
        T.Equal("3h 30m", Sheet(r4, 3)[1][4], "was offline from history");

        // Currently offline replays history for a past period.
        var past = Reports.Summary(evs, evs, State(), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13));
        var cur = Sheet(past, 4);
        T.Equal(2, cur.Count, "one device still offline at end of past day");
        T.Equal(b, cur[1][0], "still offline is b");

        // ZIP.
        var dir = Path.Combine(Path.GetTempPath(), "apmia-rep-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var store = new StateStore(Options.Create(new MonitorOptions { DataDirectory = dir }), new TestEnv(dir));
            await store.InitializeAsync(default);
            var j = new JournalStore(store);
            var e1 = Ev("e1", a, Server.Tn, Status.Inactive, At(12, 11, 30));
            var e2 = Ev("e2", a, Server.Apm, Status.Active, At(12, 12, 0));
            var e3 = Ev("e3", b, Server.Tn, Status.Inactive, At(12, 12, 30)); // no evidence file
            var f1 = await j.WriteEvidenceAsync(e1, new { @event = e1, packets = new[] { new { logAt = At(12, 11, 0), raw = "=raw\nline", pvt = new { batteryVoltage = 3.9, gsm = 12, ignition = true, mainPowerConnected = false }, alertIds = new[] { "x" } } }, reason = new { primary = "No data", supporting = new[] { "Weak GSM" } } }, default);
            var f2 = await j.WriteEvidenceAsync(e2, new { ok = true }, default);
            using var ms = new MemoryStream();
            await Reports.WriteLogsZipAsync(ms, [e1 with { EvidenceFile = f1 }, e2 with { EvidenceFile = f2 }, e3, e1 with { Imei = "../x" }], j, default);
            using var zip = new ZipArchive(new MemoryStream(ms.ToArray()));
            var names = zip.Entries.Select(e => e.FullName).ToList();
            T.True(names.Contains($"{a}/2026-12-12_1130_TN_INACTIVE.json"), "json entry");
            T.True(names.Contains($"{a}/2026-12-12_1130_TN_INACTIVE.txt"), "txt entry");
            T.True(names.Contains($"{b}/2026-12-12_1230_TN_INACTIVE.txt") && !names.Contains($"{b}/2026-12-12_1230_TN_INACTIVE.json"), "missing evidence: header-only txt");
            T.False(names.Any(n => n.Contains("profiles") || n.Contains("credentials") || n.Contains("..")), "no sensitive or traversal paths");
            string Read(string n) { using var r = new StreamReader(zip.GetEntry(n)!.Open()); return r.ReadToEnd(); }
            var lines = Read("index.csv").Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            T.Equal(4, lines.Length, "index header plus 3 events");
            T.True(lines[^1].EndsWith(",\"\""), "empty file column when evidence missing");
            var txt = Read($"{a}/2026-12-12_1130_TN_INACTIVE.txt");
            T.True(txt.Contains($"IMEI: {a}") && txt.Contains("12 Dec 2026 11:00 | Main power off | 3.9 | 12 | on | x | =raw line"), "evidence text");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
