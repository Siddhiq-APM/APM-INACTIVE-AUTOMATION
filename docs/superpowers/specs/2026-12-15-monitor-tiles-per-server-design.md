# Live monitor tiles: one row per server (short design)

Approved 15 Dec 2026 ("YES GO AHEAD WITH TWO ROWS").

## Why
The tile row mixes TN and APM: "Unknown 619" counts a device if either server has no status (8 TN, 611 APM),
and "Went offline / Came online today" mix both servers' events. Operators cannot tell which server a number is about,
and the inactive/active numbers give no sense of scale.

## Design
- "All devices N" line above two rows: **TN server** and **APM server**.
- Each row, five tiles, counting that server only:
  - Inactive: count, "of N · P%", thin bar. Click → Devices filtered `tn-inactive` / `apm-inactive`.
  - Active: same, green. Click → `tn-active` / `apm-active`.
  - Unknown: count; TN note "x not on TN · y not checked", APM note "no APM data yet". Click → new filters `tn-unknown` / `apm-unknown`.
  - Went offline today: distinct devices with an Inactive event on that server today. Click → Live events, that server, offline.
  - Came online today: same for Active events.
- A device that changed on both servers counts once in each row (each row is about one server).
- Categories strip, tabs and everything below stay as they are.
- Remote (view-only) page shows the same tiles.

## Approaches
- **Two rows, one per server (chosen):** nothing merged, every number belongs to one server.
- Single row with a "TN x · APM y" split under each number: smaller, but the tiles still mix servers. Rejected.

## Builder's calls
- Percent rounds to whole numbers; 0 devices shows 0%.
- The old combined `unknown`, `offlineToday`, `onlineToday` fields stay in `/api/status` (reports/other callers), new `tn`/`apm` objects are added.
- Narrow screens: each row wraps to fewer columns.
