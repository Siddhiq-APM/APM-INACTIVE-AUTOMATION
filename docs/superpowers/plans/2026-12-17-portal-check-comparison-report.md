# Check Every TN Device and Compare with TN's Report: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Watch all 12,289 devices registered on TN, and answer each TN offline report with a proven, downloadable comparison.

**Architecture:** Two new Python helpers read TN's tables and walk the 1,000-row pages; the server hands a walking Chrome one IMEI at a time, so every current safety rule still applies to each result. Each TN report is an unchanging file. A tracker collects the proof per device from the readings as they arrive, and pure functions turn proof into results, page and Excel.

**Tech Stack:** .NET 10, Python + Playwright over CDP, vanilla JS, openpyxl. No new packages.

**Spec:** `docs/superpowers/specs/2026-12-17-portal-check-comparison-report-design.md`

## Global Constraints

- Stop at Gates 1, 2 and 3 for the operator's go-ahead.
- Read-only on TN. The operator types every CAPTCHA. At least 1 s between devices on a Chrome.
- A failed check is Unknown, never Inactive. A device is never called live or not live without a check that proves it.
- A partial read of a TN table never marks a device missing and is never saved as a report.
- Owner, address and mobile are never printed by a helper, saved, logged or exported.
- Current reports keep every sheet and layout. Old `state.json` loads unchanged.
- "Use TN's device list" (`MonitorSettings.UseTnList`) is `false` by default; off = the app works as today.
- Report window 8 h, missed margin 9 h, live-now check age 4 h, coverage 95%, report look every 10 min, retry after 2 min, limit 20,000 devices.
- Fixtures, docs and commits: invented IMEIs (`86000000000xxxx`), plates and names only.
- Commits stay local. Never commit the diagnostics ZIPs.

Test commands:
- **C#:** `dotnet run --project tests/Contracts -c Release` → `ALL PASSED`
- **PY:** `python tests/test_workers.py` → `PY OK`, and `python tests/test_tn_pages.py` → `TN PAGES OK` (headless Chrome, fake portal)
- **XLSX:** `python tests/test_report_xlsx.py` → `REPORT XLSX OK`
- **SMOKE:** `python tests/smoke_test.py` → `SMOKE PASSED`

## Review Focus

1. TN moves rows between page loads, so a page repeats or skips devices (Task 1, Task 2).
2. TN refreshes its report while the app is reading it (Task 1, Task 5).
3. The app restarts in the middle of checking a report (Task 6).
4. A logged-out Chrome answers for a device and is counted as "checked" (Task 6).
5. The pop-up of the previous device is read as the next one's while walking (Task 1).

---

## Stage A: prove the speed

### Task 1: TN table reader, page walker and trial

**Files:** Create `workers/tn_list.py`, `workers/tn_walk.py`, `tools/tn_walk_trial.py`. Modify `workers/tn_check.py` (move "select row, Locate, read pop-up" out of `run` into `locate_row`). Test `tests/test_workers.py`.

**Interfaces, produced:**
- `tn_check.locate_row(page, imei, dialogs, out) -> None`: fills `out` as `run` does today, for a row already on screen.
- `tn_list.py <slot> vehicles|report|refreshed` prints one JSON line:
  - `{"ok":bool,"notAuthenticated":bool,"error":str|null,"total":int,"refreshedText":str|null,"rows":[...]}`
  - vehicles row: `{"imei","vehicle","chassis","rto","class","status","franchisee"}`
  - report row: `{"imei","vehicle","lastDataText","hours","rto","class","status","franchisee"}`
- `tn_list.merge(rounds: list[list[dict]], total: int) -> tuple[list[dict], bool]`: different IMEIs, and whether their number equals `total`.
- `tn_walk.py <slot>` speaks JSON lines. In: `{"open":page}`, `{"check":imei}`, end of input = exit. Out: `{"page":n,"pages":n,"imeis":[...]}`, or one `TnRaw` line.

- [x] **Step 1: Failing tests** (fake page objects, as the file does today)

