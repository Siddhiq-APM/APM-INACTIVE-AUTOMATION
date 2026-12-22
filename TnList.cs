namespace ApmIa;

/// <summary>One device of TN's Vehicle List. Owner, address and mobile go only to the ContactStore (followup.db), never into state.json.</summary>
public sealed record TnTableRow(string Imei, string Vehicle, string Chassis, string Rto, string Class, string Status, string Franchisee,
    string Owner = "", string Address = "", string Mobile = "", string LastDataText = "", double Hours = 0);

/// <summary>What tn_list.py read. Complete only when it holds as many different IMEIs as TN says it has.</summary>
public sealed record TnTable(bool Ok, bool NotAuthenticated, string? Error, int Total, string? RefreshedText, IReadOnlyList<TnTableRow> Rows, double? DurationHours = null)
{
    public bool Complete => Ok && Total > 0 && Rows.Count == Total;
}

public static class TnList
{
    /// <summary>Adds the devices TN lists, fills their TN details and counts the complete reads that missed a device.
    /// A device missing from two complete reads in a row is off TN; an incomplete or failed read never counts as missing.</summary>
    public static (int Added, int Gone, int Back) Apply(AppState s, TnTable t, DateTimeOffset now)
    {
        if (!t.Ok) return (0, 0, 0);
        int added = 0, gone = 0, back = 0;
        var at = s.Devices.Select((d, i) => (d.Imei, i)).ToDictionary(x => x.Imei, x => x.i);
        var listed = new HashSet<string>();
        foreach (var r in t.Rows)
        {
            if (!listed.Add(r.Imei)) continue;
            if (at.TryGetValue(r.Imei, out var i))
            {
                var d = s.Devices[i];
                if (d.OffTn) back++;
                s.Devices[i] = d with { Vehicle = d.Vehicle.Length > 0 ? d.Vehicle : r.Vehicle, Chassis = r.Chassis, Rto = r.Rto,
                    Class = r.Class, TnStatus = r.Status, Franchisee = r.Franchisee, TnMissed = 0 };
            }
            else if (s.Devices.Count < Imports.MaxDevices)
            {
                s.Devices.Add(new Device(r.Imei, r.Vehicle, now, r.Chassis, r.Rto, r.Class, r.Status, r.Franchisee));
                s.Status[r.Imei] = DeviceState.New(r.Imei);
                added++;
            }
        }
        if (!t.Complete) return (added, 0, back);
        for (var i = 0; i < s.Devices.Count; i++)
        {
            var d = s.Devices[i];
            if (listed.Contains(d.Imei) || !d.ListedByTn) continue;
            s.Devices[i] = d with { TnMissed = d.TnMissed + 1 };
            if (d.TnMissed + 1 == 2) gone++;
        }
        s.TnListAt = now;
        s.TnListTotal = t.Total;
        return (added, gone, back);
    }
}
