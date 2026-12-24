using ApmIa;
using Microsoft.Extensions.Options;

/// <summary>The managed command list: no-spaces rule, who may save what, labels only in lists and audit.</summary>
static class CommandTests
{
    public static void Run()
    {
        T.True(CommandText.Check("GETVSTATUS") is null, "a plain command is fine");
        foreach (var bad in new[] { "GET\tVSTATUS", "GET\u00A0VSTATUS", "GET\u200BVSTATUS", "GET\nVSTATUS", "GET\r\nX", "", " ", new string('A', 161) })
            T.True(CommandText.Check(bad) is not null, "refused: " + bad.Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t").Replace("\u00A0", "NBSP").Replace("\u200B", "ZWSP"));
        foreach (var good in new[] { "GET VSTATUS", "SET SLEEP 30,90", "SET FOTA 1.1.1.1,21,u,p,f.bin", "A  B" }) T.True(CommandText.Check(good) is null, "ordinary spaces are allowed: " + good);
        T.True(CommandText.Check(" A") is not null && CommandText.Check("A ") is not null, "but not at the start or end");
        T.True(CommandText.Check(new string('A', 160)) is null, "160 characters is the limit");
        T.True(CommandText.Check("SET FOTA x,{file}", true) is null, "one {file} mark");
        T.True(CommandText.Check("SET FOTA x", true) is not null, "a firmware command needs the mark");
        T.True(CommandText.Check("SET FOTA {file}{file}", true) is not null, "and not two");
        T.True(CommandText.Check("SET MOTA 1.2.3.4,21,u,p,f.bin") is null, "SET MOTA has its one space");
        foreach (var bad in new[] { "SET FOTA \tx", "SET FOTA x\u00A0y" })
            T.True(CommandText.Check(bad) is not null, "tabs and odd spaces stay refused: " + bad.Replace("\t", "TAB").Replace("\u00A0", "NBSP"));
        T.True(CommandText.Check("GETX{file}", false) is not null, "a mark outside a firmware command");

        PasswordHasher.Iterations = 1_000;
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".artifacts", "cmd-" + Guid.NewGuid().ToString("N")));
        var opts = Options.Create(new MonitorOptions { DataDirectory = dir });
        var db = new FollowupDb(opts, new TestEnv(dir)); db.Migrate();
        var users = new UserService(db); var audit = new Audit(db); var store = new CommandStore(db, audit);
        Session S(string n, Role r) => new(users.Create(n, n, r, "Alpha-Bravo-1234").Id, n, n, r, false);
        var sup = S("sue", Role.Support); var lead = S("lena", Role.Lead); var admin = S("adam", Role.Admin);

        T.True(store.List(Role.Admin).All(c => !c.Text.Any(ch => char.IsWhiteSpace(ch) && ch != ' ')), "no seeded command contains a space except the fixed words SET FOTA / SET MOTA");
        T.True(store.List(Role.Admin).Where(c => c.Active).All(c => c.Text.StartsWith("GET", StringComparison.Ordinal)), "only the read commands (GET...) are switched on");
        T.True(store.List(Role.Admin).All(c => !c.Text.StartsWith("SET", StringComparison.Ordinal) || !c.Active), "no SET... command (firmware, reset) is switched on");
        T.True(store.List(Role.Admin).Count(c => c.Active) == 6, "the six read commands are on");
        T.False(store.List(Role.Admin).Any(c => new[] { "MRESET", "SETMRESET", "VRESET", "SETDEFAULT", "SETDFTP" }.Any(x => c.Text.Contains(x))), "no dangerous command is seeded");
        T.True(store.List(Role.Admin).Any(c => c.Text == "SET MOTA {fota},{file}" && c.TakesFile && !c.Active), "GPS firmware (SET MOTA) is seeded, off");
        T.True(store.List(Role.Admin).Any(c => c.Text == "SET FOTA {fota},{file}" && c.TakesFile && !c.Active), "GSM firmware (SET FOTA) stays off");
        // admin-only custom command
        var denyCustom = false; try { store.SaveCustom(lead, "GETVSTATUS"); } catch (ForbiddenException) { denyCustom = true; }
        T.True(denyCustom, "a lead cannot send a custom command");
        foreach (var bad in new[] { "GET\tVSTATUS", "", "SETMRESET", "vreset", "SETDFTP1" }) { var refused = false; try { store.SaveCustom(admin, bad); } catch (ClaimRefused) { refused = true; } T.True(refused, "custom command refused: " + bad); }
        var cust = store.SaveCustom(admin, "GETVSTATUS"); var cust2 = store.SaveCustom(admin, "GETLOCATION");
        T.True(cust.Id == cust2.Id && cust2.Text == "GETLOCATION" && cust2.Who == 2 && cust2.Active, "one reserved admin-only custom command, rewritten each time");
        T.False(store.List(Role.Support).Any(c => c.Id == cust.Id) || store.List(Role.Lead).Any(c => c.Id == cust.Id), "support and lead never see the custom command");
        T.True(store.List(Role.Support).All(c => c.Who == 0), "Support sees only Support commands");

        var denied = false; try { store.Save(sup, new(0, "X", "XCMD", 0, false, true)); } catch (ForbiddenException) { denied = true; }
        T.True(denied, "support cannot manage commands");
        var a = store.Save(lead, new(0, "My read", "MYREAD", 0, false, true)); T.True(a.Id > 0, "a lead adds a command");
        T.True(store.List(Role.Support, true).Any(c => c.Label == "My read"), "an active Support command shows for Support");
        var dup = false; try { store.Save(lead, new(0, "My read", "OTHER", 0, false, true)); } catch (ClaimRefused) { dup = true; }
        T.True(dup, "the same label twice is refused");
        store.Save(lead, new(0, "Spaced", "A B", 0, false, true));
        T.True(store.List(Role.Lead).Any(c => c.Text == "A B"), "text with a space can be saved");
        var sneaky = false; try { store.Save(lead, new(0, "Sneaky", "SET DEF AULT", 0, false, true)); } catch (ClaimRefused) { sneaky = true; }
        T.True(sneaky, "a reset command is still refused when spaces are put inside its name");
        var adminOnly = false; try { store.Save(lead, new(0, "Secret", "SECRETCMD", 2, false, true)); } catch (ForbiddenException) { adminOnly = true; }
        T.True(adminOnly, "a lead cannot save an admin-only command");
        var ad = store.Save(admin, new(0, "Secret", "SECRETCMD", 2, false, true));
        T.False(store.List(Role.Lead).Any(c => c.Id == ad.Id), "a lead does not see admin-only commands");
        var del = false; try { store.Delete(lead, ad.Id); } catch (ForbiddenException) { del = true; }
        T.True(del, "a lead cannot delete an admin-only command");
        store.Save(lead, a with { Text = "MYREAD2" }); T.Equal("MYREAD2", store.Get(a.Id)!.Text, "edit by id");
        store.SetActive(lead, a.Id, false); T.False(store.List(Role.Support, true).Any(c => c.Id == a.Id), "switched off hides it");
        store.Delete(lead, a.Id); T.True(store.Get(a.Id) is null, "deleted");

        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT COUNT(*) FROM audit WHERE action LIKE 'command.%' AND (detail LIKE '%MYREAD%' OR detail LIKE '%SECRETCMD%')";
        T.Equal(0L, (long)q.ExecuteScalar()!, "no command text in the audit");
        q.CommandText = "SELECT COUNT(*) FROM audit WHERE action LIKE 'command.%' AND detail = 'My read'";
        T.True((long)q.ExecuteScalar()! >= 3, "the label is in the audit for add, edit, switch and delete");
    }
}