```python
rows, done = merge([[{"imei": A}, {"imei": B}], [{"imei": B}, {"imei": C}]], 3)
assert [r["imei"] for r in rows] == [A, B, C] and done
assert merge([[{"imei": A}]], 2)[1] is False                      # short read is never complete
assert vehicle_row(FULL_ROW).keys() == {"imei","vehicle","chassis","rto","class","status","franchisee"}  # no owner data
assert report_row(REPORT_ROW)["lastDataText"] == "11/12/2026 07:26:00 PM"
assert run_walk(page, ["check C"]) == [{"imei": C, "ok": False, "error": "not on this page"}]
assert walk_result(stale_popup_of=A, checking=B)["ok"] is False    # the last pop-up is never reused
assert walk_result(alert="Improper Device Fitment! Critical Alerts received from device.")["lastSeenText"] == SEEN
```

- [x] **Step 2:** PY. Expected: FAIL, `No module named 'tn_list'`.
- [x] **Step 3:** Extract `locate_row`; `run` calls it. PY for the old tests must still pass before going on.
- [x] **Step 4:** `tn_list.py`: open the page by its menu link, set 1,000 rows through the page's own DataTable, read each page's rows, up to 3 rounds. `report` sets Complaint Type All and returns `error: "refreshed while reading"` when "Last Refreshed" differs before and after. Page code returns only the fields above, so owner data never leaves the browser.
- [x] **Step 5:** `tn_walk.py`: keep the page open between commands. Before Locate, require `#info1` closed; after selecting, require the selected row to hold exactly the asked IMEI. Session states come from `tn_state.page_state`.
- [x] **Step 6:** `tools/tn_walk_trial.py <slot>`: 20 batches of 10. Walk a batch, then check it with `tn_check`. Print only: agreed, differed with moved data time, differed otherwise, failures, average and slowest walk seconds, estimated round for 10 Chromes. Then both tables twice: total, different IMEIs, rounds used; largest gap between TN's hours and `refreshed - last data`; smallest hours; counts by status and class in list and report.
- [x] **Step 7:** PY, SMOKE. Commit `feat: read TN's tables and walk its list pages`.

**GATE 1.** The operator logs in one worker Chrome; run the trial. Pass: 0 "differed otherwise", both totals match. 6 s or less a device: go on. Slower: the operator decides. Write the numbers, the confirmed 8 h / 9 h values and any status TN never reports into the spec.

---

## Stage B: check every device (1.4.0, with the full APM details already built)

### Task 2: Device list from TN

**Files:** Create `TnList.cs`. Modify `Models.cs`, `Imports.cs` (`MaxDevices = 20000`), `TnRunner.cs`, `Api.cs`, `Program.cs`, `wwwroot/app.js`. Test `tests/Contracts/TnListTests.cs`, `tests/smoke_test.py`, create `tests/tn_list.py` (fake, beside `fake_tn.py`, where the runner looks; `test_workers.py` must keep `workers/` first on its path so it tests the real one).

**Interfaces, produced:**
- `Device(string Imei, string Vehicle, DateTimeOffset AddedAt, string Chassis = "", string Rto = "", string Class = "", string TnStatus = "", string Franchisee = "", int TnMissed = 0)`; `bool Device.OffTn => TnMissed >= 2`
- `MonitorSettings.UseTnList = false`; `AppState.TnListAt`, `AppState.TnListTotal` (copied in `StateStore.UpdateAsync`)
- `record TnTable(bool Ok, bool NotAuthenticated, string? Error, int Total, string? RefreshedText, IReadOnlyList<TnTableRow> Rows)`; `bool TnTable.Complete`
- `ITnRunner.ReadTableAsync(int slot, string what, CancellationToken ct) -> Task<TnTable>` (5 min limit)
- `static (int Added, int Gone, int Back) TnList.Apply(AppState s, TnTable t, DateTimeOffset now)`
- `POST /api/tn-list/read`

- [ ] **Step 1: Failing tests**

```csharp
T.Equal((2, 0, 0), TnList.Apply(s, Table(A, B), now), "new devices added");
T.Equal("TN00XX0001", s.Devices[0].Vehicle, "vehicle from TN");
TnList.Apply(s, Table(A), now); T.False(Dev(B).OffTn, "missing once: kept");
TnList.Apply(s, Table(A) with { Total = 2 }, now); T.Equal(1, Dev(B).TnMissed, "an incomplete read never counts as missing");
TnList.Apply(s, Table(A), now); T.True(Dev(B).OffTn, "missing from two complete reads");
TnList.Apply(s, Table(A, B), now); T.False(Dev(B).OffTn, "back on TN");
T.Equal(0, Dev(Uploaded).TnMissed, "an uploaded device TN never listed is not 'gone'");
```

