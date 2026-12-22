# Multi-state Inactive Checking Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Check Tamil Nadu, Maharashtra and Odisha devices 24/7 in one app, 10 Chromes per state, switched on one state at a time after TN is proven.

**Architecture:** Each device carries a state, and each state owns a fixed block of Chrome slots. `Server.Tn` keeps its name but means "this device's state server", so detection, evidence and reports are reused. Each new state adds one table row and one Python check that prints the same JSON as `tn_check.py`.

**Tech Stack:** .NET 10, Python 3.14 + Playwright over CDP, vanilla JS dashboard, Inno Setup. No new packages.

**Spec:** `docs/superpowers/specs/2026-12-16-multi-state-design.md`

## Global Constraints

- **Stop at every gate.** Gates A to D need the operator's go-ahead. No task after a gate starts before it.
- Slots and ports: TN 0-14 (9323-9337), MH 15-24 (9338-9347), OD 25-34 (9348-9357). At most 30 Chromes across all states.
- With only TN on, checks, alerts, dashboard and reports are the same as 1.3.2.
- A logged-out, blank, changed or unreadable page gives Unknown, never Inactive and never "not found".
- The CAPTCHA is always typed by the operator. Never reload or refill a login form that already holds the right values.
- Credentials travel only in a child process's environment. Never in arguments, logs, API answers or test files.
- Saved real pages are cleaned of IMEIs, names, phones, addresses and vehicle numbers before they enter the repo.
- Old `state.json`, events and loops must load unchanged: every new field has a default meaning TN.
- Commits stay local on a feature branch; no push without the operator's OK.

Test commands used below:
- **C#:** `dotnet run --project tests/Contracts -c Release` → `ALL PASSED`
- **PY:** `python tests/test_workers.py` → `PY OK`
- **SMOKE:** `python tests/smoke_test.py` → every line passes (after Task 1)

## Review Focus

1. A state logs out while the others work: its devices go Unknown/unchanged, the others keep checking, and the alert names the right state. (Tasks 4, 6)
2. Upgrading a running TN laptop: 3,921 devices, history and Chrome logins are all still there. (Tasks 3, 4)
3. One state stops giving results while another is healthy: the healthy one must not hide the alert. (Task 6)
4. A portal changes its page or shows its time in a new format: Unknown, never Inactive. (Tasks 11, 14)
5. A state is switched off while it still has devices: no false alerts, no checks, devices kept. (Tasks 4, 6)

---

# Stage 1: prove TN (do this now)

### Task 1: Repair the smoke test

It has failed at `summary: TN went offline = 1` since before 1.3.2, so nothing after that line runs. The later stages need it.

**Files:** Modify `tests/smoke_test.py:190` or `Reports.cs`, whichever is wrong.

- [x] **Step 1:** Run SMOKE. Expected: FAIL at `summary: TN went offline = 1`.
- [x] **Step 2:** Find the cause with superpowers:systematic-debugging. The line expects a row labelled `TN went offline`; `Reports.cs:81` now writes `Went offline in period` with separate TN and APM columns. Confirm this in the generated sheet before changing anything.
- [x] **Step 3:** If confirmed, check the current layout instead: the `Went offline in period` row has `1` in the TN column. If the number itself is wrong, fix `Reports.cs`.
- [x] **Step 4:** Run SMOKE. Expected: all lines pass. Fix any later failure the same way.
- [x] **Step 5:** Commit `test: smoke test follows the current report layout`.

### Task 2: TN acceptance on the laptop (operator + builder)

**Files:** Create `docs/acceptance/2026-12-tn.md` (results only, no IMEIs or logins).

- [ ] **Step 1:** Record the laptop's memory and CPU threads:

```powershell
$c = Get-CimInstance Win32_ComputerSystem; "{0:N0} GB RAM, {1} CPU threads" -f ($c.TotalPhysicalMemory/1GB), $c.NumberOfLogicalProcessors
```

