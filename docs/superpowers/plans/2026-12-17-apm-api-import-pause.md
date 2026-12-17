# New APM API, Sheet Cross-check, Pause and Resume Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Read the new APM API four IMEIs at a time, show its details, let the operator change the API by hand, cross-check uploaded sheets, and pause without losing Chrome logins.

**Architecture:** `ApmClient` gains one batch call that returns a result per IMEI; the single call uses it. API settings live in `AppState.ApmApi` and full answers in one file per device, so `state.json` stays small. `Paused` is a flag beside `Running` that only the check loops and stall alerts read.

**Tech Stack:** .NET 10, vanilla JS, Python smoke test. No new packages.

**Spec:** `docs/superpowers/specs/2026-12-17-apm-api-import-pause-design.md`

## Global Constraints

- Stop at Gate 1 and Gate 2 for the operator's go-ahead.
- An APM failure, `found: false` or a missing IMEI gives Unknown, never Inactive.
- Match answers by IMEI, never by position.
- No real password, phone number, owner name, plate or IMEI in fixtures, logs, docs or commits.
- Old `state.json` loads unchanged. Every new `AppState` property must also be copied in `StateStore.UpdateAsync`.
- `item1.noOfSatellites` is never used for categories.
- Commits stay local. No push without the operator's OK.

Test commands:
- **C#:** `dotnet run --project tests/Contracts -c Release` → `ALL PASSED`
- **SMOKE:** `python tests/smoke_test.py` → `SMOKE PASSED`
- **PY:** `python tests/test_workers.py` → `PY OK`

## Review Focus

1. APM answers with devices in another order, or leaves one out (Task 2).
2. The API only reads `imei` and ignores `imeis` (Task 2: missing IMEIs are asked for alone).
3. An Excel sheet with a title row, blank rows or the IMEI in another column (Task 5).
4. The app restarts, or the PC sleeps, while paused (Task 6).
5. A wrong API setting is saved while 3,900 devices run (Task 4: Test, Reset, and Unknown instead of Inactive).

---

## Stage 1: keep APM working (1.3.3)

### Task 1: Read the new answer

**Files:** Modify `ApmClient.cs`. Create `tests/Contracts/apm-v2.json` (invented values). Test `tests/Contracts/ApmTests.cs`.

**Interfaces:** Produces `static IReadOnlyDictionary<string, ApmResult> ApmClient.ParseMany(int httpStatus, string body, IReadOnlyList<string> imeis)` with one entry per asked IMEI. `Parse(status, body)` stays for the old layout.

- [x] **Step 1:** Make the fixture from the operator's sample: same structure, IMEI `860000000000001`, plate `TN00XX0000`, invented names and SIMs. Keep `lastData: null`, `deviceTime: "2026-12-17T11:45:28+05:30"`, `deviceDate: "2026-12-17T00:00:00Z"`.
- [x] **Step 2: Failing tests**

```csharp
var v2 = ApmClient.ParseMany(200, File.ReadAllText(fixture), ["860000000000001"])["860000000000001"];
T.True(v2.Ok, "v2 ok");
T.Equal(DateTimeOffset.Parse("2026-12-17T06:15:28Z"), v2.LatestDataAt!.Value, "v2 device time");
var two = ApmClient.ParseMany(200, """{"success":true,"devices":[{"imei":"b","found":true,"item1":{"deviceTime":"2026-12-17T06:00:00Z"}},{"imei":"a","found":false}]}""", ["a","b","c"]);
T.True(two["b"].Ok, "matched by imei");
T.True(two["a"].Ok && two["a"].LatestDataAt is null, "not found");
T.Equal("APM left this IMEI out of its answer.", two["c"].Error, "missing");
T.False(ApmClient.ParseMany(200, """{"success":false}""", ["a"])["a"].Ok, "failure reaches every imei");
T.True(ApmClient.ParseMany(200, """{"device":{"lastData":"2026-12-17T06:00:00Z"}}""", ["a"])["a"].Ok, "old layout, one imei");
```