- [ ] **Step 2:** C#. Expected: FAIL to build, `TnList` not found.
- [ ] **Step 3:** Implement. Read at Start when the last complete read is over 24 h old, then daily, and on the button. An `OffTn` device leaves TN checks and report totals, not APM checks or history. `TnMissed` counts only for devices TN listed before.
- [ ] **Step 4:** Settings: the switch, "Read TN list now", "12,289 of 12,289 read, 17 Dec 06:00". With the switch on, the Devices page has no Import.
- [ ] **Step 5:** SMOKE: two fake TN devices appear without an import; with the switch off, import works as before. C#, PY. Commit `feat: take the device list from TN`.

### Task 3: Walk the pages from the server

**Files:** Modify `TnQueue.cs`, `TnRunner.cs`, `TnScheduler.cs`. Test `TnQueueTests.cs`, `MonitorTests.cs`, create `tests/tn_walk.py` (fake).

**Interfaces:**
- Consumes: `tn_walk.py` protocol (Task 1), `Device.OffTn` (Task 2).
- Produces: `enum TnPriority { Canary = -1, Confirm = 0, ApmChanged = 1, OnReport = 2, WasInactive = 3, Rotation = 4 }`
- `TnWork? TnQueue.TakeFrom(int slot, int aliveSlots, DateTimeOffset now, IReadOnlyCollection<string> onPage, Func<string, DateTimeOffset?> lastTnCheck, TimeSpan minRecheck)`: same order and `AvoidSlot` rules as `Take`, only IMEIs on the page.
- `ITnRunner.OpenWalkAsync(int slot, CancellationToken ct) -> Task<ITnWalk>`; `interface ITnWalk : IAsyncDisposable { Task<TnPageRows?> OpenAsync(int page, CancellationToken ct); Task<TnRaw> CheckAsync(string imei, CancellationToken ct); }` (120 s limit per call; `TnPageRows(int Page, int Pages, IReadOnlyList<string> Imeis)`)
- `static int TnScheduler.SearchSlots(int workers) => Math.Max(1, workers / 5)`

- [ ] **Step 1: Failing tests**

```csharp
T.Equal(B, q.TakeFrom(0, 2, now, [A, B], Last(A: now), re)!.Imei, "only due devices on the page");
T.Null(q.TakeFrom(1, 2, now, [B], Last(), re), "a device in another Chrome's hands is skipped");
T.Null(q.TakeFrom(0, 2, now, [C], Last(), re), "a confirmation avoids the Chrome that suspected it"); // Confirm(C), AvoidSlot 0
T.Equal(D, q.TakeFrom(0, 2, now, [A, D], Last(), re)!.Imei, "devices on TN's report come first");        // OnReport(D)
T.Equal(2, TnScheduler.SearchSlots(10), "two of ten take urgent searches first");
T.Equal("search", modeAfter(walkFailures: 3), "three failures in a row: search for an hour");
```

- [ ] **Step 2:** C#. Expected: FAIL to build, `TakeFrom` not found.
- [ ] **Step 3:** Slot loop with the switch on: search slots take `Canary`, `Confirm` and `ApmChanged` with `tn_check` first; every slot otherwise walks, starting on a different page each, and moves on when `TakeFrom` returns null. Each result goes through today's `ResultAsync`. Dispose the walk before any `tn_check`, canary, keep-alive or repair on that slot.
- [ ] **Step 4:** Gap 1 s, or 5 s while over 20% of TN checks failed in the last 5 minutes. A dead or silent helper is killed, its one device is Unknown.
- [ ] **Step 5:** SMOKE with the switch on: all fake devices checked by walking; kill one fake walker, the rest still finish. C#, PY. Commit `feat: check TN devices by walking the list pages`.

### Task 4: Size

**Files:** Modify `StateStore.cs`, `MonitorService.cs`, `ApmPoller.cs`, `ApmClient.cs`. Test `StoreTests.cs`, `ApmTests.cs`, `ReportTests.cs`.