- [ ] **Step 2:** Install 1.3.2 with "Keep this PC awake" ticked. Start, and log in to all 10 Chromes.
- [ ] **Step 3:** Run the table below. Every line must pass.

| Test | Pass |
|---|---|
| Lid closed, charger in, 20 min | Readings continue with no gap over 5 min |
| Screen off for 30 min | Same |
| Log one worker out by hand | CAPTCHA alert within 5 min; username and password filled |
| Log that worker back in | It checks again within 1 min, without Stop/Start |
| Force sleep for 10 min, then wake | All logged-in workers check again within 3 min |
| 24 h untouched except CAPTCHAs | No Stop/Start needed; no `stalled` alert; no server restart |
| 20 devices compared with the TN site | 20 of 20 have the same last-data time |

- [ ] **Step 4:** From the 24 h diagnostics record: checks per minute, TN session length, Chrome restarts, peak memory and CPU.
- [ ] **Step 5:** Commit the acceptance file.

**GATE A.** All lines pass, and the operator has chosen the PC for 30 Chromes using the memory table in the spec. If a line fails, fix TN first.

---

# Stage 2: shared base, still TN only

### Task 3: State table and settings

**Files:** Create `States.cs`, `workers/portals.py`, `tests/Contracts/StateTests.cs`. Modify `Models.cs`, `Api.cs` (`ValidateSettings`, settings save), `TnScheduler.cs`, `WatchdogService.cs` (the `Workers.Count` calls), `workers/ia_config.py`, `tests/Contracts/{ApiTests,Program}.cs`, `tests/test_workers.py`.

**Interfaces (produces):**

```csharp
public sealed record StatePortal(string Key, string Name, string PortalId, string Url, string CheckScript, int FirstSlot, int MaxChromes);
public static class States
{
    public const int MaxTotal = 30;
    public static readonly StatePortal[] All;                       // TN, MH, OD: values from the spec
    public static StatePortal? Find(string? key);                   // null or "" = TN; unknown = null
    public static StatePortal OfSlot(int slot);
    public static int Count(MonitorSettings s, StatePortal p);      // TN = WorkerCount; others = StateChromes, default 0
    public static int[] Slots(MonitorSettings s, StatePortal p);
    public static int[] ActiveSlots(MonitorSettings s);
    public static bool AlertsOn(MonitorSettings s, string key);     // TN always true
    public static bool Ready(StatePortal p, string workersDir);     // its check script exists
    public static string WorkerName(int slot);                      // "worker 3" for TN, "Maharashtra worker 3" otherwise
}
// Workers.Max becomes 35 (array size only); Workers.Count is removed.
// MonitorSettings gains, at the end:
//   Dictionary<string,int>? StateChromes = null, string[]? AlertStates = null, int MaxChecksAtOnce = 15
```

```python
# portals.py
PORTALS = {"TN": Portal(...), "MH": Portal(...), "OD": Portal(...)}   # NamedTuple: key, portal_id, host, url, first_slot, max_chromes
def portal_of_slot(slot: int) -> Portal
def slots_from_env() -> list[int]     # APM_IA_WORKER_SLOTS="0,1,15"; missing or bad = range(10)
# ia_config: MAX_WORKERS = 35; WORKER_PORTS = 9323..9357
```

- [ ] **Step 1: Failing tests.** C# `StateTests`:

