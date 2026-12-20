namespace ApmIa;

/// <summary>What picking a sub-category already tells us about the call: the call outcome and/or what the customer said (handover section 6; the codes are the ones in FollowupCodes).
/// Only entries with a clear match are listed; the rest say nothing.</summary>
public static class FollowupMap
{
    // sub-category code -> (call outcome, customer said)
    static readonly Dictionary<string, (string? Outcome, string? Said)> Map = new()
    {
        ["C.1"] = (null, "V6"), ["C.2"] = (null, "V10"), ["C.3"] = (null, "V5"), ["C.4"] = (null, "V11"), ["C.5"] = (null, "V7"), ["C.6"] = ("C7", null),
        ["C.7"] = ("C4", null), ["C.8"] = ("C2", null), ["C.9"] = (null, "V3"), ["C.10"] = (null, "V1"), ["C.11"] = (null, "V12"), ["A1.f"] = (null, "V12"),
        ["B6.a"] = (null, "V11"), ["B6.b"] = (null, "V10"), ["B6.c"] = (null, "V13"), ["B6.d"] = ("C5", null), ["B6.e"] = (null, "V6"),
    };

    public static (string? Outcome, string? Said) FromSub(string? sub)
    {
        var code = (sub ?? "").Split(' ', 2)[0];
        return Map.TryGetValue(code, out var m) ? m : (null, null);
    }

    /// <summary>The C sub-category that fits what was said or the call outcome, or null.</summary>
    public static string? SubFor(string? outcome, string? said)
    {
        foreach (var (code, m) in Map)
            if (code.StartsWith("C.", StringComparison.Ordinal) && (said is not null && m.Said == said || outcome is not null && m.Outcome == outcome))
                return FollowupLists.Subs["C"].First(s => s.StartsWith(code + " ", StringComparison.Ordinal));
        return null;
    }
}
