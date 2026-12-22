using System.Globalization;
using System.Text.Json;

namespace ApmIa;

public sealed record SnapPacket(DateTimeOffset At, string Type, string Raw, double? Main, double? Battery, int? Csq, bool? GpsFix);

/// <summary>What a device looked like at three moments of a follow-up, so the next person can compare: when it was closed as live (kind "live": the
/// 10 newest packets of that check), just before it went offline again ("offline": the last 10 packets APM holds before it stopped) and when it came
/// online by itself ("online": the first 10 after). Raw packets, so they are shown only in the follow-up card for a held device (Lead and Admin: any),
/// audited, never in a list or export, and deleted after 30 days.</summary>
public sealed class SnapshotService(FollowupDb db, StateStore store, IApmEvidenceSource apm, AssignmentService assignments, WatchService watches, AlertService alerts)
{
    public static readonly TimeSpan Keep = TimeSpan.FromDays(30);
    public const string Live = "live", Offline = "offline", Online = "online";

    public static IReadOnlyList<SnapPacket> Take(IEnumerable<ApmLogRow> logs, bool newest, int n = 10) =>
        [.. (newest ? logs.OrderByDescending(l => l.LogAt) : logs.OrderBy(l => l.LogAt)).Take(n).Select(l =>
        {
            var p = Ais140.ToPacket(l.LogAt, l.Data); var v = p.Pvt;
            return new SnapPacket(l.LogAt, p.PacketType ?? "other", l.Data, v?.MainVoltage, v?.BatteryVoltage, v?.Gsm, v?.GpsFix);
        })];

    public void Save(string imei, string kind, long? owner, IReadOnlyList<SnapPacket>? packets, DateTimeOffset now)
    {
        using var c = db.Open();
        using (var q = c.CreateCommand())
        {
            q.CommandText = "INSERT INTO device_snapshots(imei, kind, at, owner_id, summary, packets) VALUES($i, $k, $t, $o, $s, $p)";
            q.Parameters.AddWithValue("$i", imei); q.Parameters.AddWithValue("$k", kind); q.Parameters.AddWithValue("$t", FollowupDb.Stamp(now));
            q.Parameters.AddWithValue("$o", (object?)owner ?? DBNull.Value);
            q.Parameters.AddWithValue("$s", JsonSerializer.Serialize(FollowupDeviceService.Snapshot(store.Read(), imei)));
            q.Parameters.AddWithValue("$p", JsonSerializer.Serialize(packets ?? []));
            q.ExecuteNonQuery();
        }
        using var d = c.CreateCommand(); d.CommandText = "DELETE FROM device_snapshots WHERE at < $t"; d.Parameters.AddWithValue("$t", FollowupDb.Stamp(now - Keep)); d.ExecuteNonQuery();
    }

    public IReadOnlyList<object> For(string imei)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT id, kind, at, summary, packets FROM device_snapshots WHERE imei = $i ORDER BY at DESC LIMIT 12"; q.Parameters.AddWithValue("$i", imei);
        using var r = q.ExecuteReader(); var list = new List<object>();
        while (r.Read())
        {
            var packets = JsonSerializer.Deserialize<List<SnapPacket>>(r.GetString(4)) ?? [];
            list.Add(new
            {
                id = r.GetInt64(0), kind = r.GetString(1), at = DateTimeOffset.Parse(r.GetString(2), CultureInfo.InvariantCulture),
                summary = r.IsDBNull(3) ? default : JsonDocument.Parse(r.GetString(3)).RootElement.Clone(),
                packets = packets.Select(p => new { at = p.At, type = p.Type, raw = p.Raw, mainVolts = p.Main, batteryVolts = p.Battery, csq = p.Csq, gpsFixed = p.GpsFix }),
            });
        }
        return list;
    }

    /// <summary>A monitor event on a device somebody holds (or watches after closing it as live): save the packets around the change. Only APM events,
    /// as APM is where "the device stopped sending" shows; a device off TN only keeps sending.</summary>
    public async Task OnEventAsync(MonitorEvent e, DateTimeOffset now, CancellationToken ct)
    {
        if (e.Server != Server.Apm) return;
        var held = assignments.OpenFor(e.Imei); var owner = held?.AssigneeId ?? watches.OwnerOf(e.Imei, now);
        if (owner is null) return;
        if (e.Direction == Status.Inactive)
        {
            var to = e.LastDataAt.AddMinutes(2);
            var r = await apm.GetAsync(e.Imei, to.AddHours(-6), to, true, ct);
            if (r.Ok) Save(e.Imei, Offline, owner, Take(r.Logs, true), now);
        }
        else if (held is not null)
        {
            var from = e.LastDataAt.AddMinutes(-1);
            var r = await apm.GetAsync(e.Imei, from, from.AddHours(1), true, ct);
            if (r.Ok) Save(e.Imei, Online, owner, Take(r.Logs, false), now);
            alerts.Raise(owner.Value, AlertKind.Online, $"Device {e.Imei} came online by itself. Open it to compare with before.", e.Imei, null, now);
        }
    }
}
