# Monitor tiles per server – Implementation Plan

> Execution: Native (inline), as for the previous plans.

**Goal:** Split the live monitor tiles into a TN row and an APM row with "of N · %" on inactive/active.
**Spec:** docs/superpowers/specs/2026-12-15-monitor-tiles-per-server-design.md

## Global constraints
- Each row counts one server only. Old combined status fields stay.
- No new dependencies. Asset version in index.html bumped.

## Review focus
- 0 devices (no division by zero, shows 0%).
- A device offline on both servers today counts in both rows, once per row (distinct IMEI).
- Unknown filters return exactly the devices counted by the Unknown tile.

### Task 1: Per-server counts (Models.cs, Api.cs, tests/Contracts/StatusTests.cs)
- Produces: `record ServerCounts(int Active, int Inactive, int Unknown, int OfflineToday, int OnlineToday)` with
  `static ServerCounts Of(IReadOnlyList<DeviceState> states, IEnumerable<MonitorEvent> today, Server server)`.
- Test `ServerCountsSplit`: 3 devices (TN Inactive/Active/Unknown; APM Unknown/Unknown/Active), events today: dev1 TN Inactive twice,
  dev1 APM Inactive, dev2 TN Active → TN (1,1,1,1,1), APM (1,0,2,1,0).
- Status adds `tn` and `apm` objects; device filter adds `tn-unknown`, `apm-unknown` (`Matches` helper shared with the tile so counts equal filter results; test it).
- Run `dotnet run --project tests/Contracts` → ALL PASSED. Commit.

### Task 2: Two-row tiles (wwwroot/app.js, wwwroot/styles.css, index.html)
- Replace the 8-tile `.kpis` row with header line + two `.srow` rows of 5 tiles; evtile carries server + direction.
- `evtile` click sets `evFilter` to Tn/Apm and `evDir` to Inactive/Active.
- Devices dropdown gains "TN unknown", "APM unknown".
- Verify in the browser pane on 127.0.0.1:5188; then all four suites; commit; restart; rebuild installer.
