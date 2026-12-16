namespace ApmIa;

public sealed class WorkerTrust
{
    static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    readonly object _gate = new();
    readonly Dictionary<int, DateTimeOffset> _success = new();
    readonly HashSet<int> _broken = new();
    readonly Dictionary<int, int> _failedRepairs = new();

    public void MarkSuccess(int slot, DateTimeOffset now) { lock (_gate) _success[slot] = now; }
    public bool Trusted(int slot, DateTimeOffset now) { lock (_gate) return _success.TryGetValue(slot, out var t) && now - t <= Window; }
    /// <summary>A broken session also loses its trust: after re-login it must prove itself again.</summary>
    public void MarkBroken(int slot) { lock (_gate) { _broken.Add(slot); _success.Remove(slot); } }
    public bool Broken(int slot) { lock (_gate) return _broken.Contains(slot); }
    public void ClearBroken(int slot) { lock (_gate) _broken.Remove(slot); }

    /// <summary>Repairs since this worker's Chrome last let a helper attach; the watchdog restarts that Chrome at 3.</summary>
    public int FailedRepairs(int slot) { lock (_gate) return _failedRepairs.GetValueOrDefault(slot); }
    public void RepairFailed(int slot) { lock (_gate) _failedRepairs[slot] = _failedRepairs.GetValueOrDefault(slot) + 1; }
    /// <summary>Asks every worker to test and repair its page now (after the PC wakes). Each worker compares Probes.</summary>
    public int Probes => Volatile.Read(ref _probes);
    public void ProbeAll() => Interlocked.Increment(ref _probes);
    int _probes;
    public void RepairOk(int slot) { lock (_gate) _failedRepairs.Remove(slot); }
}
