using System.Text.RegularExpressions;

namespace ApmIa;

/// <summary>What a person working a device needs to see: power, battery, signal, GPS, firmware, last data. Held devices only (Lead and Admin: any).
/// Read from the state already on this PC; no new APM call.</summary>
public sealed class FollowupDeviceService(StateStore store, Audit audit, IApmEvidenceSource apm, ApmDetails? details = null, SnapshotService? snaps = null, FollowupDb? db = null)
{
    /// <summary>"V1.6.4" and "1.6.4" are the same version.</summary>
    public static string? Clean(string? fw) { var t = (fw ?? "").Trim(); if (t.StartsWith("AMV", StringComparison.OrdinalIgnoreCase)) t = t[2..].Replace('_', '.'); /* Neoway MCU writes AMV4_0 */ if (t.Length > 0 && (t[0] is 'V' or 'v')) t = t[1..]; return t.Length == 0 ? null : t; }

    /// <summary>True only when both read as dotted numbers and the first is lower; an unreadable version is never called older.</summary>
    public static bool IsOlder(string? fw, string? standard)
    {
        static int[]? P(string? s) { var m = Regex.Match(Clean(s) ?? "", @"^\d+(\.\d+)*"); return m.Success ? m.Value.Split('.').Select(int.Parse).ToArray() : null; }
        var a = P(fw); var b = P(standard); if (a is null || b is null) return false;
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++) { var x = i < a.Length ? a[i] : 0; var y = i < b.Length ? b[i] : 0; if (x != y) return x < y; }
        return false;
    }

    AppState Allowed(Session by, string imei)
    {
        if (!Imports.IsImei(imei)) throw new ClaimRefused("Invalid IMEI.");
        var s = store.Read();
        if (s.Devices.All(d => d.Imei != imei)) throw new ClaimRefused("Device not found.");
        return s;
    }

    /// <summary>The newest packets APM holds for a device, as APM wrote them. Read on demand, never kept; the audit row names the device only.</summary>
    public async Task<object> RawAsync(Session by, string imei, int minutes, DateTimeOffset now, CancellationToken ct)
    {
        Allowed(by, imei); minutes = Math.Clamp(minutes, 5, 1440);
        var s = store.Read();
        var r = await apm.GetAsync(imei, now.AddMinutes(-minutes), now, true, ct);
        if (!r.Ok) throw new ClaimRefused("APM did not answer. Try again in a moment.");
        // Nothing lately: APM keeps its logs, so look back from the last time the device was heard, to see what it sent before it stopped.
        DateTimeOffset? last = new[] { s.Status.GetValueOrDefault(imei)?.Apm.LastDataAt, s.Latest(imei)?.At }.Where(x => x is not null).Max();
        DateTimeOffset? anchored = null;
        if (r.Logs.Count == 0 && last is { } l && l < now.AddMinutes(-minutes))
        {
            foreach (var span in new[] { TimeSpan.FromHours(6), TimeSpan.FromDays(3), TimeSpan.FromDays(14) })
            {
                var back = await apm.GetAsync(imei, l.AddMinutes(2) - span, l.AddMinutes(2), true, ct);
                if (!back.Ok) break;
                if (back.Logs.Count > 0) { r = back; anchored = l; break; }
            }
        }
        audit.Write(by.UserId, "raw.view", imei, null, now);
        var packets = r.Logs.OrderByDescending(l => l.LogAt).Take(50).Select(l =>
        {
            var p = Ais140.ToPacket(l.LogAt, l.Data); var v = p.Pvt;
            return new { at = l.LogAt, type = p.PacketType ?? "other", raw = l.Data, mainVolts = v?.MainVoltage, batteryVolts = v?.BatteryVoltage, csq = v?.Gsm, gpsFixed = v?.GpsFix };
        }).ToList();
        return new { imei, minutes, total = r.Logs.Count, packets, lastHeard = last, olderThanWindow = anchored is not null };
    }

    /// <summary>The saved before-and-after packets of a device the person holds. Raw packets: audited like Show raw data.</summary>
    public IReadOnlyList<object> Snapshots(Session by, string imei, DateTimeOffset now)
    {
        Allowed(by, imei);
        var list = snaps?.For(imei) ?? [];
        if (list.Count > 0) audit.Write(by.UserId, "snapshot.view", imei, null, now);
        return list;
    }

    public object Data(Session by, string imei, DateTimeOffset now)
    {
        var s = Allowed(by, imei);
        var daily = details?.Read(imei) is { } saved ? (Read: ApmVersionSource.Read(saved.Device, saved.At), saved.At) : default;
        var mcu = db is null ? null : DeviceVersions.Answered(db, imei, "MOTA");
        var gsm = db is null ? null : DeviceVersions.Answered(db, imei, "FOTA");
        return Snapshot(s, imei,
            mcu is { } m && (daily.Read.McuAt is not { } mat || m.At >= mat) ? m.Version : details?.Mcu(imei),
            gsm is { } g && (s.Latest(imei)?.At is not { } pat || g.At >= pat) ? g.Version : null);
    }

    /// <summary>The same numbers without the access check, for a list whose rows the caller already owns.</summary>
    public static object Snapshot(AppState s, string imei, string? mcu = null, string? answered = null)
    {
        var i = s.Latest(imei); var st = s.Status.GetValueOrDefault(imei);
        var kind = DeviceType.Of(imei);
        var standard = SimFiles.Standard(s.Settings, kind, false);
        var fw = Clean(answered ?? i?.Firmware);
        return new
        {
            imei, deviceType = kind.ToString(), packetAt = i?.At, mainVolts = i?.MainVolts, mainOk = i?.MainVolts is { } v ? v >= s.Settings.CatMainVoltsBelow : (bool?)null,
            batteryVolts = i?.BatteryVolts, csq = i?.Csq, gpsFixed = i?.GpsFix, sats = i?.Sats, ignition = i?.Ignition, speed = i?.Speed, sim = i?.Sim,
            firmware = fw, mcu, apmOnline = st?.Apm.Confirmed == Status.Active, firmwareStandard = standard, firmwareOlder = IsOlder(fw, standard),
            apmLastData = st?.Apm.LastDataAt, tnLastData = st?.Tn.LastDataAt,
        };
    }
}