- [x] **Step 3:** Run C#. Expected: build fails, `ParseMany` missing.
- [x] **Step 4:** Implement. Per-device parsing is the existing `Parse` body moved to `static ApmResult ParseDevice(JsonElement e, int status)`. An old-layout body answers only when one IMEI was asked.
- [x] **Step 5:** `GetAsync` sends `imeis: [imei]` as well as `imei`, plus `isFirmwareNeeded: false`, `isMCUNeeded: false`, and reads with `ParseMany`.
- [x] **Step 6:** Change `FakeApm` in `tests/smoke_test.py` to answer in the new layout. Run C# and SMOKE. Commit `fix: read the new APM API answer`.

### Task 2: Four IMEIs per request

**Files:** Modify `ApmClient.cs`, `ApmPoller.cs`. Test `ApmTests.cs`, `tests/smoke_test.py`.

**Interfaces:** Produces `Task<IReadOnlyDictionary<string, ApmResult>> ApmClient.GetManyAsync(IReadOnlyList<string> imeis, DateTimeOffset from, DateTimeOffset to, bool logs, bool details, CancellationToken ct)`. `GetAsync` calls it with one IMEI.

- [x] **Step 1: Failing tests** with a fake `HttpMessageHandler`: 4 IMEIs give one request whose `imeis` has 4 items; HTTP 500 gives 4 failed results; with a server that answers only `imei`, the other 3 each get one request of their own and all 4 results are Ok.
- [x] **Step 2:** Run C#. Expected: FAIL.
- [x] **Step 3:** Implement `GetManyAsync`. The retry of missing IMEIs happens once, inside it. Timeout stays 45 s per request.
- [x] **Step 4:** In `ApmPoller`, `due.Chunk(4)` goes through the existing `Parallel.ForEachAsync` with 4 at once. Each IMEI still gets its own reading, so one failure cannot change another. The 429/5xx pause and login-error rules act once per request.
- [x] **Step 5:** SMOKE asserts that `FakeApm` received a request with 3 IMEIs. Run C# and SMOKE. Commit `feat: check four IMEIs per APM request`.

### Task 2b: Power, GPS and battery on every check (added 17 Dec)

**Interfaces:** `ApmResult.Live` and `AppState.Live` (`DeviceInfo` from `item1`); `DeviceInfo? AppState.Latest(string imei)`, used by dashboard, reports and categories. Task 7 adds ignition, speed and vehicle status.

- [x] Failing tests, then live values saved with every check. A device's log is read again only when its data is 10+ minutes newer than the last read.

### Task 3: Release 1.3.3

- [x] **Step 1:** Set 1.3.3 in `ApmIa.csproj` and `installer/APM-IA.iss`. Run C#, PY, SMOKE, `python tests/test_installer.py`, `python tests/test_report_xlsx.py`.
- [x] **Step 2:** Build the installer. Change the version in `docs/acceptance/2026-12-tn.md` to 1.3.3 and add a row: "APM: 20 devices show the same last-data time as APM Connect".
- [x] **Step 3:** Commit `chore: release 1.3.3`.
- [ ] **Step 4 (operator):** Install on the laptop, check that APM login shows ✓ and APM statuses fill in, then run the TN test sheet on it.

**GATE 1.** APM results are right on the live API. Tasks 4-7 may be built while the 24 h test runs, but are not installed before it ends.

---

## Stage 2: new features (1.4.0)

### Task 4: Change the API by hand

**Files:** Modify `Models.cs`, `StateStore.cs`, `ApmClient.cs`, `ApmPoller.cs`, `Program.cs`, `Api.cs`, `WatchdogService.cs` (`ApmBase` uses the saved address), `wwwroot/app.js`. Test `ApmTests.cs`, `ApiTests.cs`.

**Interfaces:** Produces `record ApmApiSettings(string Url, int ImeisPerRequest = 4, string RequestJson, string DeviceList = "devices", string[] TimeFields)` in `AppState.ApmApi` (null = default from `MonitorOptions`); `static string ApmRequest.Build(string template, ...)`; `GET/POST /api/apm-api`, `POST /api/apm-api/test`.

Default request, where a string that is exactly a placeholder becomes the typed value:

```json
{"username":"{{username}}","password":"{{password}}","imeis":"{{imeis}}","imei":"{{imei}}","isLogNeeded":"{{logs}}","isFirmwareNeeded":"{{details}}","isMCUNeeded":"{{details}}","fromDate":"{{from}}","toDate":"{{to}}"}
```

