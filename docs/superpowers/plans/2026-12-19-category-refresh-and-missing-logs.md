# Category refresh, missing APM packets, UI speed: fix plan (19 Dec 2026)

Evidence: live server (4,396 devices), read-only, plus the code. No APM credentials were used.

## What the live data showed

| # | Finding | Evidence | Certainty |
|---|---------|----------|-----------|
| 1 | The Devices page never refreshes. `poll()` (every 5 s) re-renders only the Monitor page. Rows, filter results and category chips on Devices stay as first loaded. | `wwwroot/app.js` `poll()`/`loadDevices()` | proven in code |
| 2 | An open category keeps the evidence text it had when it started. `Categories.Step` only adds or removes periods and never updates evidence. 16 APM-active devices still say "last data 09 Dec" in B4. | `Categories.cs` Step; live scan | proven |
| 3 | ~~Device repeated across pages~~ Withdrawn: my scan took 176 requests while live data moved; paging a live newest-first list always shifts. Not a bug. | | withdrawn |
| 4 | Device window takes 18 s, `/api/status` 3 s on the live server. The detail call reads 90 days of every device's events and category changes to show one device. | timed calls; `Api.cs` `/api/devices/{imei}` | proven |
| 5 | B4 "No data / logs on APM" (3,158 devices) means "no stored `$PVT` packet", not "APM has no logs". 2,429 of them last reported over 7 days ago or never (APM keeps no logs: correct). 92 have data in the last 3 days (16 APM-active, 76 inactive) and still no stored packet. | live scan; `Categories.Evaluate` `hasPackets = s.Info.ContainsKey` | cause of the 92 NOT proven |
| 6 | Events say "No packets recorded" for a device that just came back: the evidence window runs from the previous inactive time to now, which can be weeks. | `EvidenceCollector.CollectAsync` | hypothesis |
| 7 | B1 starts and clears every ~6 min on some devices (19 changes in 2 h for one IMEI). Live power readings alternate. | `/api/categories` | needs data, not a bug proof |
| 8 | Environment, not code: TN and APM unreachable from the server 13 times (ERR_NAME_NOT_RESOLVED), 57 TN checks hit the 120 s limit, 14 times only 9 of 10 Chromes reachable. | `/api/issues` | operator network |

## Tasks (TDD, each ends with the suites green)

1. **Devices page refreshes** (finding 1). `poll()` calls `loadDevices()` when the Devices view is open and no control has focus. Keep filter, search and page.
2. **Evidence follows the data** (finding 2). `Categories.Step` replaces an open period's evidence when the new text differs; no new journal line. Test: open B4 with old evidence, new pass with new evidence, period `Since` unchanged and evidence updated.
3. ~~Stable order~~ withdrawn (see finding 3).
4. **Fast device window** (finding 4). Cache the parsed events and category changes of closed days in `JournalStore` (closed days never change); only today is re-read.
5. **Missing packets, measured first** (findings 5, 6). When a log read returns logs but none parse, write one summary line per device per day to the issue log (log count and packet types such as `PVT`, `HLM`; no personal data). B4 evidence says "APM sends data but no readable position packet yet" when APM data is under 3 days old, and "APM has no logs for it" otherwise. If no `$PVT` is found, widen the window 3 h, then 24 h, then 72 h (not forever). Cap the event evidence window at 24 h before the event.
6. **B1 flapping** (finding 7). Decide after task 5's data: hold B1 until 3 consecutive 5-minute polls agree.

Tasks 1 to 4 are proven and safe. Task 5's widening and wording need the operator's diagnostics from a real run to confirm which cause the 92 devices have. Task 6 waits for data.

## Status (19 Dec)

Tasks 1, 2, 4 done (8b07b53). Task 5 done: log window widens 3 h, 24 h, 72 h per device; one issue-log line per device per day names what APM returned (counts by packet type, never packets); B4 wording splits recent (under 3 days) from old; event evidence windows bounded (Active: at most 24 h back; Inactive: at most 24 h after the last data). Task 6 (B1 flapping) waits for the next real diagnostics run.
