namespace ApmIa;

public sealed record DetectorResult(DeviceState Next, Transition? Transition, bool NeedsConfirm);

public static class TransitionDetector
{
    public static DetectorResult Apply(DeviceState current, Reading r, DateTimeOffset now)
    {
        var isTn = r.Server == Server.Tn;
        var old = isTn ? current.Tn : current.Apm;
        var other = isTn ? current.Apm : current.Tn;
        var own = isTn ? "tn" : "apm";
        var s = old with { LastCheckedAt = r.CheckedAt, LastReading = r.Status, LastDataAt = r.LastDataAt ?? old.LastDataAt };
        var cleared = s with { Suspected = false, SuspectSlot = null, SuspectedAt = null };

        DetectorResult Done(ServerState next, Transition? t = null, bool confirm = false)
            => new(isTn ? current with { Tn = next } : current with { Apm = next }, t, confirm);

        if (r.Status == Status.Unknown) return Done(s);
        if (old.Confirmed == Status.Unknown)
            return Done(s with { Confirmed = r.Status, Since = r.Status == Status.Inactive ? r.LastDataAt : r.CheckedAt });
        if (r.Status == old.Confirmed) return Done(cleared);

        if (r.Status == Status.Active) // confirmed Inactive -> Active, no second look needed
            return Done(cleared with { Confirmed = Status.Active, Since = now },
                new(r.Imei, r.Server, Status.Active, r.LastDataAt ?? r.CheckedAt, own, now, now, old.Since));

        // Inactive while confirmed Active
        if (!old.Suspected)
            return Done(s with { Suspected = true, SuspectSlot = r.WorkerSlot, SuspectedAt = now }, confirm: true);
        if (isTn && r.WorkerSlot is not null && r.WorkerSlot == old.SuspectSlot)
            return Done(s, confirm: true); // same TN worker again: needs a different worker to confirm

        var (lastData, source) =
            r.LastDataAt is { } a ? (a, own) :
            old.LastDataAt is { } b ? (b, own) :
            other.LastDataAt is { } c ? (c, isTn ? "apm" : "tn") :
            (now, "detected");
        return Done(cleared with { Confirmed = Status.Inactive, Since = lastData },
            new(r.Imei, r.Server, Status.Inactive, lastData, source, old.SuspectedAt ?? now, now, old.Since));
    }
}