- [ ] **Step 1: Failing tests:** the default builds `imeis` as an array and `isLogNeeded` as a boolean; a password containing `"` and `\` still gives valid JSON; refused: `http://` (except 127.0.0.1 in Testing), an address containing a username or query, invalid JSON, no `{{imeis}}` or `{{imei}}`, the saved password typed into the request, IMEIs per request outside 1-20; default time fields are `device.lastData`, `item1.deviceTime`, `item2.deviceDate`; a renamed list and time field are read when set.
- [ ] **Step 2:** Run C#. Expected: FAIL.
- [ ] **Step 3:** Implement by parsing the template to `JsonNode` and replacing values, never by joining text. Keep redirects off on the APM `HttpClient` (`Program.cs:35` already does this). The endpoints are not added to the `Relay.cs` allow list.
- [ ] **Step 4:** Test sends one request for an IMEI the operator types, with the unsaved settings, and returns: HTTP status, found or not, last-data time, and the field names received. It never returns the request. It changes no device.
- [ ] **Step 5:** Settings card as in the spec. When the host differs from the saved one, confirm: "Your APM username and password will be sent to HOST. Continue?"
- [ ] **Step 6:** Run C# and SMOKE. Commit `feat: APM API can be changed and tested in Settings`.

### Task 5: Upload cross-check

**Files:** Modify `Imports.cs`, `Models.cs`, `StateStore.cs`, `Api.cs`, `Reports.cs`, `wwwroot/app.js`. Test `ImportTests.cs`, `ReportTests.cs`, `tests/smoke_test.py`.

**Interfaces:** `Imports.ApplyDevicePaste` returns `Result<ImportSummary>`; `record ImportSummary(int Added, int Existing, int Repeated, IReadOnlyList<string> Invalid)`; `AppState.LastImport` is `record ImportBatch(DateTimeOffset At, string[] Added, string[] Existing)`. Both import endpoints return `imported` (unchanged), `existing`, `repeated`, `invalid`, `total`.

- [ ] **Step 1: Failing tests:** with A stored, a sheet of A, B, B, `12345` gives Added 1, Existing 1, Repeated 1, Invalid `["line 4: 12345"]`; A keeps the same status object; a sheet with a title row, a header `S.No,IMEI,Vehicle` and blank rows takes the IMEI column; no valid IMEI returns an error and changes nothing; 5,001 devices returns an error and changes nothing; an IMEI shown as `8.6E+14` is reported invalid, not guessed.
- [ ] **Step 2:** Run C#. Expected: FAIL.
- [ ] **Step 3:** Implement. The IMEI column is the one under a cell named `imei` (any case), else the first. Vehicle is the column under `vehicle`, else the next one.
- [ ] **Step 4:** Due order: never-checked devices first in `ApmSchedule.Due`, without the start-up spread once `startedAt` is older than one interval. TN rotation already puts them first; add a test that pins it.
- [ ] **Step 5:** Upload result dialog with the four counts and the first 20 invalid lines. Devices filter `last-upload`, a New badge for 24 h from `Device.AddedAt`, and `GET /api/reports/last-upload.xlsx` (IMEI, Vehicle, New or Already there, Added on, TN status, TN last data, APM status, APM last data). "Added on" also goes into the main device sheet.
- [ ] **Step 6:** SMOKE uploads a mixed sheet while running: `running` stays true, old devices keep their last-checked times, and the new one gets TN and APM readings. Run C# and SMOKE. Commit `feat: uploaded sheets are cross-checked while monitoring runs`.

### Task 6: Pause and resume

**Files:** Modify `Models.cs`, `StateStore.cs`, `MonitorService.cs`, `ApmPoller.cs`, `TnScheduler.cs`, `Categories.cs`, `WatchdogService.cs`, `Api.cs`, `wwwroot/app.js`. Test `MonitorTests.cs`, `WatchdogTests.cs`, `tests/smoke_test.py`.

**Interfaces:** `AppState.PausedAt` and `AppState.ResumedAt` (`DateTimeOffset?`); `bool IReadingSink.Checking` = running and not paused; `MonitorService.PauseAsync/ResumeAsync(ct)`; `POST /api/monitor/pause`, `/resume`; status gains `pausedAt`.

