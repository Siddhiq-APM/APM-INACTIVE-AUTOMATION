using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ApmIa;

/// <summary>Append-only JSONL journals (events, readings) plus per-event evidence files, bucketed by IST day.</summary>
public sealed class JournalStore(StateStore store)
{
    private static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    private static readonly JsonSerializerOptions Compact = new(StateStore.Json) { WriteIndented = false };
    private readonly SemaphoreSlim gate = new(1, 1);
    // Parsed events and category files, kept while the file's length and write time are unchanged: a device window reads 90 days
    // of them, and closed days never change, so only today's file is parsed again. ponytail: unbounded by day count, cleared past 400 files.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, DateTime Written, object Rows)> parsed = new();
    /// <summary>How many journal files were actually parsed (not served from the cache); for tests.</summary>
    public int FilesParsed;

    public static DateOnly IstDay(DateTimeOffset t) => DateOnly.FromDateTime(t.ToOffset(Ist).DateTime);
    private static string Day(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private string Dir(string name) => Path.Combine(store.DirectoryPath, name);

    public Task AppendReadingAsync(Reading r, CancellationToken ct) =>
        AppendAsync(Path.Combine(Dir("readings"), Day(IstDay(r.CheckedAt)) + ".jsonl"), r, ct);

    public Task AppendEventAsync(MonitorEvent e, CancellationToken ct) =>
        AppendAsync(Path.Combine(Dir("events"), Day(IstDay(e.ConfirmedAt)) + ".jsonl"), e, ct);

    public Task AppendCategoryAsync(CategoryChange c, CancellationToken ct) =>
        AppendAsync(Path.Combine(Dir("categories"), Day(IstDay(c.At)) + ".jsonl"), c, ct);

    public async Task<List<CategoryChange>> ReadCategoryChangesAsync(DateOnly fromIst, DateOnly toIst, CancellationToken ct)
    {
        var all = new List<CategoryChange>();
        for (var d = fromIst; d <= toIst; d = d.AddDays(1))
            all.AddRange(await CachedLinesAsync<CategoryChange>(Path.Combine(Dir("categories"), Day(d) + ".jsonl"), ct));
        return all;
    }

    public Task AppendLoopAsync(CategoryLoop l, CancellationToken ct) =>
        AppendAsync(Path.Combine(Dir("loops"), Day(IstDay(l.At)) + ".jsonl"), l, ct);

    public async Task<List<CategoryLoop>> ReadLoopsAsync(DateOnly fromIst, DateOnly toIst, CancellationToken ct)
    {
        var all = new List<CategoryLoop>();
        for (var d = fromIst; d <= toIst; d = d.AddDays(1))
            all.AddRange(await ReadLinesAsync<CategoryLoop>(Path.Combine(Dir("loops"), Day(d) + ".jsonl"), ct));
        return all;
    }

    public Task AppendWatchdogAsync(object row, CancellationToken ct) =>
        AppendAsync(Path.Combine(Dir("watchdog"), "watchdog.jsonl"), row, ct);

    private async Task AppendAsync(string path, object row, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(row, row.GetType(), Compact) + "\n");
        await gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var f = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            // A torn last line (crash mid-write) must not swallow this row: start on a fresh line.
            if (f.Length > 0)
            {
                f.Seek(-1, SeekOrigin.End);
                if (f.ReadByte() != (int)'\n') await f.WriteAsync("\n"u8.ToArray(), ct);
            }
            f.Seek(0, SeekOrigin.End);
            await f.WriteAsync(bytes, ct);
            f.Flush(true);
        }
        finally { gate.Release(); }
    }

    public async Task<string> WriteEvidenceAsync(MonitorEvent e, object evidence, CancellationToken ct)
    {
        var rel = $"logs/{Day(IstDay(e.ConfirmedAt))}/{e.Imei}/{e.Id}.json";
        var full = Path.Combine(store.DirectoryPath, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllTextAsync(full, JsonSerializer.Serialize(evidence, StateStore.Json), ct);
        return rel;
    }

    public async Task<JsonDocument?> ReadEvidenceAsync(string relativePath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath) ||
            relativePath.Contains("..") || !relativePath.Replace('\\', '/').StartsWith("logs/")) return null;
        var full = Path.GetFullPath(Path.Combine(store.DirectoryPath, relativePath));
        if (!full.StartsWith(Path.GetFullPath(Path.Combine(store.DirectoryPath, "logs")) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(full)) return null;
        await using var f = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return await JsonDocument.ParseAsync(f, cancellationToken: ct);
    }

    public async Task<List<MonitorEvent>> ReadEventsAsync(DateOnly fromIst, DateOnly toIst, CancellationToken ct)
    {
        var all = new List<MonitorEvent>();
        for (var d = fromIst; d <= toIst; d = d.AddDays(1))
            all.AddRange(await CachedLinesAsync<MonitorEvent>(Path.Combine(Dir("events"), Day(d) + ".jsonl"), ct));
        return all;
    }

    public async Task<List<Reading>> RecentReadingsAsync(string imei, int max, CancellationToken ct)
    {
        var today = IstDay(DateTimeOffset.UtcNow);
        var rows = new List<Reading>();
        foreach (var d in new[] { today.AddDays(-1), today })
            rows.AddRange((await ReadLinesAsync<Reading>(Path.Combine(Dir("readings"), Day(d) + ".jsonl"), ct)).Where(r => r.Imei == imei));
        return rows.Count > max ? rows.GetRange(rows.Count - max, max) : rows;
    }

    private async Task<List<T>> CachedLinesAsync<T>(string path, CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (!info.Exists) { parsed.TryRemove(path, out _); return []; }
        if (parsed.TryGetValue(path, out var hit) && hit.Length == info.Length && hit.Written == info.LastWriteTimeUtc) return (List<T>)hit.Rows;
        var rows = await ReadLinesAsync<T>(path, ct);
        Interlocked.Increment(ref FilesParsed);
        if (parsed.Count > 400) parsed.Clear();
        parsed[path] = (info.Length, info.LastWriteTimeUtc, rows);
        return rows;
    }

    // Readers never take the append gate, so a long scan cannot stall monitoring writes. A torn last line (a crash,
    // or an append in progress) never parses, because a JSON object is only complete at its final brace: it is skipped.
    private static async Task<List<T>> ReadLinesAsync<T>(string path, CancellationToken ct)
    {
        var rows = new List<T>();
        if (!File.Exists(path)) return rows;
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(f, Encoding.UTF8);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0) continue;
            try { if (JsonSerializer.Deserialize<T>(line, StateStore.Json) is { } row) rows.Add(row); }
            catch (JsonException) { }
        }
        return rows;
    }
}
