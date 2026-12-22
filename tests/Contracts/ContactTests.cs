using System.Text.Json;
using ApmIa;
using Microsoft.Extensions.Options;

/// <summary>The Customer and dealer card: who may see it, what it holds, where it is kept.</summary>
static class ContactTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
    static string Imei(int i) => "8600000000" + i.ToString("D5");
    const string ApmJson = """{"device":{"dealerName":"TEST DEALER","endUserName":"TEST OWNER","plateNo":"TN00XX0000","distributorName":"TEST DISTRIBUTOR","subDistributorName":"TEST SUB","chassis":"CH1"},"deviceInfo":{"endUserMobile":"9000000001","sims":[{"slot":1,"vendor":"Airtel","number":"1000000000001","iccid":"899"}]},"item2":{"deviceMake":"M","deviceModel":"X"}}""";

    static JsonElement J(object o) => JsonSerializer.SerializeToElement(o);
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "con-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        await store.UpdateAsync(s => { for (var i = 0; i < 3; i++) { s.Devices.Add(new Device(Imei(i), "TN01AB" + i, T0, Franchisee: "TEST DEALER")); s.Categories[Imei(i)] = new() { ["B4"] = new("B4", T0, "") }; } return 0; }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        Session U(string n, Role r) { var u = users.Create(n, n, r, "Alpha-Bravo-1234"); return new Session(u.Id, n, n, r, false); }
        var a = U("sam", Role.Support); var b = U("sue", Role.Support); var lead = U("lena", Role.Lead);
        var tn = new ContactStore(db); var apm = new ApmDetails(dir); var audit = new Audit(db);
        var svc = new ContactService(tn, apm, store, assign, audit);

        // ---- the store ----
        tn.SaveAll([new TnTableRow(Imei(0), "V", "C", "R", "K", "S", "TEST DEALER", "TN OWNER", "1 Test Street", "9000000009"), new TnTableRow(Imei(1), "V", "C", "R", "K", "S", "D")], T0);
        T.Equal("TN OWNER", tn.Read(Imei(0))!.Owner, "owner saved"); T.Equal("9000000009", tn.Read(Imei(0))!.Mobile, "mobile saved");
        T.Null(tn.Read(Imei(1)), "a row with nothing in it saves nothing");
        tn.SaveAll([new TnTableRow(Imei(0), "V", "C", "R", "K", "S", "D", "NEW OWNER", "", "9000000009")], T0.AddDays(1));
        T.Equal("NEW OWNER", tn.Read(Imei(0))!.Owner, "a later read replaces the answer");

        // ---- the card ----
        apm.Save(Imei(0), ApmJson, T0);
        var card = J(svc.Card(lead, Imei(0), T0)); var ap = card.GetProperty("apm"); var tt = card.GetProperty("tn");
        T.Equal("TEST DEALER", ap.GetProperty("dealer").GetString(), "APM dealer"); T.Equal("TEST OWNER", ap.GetProperty("owner").GetString(), "APM owner"); T.Equal("9000000001", ap.GetProperty("ownerMobile").GetString(), "APM mobile");
        T.Equal("TEST DISTRIBUTOR", ap.GetProperty("distributor").GetString(), "APM distributor"); T.Equal("M X", ap.GetProperty("make").GetString(), "APM make and model");
        T.Equal(1, ap.GetProperty("sims").GetArrayLength(), "SIMs"); T.True(ap.GetProperty("all").GetArrayLength() > 8, "every APM field is listed");
        T.Equal("NEW OWNER", tt.GetProperty("owner").GetString(), "TN owner"); T.Equal("TEST DEALER", tt.GetProperty("dealer").GetString(), "TN franchisee");
        var differs = card.GetProperty("differs").EnumerateArray().Select(x => x.GetString()).ToList();
        T.True(differs.Contains("owner") && differs.Contains("mobile") && !differs.Contains("dealer"), "owner and mobile differ between APM and TN, the dealer agrees");
        var none = J(svc.Card(lead, Imei(2), T0));
        T.True(none.GetProperty("apm").ValueKind == JsonValueKind.Null && none.GetProperty("tn").GetProperty("owner").ValueKind == JsonValueKind.Null, "nothing read yet shows as empty, not as an error");

        // ---- who may see it ----
        var refused = false; try { svc.Card(a, Imei(0), T0); } catch (ForbiddenException) { refused = true; }
        T.True(refused, "support does not see a device they do not hold");
        var mine = assign.Claim(a, "B4", 1, T0).Imeis[0];
        T.Equal(mine, J(svc.Card(a, mine, T0)).GetProperty("imei").GetString(), "support sees the device they hold");
        var other = false; try { svc.Card(b, mine, T0); } catch (ForbiddenException) { other = true; }
        T.True(other, "another support person does not see it");
        var bad = false; try { svc.Card(lead, "..\\x", T0); } catch (ClaimRefused) { bad = true; }
        T.True(bad, "only an IMEI is accepted");

        // ---- audit holds who looked, never the values ----
        using (var c = db.Open())
        {
            using var q = c.CreateCommand(); q.CommandText = "SELECT group_concat(coalesce(detail,'') || '|' || coalesce(imei,''), ';'), count(*) FROM audit WHERE action = 'contacts.view'";
            using var r = q.ExecuteReader(); r.Read();
            T.Equal(3, r.GetInt32(1), "each successful view is audited once (refusals are not views)");
            T.False(r.GetString(0).Contains("OWNER") || r.GetString(0).Contains("9000000001"), "no values in the audit");
        }

        // ---- where it stays ----
        T.True(RelayRules.Allowed("GET", $"/api/followup/contact/{Imei(0)}"), "signed-in follow-up users reach it through the relay, like the rest of follow-up");
        T.False(RelayRules.Allowed("GET", $"/api/devices/{Imei(0)}/apm"), "the full APM answer stays off the relay");
        using var zip = new MemoryStream(); Diagnostics.WriteZip(zip, dir, "x");
        T.False(System.Text.Encoding.Latin1.GetString(zip.ToArray()).Contains("followup.db"), "not in the diagnostics ZIP");
        await store.UpdateAsync(s => 0, true, default);
        T.False(File.ReadAllText(Path.Combine(dir, "state.json")).Contains("NEW OWNER"), "not in state.json");
        tn.Delete(Imei(0)); T.Null(tn.Read(Imei(0)), "removed with its device");
        tn.SaveAll([new TnTableRow(Imei(0), "V", "C", "R", "K", "S", "D", "X", "", "")], T0); tn.Clear(); T.Null(tn.Read(Imei(0)), "Clear data empties it");
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }
}
