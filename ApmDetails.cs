using System.Collections.Concurrent;
using System.Text.Json;

namespace ApmIa;

/// <summary>APM's full answer for each device, one file per IMEI in data/apm-details. Holds the owner's name and mobile. The raw answer is
/// shown on this PC only; the follow-up "Customer and dealer" card (ContactService) shows it to the team. Never in reports or the diagnostics ZIP.</summary>
public sealed class ApmDetails(string dataDir)
{
    public sealed record Saved(DateTimeOffset At, JsonElement Device);
    public const string Folder = "apm-details";
    readonly string folder = Path.Combine(dataDir, Folder);
    readonly ConcurrentDictionary<string, DateTimeOffset> nextRead = new();

    string? PathOf(string imei) => Imports.IsImei(imei) ? Path.Combine(folder, imei + ".json") : null;

    /// <summary>First check, then once a day: firmware and MCU history make the answer several times larger.</summary>
    public bool Due(string imei, DateTimeOffset now) => now >= nextRead.GetOrAdd(imei,
        i => PathOf(i) is { } p && File.Exists(p) ? new DateTimeOffset(File.GetLastWriteTimeUtc(p)).AddDays(1) : DateTimeOffset.MinValue);

    /// <summary>json null: APM does not know the IMEI, so there is nothing to keep until the next day's try.</summary>
    public void Save(string imei, string? json, DateTimeOffset now)
    {
        if (json is not null && PathOf(imei) is { } path)
        {
            Directory.CreateDirectory(folder);
            var temp = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temp, $"{{\"at\":\"{now.UtcDateTime:O}\",\"device\":{json}}}");
            File.Move(temp, path, true);
        }
        nextRead[imei] = now.AddDays(1);
    }

    /// <summary>The read failed: normal checks go on without details, and they are tried again in an hour.</summary>
    public void Postpone(string imei, DateTimeOffset now) => nextRead[imei] = now.AddHours(1);

    public Saved? Read(string imei)
    {
        if (PathOf(imei) is not { } path) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            return new(doc.RootElement.GetProperty("at").GetDateTimeOffset(), doc.RootElement.GetProperty("device").Clone());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { return null; }
    }

    readonly ConcurrentDictionary<string, (DateTime Stamp, string? Mcu)> mcuCache = new();
    /// <summary>The MCU version from the last full APM read (daily), or null. Only the version text is returned, cached until the file changes.</summary>
    public string? Mcu(string imei)
    {
        if (PathOf(imei) is not { } path) return null;
        try
        {
            if (!File.Exists(path)) return null;
            var stamp = File.GetLastWriteTimeUtc(path);
            if (mcuCache.TryGetValue(imei, out var c) && c.Stamp == stamp) return c.Mcu;
            string? mcu = null;
            if (Read(imei) is { } s && s.Device.ValueKind == JsonValueKind.Object && s.Device.TryGetProperty("device", out var d) && d.ValueKind == JsonValueKind.Object
                && d.TryGetProperty("mcuVersion", out var m) && m.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(m.GetString())) mcu = m.GetString()!.Trim();
            mcuCache[imei] = (stamp, mcu); return mcu;
        }
        catch (IOException) { return null; }
    }

    public void Delete(string imei)
    {
        nextRead.TryRemove(imei, out _);
        try { if (PathOf(imei) is { } p && Directory.Exists(folder)) File.Delete(p); } catch (IOException) { }
    }

    /// <summary>After "Clear data" moved the files to the backup.</summary>
    public void Forget() => nextRead.Clear();
}