- [ ] **Step 1: Failing tests:** 12,289 devices: routine updates save at most once in 15 s; a transition saves at once, a first suspicion does not; `ApmSchedule.Due` puts `first` devices at the front and returns at most 400 a tick; `SummaryData` for 12,289 devices over 7 days builds within 60 s.
- [ ] **Step 2:** C#. Expected: FAIL on the save count.
- [ ] **Step 3:** `Arm()` waits 15 s; `OnReadingAsync` flushes only for a transition; `ApmSchedule.Due(..., IReadOnlySet<string>? first = null, int max = 400)`.
- [ ] **Step 4:** Measure `RenderAsync` with that report. Over 120 s: raise its limit to 300 s and note the time here.
- [ ] **Step 5:** C#, XLSX, SMOKE. Version 1.4.0, installer (keep 1.3.3 as `-1.3.3.exe`). Commit `feat: hold 12,289 devices`.

**GATE 2.** Needs a passed 1.3.3 laptop test. Operator installs 1.4.0, turns the switch on and runs one full round. Record: round time, failure rate, memory, APM round time, devices read. Go on with the operator's OK.

---

## Stage C: the comparison (1.5.0)

### Task 5: Watch TN's report

**Files:** Create `TnReports.cs`. Modify `TnScheduler.cs`, `Api.cs` (`DayEntries`, `DataReset`), `Program.cs`. Test `tests/Contracts/TnReportTests.cs`, `tests/tn_list.py`.

**Interfaces, produced:**
- `record TnReportRow(string Imei, string Vehicle, DateTimeOffset? LastDataAt, double Hours, string Rto, string Class, string TnStatus, string Franchisee)`
- `record TnReport(DateTimeOffset RefreshedAt, DateTimeOffset ReadAt, IReadOnlyList<TnReportRow> Rows)`
- `TnReports`: `TnReport? Latest`, `IReadOnlyList<DateTimeOffset> List()`, `TnReport? Read(DateTimeOffset refreshedAt)`, `Task SaveAsync(TnReport)`, `static TnReport? Parse(TnTable t, DateTimeOffset now)`, `event Action<TnReport>? Arrived`
- Files: `data/tn-reports/<yyyy-MM-dd>_<HHmmss>.json`, IST; temp name then move.

- [ ] **Step 1: Failing tests**

```csharp
var r = TnReports.Parse(Table("17/12/2026 13:16:12", total: 2, rowA, rowB), now)!;
T.Equal(DateTimeOffset.Parse("2026-12-17T07:46:12Z"), r.RefreshedAt, "refresh time is IST");
T.Equal(DateTimeOffset.Parse("2026-12-11T13:56:00Z"), r.Rows[0].LastDataAt, "12-hour clock, IST");
T.Null(TnReports.Parse(Table("17/12/2026 13:16:12", total: 3, rowA, rowB), now), "a short read is not a report");
T.False(await SaveTwice(r), "the same refresh is saved once");
T.Equal(2, queue.Pending().Count(p => p.Priority == TnPriority.OnReport), "its devices go first");
```

- [ ] **Step 2:** C#. Expected: FAIL to build.
- [ ] **Step 3:** With the switch on, a search slot looks every 10 minutes while monitoring runs; a failed or mixed read is tried again in 2 minutes. On arrival, queue its devices as `OnReport` and pass them to `ApmSchedule.Due` as `first`. A report device missing from the list is still checked on TN.
- [ ] **Step 4:** Storage clean-up and "Clear data" include `tn-reports`. SMOKE: changing the fake refresh time produces one saved report. C#. Commit `feat: save each new TN offline report`.

### Task 6: Proof and results

**Files:** Create `Comparison.cs`. Modify `Models.cs` (`Reading.DateOnly`), `ApmClient.cs` (`ApmResult.DateOnly`), `StatusRules.cs` (APM future time gives no time), `ApmPoller.cs`, `MonitorService.cs`, `TnScheduler.cs`. Test `tests/Contracts/ComparisonTests.cs`.

