using System.Text.Json;

namespace ApmIa;

/// <summary>What TN's Vehicle List says about a device's owner. Kept in followup.db on this PC only, never in state.json,
/// the reports, the Excel tracker, the diagnostics ZIP or any log.</summary>
public sealed record TnContact(string Owner, string Address, string Mobile, DateTimeOffset ReadAt);

public sealed class ContactStore(FollowupDb db)
{
    /// <summary>One transaction for a whole read. A row with nothing in it keeps the older answer.</summary>
    public void SaveAll(IEnumerable<TnTableRow> rows, DateTimeOffset now)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        using var q = c.CreateCommand(); q.Transaction = tx;
        q.CommandText = "INSERT INTO tn_contacts(imei, owner, address, mobile, read_at) VALUES($i, $o, $a, $m, $t) " +
                        "ON CONFLICT(imei) DO UPDATE SET owner = $o, address = $a, mobile = $m, read_at = $t";
        var i = q.Parameters.Add("$i", Microsoft.Data.Sqlite.SqliteType.Text); var o = q.Parameters.Add("$o", Microsoft.Data.Sqlite.SqliteType.Text);
        var a = q.Parameters.Add("$a", Microsoft.Data.Sqlite.SqliteType.Text); var m = q.Parameters.Add("$m", Microsoft.Data.Sqlite.SqliteType.Text);
        q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now));
        foreach (var r in rows)
        {
            if (string.IsNullOrWhiteSpace(r.Owner) && string.IsNullOrWhiteSpace(r.Address) && string.IsNullOrWhiteSpace(r.Mobile)) continue;
            i.Value = r.Imei; o.Value = r.Owner.Trim(); a.Value = r.Address.Trim(); m.Value = r.Mobile.Trim();
            q.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public TnContact? Read(string imei)
    {
        using var c = db.Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT owner, address, mobile, read_at FROM tn_contacts WHERE imei = $i"; q.Parameters.AddWithValue("$i", imei);
        using var r = q.ExecuteReader();
        return r.Read() ? new(r.GetString(0), r.GetString(1), r.GetString(2), DateTimeOffset.Parse(r.GetString(3), System.Globalization.CultureInfo.InvariantCulture)) : null;
    }

    public void Delete(string imei)
    {
        using var c = db.Open();
        using var q = c.CreateCommand(); q.CommandText = "DELETE FROM tn_contacts WHERE imei = $i"; q.Parameters.AddWithValue("$i", imei);
        q.ExecuteNonQuery();
    }

    public void Clear()
    {
        using var c = db.Open();
        using var q = c.CreateCommand(); q.CommandText = "DELETE FROM tn_contacts"; q.ExecuteNonQuery();
    }
}

/// <summary>The "Customer and dealer" card of a device: everything APM and TN say about who to call. Lead and Admin see any device,
/// Support only the ones they hold. Each view is audited (who, which device, when: never the values).</summary>
public sealed class ContactService(ContactStore tn, ApmDetails apm, StateStore store, AssignmentService assignments, Audit audit)
{
    static string? S(JsonElement e, params string[] path)
    {
        var cur = e;
        foreach (var p in path)
        {
            if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(p, out var next)) return null;
            cur = next;
        }
        var t = (cur.ValueKind switch { JsonValueKind.String => cur.GetString(), JsonValueKind.Number => cur.GetRawText(), _ => null })?.Trim();
        return string.IsNullOrEmpty(t) ? null : t;
    }

    static void Flatten(JsonElement e, string path, List<string[]> into, int depth = 0)
    {
        if (e.ValueKind == JsonValueKind.Object && depth < 6) { foreach (var p in e.EnumerateObject()) Flatten(p.Value, path.Length == 0 ? p.Name : path + "." + p.Name, into, depth + 1); }
        else if (e.ValueKind == JsonValueKind.Array && depth < 6) { var n = 0; foreach (var x in e.EnumerateArray()) Flatten(x, $"{path}[{n++}]", into, depth + 1); }
        else
        {
            var v = e.ValueKind switch { JsonValueKind.String => e.GetString(), JsonValueKind.Number => e.GetRawText(), JsonValueKind.True => "Yes", JsonValueKind.False => "No", _ => null };
            if (!string.IsNullOrWhiteSpace(v)) into.Add([path, v.Trim()]);
        }
    }

    static string Digits(string? s) { var d = new string((s ?? "").Where(char.IsDigit).ToArray()); return d.Length > 10 ? d[^10..] : d; }
    static string Norm(string? s) => string.Join(' ', (s ?? "").Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    public object Card(Session by, string imei, DateTimeOffset now)
    {
        if (!Imports.IsImei(imei)) throw new ClaimRefused("Invalid IMEI.");
        var device = store.Read().Devices.FirstOrDefault(d => d.Imei == imei) ?? throw new ClaimRefused("Device not found.");
        if (by.Role is not (Role.Lead or Role.Admin) && assignments.OpenFor(imei)?.AssigneeId != by.UserId)
            throw new ForbiddenException("Customer details are shown for the devices you hold. Claim this device first.");
        audit.Write(by.UserId, "contacts.view", imei, null, now);

        var t = tn.Read(imei);
        var saved = apm.Read(imei);
        object? a = null; string? dealer = null, owner = null, mobile = null;
        if (saved is { } sv)
        {
            var r = sv.Device;
            dealer = S(r, "device", "dealerName"); owner = S(r, "device", "endUserName"); mobile = S(r, "deviceInfo", "endUserMobile") ?? S(r, "device", "phoneNumber");
            var sims = new List<string[]>();
            if (r.TryGetProperty("deviceInfo", out var di) && di.ValueKind == JsonValueKind.Object && di.TryGetProperty("sims", out var ss) && ss.ValueKind == JsonValueKind.Array)
                foreach (var s in ss.EnumerateArray()) sims.Add([S(s, "slot") ?? "", S(s, "vendor") ?? "", S(s, "number") ?? "", S(s, "iccid") ?? ""]);
            var all = new List<string[]>(); Flatten(r, "", all);
            a = new
            {
                readAt = sv.At, distributor = S(r, "device", "distributorName"), subDistributor = S(r, "device", "subDistributorName"), dealer, owner, ownerMobile = mobile,
                plate = S(r, "device", "plateNo"), chassis = S(r, "device", "chassis"), serial = S(r, "device", "serial"),
                make = string.Join(' ', new[] { S(r, "item2", "deviceMake"), S(r, "item2", "deviceModel") }.Where(x => x is not null)), rto = S(r, "device", "rtoName"),
                purchased = S(r, "device", "dateofUserPurchase"), addedToApm = S(r, "device", "entryDate"), sims, all
            };
        }
        var differs = new List<string>();
        if (t is not null)
        {
            if (Norm(dealer).Length > 0 && Norm(device.Franchisee).Length > 0 && Norm(dealer) != Norm(device.Franchisee)) differs.Add("dealer");
            if (Norm(owner).Length > 0 && Norm(t.Owner).Length > 0 && Norm(owner) != Norm(t.Owner)) differs.Add("owner");
            if (Digits(mobile).Length > 0 && Digits(t.Mobile).Length > 0 && Digits(mobile) != Digits(t.Mobile)) differs.Add("mobile");
        }
        return new
        {
            imei, apm = a,
            tn = new { owner = t?.Owner, address = t?.Address, mobile = t?.Mobile, readAt = t?.ReadAt, dealer = device.Franchisee, vehicle = device.Vehicle, chassis = device.Chassis, rto = device.Rto, vehicleClass = device.Class, status = device.TnStatus },
            differs
        };
    }
}
