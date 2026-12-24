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

/// <summary>The ICCID on record for a device and the table "MAKE=file" (one per line) an admin keeps in Settings.</summary>
public static class SimFiles
{
    static readonly Regex Iccid = new(@"^\d{18,21}F?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex Make = new(@"^[A-Za-z0-9_-]{1,30}$", RegexOptions.Compiled);

    /// <summary>The ICCID of the lowest-numbered SIM slot that has one, from the saved APM details. Null if none or not a plain ICCID (it goes into a web address).</summary>
    public static string? IccidOf(JsonElement device)
    {
        if (device.ValueKind != JsonValueKind.Object || !device.TryGetProperty("deviceInfo", out var di) || di.ValueKind != JsonValueKind.Object
            || !di.TryGetProperty("sims", out var sims) || sims.ValueKind != JsonValueKind.Array) return null;
        string? best = null; var bestSlot = int.MaxValue;
        foreach (var s in sims.EnumerateArray())
        {
            if (s.ValueKind != JsonValueKind.Object || !s.TryGetProperty("iccid", out var i) || i.ValueKind != JsonValueKind.String) continue;
            var v = i.GetString()?.Trim() ?? ""; if (!Iccid.IsMatch(v)) continue;
            var slot = s.TryGetProperty("slot", out var sl) && sl.ValueKind == JsonValueKind.Number && sl.TryGetInt32(out var n) ? n : 99;
            if (slot < bestSlot) (best, bestSlot) = (v, slot);
        }
        return best;
    }

    static IEnumerable<(string Make, string File)> Rows(string table) =>
        (table ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('=', 2, StringSplitOptions.TrimEntries)).Select(p => (p[0], p.Length > 1 ? p[1] : ""));

    public static string? FileFor(string table, string make) => Rows(table).Where(r => r.Make.Equals(make, StringComparison.OrdinalIgnoreCase)).Select(r => r.File).FirstOrDefault();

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
