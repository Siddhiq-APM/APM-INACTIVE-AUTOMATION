namespace ApmIa;

public sealed class WorkerTrust
{
    static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    readonly object _gate = new();
    readonly Dictionary<int, DateTimeOffset> _success = new();
    readonly HashSet<int> _broken = new();

    public void MarkSuccess(int slot, DateTimeOffset now) { lock (_gate) _success[slot] = now; }
    public bool Trusted(int slot, DateTimeOffset now) { lock (_gate) return _success.TryGetValue(slot, out var t) && now - t <= Window; }
    public void MarkBroken(int slot) { lock (_gate) _broken.Add(slot); }
    public bool Broken(int slot) { lock (_gate) return _broken.Contains(slot); }
    public void ClearBroken(int slot) { lock (_gate) _broken.Remove(slot); }
}
