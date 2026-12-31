using System.Text.RegularExpressions;
using System.Text.Json;

namespace ApmIa;

/// <summary>Asks the SIM-make service which make an ICCID belongs to. Only the make is returned: IMSI and numbers in the answer are never read.</summary>
public interface ISimMakeApi { Task<string?> MakeAsync(string iccid, CancellationToken ct); }

public sealed class SimMakeApi(HttpClient http, StateStore store) : ISimMakeApi
{
    public async Task<string?> MakeAsync(string iccid, CancellationToken ct)
    {
        try
        {
            var url = store.Read().Settings.SimMakeUrl.TrimEnd('/') + "/" + Uri.EscapeDataString(iccid);
            using var t = CancellationTokenSource.CreateLinkedTokenSource(ct); t.CancelAfter(TimeSpan.FromSeconds(10));
            using var r = await http.GetAsync(url, t.Token);
            if (!r.IsSuccessStatusCode) return null;
            using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync(t.Token));
            return d.RootElement.ValueKind == JsonValueKind.Object && d.RootElement.TryGetProperty("simMake", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()?.Trim() : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; } // down, slow or not JSON: the caller says "could not be read"
    }
}

/// <summary>SIM makes to show a person: read once per card and remembered. A firmware send asks the service again itself.</summary>
public sealed class SimMakes(FollowupDb db, ISimMakeApi api, ApmDetails details)
{
    /// <summary>Make by SIM slot (null: not read). With ask false only what is already remembered. A failed read is not remembered.</summary>
    public async Task<SortedDictionary<int, string?>> OfAsync(string imei, CancellationToken ct, bool ask = true)
    {
        var found = new SortedDictionary<int, string?>();
        if (details.Read(imei) is not { } saved) return found;
        foreach (var (slot, iccid) in SimFiles.Cards(saved.Device))
        {
            var make = Known(iccid);
            if (make is null && ask && await api.MakeAsync(iccid, ct) is { Length: > 0 } read)
            {
                using var c = db.Open(); using var q = c.CreateCommand();
                q.CommandText = "INSERT OR REPLACE INTO sim_makes(iccid, make) VALUES($i, $m)"; q.Parameters.AddWithValue("$i", iccid); q.Parameters.AddWithValue("$m", make = read);
                q.ExecuteNonQuery();
            }
            found[slot] = make;
        }
        return found;
    }

    /// <summary>The make of the card that decides the firmware file: the lowest slot with an ICCID.</summary>
    public async Task<string?> MainAsync(string imei, CancellationToken ct, bool ask = true) => (await OfAsync(imei, ct, ask)).Values.FirstOrDefault();

    string? Known(string iccid)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT make FROM sim_makes WHERE iccid = $i"; q.Parameters.AddWithValue("$i", iccid);
        return q.ExecuteScalar() as string;
    }
}

/// <summary>The ICCID on record for a device and the table "MAKE=file" (one per line) an admin keeps in Settings.</summary>
public static class SimFiles
{
    static readonly Regex Iccid = new(@"^\d{18,21}F?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex Make = new(@"^[A-Za-z0-9_-]{1,30}$", RegexOptions.Compiled);

    /// <summary>The ICCID of the lowest-numbered SIM slot that has one, from the saved APM details. Null if none or not a plain ICCID (it goes into a web address).</summary>
    public static string? IccidOf(JsonElement device) => Cards(device).Select(x => x.Iccid).FirstOrDefault();

    /// <summary>Each SIM with a plain ICCID (it goes into a web address), lowest slot first. A SIM with no slot number counts as slot 99.</summary>
    public static IEnumerable<(int Slot, string Iccid)> Cards(JsonElement device)
    {
        if (device.ValueKind != JsonValueKind.Object || !device.TryGetProperty("deviceInfo", out var di) || di.ValueKind != JsonValueKind.Object
            || !di.TryGetProperty("sims", out var sims) || sims.ValueKind != JsonValueKind.Array) return [];
        var found = new List<(int Slot, string Iccid)>();
        foreach (var s in sims.EnumerateArray())
        {
            if (s.ValueKind != JsonValueKind.Object || !s.TryGetProperty("iccid", out var i) || i.ValueKind != JsonValueKind.String) continue;
            var v = i.GetString()?.Trim() ?? ""; if (!Iccid.IsMatch(v)) continue;
            found.Add((s.TryGetProperty("slot", out var sl) && sl.ValueKind == JsonValueKind.Number && sl.TryGetInt32(out var n) ? n : 99, v));
        }
        return found.OrderBy(x => x.Slot);
    }

    public static IReadOnlyList<string> Makes(string table) => [.. Rows(table).Select(r => r.Make).Where(m => m.Length > 0)];

    static IEnumerable<(string Make, string File)> Rows(string table) =>
        (table ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('=', 2, StringSplitOptions.TrimEntries)).Select(p => (p[0], p.Length > 1 ? p[1] : ""));

    public static string? FileFor(string table, string make) => Rows(table).Where(r => r.Make.Equals(make, StringComparison.OrdinalIgnoreCase)).Select(r => r.File).FirstOrDefault();

    /// <summary>The version in a firmware file's name (QT_1.6.2.bin is 1.6.2). Empty when the name holds none, or two different ones.</summary>
    public static string VersionOf(string file)
    {
        // Neoway MCU files write it MCU_AMV4_0.bin, with _ for the dot.
        var amv = Regex.Match(file ?? "", @"AMV(\d+(?:[._]\d+)+)", RegexOptions.IgnoreCase);
        if (amv.Success) return amv.Groups[1].Value.Replace('_', '.');
        var found = Regex.Matches(file ?? "", @"\d+(\.\d+)+").Select(m => m.Value).Distinct().ToList();
        return found.Count == 1 ? found[0] : "";
    }

    /// <summary>The files an admin has set for this kind of device and part. Neoway GSM uses the SIM make table when it has lines.</summary>
    public static IReadOnlyList<string> Configured(MonitorSettings s, DeviceKind kind, bool gps)
    {
        var neo = kind == DeviceKind.Neoway;
        if (!gps && neo && s.FotaFilesBySimMake.Trim().Length > 0) return [.. Rows(s.FotaFilesBySimMake).Select(r => r.File)];
        var file = gps ? (neo ? s.MotaFileNeoway : s.MotaFileQuicktel) : (neo ? s.FotaFileNeoway : s.FotaFileQuicktel);
        return file.Length == 0 ? [] : [file];
    }

    /// <summary>A device below this is older: the highest version among the set files. Empty when no name holds one.</summary>
    public static string Standard(MonitorSettings s, DeviceKind kind, bool gps) => Configured(s, kind, gps).Select(VersionOf)
        .Aggregate("", (best, v) => best.Length == 0 || FollowupDeviceService.IsOlder(best, v) ? v : best);

    public static string? TableError(string table)
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (m, f) in Rows(table))
        {
            if (!Make.IsMatch(m) || f.Length == 0) return "SIM make table: each line must be MAKE=file.bin (the make in letters, digits, - or _).";
            if (Api.FotaFileError(f) is { } e) return $"SIM make table, {m}: {e}";
            if (!seen.Add(m)) return $"SIM make table: {m} is listed twice.";
        }
        return null;
    }
}