- [ ] **Step 1: Failing tests:** pause when stopped is refused; pause keeps `Running` true, so Chromes and the login monitor stay; `Checking` is false; state reloads as paused; Start and Stop clear the pause; while paused there is no `stalled`, `tn-stalled` or `apm-stalled`, but `tn-session` stays; right after a 3 h pause there is no stall alert; `paused` (severity high) appears at 60 minutes.
- [ ] **Step 2:** Run C#. Expected: FAIL.
- [ ] **Step 3:** Implement. `ApmPoller`, `TnScheduler.SlotLoop` (only the `RunOneAsync` line) and `CategoryService` test `Checking`; everything else keeps testing `Running`. The idle repair every 4 minutes goes on, so a logout during a pause is seen. Stall alerts count from the later of `runningSince` and `ResumedAt`. The sleep guard stays on.
- [ ] **Step 4:** Buttons and yellow bar as in the spec, with "Paused for 12 min. Chromes stay logged in." Error-rate, outage and category alerts keep their last state while paused.
- [ ] **Step 5:** SMOKE: pause, wait for checks in progress, no new readings for 5 s, restart, still paused, resume, new readings within 15 s. Run C#, PY and SMOKE. Commit `feat: pause and resume without closing Chrome`.

### Task 7: Show the new details

*Built 17 Dec, before Tasks 4-6, at the operator's request. As built: live values are extra fields on `DeviceInfo`, not a new record; "All fields" lists every field, including those shown above.*

**Files:** Create `ApmDetails.cs`. Modify `Models.cs`, `StateStore.cs`, `ApmClient.cs`, `ApmPoller.cs`, `Api.cs`, `Reports.cs`, `wwwroot/app.js`, `wwwroot/styles.css`. Test `ApmTests.cs`, `ApiTests.cs`, `ReportTests.cs`, `RelayTests.cs`.

**Interfaces:** `record ApmLive(DateTimeOffset At, double? MainVolts, double? BatteryVolts, int? Csq, bool? GpsFix, bool? Ignition, double? Speed, string? VehicleStatus)` in `AppState.Live`; `ApmResult` gains `ApmLive? Live` and `string? Json` (this device's part); `ApmDetails.SaveAsync/ReadAsync/Delete(imei)` on `data/apm-details/<imei>.json`; `GET /api/devices/{imei}/apm`, `POST /api/devices/{imei}/apm/refresh`.

- [x] **Step 1: Failing tests:** the fixture gives Live 12.7 V, 4.1 V, CSQ 31, GPS fixed, ignition off, "Stopped"; `noOfSatellites: 0` leaves B3 unchanged; details older than 24 h are due, newer are not; a path with anything but 15 digits is refused; the relay refuses `/api/devices/860000000000001/apm`; the Excel report and diagnostics ZIP contain neither the fixture's owner name nor mobile; removing a device and "Clear data" delete its file.
- [x] **Step 2:** Run C#. Expected: FAIL.
- [x] **Step 3:** Implement. Batches ask for details only when one of their devices is due. Files are written to a temp name and moved.
- [x] **Step 4:** Device window groups as in the spec. All fields: every value not shown above, flattened as `item2.runningHours`, empty ones hidden behind "Show empty". Text goes through `esc`. Times without an offset are UTC and shown in IST; `0001-01-01` shows as empty.
- [x] **Step 5:** Health chips use Live when it is newer than the last packet. New downloaded sheet "Device details": IMEI, Plate, Chassis, Serial, Firmware, Firmware last seen, MCU, SIM 1-3 number, ICCID and operator, Distributor, Sub-distributor, Dealer, RTO, Purchase date, Added on, Details read at.
- [x] **Step 6:** Open the device window in a browser at desktop and 375 px width with the fixture. Run C#, SMOKE and `python tests/test_report_xlsx.py`. Commit `feat: show the full APM details of a device`.

### Task 8: Review and release 1.4.0

- [ ] **Step 1:** One fresh review of the whole change against the spec and the Review Focus list. Fix what matters, each with a test that failed first.
- [ ] **Step 2:** Set 1.4.0. In `2026-12-16-multi-state.md`, move its releases to 1.5.0, 1.6.0 and 1.7.0. Update both READMEs. Run every suite and build the installer. Commit.
- [ ] **Step 3 (operator):** Back up `data`, install, then: upload a mixed sheet while running; pause 10 min and resume with no CAPTCHA needed unless TN itself logged out; press Test in APM API; compare 5 device windows with APM Connect.

**GATE 2.** All four pass. Then Maharashtra and Odisha continue from the multi-state plan.