```csharp
T.Equal("TN", States.OfSlot(14).Key, "slot 14"); T.Equal("MH", States.OfSlot(15).Key, "slot 15"); T.Equal("OD", States.OfSlot(34).Key, "slot 34");
var old = JsonSerializer.Deserialize<MonitorSettings>("{\"workerCount\":12}", StateStore.Json)!;
T.Equal("0,1,2,3,4,5,6,7,8,9,10,11", string.Join(",", States.ActiveSlots(old)), "old settings: TN only, same slots");
T.True(Api.ValidateSettings(new(WorkerCount: 10, StateChromes: new() { ["MH"] = 10, ["OD"] = 10 }), false) is null, "30 allowed");
T.NotNull(Api.ValidateSettings(new(WorkerCount: 11, StateChromes: new() { ["MH"] = 10, ["OD"] = 10 }), false), "31 refused");
T.NotNull(Api.ValidateSettings(new(WorkerCount: 16), false), "TN over 15 refused");
T.NotNull(Api.ValidateSettings(new(StateChromes: new() { ["XX"] = 1 }), false), "unknown state refused");
T.NotNull(Api.ValidateSettings(new(WorkerCount: 0), false), "no Chromes at all refused");
T.True(Api.ValidateSettings(new(WorkerCount: 0, StateChromes: new() { ["MH"] = 10 }), false) is null, "second PC without TN");
T.Equal("worker 3", States.WorkerName(2), "TN wording unchanged"); T.Equal("Maharashtra worker 1", States.WorkerName(15), "MH name");
```

Python: `portal_of_slot(15).key == "MH"`, `WORKER_PORTS[15] == 9338`, `WORKER_PORTS[34] == 9357`, and the regex-read rows of `States.cs` equal `PORTALS` (key, portal id, url, first slot, max).

- [ ] **Step 2:** Run C# and PY. Expected: build error for `States`; `ModuleNotFoundError: portals`.
- [ ] **Step 3:** Implement. `MaxChecksAtOnce` must be 1-30. Replace every `Workers.Count` call with `States.Count` for TN or `States.ActiveSlots`. Error texts: `"At most 30 Chromes in total (now {n})."`, `"{Name} Chromes must be 0-{max}."`, `"Turn on at least one Chrome."` Saving settings also refuses a state that is not `Ready`: `"{Name} is not in this version yet."` (not checked in the Testing environment).
- [ ] **Step 4:** Update the old assertions that fix the limit at 15 (`ApiTests.cs:32-36`, `test_workers.py:12-13` and the slot-16 rejection at `:237-240`, which becomes slot 36). Run C# and PY. Expected: both pass.
- [ ] **Step 5:** Commit `feat: state table with Chrome slots per state; only TN is on`.

### Task 4: Devices, queue and scheduler by state

**Files:** Modify `Models.cs` (`Device`), `Imports.cs`, `TnQueue.cs`, `TnScheduler.cs`, `TnRunner.cs`, `MonitorService.cs`, `ApmPoller.cs`, `WatchdogService.cs` and `Api.cs` (users of `TnSessionError`, import), tests `{ImportTests,TnQueueTests,MonitorTests,StoreTests}.cs`.

**Interfaces:**
- Consumes: `States.*`.
- Produces: `Device(string Imei, string Vehicle, DateTimeOffset AddedAt, string State = "TN")`; `ImportResult(int Added, int Skipped)`; `Imports.ApplyDevicePaste(AppState s, string text, string state = "TN") -> Result<ImportResult>`; `TnQueue.Take(..., TimeSpan minRecheck, Func<string,bool>? mine = null)` where `mine` limits pending requests; `MonitorService.SessionErrors` (one entry per state, replaces `TnSessionError`); `TnScheduler.SessionMessage(StatePortal p, IEnumerable<int> slots)`; `Imports.MaxDevicesPerState = 5000`; `TnScheduler.AliveSlots(long[] ticks, bool[] busy, Func<int,bool> broken, DateTimeOffset now, IEnumerable<int>? slots = null)`.

