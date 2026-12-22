using ApmIa;

static class TnQueueTests
{
    public static void Run()
    {
        var now = DateTimeOffset.Parse("2026-12-12T10:00:00Z");
        var imeis = new[] { "A", "B" };
        Func<string, DateTimeOffset?> none = _ => null;
        var five = TimeSpan.FromSeconds(300);

        var q = new TnQueue();
        q.Request("A", TnPriority.Confirm, now, avoidSlot: 0);
        T.Null(q.Take(0, 3, now, Array.Empty<string>(), none, five), "avoid slot 0");
        T.Equal("A", q.Take(1, 3, now, Array.Empty<string>(), none, five)?.Imei, "slot 1 takes");

        // follow-up checks: after a confirmation, before everything else, two at a time, never held back by minRecheck
        q = new TnQueue();
        var recent = (Func<string, DateTimeOffset?>)(_ => now.AddSeconds(-5));
        q.Request("R", TnPriority.ApmChanged, now);
        q.Request("F", TnPriority.Followup, now);
        q.Request("C", TnPriority.Confirm, now);
        T.Equal("C", q.Take(0, 3, now, Array.Empty<string>(), recent, five)?.Imei, "followup_priority_after_confirm_before_rest: confirm first");
        T.Equal("F", q.Take(1, 3, now, Array.Empty<string>(), recent, five)?.Imei, "then the follow-up check, even though TN was read 5 s ago");
        T.Equal("R", q.Take(2, 3, now, Array.Empty<string>(), none, five)?.Imei, "then the rest");

        q = new TnQueue();
        foreach (var i in new[] { "F1", "F2", "F3" }) q.Request(i, TnPriority.Followup, now);
        T.Equal("F1", q.Take(0, 3, now, Array.Empty<string>(), none, five)?.Imei, "first fresh check");
        T.Equal("F2", q.Take(1, 3, now, Array.Empty<string>(), none, five)?.Imei, "second fresh check");
        T.Null(q.Take(2, 3, now, Array.Empty<string>(), none, five), "cap_two_fresh_checks_at_once_third_is_queued: no third");
        T.Equal(1, q.FollowupPosition("F3"), "third waits at position 1");
        T.Equal(0, q.FollowupPosition("F1"), "a running one is position 0");
        T.Null(q.FollowupPosition("nobody"), "unknown device has no position");
        q.Request("K", TnPriority.Confirm, now, isCanary: true);
        T.Equal("K", q.Take(2, 3, now, Array.Empty<string>(), none, five)?.Imei, "confirm_and_canary_never_wait_for_fresh_checks");
        q.Done("F1");
        T.Equal("F3", q.Take(2, 3, now, Array.Empty<string>(), none, five)?.Imei, "a finished check frees the place");

        q = new TnQueue();
        q.Request("A", TnPriority.Confirm, now, avoidSlot: 0);
        T.Equal("A", q.Take(0, 1, now, Array.Empty<string>(), none, five)?.Imei, "alive 1 ignores avoid");

        q = new TnQueue();
        T.Equal("B", q.Take(0, 2, now, imeis, i => i == "A" ? now.AddSeconds(-60) : null, five)?.Imei, "null first");
        T.Null(q.Take(0, 2, now, new[] { "A" }, _ => now.AddSeconds(-60), five), "recent skipped");

        q = new TnQueue();
        q.Request("B", TnPriority.ApmChanged, now);
        var w = q.Take(0, 2, now, imeis, none, five);
        T.Equal("B", w?.Imei, "apm over rotation");
        T.Equal(TnPriority.ApmChanged, w!.Priority, "priority");
        T.Null(q.Take(1, 2, now, new[] { "B" }, none, five), "in flight not twice");
        q.Done("B");
        T.Equal("B", q.Take(1, 2, now, new[] { "B" }, none, five)?.Imei, "after Done");

        q = new TnQueue();
        q.Request("A", TnPriority.Confirm, now.AddSeconds(10));
        T.Null(q.Take(0, 2, now, Array.Empty<string>(), none, five), "future notBefore");
        T.Equal("A", q.Take(0, 2, now.AddSeconds(11), Array.Empty<string>(), none, five)?.Imei, "due");

        q = new TnQueue();
        q.Request("A", TnPriority.Rotation, now);
        q.Request("A", TnPriority.Confirm, now, avoidSlot: 2, isCanary: true);
        q.Request("A", TnPriority.WasInactive, now);
        T.Equal(1, q.Pending().Count, "single pending");
        T.Equal(TnPriority.Confirm, q.Pending()[0].Priority, "keeps higher");

        q = new TnQueue();
        q.Request("A", TnPriority.Confirm, now);
        q.Request("C", TnPriority.Canary, now, isCanary: true);
        var c = q.Take(0, 2, now, imeis, none, five);
        T.True(c!.IsCanary && c.Imei == "C", "canary first");

        q = new TnQueue();
        q.Request("A", TnPriority.WasInactive, now);
        T.Null(q.Take(0, 2, now, Array.Empty<string>(), _ => now.AddSeconds(-60), five), "minRecheck for non-confirm");

        q = new TnQueue();
        q.Request("A", TnPriority.Confirm, now, avoidSlot: 0);
        T.Null(q.Take(0, 3, now, new[] { "A" }, none, five), "pending avoided imei not taken as rotation");

        // rotation starved past 3 x minRecheck goes ahead of WasInactive, never ahead of Confirm
        Func<string, DateTimeOffset?> ages = i => i == "B" ? now.AddMinutes(-16) : now.AddMinutes(-6);
        q = new TnQueue();
        q.Request("A", TnPriority.WasInactive, now);
        T.Equal("B", q.Take(0, 2, now, imeis, ages, five)?.Imei, "overdue rotation beats P2");
        q = new TnQueue();
        q.Request("A", TnPriority.WasInactive, now);
        T.Equal("A", q.Take(0, 2, now, imeis, i => now.AddMinutes(-6), five)?.Imei, "P2 first while rotation not overdue");
        q = new TnQueue();
        q.Request("A", TnPriority.Confirm, now);
        T.Equal("A", q.Take(0, 2, now, imeis, ages, five)?.Imei, "confirm beats overdue rotation");
        q = new TnQueue();
        q.Request("A", TnPriority.ApmChanged, now);
        T.Equal("A", q.Take(0, 2, now, imeis, ages, five)?.Imei, "apm-changed beats overdue rotation");

        // fleet-size steady state: every device overdue; a WasInactive device that is the oldest
        // must still be checked (rotation picks it and consumes its pending request)
        Func<string, DateTimeOffset?> fleet = i => i == "A" ? now.AddMinutes(-30) : now.AddMinutes(-20);
        q = new TnQueue();
        q.Request("A", TnPriority.WasInactive, now);
        T.Equal("A", q.Take(0, 2, now, imeis, fleet, five)?.Imei, "overdue rotation still reaches P2-pending device");
        T.Equal(0, q.Pending().Count, "rotation take consumes the P2 request");

        var t = new WorkerTrust();
        T.False(t.Trusted(0, now), "untrusted initially");
        t.MarkSuccess(0, now);
        T.True(t.Trusted(0, now.AddMinutes(9)), "trusted +9");
        T.False(t.Trusted(0, now.AddMinutes(11)), "untrusted +11");
        t.MarkBroken(0); T.True(t.Broken(0), "broken");
        t.ClearBroken(0); T.False(t.Broken(0), "cleared");
            // TakeFrom: the same order and avoid rules, only for the devices on one TN page
        {
            var qa = new TnQueue();
            Func<string, DateTimeOffset?> last = i => i == "A" ? now : null;
            T.Equal("B", qa.TakeFrom(0, 2, now, ["A", "B"], last, five)?.Imei, "only due devices on the page");
            qa.Done("B");
            qa = new TnQueue();
            qa.Request("B", TnPriority.Rotation, now);
            T.Equal("B", qa.TakeFrom(0, 2, now, ["B"], none, five)?.Imei, "a device on the page is taken");
            T.Null(qa.TakeFrom(1, 2, now, ["B"], none, five), "a device in another Chrome's hands is skipped");
            qa = new TnQueue();
            qa.Request("C", TnPriority.Confirm, now, avoidSlot: 0);
            T.Null(qa.TakeFrom(0, 2, now, ["C"], none, five), "a confirmation avoids the Chrome that suspected it");
            T.Equal("C", qa.TakeFrom(1, 2, now, ["C"], none, five)?.Imei, "and goes to another");
            qa = new TnQueue();
            qa.Request("D", TnPriority.OnReport, now);
            T.Equal("D", qa.TakeFrom(0, 2, now, ["A", "D"], none, five)?.Imei, "devices on TN's report come first");
            qa = new TnQueue();
            qa.Request("D", TnPriority.Confirm, now);
            T.Null(qa.TakeFrom(0, 2, now, ["A"], i => now, five), "a request for a device on another page waits for that page");
            T.Equal("D", qa.Take(0, 2, now, ["D"], none, five)?.Imei, "and is still there for a search");
            qa = new TnQueue();
            qa.Request("E", TnPriority.WasInactive, now);
            T.Null(qa.Take(0, 2, now, ["A", "E"], i => now, five, TnPriority.ApmChanged), "an urgent-only take leaves slower work alone");
            qa.Request("F", TnPriority.ApmChanged, now);
            T.Equal("F", qa.Take(0, 2, now, ["A", "E"], none, five, TnPriority.ApmChanged)?.Imei, "and takes urgent work");
            T.True(TnPriority.OnReport > TnPriority.ApmChanged && TnPriority.OnReport < TnPriority.WasInactive, "priority order");
        }
}
}