**Interfaces, produced:**
- `enum ReportResult { LiveAtRefresh, SentAfter, StillNotLive, NoDataTime, NotChecked }`
- `record Proof(bool InWindow = false, DateTimeOffset? Latest = null, DateTimeOffset? OkAt = null, bool TimeOrPopupSinceRefresh = false, Status Last = Status.Unknown)`
- `static Proof Comparison.Add(Proof p, Reading r, DateTimeOffset refreshedAt)`; `static ReportResult Comparison.Result(Proof p, DateTimeOffset refreshedAt)`; `static bool? Comparison.LiveNow(Proof p, DateTimeOffset now)`
- `record ComparisonRow(TnReportRow Tn, Device? Device, Proof TnProof, Proof ApmProof, ReportResult TnResult, ReportResult ApmResult, bool? TnLive, bool? ApmLive, string Categories, string Cause)`
- `record ComparisonData(DateTimeOffset RefreshedAt, DateTimeOffset MadeAt, double TnCoverage, double ApmCoverage, IReadOnlyList<ComparisonRow> Rows, IReadOnlyList<ComparisonRow> Missed, IReadOnlyList<string> NeverSent, bool Frozen)`; `bool ComparisonData.Finished`
- `ComparisonTracker`: `void On(Reading r)`, `Task SeedAsync(TnReport r, ct)`, `ComparisonData? Build(DateTimeOffset now)`, `ComparisonData? Read(DateTimeOffset refreshedAt)`

- [ ] **Step 1: Failing tests,** `R` = 13:16

```csharp
Is(LiveAtRefresh, Data(R.AddHours(-8).AddSeconds(1), at: R.AddHours(-2)), "read before the refresh still proves it");
Is(LiveAtRefresh, Data(R, at: R.AddMinutes(5)), "exactly at the refresh");
Is(SentAfter,     Data(R.AddMinutes(1), at: R.AddMinutes(5)), "only newer data: TN may have been right");
Is(LiveAtRefresh, [Data(R.AddHours(-1), at: R), Data(R.AddHours(1), at: R.AddHours(2))], "proof is not lost to newer data");
Is(StillNotLive,  Data(R.AddHours(-8), at: R.AddMinutes(5)), "eight hours or more");
Is(StillNotLive,  Popup(at: R.AddMinutes(5)), "TN's no-data answer");
Is(NotChecked,    Data(R.AddHours(-20), at: R.AddMinutes(-5)), "only checked before the refresh");
Is(NotChecked,    LoggedOut(at: R.AddMinutes(5)), "a logged-out Chrome is not a check");
Is(NoDataTime,    NotFound(at: R.AddMinutes(5)), "IMEI not found");
Is(NoDataTime,    ApmFuture(at: R.AddMinutes(5)), "wrong clock on APM");
Is(NoDataTime,    ApmDayOnly(R.AddHours(-3), at: R.AddMinutes(5)), "a date without a time proves nothing");
T.Null(Comparison.LiveNow(ActiveProof(okAt: now.AddHours(-4.1)), now), "too old to say");
T.Equal(data.Rows.Count, Enum.GetValues<ReportResult>().Sum(x => data.Rows.Count(r => r.TnResult == x)), "results add up");
T.Equal(0, data.Missed.Count(m => m.TnProof.Latest > R.AddHours(-9)), "missed needs nine hours");
SameAfterRestart(); FrozenAfterNextReport();
```

- [ ] **Step 2:** C#. Expected: FAIL to build.
- [ ] **Step 3:** Implement. A successful check has no error and is not logged out: `ReportAsync` sets `Error = "TN logged out"` for `NotAuthenticated`. Keep proof for every device, not only those on the report, for "Missed by TN". Leave out of "Missed" any status or class Gate 1 showed TN never reports. `SeedAsync` reads the journals from `R - 8 h`, one line at a time.
- [ ] **Step 4:** When a newer report arrives, write the old one's `ComparisonData` to `<same name>.result.json`; `Read` uses that file from then on.
- [ ] **Step 5:** C#. Commit `feat: prove each device on TN's report live or not`.

### Task 7: "TN report check" page

**Files:** Modify `Api.cs`, `Relay.cs`, `wwwroot/index.html`, `wwwroot/app.js`, `wwwroot/styles.css`. Test `RelayTests.cs`, `tests/smoke_test.py`.

**Interfaces, produced:** `GET /api/tn-reports` (list, next look, last error); `GET /api/tn-reports/{yyyyMMddHHmmss}?filter=&q=&page=` (counts and 25 rows); both on the relay's allow list, 14 digits only.

