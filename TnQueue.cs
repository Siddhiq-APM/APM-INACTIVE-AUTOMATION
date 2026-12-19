namespace ApmIa;

public enum TnPriority { Canary = -1, Confirm = 0, ApmChanged = 1, OnReport = 2, WasInactive = 3, Rotation = 4 }

public sealed record TnWork(string Imei, TnPriority Priority, bool IsCanary);

public sealed class TnQueue
{
    sealed record Req(string Imei, TnPriority Priority, DateTimeOffset NotBefore, int? AvoidSlot, bool IsCanary);

    readonly object _gate = new();
    readonly Dictionary<string, Req> _pending = new();
    readonly HashSet<string> _inFlight = new();

    public void Request(string imei, TnPriority p, DateTimeOffset notBefore, int? avoidSlot = null, bool isCanary = false)
    {
        lock (_gate)
        {
            if (_pending.TryGetValue(imei, out var old) && old.Priority <= p) return;
            _pending[imei] = new Req(imei, p, notBefore, avoidSlot, isCanary);
        }
    }

    /// <summary>Work for a search. With <paramref name="most"/> only the urgent kinds (up to that priority) are taken.</summary>
    public TnWork? Take(int slot, int aliveSlots, DateTimeOffset now, IReadOnlyList<string> imeis,
        Func<string, DateTimeOffset?> lastTnCheck, TimeSpan minRecheck, TnPriority? most = null) =>
        TakeCore(slot, aliveSlots, now, imeis, null, lastTnCheck, minRecheck, most);

    /// <summary>Work for a Chrome walking a TN page: the same order and rules as <see cref="Take"/>, but only for the
    /// devices on that page. Urgent requests for devices on other pages wait for a search or for their page.</summary>
    public TnWork? TakeFrom(int slot, int aliveSlots, DateTimeOffset now, IReadOnlyCollection<string> onPage,
        Func<string, DateTimeOffset?> lastTnCheck, TimeSpan minRecheck) =>
        TakeCore(slot, aliveSlots, now, [.. onPage], onPage as ISet<string> ?? onPage.ToHashSet(), lastTnCheck, minRecheck, null);

    TnWork? TakeCore(int slot, int aliveSlots, DateTimeOffset now, IReadOnlyList<string> imeis, ISet<string>? only,
        Func<string, DateTimeOffset?> lastTnCheck, TimeSpan minRecheck, TnPriority? most)
    {
        lock (_gate)
        {
            bool Old(string i) => lastTnCheck(i) is not { } t || now - t >= minRecheck;
            var best = _pending.Values
                .Where(r => r.NotBefore <= now && !_inFlight.Contains(r.Imei) && (only is null || only.Contains(r.Imei)) && (most is null || r.Priority <= most)
                    && (aliveSlots == 1 || r.AvoidSlot != slot)
                    && (r.Priority <= TnPriority.Confirm || Old(r.Imei)))
                .OrderBy(r => r.Priority).ThenBy(r => r.NotBefore).FirstOrDefault();
            // Devices waiting on a WasInactive/Rotation request stay in rotation, so an overdue rotation pass
            // can never starve them; taking one consumes its pending request.
            var rot = imeis.Where(i => !_inFlight.Contains(i)
                    && (!_pending.TryGetValue(i, out var pr) || pr.Priority >= TnPriority.WasInactive) && Old(i))
                .OrderBy(i => lastTnCheck(i) ?? DateTimeOffset.MinValue).FirstOrDefault();
            // A steady stream of WasInactive re-checks must not starve rotation: a device unchecked for
            // 3 x minRecheck goes ahead of P2/P3 work (Canary, Confirm and ApmChanged still come first).
            var overdue = rot is not null && (lastTnCheck(rot) is not { } last || now - last >= minRecheck * 3);
            if (best is not null && !(overdue && best.Priority >= TnPriority.WasInactive))
            {
                _pending.Remove(best.Imei);
                _inFlight.Add(best.Imei);
                return new TnWork(best.Imei, best.Priority, best.IsCanary);
            }
            if (rot is null || most is not null) return null;
            _pending.Remove(rot);
            _inFlight.Add(rot);
            return new TnWork(rot, TnPriority.Rotation, false);
        }
    }

    public void Done(string imei) { lock (_gate) _inFlight.Remove(imei); }

    public IReadOnlyList<(string Imei, TnPriority Priority)> Pending()
    {
        lock (_gate) return _pending.Values.Select(r => (r.Imei, r.Priority)).ToList();
    }
}