- [ ] **Step 1: Failing tests.**
  - Store: a `state.json` device without `state` loads as `TN`.
  - Import: into `MH` stores `State == "MH"`; 5,000 TN devices do not stop an MH import, and the 5,001st MH device is refused; an IMEI already in TN gives `Skipped == 1` and stays TN; importing into a state with 0 Chromes is refused with `"Turn on Maharashtra in Settings first."`
  - Queue: with `mine: i => i == "B"`, a pending confirm for `A` is not taken and is still in `Pending()` afterwards.
  - Scheduler: with TN device A and MH device B, slot 0 only ever checks A and slot 15 only B; a TN no-data pop-up uses a TN canary, never an Active MH device; when all MH slots are broken, slot 0 still checks A.
  - Scheduler: with `MaxChecksAtOnce: 1` and a blocked check on slot 0, slot 1 starts nothing until it is released.
  - `SessionMessage(States.Find("MH")!, [15])` equals `"Maharashtra logged out on worker 1 — open Chrome login and type the CAPTCHA"`; the TN text is unchanged. Logging slot 15 out sets `SessionErrors["MH"]` and leaves TN's empty.
  - APM poller: devices of a state with 0 Chromes are not polled.
- [ ] **Step 2:** Run C#. Expected: FAIL (missing members, then assertions).
- [ ] **Step 3:** Implement.
  - `SlotLoop` skips slots not in `States.ActiveSlots`. `RunOneAsync` passes only its state's IMEIs, `mine`, and the alive count of its state.
  - Canary lookup filters by the device's state.
  - Check limit: a running-check counter compared with the setting before `Take`; wait 500 ms when full. Canary and keep-alive do not count. `// ponytail: first come first served; weight per state if one is starved`.
  - `ResetTabAsync` uses `States.OfSlot(slot).Url` and its host instead of the TN literals.
  - `TnRunner`: TN keeps `options.TnWorkerScript`; other states use `CheckScript` in the same folder.
- [ ] **Step 4:** Run C#, then SMOKE. Expected: both pass.
- [ ] **Step 5:** Commit `feat: each device has a state and is checked only by that state's Chromes`.

### Task 5: Chrome launch, login and recovery by state

**Files:** Create `workers/check_base.py`. Modify `workers/{launch_worker_browsers,worker_recovery,stop_worker_browsers,launch_login_browser,tn_state,tn_keepalive,tn_check}.py`, `WatchdogService.cs`, `Api.cs` (`/api/portals/login`), `tests/test_workers.py`, `tests/Contracts/WatchdogTests.cs`.

**Interfaces:**
- Consumes: `portal_of_slot`, `slots_from_env`, `States.ActiveSlots`.
- Produces: `Portal` gains `login_form: str` and `logged_in: str` (selectors or text; MH and OD stay empty until Tasks 10 and 13); `page_state(page, portal=PORTALS["TN"], timeout=None) -> "in"|"login"|"dead"|"unknown"`; `check_base.py` with `build_result`, `portal_page(context, portal, listed)` and `listed_tabs(slot)` moved from `tn_check.py`, plus `main(run, argv) -> int`; `is_portal_tab(url, portal) -> bool`; `credentials_for(portal) -> tuple[str,str] | None`; `WatchdogService.WorkersChanged(int[] before, int[] after)`.

- [ ] **Step 1: Failing tests** with the existing fake-page helpers:
  - A made-up test portal: its login marker → `login`; its logged-in marker → `in`; blank → `dead`; a hanging read → `unknown`. A portal with empty markers → always `unknown`, so it is never reloaded.
  - `portal_page` for a hung MH tab raises an error starting with `frozen tab`, the text the scheduler repairs on.
  - While the MH monitor is stuck on a hung page, the TN monitor still fills TN and writes its status.
  - With TN and MH logins in the environment, an MH page is filled only with the MH values. With no MH login saved, nothing is typed.
  - A form already holding the right username and password is not touched, whatever the state.
  - `SlotsLoggedInAgain("{\"workers\":{\"16\":true,\"1\":false}}", [0, 15])` returns `[15]`.
  - Changing Chromes from `[0..9]` to `[0..9, 15..24]` closes nothing; the reverse closes 15-24 only.
