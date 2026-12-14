using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ApmIa;

public sealed record IssueEntry(DateTimeOffset At, string Source, string Severity, string Message, string? Detail, int? Repeats);

/// <summary>Daily issue log (data\logs\issues\yyyy-MM-dd.jsonl, IST day). Every problem the server, the workers or the
/// watchdog meets lands here automatically. The same source+message is written at most once per 10 minutes, so a
/// failing site cannot flood the disk. Write never throws: logging must not break the caller.</summary>
public sealed class IssueLog(string dataDir, Func<DateTimeOffset>? clock = null)
{
    static readonly TimeSpan Throttle = TimeSpan.FromMinutes(10);
    static readonly TimeSpan Ist = TimeSpan.FromMinutes(330);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    static readonly UTF8Encoding NoBom = new(false); // a BOM on line 1 broke plain JSON-lines readers
    readonly object gate = new();
    readonly Dictionary<string, (DateTimeOffset Last, int Suppressed)> seen = [];
    readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);

    /// <summary>The app's log, for code that has no DI handle (workers, reports). Null in tests: writes are skipped.</summary>
    public static IssueLog? Current { get; set; }

    public static string Tail(string? text, int max = 2000) => text is null ? "" : text.Length <= max ? text.Trim() : text[^max..].Trim();

    public string Directory { get; } = Path.Combine(dataDir, "logs", "issues");

    static string Day(DateTimeOffset t) => t.ToOffset(Ist).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public void Write(string source, string severity, string message, string? detail = null)
    {
        try
        {
            lock (gate)
            {
                var at = now();
                var key = source + "\n" + message;
                int? repeats = null;
                if (seen.TryGetValue(key, out var s))
                {
                    if (at - s.Last < Throttle) { seen[key] = s with { Suppressed = s.Suppressed + 1 }; return; }
                    if (s.Suppressed > 0) repeats = s.Suppressed;
                }
                seen[key] = (at, 0);
                if (seen.Count > 2000) seen.Clear(); // ponytail: crude bound; a few duplicate lines after a clear are harmless
                if (detail is { Length: > 4000 }) detail = detail[^4000..];
                System.IO.Directory.CreateDirectory(Directory);
                var line = JsonSerializer.Serialize(new IssueEntry(at, source, severity, message, detail, repeats), Json) + "\n";
                File.AppendAllText(Path.Combine(Directory, Day(at) + ".jsonl"), line, NoBom);
            }
        }
        catch (Exception) { } // disk full, folder locked: the caller's work matters more than this line
    }

    /// <summary>Newest first, from today's and yesterday's files (IST).</summary>
    public IReadOnlyList<IssueEntry> Recent(int max)
    {
        var at = now();
        var list = new List<IssueEntry>();
        foreach (var day in new[] { Day(at), Day(at.AddDays(-1)) }.Distinct())
        {
            string[] lines;
            try { lock (gate) lines = File.ReadAllLines(Path.Combine(Directory, day + ".jsonl")); }
            catch (Exception) { continue; }
            foreach (var l in lines)
            {
                try { if (JsonSerializer.Deserialize<IssueEntry>(l, Json) is { } e) list.Add(e); }
                catch (JsonException) { } // torn line after a crash
            }
        }
        return [.. list.OrderByDescending(e => e.At).Take(max)];
    }

    public void Prune(int keepDays = 30)
    {
        try
        {
            var cutoff = DateOnly.ParseExact(Day(now()), "yyyy-MM-dd", CultureInfo.InvariantCulture).AddDays(-keepDays);
            foreach (var f in System.IO.Directory.EnumerateFiles(Directory, "*.jsonl"))
                if (DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(f), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d < cutoff)
                    File.Delete(f);
        }
        catch (Exception) { }
    }

    static string Marker(string dataDir) => Path.Combine(dataDir, "server.running");

    /// <summary>Leaves data\server.running for this run; true when the previous run left it behind (no clean shutdown).</summary>
    public static bool StartupMarker(string dataDir)
    {
        var path = Marker(dataDir);
        var unclean = File.Exists(path);
        try { System.IO.Directory.CreateDirectory(dataDir); File.WriteAllText(path, DateTimeOffset.UtcNow.ToString("O")); } catch (Exception) { }
        return unclean;
    }

    public static void ClearMarker(string dataDir) { try { File.Delete(Marker(dataDir)); } catch (Exception) { } }
}

/// <summary>Feeds every Warning-and-above log entry into the issue log.</summary>
public sealed class IssueLoggerProvider(IssueLog issues) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Logger(issues, "server/" + categoryName.Replace("ApmIa.", "", StringComparison.Ordinal));
    public void Dispose() { }

    sealed class Logger(IssueLog issues, string source) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning && level != LogLevel.None;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format)
        {
            if (!IsEnabled(level)) return;
            var severity = level switch { LogLevel.Critical => "critical", LogLevel.Error => "high", _ => "warning" };
            issues.Write(source, severity, format(state, ex), ex?.ToString());
        }
    }
}

/// <summary>The diagnostics ZIP an operator sends for support: issue logs, the watchdog log, server output and a summary.
/// Built from these named folders only, so credentials, state, readings and Chrome profiles can never be included.</summary>
public static class Diagnostics
{
    public static void WriteZip(Stream output, string dataDir, string summary)
    {
        using var zip = new System.IO.Compression.ZipArchive(output, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true);
        void Add(string path, string name)
        {
            try
            {
                // Files the server or supervisor still writes to are read with sharing allowed.
                using var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var dst = zip.CreateEntry(name, System.IO.Compression.CompressionLevel.Optimal).Open();
                src.CopyTo(dst);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        IEnumerable<FileInfo> Files(string rel, string pattern) =>
            System.IO.Directory.Exists(Path.Combine(dataDir, rel)) ? new DirectoryInfo(Path.Combine(dataDir, rel)).EnumerateFiles(pattern) : [];
        foreach (var f in Files(Path.Combine("logs", "issues"), "*.jsonl")) Add(f.FullName, "issues/" + f.Name);
        foreach (var f in Files("watchdog", "watchdog.jsonl")) Add(f.FullName, "watchdog/" + f.Name);
        foreach (var f in Files(Path.Combine("logs", "server"), "server-*.log").OrderByDescending(f => f.LastWriteTimeUtc).Take(20)) Add(f.FullName, "server/" + f.Name);
        using var s = new StreamWriter(zip.CreateEntry("summary.txt").Open(), Encoding.UTF8);
        s.Write(summary);
    }
}
