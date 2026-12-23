using ApmIa;
using System.Text.Json;

/// <summary>The overall search box: what it finds, and what its popup may contain.</summary>
static class LookupTests
{
    public static void Run()
    {
        var t0 = new DateTimeOffset(2026, 12, 23, 6, 0, 0, TimeSpan.Zero);
        var s = new AppState();
        s.Devices.Add(new Device("861850061716680", "TN 40 P 5779", t0, Franchisee: "Sri Murugan Auto"));
        s.Devices.Add(new Device("861850061485245", "TN19BH5888", t0));
        s.Devices.Add(new Device("861850069716680", "TN40P5780", t0)); // same last six digits as the first
        T.Equal(1, DeviceLookup.Find(s, "861850061716680").Count, "a full IMEI finds one device");
        T.Equal(2, DeviceLookup.Find(s, "716680").Count, "the last six digits find every device ending that way");
        T.Equal(1, DeviceLookup.Find(s, "tn40p5779").Shown.Count, "a vehicle number is found with spaces and case ignored");
        T.Equal(2, DeviceLookup.Find(s, "TN-40-P-57").Count, "part of a vehicle number matches several");
        T.Equal(0, DeviceLookup.Find(s, "71668").Count, "fewer than six digits is not an IMEI search");
        T.Equal(0, DeviceLookup.Find(s, "ab").Count, "two characters are too few");
        T.Equal(0, DeviceLookup.Find(s, "999999999999999").Count, "an unknown IMEI finds nothing");
        T.Equal(0, DeviceLookup.Find(s, "x' OR 1=1 --").Count, "odd text is just text");

        var d = s.Devices[0];
        var json = JsonSerializer.Serialize(DeviceLookup.Detail(s, d, "Sam", t0, false));
        T.True(json.Contains("\"imei\":\"861850061716680\"") && json.Contains("\"dealer\":\"Sri Murugan Auto\"") && json.Contains("\"holder\":\"Sam\""), "the popup carries device, dealer and holder");
        T.True(json.Contains("\"health\":null"), "power, signal and GPS are left out when the viewer is not allowed them");
        foreach (var bad in new[] { "owner", "mobile", "address", "phone" }) T.False(json.Contains(bad, StringComparison.OrdinalIgnoreCase), "no " + bad + " in the popup");
    }
}