- [ ] **Step 2:** Run PY and C#. Expected: FAIL.
- [ ] **Step 3:** Implement.
  - The server passes `APM_IA_WORKER_SLOTS` (comma-separated) instead of `APM_IA_PORTAL_WORKERS`. The slot alone decides the portal, so `--portal` is removed (and from `test_workers.py:235-242`).
  - One monitor process per state that is on: `launch_login_browser.py <portal id>`, with only its own slots and login in its environment, its own `autofill_<KEY>.lock` and `login_status_<KEY>.json` (TN keeps today's file names). The watchdog starts, restarts and stops each separately.
  - The orphan check also matches `mh_check` and `od_check`.
  - `worker_status` keys stay `slot + 1`.
  - The watchdog probes each active state's address; `RestartDue` uses the answer for that slot's own state. The `network` alert still needs every address to fail.
  - Update the ranges in `ClearSessionIfLoggedInAsync` from "beyond count" to "not in ActiveSlots".
- [ ] **Step 4:** Run PY, C#, SMOKE. Expected: all pass.
- [ ] **Step 5:** Start the app on this PC with 2 TN Chromes. Expected: both open TN, usernames are filled, the CAPTCHA is left alone.
- [ ] **Step 6:** Commit `feat: each state has its own Chromes, login monitor and recovery`.

### Task 6: Health, passes and test mode by state

**Files:** Modify `MonitorService.cs`, `WatchdogService.cs` (`Health`, `ReadingStats`), `Categories.cs` (`CategoryLoop`), `Models.cs` (`MonitorEvent`), `Api.cs` (`/api/status`), tests `{WatchdogTests,MonitorTests,TnPassTests,StoreTests}.cs`.

**Interfaces (produces):** `MonitorEvent(..., string State = "TN")`; `CategoryLoop` gains `string State = "TN"`; `MonitorService.LastUsefulAt(string state) -> DateTimeOffset?`; `MonitorService.PassesOf(string state) -> TnPasses`; `ReadingStats.Add(at, server, error, string state = "TN")` and `Counts`, `First` and `TopErrors` gain `string? state = null`; `TnPasses.MinutesLeft(..., string state = "TN")`; `CategoryChange` gains `string State = "TN"`; `Health.StateAlerts(StatePortal p, int devices, int chromes, DateTimeOffset? lastUseful, DateTimeOffset? runningSince, int total, int errors, bool alerting, DateTimeOffset now) -> IReadOnlyList<HealthAlert>`.

- [ ] **Step 1: Failing tests.**
  - TN useful 1 min ago, MH useful 20 min ago → one alert `mh-stalled`, no `tn-stalled`.
  - MH off (0 Chromes) with 50 devices → no MH alert.
  - MH 10 of 20 checks failed, TN 0 of 200 → `mh-errors` only.
  - TN already logged out, then MH logs out → a new `mh-session` alert is raised and logged while `tn-session` stays.
  - 100 MH checks do not change TN's minutes left or its failure reasons.
  - TN alone → alert categories and wording exactly as before (`tn-stalled`, `tn-errors`, `tn-outage`).
  - MH alerts off: a confirmed MH Inactive changes the device's status but records no event and raises no `EventRaised`. After switching alerts on, the old change is not raised late; the next change is.
  - A TN pass finishing writes a loop with only TN devices and `State == "TN"`, even while MH is logged out.
- [ ] **Step 2:** Run C#. Expected: FAIL.
- [ ] **Step 3:** Implement. Test mode holds back device events only; logout, stall and error alerts still show and sound. `TnOutage` runs per state with that state's devices. An APM event of a test-mode device is also held back. `/api/status` adds `states: [{ key, name, devices, counts, workers: { alive, configured }, session: { ok, error }, pass, alertsOn }]` for states that are on; existing fields keep their TN values.
- [ ] **Step 4:** Run C#, SMOKE. Expected: both pass.
- [ ] **Step 5:** Commit `feat: stalls, error rates, passes and test mode are tracked per state`.

### Task 7: Dashboard, settings and copying logins

**Files:** Modify `wwwroot/{app.js,styles.css}`, `Api.cs`, `MonitorOptions.cs`, `CredentialVault.cs`, `DesktopProgram.cs`, tests `{ApiTests,StoreTests}.cs`.

**Interfaces (produces):**
- `GET /api/devices?state=MH`, `GET /api/events?state=MH`; unknown state → 400.
- `POST /api/devices/import` and `/import-xlsx` accept `state`, return `{ imported, skipped }`.
- `POST /api/credentials/import-dims` → `{ copied: ["Maharashtra"], alreadySaved: [...], missing: [...] }`.
- `MonitorOptions.ApmDimsDirectories`: `D:\APM-DIMS`, then `%LOCALAPPDATA%\Programs\APM-DIMS`; the first one holding `data\credentials.dpapi` is used.
- `CredentialVault.ReadFileAsync(string path, ct)`.
- `app.js`: `say(text, state)` replaces the whole word `TN` with the state's key; used wherever a device's or event's text is shown.

- [ ] **Step 1: Failing tests** with a temporary vault file holding made-up logins:
  - Import copies only `mh-vahan-shakti` and `odisha-vltd`; a saved MH login is not overwritten; TN and APM are never touched.
  - No username or password appears in the answer or the issue log.
  - No file → 400 `"APM-DIMS was not found on this PC. Type the login instead."` A file from another Windows user → 400 `"These logins were saved by another Windows user. Type the login instead."`
  - The remote viewer is refused on the new address (`RelayRules.Allowed` is false).
  - `/api/devices?state=MH` returns only MH devices.
- [ ] **Step 2:** Run C#. Expected: FAIL.
- [ ] **Step 3:** Implement. Settings: Chromes per state (0 = off), "Alerts on" per state, "Checks at the same time (1-30)", MH and OD login rows, and "Copy logins from APM-DIMS". Dashboard: one tile row per state that is on. State filter, import choice and tags show only when more than one state is on. The logout banner, tray message and tab title name the state, from `states[].session`.
- [ ] **Step 4:** Run C#, SMOKE. Expected: both pass.
- [ ] **Step 5:** Open the dashboard in the Testing environment with TN only, then with MH set to 1 and the fake checker. Expected: TN only looks like 1.3.2; with MH on, the MH row, filter and tags appear; no console errors.
- [ ] **Step 6:** Commit `feat: state rows, filters and settings; copy logins from APM-DIMS`.

### Task 8: One report per state

**Files:** Modify `Reports.cs`, `Api.cs` (`Workbook`, `logs.zip`), `workers/report_xlsx.py`, `wwwroot/app.js`, tests `{ReportTests.cs,test_report_xlsx.py}`.

**Interfaces (produces):** `GET /api/reports/{summary,categories}.xlsx?state=MH` and `logs.zip?state=MH`, default TN; `Reports.ForState(AppState s, string state) -> AppState` (devices, status, info and categories of that state); the JSON given to `report_xlsx.py` gains `"state": "MH"`.

- [ ] **Step 1: Failing tests.** With one TN and one MH device, each with an event: the MH report has only the MH device, event, category changes and loops, also for a device removed since; its cells say `MH not receiving`, never `TN`, and keep the same fill colour as TN's; the TN report is cell-for-cell the same as before the change; the MH file is named `apm-ia-summary-MH_...xlsx`, TN's name is unchanged.
- [ ] **Step 2:** Run C# and `python tests/test_report_xlsx.py`. Expected: FAIL.
- [ ] **Step 3:** Implement. `report_xlsx.py` chooses colours from the original text and swaps the whole word `TN` for the state key only as it writes the cell. Vehicle and IMEI columns are never swapped.
- [ ] **Step 4:** Run C#, `test_report_xlsx.py`, SMOKE. Expected: all pass.
- [ ] **Step 5:** Commit `feat: reports per state`.

### Task 9: Release 1.4.0 and repeat the TN test

- [ ] **Step 1:** Set 1.4.0 in `ApmIa.csproj` and `installer/APM-IA.iss`. Update `README.md` and `installer/README-Installed.txt`.
- [ ] **Step 2:** Run C#, PY, SMOKE, `test_installer.py`, `test_report_xlsx.py`. Expected: all pass. One independent review of the whole branch; fix Critical and Important findings.
- [ ] **Step 3:** Back up the laptop's `data` folder. Build with `installer\build.ps1` and install over 1.3.2. Expected: same device count, history kept, all TN Chromes still logged in.
- [ ] **Step 4:** Repeat the Task 2 table on 1.4.0 with TN only. Checks per minute must be within 10% of Stage 1.

**GATE B.** 1.4.0 passes with TN only. Go back to 1.3.2 and the backup if it does not.

---

# Stage 3: Maharashtra

### Task 10: Confirm the real Maharashtra pages

APM-DIMS got no clear status from 138 of 1,034 checks, and the reason is unknown. This task finds it before code is written.

**Files:** Create `docs/portals/maharashtra.md`, `tests/fixtures/mh_{login,device,blank_packet,not_found,expired}.html` (cleaned).

- [ ] **Step 1:** Open one MH Chrome by hand (`python workers/launch_worker_browsers.py --slot 16`). The operator logs in.
- [ ] **Step 2:** Record, from the live pages and without changing anything on the portal: the marker of a logged-in page; the marker of a logged-out one; what an unknown IMEI shows; every wording of "Last packet Received", and whether it rounds down or to the nearest unit (compare with APM's exact time for 5 devices); whether "Raw Packets" shows an exact time; how long a login lasts; whether 10 logins on one account stay logged in together.
- [ ] **Step 3:** Open 10 IMEIs whose APM-DIMS status was unclear and write down what each page shows.
- [ ] **Step 4:** Save the cleaned pages. Check: no 15-digit number other than `000000000000001`, and no 10-digit phone number.
- [ ] **Step 5:** Commit. If 10 logins on one account log each other out, stop and tell the operator: that state needs more accounts or fewer Chromes.

### Task 11: `mh_check.py`

**Files:** Create `workers/mh_check.py`, `tests/test_mh.py`. Modify `workers/portals.py` (MH markers), `workers/launch_login_browser.py` (only if MH needs another username field).

**Interfaces:**
- Consumes `check_base` (Task 5).
- Produces `mh_check.py`: `packet_time(text: str, now: datetime) -> str | None` in `dd-MM-yy HH:mm:ss` IST, the format C# already reads. It returns the latest time the wording allows. The values below assume rounding down; if Task 10 finds rounding to the nearest unit, half a unit is added and the expected values change with it.

- [ ] **Step 1: Failing tests.**

```python
now = datetime(2026, 12, 20, 12, 0, 0, tzinfo=IST)
assert packet_time("Last packet Received 5 minute(s) ago", now) == "20-12-26 11:55:00"
assert packet_time("Last packet Received 2 hour(s) ago", now) == "20-12-26 10:00:00"
assert packet_time("Last packet Received 3 day(s) ago", now) == "17-12-26 12:00:00"
for t in ("Last packet Received", "", "Last packet Received 5 fortnight(s) ago"):
    assert packet_time(t, now) is None
```

  Against the saved pages in a local headless Chrome: device → `ok` with a time; blank packet → `ok`, no time; unknown IMEI → `notFound` only when Task 10's marker is there; login page → `notAuthenticated`, and the typed CAPTCHA is still in the box; expired → not `ok`; a page for a **different** IMEI → `error`, never a time.
- [ ] **Step 2:** Run `python tests/test_mh.py`. Expected: FAIL.
- [ ] **Step 3:** Implement the steps from the spec with Task 10's markers. Wait for the searched IMEI to appear on the details page, then up to 15 s for the packet line; no fixed sleeps. If Task 10 found an exact packet time, use it and keep the "ago" text as the fallback.
- [ ] **Step 4:** Run `test_mh.py`, PY, C#. Expected: all pass.
- [ ] **Step 5:** Commit `feat: Maharashtra device check`.

### Task 12: Maharashtra in test mode, then live

**Files:** Create `docs/acceptance/2026-12-mh.md`.

- [ ] **Step 0:** Release 1.5.0 as in Task 9 Steps 1-3 and install it. TN keeps running as before.

- [ ] **Step 1:** Import the 20 test IMEIs. Set MH to 2 Chromes, alerts off. Compare with the portal. Pass: 20 of 20 have the right status, and times differ by no more than one unit of what the portal shows.
- [ ] **Step 2:** Set MH to 10 Chromes and import all MH devices. Run 24 h. Pass: fewer than 5% Unknown, TN still passes its Task 2 table, memory stays under 90%.
- [ ] **Step 3:** Log every MH Chrome out. Pass: an MH logout alert appears and sounds even with device alerts off, no MH device turns Inactive, TN keeps checking.
- [ ] **Step 4:** Record and commit the results.

**GATE C.** The operator turns Maharashtra alerts on.

---

# Stage 4: Odisha

### Task 13: Confirm the real Odisha pages

**Files:** Create `docs/portals/odisha.md`, `tests/fixtures/od_{login,list,tracking,not_found,expired}.html` (cleaned).

- [ ] **Step 1:** Do Task 10's Steps 1, 2, 4 and 5 for Odisha. Record as well: how to pick the IMEI search type (APM-DIMS used `#react-select-9-input`, a generated id that may change), whether Live Tracking opens a new tab, the exact "Device Time" format, and its time zone, by comparing with APM's time for a device that is sending now.
- [ ] **Step 2:** Commit.

### Task 14: `od_check.py`

**Files:** Create `workers/od_check.py`, `tests/test_od.py`. Modify `workers/portals.py` (OD markers).

**Interfaces:** Consumes `check_base`. Produces `device_time(text: str) -> str | None` in `dd-MM-yy HH:mm:ss` IST.

- [ ] **Step 1: Failing tests.** `device_time` reads the format found in Task 13 and returns `None` for blank, `N/A` and any other format. Against the saved pages: the same six cases as Task 11, plus: the portal label says "Active" but Device Time is missing → no time, so Unknown; the Live Tracking tab is closed after every check, also after an error.
- [ ] **Step 2:** Run `python tests/test_od.py`. Expected: FAIL.
- [ ] **Step 3:** Implement the steps from the spec with Task 13's markers. Choose the search type by its visible label, not the generated id. Never click any other Action entry.
- [ ] **Step 4:** Run `test_od.py`, PY, C#. Expected: all pass.
- [ ] **Step 5:** Commit `feat: Odisha device check`.

### Task 15: Odisha live, then all 30 Chromes

**Files:** Create `docs/acceptance/2026-12-od.md`.

- [ ] **Step 1:** Release 1.6.0, then repeat Task 12 Steps 1-4 for Odisha, with TN and MH running.

**GATE D.** The operator turns Odisha alerts on.

- [ ] **Step 2:** Run TN 10 + MH 10 + OD 10 for 24 h. Pass: all three states give results the whole time, memory stays under 90%, and no state is without a useful result for 15 min unless it is logged out.
- [ ] **Step 3:** Raise "Checks at the same time" from 15 in steps of 5 while CPU stays under 85%. Keep the best value and record each state's checks per minute and round time.
- [ ] **Step 4:** Commit the results and give them to the operator.

---

## Adding another state later

One row in `States.cs` and `portals.py`, then the same three tasks: confirm its pages, write `<state>_check.py`, test mode then live. Ladakh uses the same portal software as Odisha, so it may share `od_check.py`. Above 30 Chromes it needs a second PC.
