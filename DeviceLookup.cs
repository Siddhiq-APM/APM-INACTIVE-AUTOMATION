using System.Globalization;

namespace ApmIa;

/// <summary>The overall search box: finds devices by IMEI (full or last digits) or vehicle number, and builds the popup. Never owner, address or mobile.</summary>
public static class DeviceLookup
{
    static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    public const int MaxMatches = 8;

    public static string Clean(string? q) => new string((q ?? "").Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();

    /// <summary>Up to MaxMatches devices: an IMEI ending in the digits typed (6 or more), or a vehicle number containing the text (3 or more characters).</summary>
    public static (int Count, List<Device> Shown) Find(AppState s, string? q)
    {
        var k = Clean(q);
        if (k.Length < 3 || k.Length > 20) return (0, []);
        var digits = k.All(char.IsDigit);
        var all = s.Devices.Where(d => digits && k.Length >= 6 ? d.Imei.EndsWith(k, StringComparison.Ordinal) || (k.Length == 15 && d.Imei == k) : Clean(d.Vehicle).Contains(k, StringComparison.Ordinal)).ToList();
        return (all.Count, all.Take(MaxMatches).ToList());
    }

    static string? At(DateTimeOffset? t) => t?.ToOffset(Ist).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

    /// <param name="health">Power, battery, signal, GPS and firmware: shown to a lead or admin, or to the person holding the device.</param>
    public static object Detail(AppState s, Device d, string? holder, DateTimeOffset? lastNote, bool health)
    {
        var st = s.Status.GetValueOrDefault(d.Imei) ?? DeviceState.New(d.Imei);
        var cats = s.Categories.GetValueOrDefault(d.Imei);
        var main = cats is null ? null : Categories.MainCategory(cats.Keys);
        var info = s.Latest(d.Imei);
        return new
        {
            imei = d.Imei, vehicle = d.Vehicle, dealer = d.Franchisee,
            tn = new { status = st.Tn.Confirmed.ToString(), lastData = At(st.Tn.LastDataAt) }, apm = new { status = st.Apm.Confirmed.ToString(), lastData = At(st.Apm.LastDataAt) },
            box = CrossCounts.Box(st), category = main, categorySince = main is null ? null : At(cats![main].Since), holder, lastNote = At(lastNote),
            health = !health || info is null ? null : new { at = At(info.At), power = info.MainVolts, battery = info.BatteryVolts, csq = info.Csq, gps = info.GpsFix, firmware = info.Firmware },
        };
    }
}
