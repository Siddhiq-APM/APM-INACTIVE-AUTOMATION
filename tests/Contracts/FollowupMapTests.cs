using ApmIa;
using Microsoft.Extensions.Options;

/// <summary>Customer categories C and Z, and the map between a sub-category and what the customer said / the call outcome (workbook v5, handover).</summary>
static class FollowupMapTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 21, 6, 0, 0, TimeSpan.Zero);
    static string Imei(int i) => "8600000000" + i.ToString("D5");
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    static async Task RunAsync()
    {
        T.Equal(11, FollowupLists.Subs["C"].Length, "C.1 to C.11"); T.Equal(3, FollowupLists.Subs["Z"].Length, "Z.1 to Z.3");
        T.Equal("C.8 Call not answering", FollowupLists.Subs["C"][7], "C.8 is named as in the workbook");
        T.Equal("Z.2 Waiting for raw data / logs", FollowupLists.Subs["Z"][1], "Z.2 is named as in the workbook");
        T.True(FollowupLists.Solutions["C"].Contains("Call back scheduled") && FollowupLists.Solutions["Z"].Contains("Assigned for diagnosis"), "solutions for C and Z");

        T.Equal((null, "V6"), FollowupMap.FromSub("C.1 Vehicle under service"), "C.1 means the customer said vehicle under service");
        T.Equal(("C2", null), FollowupMap.FromSub("C.8 Call not answering"), "C.8 is a call that was not answered");
        T.Equal(("C7", null), FollowupMap.FromSub("C.6 Wrong number"), "C.6 is a wrong number");
        T.Equal(("C4", null), FollowupMap.FromSub("C.7 Call back requested"), "C.7 is a call back");
        T.Equal((null, "V3"), FollowupMap.FromSub("C.9 Already live"), "C.9 is device working");
        T.Equal((null, "V10"), FollowupMap.FromSub("B6.b Vehicle sold – new owner not traceable"), "B6.b says vehicle sold");
        T.Equal(("C5", null), FollowupMap.FromSub("B6.d Customer not reachable – letter needed"), "B6.d is not reachable");
        T.Equal((null, "V12"), FollowupMap.FromSub("C.11 Customer login ID not issued"), "C.11 is V12");
        T.Equal((null, null), FollowupMap.FromSub("B1.a Main power 0V – wire disconnected / removed"), "a power sub-category says nothing about the call");
        T.Equal((null, null), FollowupMap.FromSub(null), "no sub-category");
        T.Equal("C.2 Vehicle sold", FollowupMap.SubFor(null, "V10"), "reverse: sold");
        T.Equal("C.8 Call not answering", FollowupMap.SubFor("C2", null), "reverse: not answered");
        T.Null(FollowupMap.SubFor("C1", "V4"), "nothing to suggest");

        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "fmap-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        await using var store = new StateStore(opts, new TestEnv(dir)); await store.InitializeAsync(default);
        await store.UpdateAsync(s => { for (var i = 0; i < 3; i++) { s.Devices.Add(new Device(Imei(i), "V", T0)); s.Categories[Imei(i)] = new() { ["B4"] = new("B4", T0.AddMinutes(i), "") }; } return 0; }, false, default);
        var users = new UserService(db); var alerts = new AlertService(db); var assign = new AssignmentService(db, store, alerts);
        var sop = new SopService(db); sop.EnsureSeed(); var svc = new FollowupService(db, assign, sop, alerts, store);
        var u = users.Create("sam", "sam", Role.Support, "Alpha-Bravo-1234"); var a = new Session(u.Id, "sam", "sam", Role.Support, false);
        assign.Claim(a, "B4", 1, T0); var f = svc.Open(a, assign.OpenOf(a.UserId)[0].Imei, T0);

        (string? Outcome, string? Said, string? Sub) Row(long id)
        {
            using var c = db.Open(); using var q = c.CreateCommand(); q.CommandText = "SELECT call_outcome, customer_said, sub_category FROM followup_entries WHERE id = $i"; q.Parameters.AddWithValue("$i", id);
            using var r = q.ExecuteReader(); r.Read(); return (r.IsDBNull(0) ? null : r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2));
        }
        FollowupEntry E(string? outcome, string? said, string? sub) => new(outcome, said, "Inactive", "Pending – Customer", null, "spoke", null, sub, null);
        T.Equal(("C2", null, "C.8 Call not answering"), Row(svc.AddEntry(a, f.Id, E(null, null, "C.8 Call not answering"), T0.AddMinutes(1))), "a C sub-category is allowed on a B4 device and fills the outcome");
        T.Equal(("C1", "V10", "C.2 Vehicle sold"), Row(svc.AddEntry(a, f.Id, E("C1", null, "C.2 Vehicle sold"), T0.AddMinutes(2))), "what the person chose is kept; the blank is filled");
        T.Equal(("C1", "V2", "C.2 Vehicle sold"), Row(svc.AddEntry(a, f.Id, E("C1", "V2", "C.2 Vehicle sold"), T0.AddMinutes(3))), "nothing the person chose is overwritten");
        T.Equal((null, null, "Z.1 Not yet diagnosed"), Row(svc.AddEntry(a, f.Id, E(null, null, "Z.1 Not yet diagnosed"), T0.AddMinutes(4))), "Z is allowed too");
        var bad = false; try { svc.AddEntry(a, f.Id, E(null, null, "B1.a Main power 0V – wire disconnected / removed"), T0); } catch (ClaimRefused) { bad = true; }
        T.True(bad, "another automatic category's sub-category is still refused");
        var badSol = false; try { svc.AddEntry(a, f.Id, new(null, null, "Inactive", "Pending – Customer", null, "x", null, null, "Internal battery replaced"), T0); } catch (ClaimRefused) { badSol = true; }
        T.True(badSol, "and another category's solution");
        svc.AddEntry(a, f.Id, new(null, null, "Inactive", "Pending – Customer", null, "x", null, null, "Call back scheduled"), T0.AddMinutes(5));
    }
}
