using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ApmIa;

/// <summary>Single-process JSON state with copy-on-write snapshots and atomic saves.</summary>
public sealed class StateStore(IOptions<MonitorOptions> options, IWebHostEnvironment environment,
    ILogger<StateStore>? logger = null) : IAsyncDisposable
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private readonly SemaphoreSlim gate = new(1, 1);
    private AppState state = new();
    private volatile bool dirty, disposed;
    private bool armed;
    /// <summary>Routine updates are saved at most this often: 12,289 devices make a large file (events are saved at once).</summary>
    public int SaveDelayMs { get; set; } = 15000;
    /// <summary>How many times the state file was written.</summary>
    public int Saves { get; private set; }
    private Timer? timer;
    public string DirectoryPath { get; } = Path.GetFullPath(options.Value.DataDirectory, environment.ContentRootPath);
    private string FilePath => Path.Combine(DirectoryPath, "state.json");

    public async Task InitializeAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(DirectoryPath);
        if (File.Exists(FilePath))
        {
            await using var file = File.OpenRead(FilePath);
            state = await JsonSerializer.DeserializeAsync<AppState>(file, Json, ct)
                ?? throw new InvalidDataException("The application state file is empty.");
            if (state.Settings.CatFlapCount == 2) state.Settings = state.Settings with { CatFlapCount = 3 }; // the old default (2 in 24 h); the handover says 3 in 48 h
        }
    }

    /// <summary>Published snapshots are never mutated; callers must treat the result as read-only.</summary>
    public AppState Read() => state;

    public async Task<T> UpdateAsync<T>(Func<AppState, T> action, bool flushNow, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var next = new AppState
            {
                Devices = [.. state.Devices], Status = new(state.Status), Settings = state.Settings,
                Info = new(state.Info), Live = new(state.Live), NotOnTn = new(state.NotOnTn), Categories = new(state.Categories), LastChecks = new(state.LastChecks), Running = state.Running, RunningSince = state.RunningSince,
                TnListAt = state.TnListAt, TnListTotal = state.TnListTotal
            };
            var result = action(next);
            state = next;
            dirty = true;
            if (flushNow) await SaveAsync(ct);
            else Arm();
            return result;
        }
        finally { gate.Release(); }
    }

    // Fixed delay from the first dirty update: continuous updates must not starve the save.
    private void Arm()
    {
        if (armed || disposed) return;
        armed = true;
        timer ??= new Timer(_ => _ = TimerFlushAsync(), null, Timeout.Infinite, Timeout.Infinite);
        timer.Change(SaveDelayMs, Timeout.Infinite);
    }

    public async Task FlushAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { await SaveAsync(ct); } finally { gate.Release(); }
    }

    // ponytail: debounced saves. A crash in the <=2 s window can lose status updates but never events.
    private async Task TimerFlushAsync()
    {
        if (disposed) return;
        await gate.WaitAsync();
        try
        {
            armed = false;
            if (!dirty) return;
            await SaveAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "State save failed; will retry.");
            if (logger is null) Console.Error.WriteLine("State save failed; will retry: " + ex.Message);
            Arm();
        }
        finally { gate.Release(); }
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(DirectoryPath);
        var temporary = FilePath + ".tmp";
        await using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
            65536, FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            await JsonSerializer.SerializeAsync(file, state, Json, ct);
            await file.FlushAsync(ct);
        }
        File.Move(temporary, FilePath, true);
        Saves++;
        dirty = false; // only after a successful save, so failures are retried
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        if (timer is not null) await timer.DisposeAsync();
        if (dirty) await FlushAsync(CancellationToken.None);
    }
}