- [ ] **Step 1: Failing tests:** SMOKE: after a fake report of 4 devices the counts are live at refresh 1, sent after 1, still not live 1, not checked 1, and each filter returns its device. Relay: both paths allowed with GET, refused with POST; `/api/tn-reports/../state` refused.
- [ ] **Step 2:** SMOKE. Expected: FAIL, 404.
- [ ] **Step 3:** Build the page as sketched in the spec: report picker, coverage, the count table, filter buttons, 25 rows a page, "Checking is not finished" under 95%. Before the first report: "No TN report read yet" and when the next look is. All text through `esc`, no inline styles.
- [ ] **Step 4:** Check in a browser at desktop and 375 px with invented data. SMOKE, C#. Commit `feat: TN report check page`.

### Task 8: Management Excel

**Files:** Modify `Reports.cs`, `workers/report_xlsx.py`, `Api.cs`, `Relay.cs`, `wwwroot/app.js`. Test `ReportTests.cs`, `tests/test_report_xlsx.py`.

**Interfaces, produced:** `static ReportData Reports.ComparisonSheets(ComparisonData c, IReadOnlyList<string[]> currentSummary)`; `GET /api/tn-reports/{stamp}/comparison.xlsx` → `apm-ia-tn-comparison_<yyyy-MM-dd_HHmm>.xlsx`, on the allow list.

- [ ] **Step 1: Failing tests:** sheets are exactly "Management summary", "TN report vs our data", "Sending, reported not live", "Still not live", "APM live, TN not live", "Missed by TN", "Summary", `_results`; the five results on sheet 1 equal the rows on sheet 2; sheet 3 marks "TN report wrong" only for `LiveAtRefresh`; "Still not live" is longest silence first; no owner, address or mobile heading; unfinished data says "Checking is not finished"; a frozen report gives the same bytes of data twice.
- [ ] **Step 2:** C#, XLSX. Expected: FAIL.
- [ ] **Step 3:** Implement in the current report style, with one stacked bar chart of the results for TN and APM, counts by RTO and by franchisee, and the rules note. `summary.xlsx` and `categories.xlsx` keep their sheets: their current tests stay unchanged and pass.
- [ ] **Step 4:** Open a 12,289-device file and look at every sheet. C#, XLSX, SMOKE. Commit `feat: management report comparing TN's list with our data`.

### Task 9: Upload as a lookup

**Files:** Modify `Imports.cs`, `Reports.cs`, `Api.cs`, `workers/xlsx_to_csv.py`, `wwwroot/app.js`. Test `ImportTests.cs`, `tests/smoke_test.py`.

**Interfaces, produced:** `static (IReadOnlyList<string> Imeis, int Repeated, int Invalid) Imports.FindImeis(string csv)`; `POST /api/lookup` (text or workbook) → rows; `POST /api/lookup.xlsx` → file. Not on the relay.

- [ ] **Step 1: Failing tests**

```csharp
var f = Imports.FindImeis("Device list\n\nSl,Vehicle,IMEI\n1,TN00,860000000000001\n2,TN00,860000000000001\n3,TN00,12345\n");
T.Equal(1, f.Imeis.Count, "IMEI in any column under a title row"); T.Equal((1, 1), (f.Repeated, f.Invalid), "counted");
```
  SMOKE: a lookup of one known and one unknown IMEI returns its status and "Not on TN"; the device count is unchanged.
- [ ] **Step 2:** C#. Expected: FAIL to build.
- [ ] **Step 3:** The IMEI column is the one headed IMEI, else the one with most 15-digit values; IMEIs Excel stored as numbers are read in full. Rows use the comparison columns, with report columns blank when the device is not on the report.
- [ ] **Step 4:** C#, SMOKE, browser check. Commit `feat: look up chosen IMEIs`.

### Task 10: Review and release 1.5.0

- [ ] **Step 1:** One fresh review of the whole change against the spec and Review Focus. Fix what matters, each with a failing test first.
- [ ] **Step 2:** All four suites and `tests/test_installer.py`. Version 1.5.0, installer, `docs/acceptance/2026-12-tn.md` gets the comparison rows.

**GATE 3.** One report around noon and one around 7 pm: 20 devices from each checked by hand on TN and APM Connect, at least 3 from every result. Every one must match before the report goes to management.

Pause and resume and the API settings card (17 Dec plan, Tasks 4 and 6) come after this, unless the operator asks for them earlier. Its Task 5 is replaced by Task 9.
