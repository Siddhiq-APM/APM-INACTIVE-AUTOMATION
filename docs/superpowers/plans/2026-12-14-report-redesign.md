# Report redesign Implementation Plan

> Executed inline (Native), as for the previous plans.

**Goal:** summary sheet with separate TN and APM columns, and a per-device timeline with one column per full TN pass.
**Spec:** docs/superpowers/specs/2026-12-14-report-redesign-design.md

### Task 1: Loop snapshots
- `CategoryLoop(DateTimeOffset At, Dictionary<string, Dictionary<string,string>> Open)` in Categories.cs.
- JournalStore: `AppendLoopAsync(CategoryLoop)`, `ReadLoopsAsync(fromIst, toIst)`; folder `loops`.
- WatchdogService tick: when `Passes.Update` returns a higher Done, append a snapshot of `state.Categories`.
- Api.DayEntries includes `loops` (Clear all data moves them).
- Test: DataResetTests / WatchdogTests cover loops moved; journal round trip.

### Task 2: Summary sheet
- Reports.SummaryData: sheet "Summary" with `Measure, TN server, APM server` rows as in the spec; tests on the counts
  (each column totals the devices uploaded; a device in B4 and B6 counts once, under B4).
- RenderAsync fallback note and report_xlsx.py chart anchor use "Summary".

### Task 3: Device timeline
- `SummaryData(..., IReadOnlyList<CategoryLoop>? loops)`; "Device timeline" as the second sheet of both reports.
- Test: Start / Retained / Updated cells, loop header time, final status, no-loop fallback.

### Task 4: Excel styling
- report_xlsx.py: Updated cells amber, final status fills, freeze B2 on the timeline. Test in test_report_xlsx.py.

### Task 5: Verify and ship
- All four suites, restart, live report check, version 1.2.9, installer.
