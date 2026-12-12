# APM Inactive Automation Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A new local Windows app, at `D:\APM-INACTIVE-AUTOMATION`, that monitors uploaded IMEIs on TN and APM Connect until the operator stops it. It records every active ↔ inactive change with APM log evidence and a likely reason, and exports a daily/custom-range Excel summary and a ZIP of logs per IMEI.

**Architecture:** An ASP.NET minimal API (localhost:5188) hosts these parts:
- **ApmPoller:** checks every device through the APM API every 5 minutes.
- **TnScheduler:** feeds a priority queue to 10 Chrome workers (CDP 9323–9332). Each worker runs a Python Playwright TN check.
- **MonitorService:** turns readings into confirmed transitions, collects evidence and writes events.

Pure, separately tested classes hold the rules: status classification, transition detection, reasons, queue and reports. State lives in `data\state.json`. History is append-only JSONL.

**Tech Stack:**
- C# / .NET 10 minimal API
- Vanilla JS/HTML/CSS
- Python 3 + Playwright (attached over CDP to Google Chrome)
- System.IO.Compression
- Windows DPAPI
- Optional WebView2 desktop shell

**Spec:** `docs/superpowers/specs/2026-12-12-apm-inactive-automation-design.md`. Read it before any task.

**Source to copy from (read-only):** `D:\APM-DIMS`. Never modify anything under `D:\APM-DIMS`.

## Global Constraints

- Root `D:\APM-INACTIVE-AUTOMATION`, C# namespace `ApmIa`, main project `ApmIa.csproj` (`Microsoft.NET.Sdk.Web`, `net10.0`, `Nullable` enable, `TreatWarningsAsErrors` true).
- No NuGet packages, except `Microsoft.Web.WebView2` 1.0.2903.40 in `ApmIa.Desktop.csproj`.
- Listen on `IPAddress.Loopback:5188` only. In the `Testing` environment only, use port `APM_IA_TEST_PORT` (1024–65535).
- Chrome worker slot `n` (0–9) uses CDP port `9323 + n`. There are 10 workers.
- Env var prefix `APM_IA_` everywhere APM-DIMS used `APM_DIMS_`.
- Store all times as UTC ISO-8601 and display them in IST (`Asia/Kolkata`). Parse TN `Date & Time` (`dd-MM-yy HH:mm:ss`, also `dd-MM-yyyy`) as IST (+05:30). A "day" is an IST calendar day.
- Defaults:

  | Setting | Value |
  |---|---|
  | TN cut-off | 2 h |
  | APM cut-off | 2 h |
  | APM poll interval | 300 s |
  | TN minimum re-check | 300 s |
  | Confirm delay | 120 s |
  | Worker trusted window | 10 min |
  | Keep-alive idle | 4 min |
  | Stalled loop | 10 min |
  | APM parallel requests | 4 |
  | Gap after each TN search | 5 s |
  | GSM weak below | 10 |
  | Battery low below | 3.6 V |
  | Max devices | 5,000 |

- An `Unknown` reading never causes a transition.
- Data layout exactly as spec §6:
  - `data\state.json`
  - `data\events\yyyy-MM-dd.jsonl`
  - `data\readings\yyyy-MM-dd.jsonl`
  - `data\logs\yyyy-MM-dd\<IMEI>\<eventId>.json`
  - `data\watchdog\watchdog.jsonl`
  - `data\profiles\`
  - `data\credentials.dpapi`
- Never put `data\profiles\` or `credentials.dpapi` into an export, log or API response.
- Start external processes with `ProcessStartInfo.ArgumentList`, never a shell string. Pass credentials only through the child's environment.
- Copy the security middleware from `D:\APM-DIMS\Program.cs:72-108` (Host/Origin checks, `X-APM-Request: local` on writes, CSP, the error envelope).
- C# tests are console programs that throw on failure: `tests/Contracts`. Run them with `dotnet run --project tests/Contracts`. They print `ALL PASSED`. Python tests: `python -B tests/test_workers.py`.
- Commits go to a new local git repo in `D:\APM-INACTIVE-AUTOMATION`. Never push.

## Review Focus

1. **Only one Chrome worker alive.** A P0 confirmation can never run on a "different" worker. Expected: when only one slot is alive, the avoid-slot rule is lifted. The canary trust rule still prevents false events. *Test in Task 7.*
2. **TN shows a future timestamp** (wrong device clock). Expected: `Unknown`, not `Active`. *Test in Task 3.*
3. **App restarts while a device is "suspected inactive".** Expected: after restart, a P0 confirmation is queued again. The suspicion is not lost and no event is raised early. *Test in Task 8.*
4. **Report range starts after the device went offline.** For example, it went offline yesterday and came back today, and the report covers today. Expected: the online event's "was offline for" uses the earlier inactive event, which lies outside the range. *Test in Task 11.*
5. **Re-uploading IMEIs while monitoring runs** (duplicates, and a mix of new and existing). Expected: no duplicate devices. A new device gets a baseline reading with no event. Existing devices keep their status. *Test in Task 2.*

---

### Task 1: Project skeleton, git repo, test harness

**Files:**
- Create: `ApmIa.csproj`, `Directory.Build.props`, `appsettings.json`, `.gitignore`, `Program.cs`
- Test: `tests/Contracts/Contracts.csproj`, `tests/Contracts/Program.cs`, `tests/Contracts/T.cs`

**Interfaces:**
- Produces:
  - `MonitorOptions` (bound from config section `Monitor`): `DataDirectory="data"`, `PythonExecutable="python"`, `ApmApiUrl="https://apmconnect.app/api/AdminAPI/GetDeviceDetailsWithTracking"`, `TnWorkerScript="workers/tn_check.py"`, `RequireChromeWorkers=true`.
  - `GET /api/health` returns `{status:"ok", application:"APM-INACTIVE-AUTOMATION"}`.
  - The test helper `T` has `Equal<TValue>(TValue expected, TValue actual, string what)`, `True(bool, string)`, `False(bool, string)`, `Null(object?, string)`, `NotNull(object?, string)`. On failure, each throws `Exception($"{what}: expected {e}, got {a}")`.

- [ ] **Step 1:** `git init` in `D:\APM-INACTIVE-AUTOMATION`. The `.gitignore` covers `bin/`, `obj/`, `data/`, `tests/.artifacts/`, `__pycache__/` and `dist/`. Commit the existing `docs/` first: `git add docs && git commit -m "docs: design and plan"`.
- [ ] **Step 2:** Create `ApmIa.csproj`. Copy `D:\APM-DIMS\ApmDims.csproj`, keep its `Compile Remove` for `DesktopProgram.cs` and `tests\**`, and drop the `check_result` lines. Create `Directory.Build.props`, a copy with `ApmDims.Desktop` renamed to `ApmIa.Desktop`. Create `appsettings.json` with `AllowedHosts: "localhost;127.0.0.1"`, logging copied, and the `Monitor` section using the defaults above.
- [ ] **Step 3:** Create `Program.cs`:
  1. The builder: console logging only, Kestrel on loopback 5188 with the Testing port override (copy `D:\APM-DIMS\Program.cs:8-23`), and `MaxRequestBodySize = 2_500_000`.
  2. Bind `MonitorOptions`.
  3. The copied security middleware.
  4. Static files with no-store on `index.html` and `app.js`.
  5. `/api/health`.
- [ ] **Step 4:** Create `tests/Contracts`: a console exe referencing `..\..\ApmIa.csproj` (copy `D:\APM-DIMS\tests\ReportContract\ReportContract.csproj`). Its `Program.cs` calls each `*Tests.Run()` in order and then prints `ALL PASSED`. It starts with no test classes.
- [ ] **Step 5:** Run `dotnet build ApmIa.csproj -c Release` (expect 0 errors) and `dotnet run --project tests/Contracts` (expect `ALL PASSED`).
- [ ] **Step 6:** Commit: `git add -A && git commit -m "chore: project skeleton and contract test harness"`.

### Task 2: Models, state store, journal, device import

**Files:**
- Create: `Models.cs`, `StateStore.cs`, `JournalStore.cs`, `Imports.cs`, `CredentialVault.cs` (copy `D:\APM-DIMS\CredentialVault.cs` with only the namespace changed)
- Test: `tests/Contracts/StoreTests.cs`, `tests/Contracts/ImportTests.cs`

**Interfaces:**
- Produces (`Models.cs`):
```csharp
public enum Server { Tn, Apm }
public enum Status { Unknown, Active, Inactive }
public sealed record Device(string Imei, string Vehicle, DateTimeOffset AddedAt);
public sealed record ServerState(Status Confirmed, DateTimeOffset? Since, DateTimeOffset? LastDataAt,
    DateTimeOffset? LastCheckedAt, Status LastReading, bool Suspected, int? SuspectSlot, DateTimeOffset? SuspectedAt)
{ public static ServerState New() => new(Status.Unknown, null, null, null, Status.Unknown, false, null, null); }
public sealed record DeviceState(string Imei, ServerState Tn, ServerState Apm)
{ public static DeviceState New(string imei) => new(imei, ServerState.New(), ServerState.New()); }
public sealed record Reading(string Imei, Server Server, Status Status, DateTimeOffset? LastDataAt,
    DateTimeOffset CheckedAt, int? WorkerSlot, bool Popup, string? Error, string? Raw);
public sealed record MonitorSettings(double TnCutoffHours = 2, double ApmCutoffHours = 2,
    int ApmIntervalSeconds = 300, int TnMinRecheckSeconds = 300, int ConfirmDelaySeconds = 120,
    int GsmWeakBelow = 10, double BatteryLowVolts = 3.6, bool AutoStart = true, bool Sound = true);
public sealed record Transition(string Imei, Server Server, Status To, DateTimeOffset LastDataAt,
    string LastDataSource /* "tn" | "apm" | "detected" */, DateTimeOffset DetectedAt,
    DateTimeOffset ConfirmedAt, DateTimeOffset? PreviousSince);
public sealed record ReasonResult(string Primary, string[] Supporting, string[] EvidenceLines);
public sealed record MonitorEvent(string Id, string Imei, string Vehicle, Server Server, Status Direction,
    DateTimeOffset LastDataAt, string LastDataSource, DateTimeOffset DetectedAt, DateTimeOffset ConfirmedAt,
    DateTimeOffset? PreviousStatusSince, TimeSpan? DurationOfPreviousState, string PrimaryReason,
    string[] SupportingReasons, string EvidenceFile);
public sealed class AppState {
    public List<Device> Devices { get; set; } = [];
    public Dictionary<string, DeviceState> Status { get; set; } = [];
    public MonitorSettings Settings { get; set; } = new();
    public bool Running { get; set; }
    public DateTimeOffset? RunningSince { get; set; }
}
public sealed record Result<T>(T? Value, string? Error) { /* copy from D:\APM-DIMS\Models.cs:66-71 */ }
```
  Serialise enums as strings (`JsonStringEnumConverter` in both stores' options).
- `StateStore(IOptions<MonitorOptions>, IWebHostEnvironment)`:
  - `string DirectoryPath`
  - `Task InitializeAsync(CancellationToken)`
  - `AppState Read()`
  - `Task<T> UpdateAsync<T>(Func<AppState,T> action, bool flushNow, CancellationToken)`
  - `Task FlushAsync(CancellationToken)`

  Copy-on-write as in `D:\APM-DIMS\StateStore.cs` (clone the lists and the dictionary shallowly, since the records are immutable). Unlike APM-DIMS, `InitializeAsync` does **not** pause or alter `Running`. When `flushNow` is false, the state is marked dirty and a 2 s timer saves it. Saves are atomic: write a temp file, then `File.Move(..., true)`.
  > `ponytail:` debounced saves. A crash in the ≤2 s window can lose status updates but never events. Save immediately (`flushNow: true`) on transitions and on Start/Stop.
- `JournalStore(StateStore store)`:
  - `Task AppendReadingAsync(Reading r, CancellationToken)`
  - `Task AppendEventAsync(MonitorEvent e, CancellationToken)`
  - `Task<string> WriteEvidenceAsync(MonitorEvent e, object evidence, CancellationToken)`. It returns the relative path `logs/yyyy-MM-dd/<imei>/<id>.json`.
  - `Task<List<MonitorEvent>> ReadEventsAsync(DateOnly fromIst, DateOnly toIst, CancellationToken)`
  - `Task<JsonDocument?> ReadEvidenceAsync(string relativePath, CancellationToken)`. It rejects paths containing `..` or rooted paths.
  - `Task<List<Reading>> RecentReadingsAsync(string imei, int max, CancellationToken)`. It scans today's and yesterday's files only.
  - `static DateOnly IstDay(DateTimeOffset t)`

  The file's day is the IST day of `ConfirmedAt` / `CheckedAt`. Appends are serialised by one `SemaphoreSlim` and use `FileStream` append with `Flush(true)`. Readers skip a final line that does not parse.
- `Imports.ApplyDevicePaste(AppState s, string text) -> Result<int>`: lines of `imei` or `imei,vehicle`, with an optional header. The IMEI must match `^\d{15}$`. All-or-nothing on invalid lines. Duplicates within the text, or IMEIs already present, are skipped and not counted. The total is capped at 5,000. New devices get `DeviceState.New`. Reuse the CSV parsing in `D:\APM-DIMS\Imports.cs:14-58`.

- [ ] **Step 1: Write failing tests.** `StoreTests.Run()`:
  - **Torn line ignored:** append two events, then append the raw text `{"id":"x` to the same day file. `ReadEventsAsync` returns 2.
  - **Day bucketing:** an event with `ConfirmedAt = 2026-12-11T19:00:00Z` (00:30 IST on 12 Dec) is stored in `events/2026-12-12.jsonl`.
  - **Running survives restart:** set `Running=true` with `flushNow:true`, create a new `StateStore` on the same folder and initialise it. `Read().Running` is true.
  - **Evidence path traversal:** `ReadEvidenceAsync("../state.json")` returns null.

  `ImportTests.Run()`:
  - Importing `"861329084271502\n861329084271502,TN01AB1234\nimei\n"` returns `1`, with 1 device.
  - Re-importing `"861329084271502\n861329082961641"` returns `1` and leaves 2 devices. The existing device's `Status` entry is unchanged (same reference).
  - `"12345"` gives an error and leaves the devices unchanged.

  Use temp folders under `tests/.artifacts/`.
- [ ] **Step 2:** Run `dotnet run --project tests/Contracts`. Expected: a compile failure (types missing).
- [ ] **Step 3:** Implement `Models.cs`, `StateStore.cs`, `JournalStore.cs`, `Imports.cs` and `CredentialVault.cs` to the interfaces above. Register `StateStore`, `JournalStore` and `CredentialVault` as singletons in `Program.cs`, and call `InitializeAsync` at startup.
- [ ] **Step 4:** Run the tests. Expected: `ALL PASSED`.
- [ ] **Step 5:** Commit: `feat: state store, journal and device import`.

### Task 3: Status rules (TN and APM classification)

**Files:**
- Create: `StatusRules.cs`
- Test: `tests/Contracts/StatusTests.cs`

**Interfaces:**
- Produces:
```csharp
public sealed record TnRaw(string Imei, bool Ok, bool NotAuthenticated, bool NotFound, string? Popup,
    string? LastSeenText, string? TelemetryText, string? AlertsText, string? Error, double DurationSeconds);
public static class StatusRules {
    public static DateTimeOffset? ParseTnTime(string? text);              // dd-MM-yy / dd-MM-yyyy HH:mm:ss, IST
    public static (Status Status, DateTimeOffset? LastDataAt) ClassifyTn(TnRaw raw, MonitorSettings s, DateTimeOffset now);
    public static Status ClassifyApm(DateTimeOffset? latestDataAt, MonitorSettings s, DateTimeOffset now);
    public static bool IsNoDataPopup(string? popup); // contains "no data received" or "no vehicle details" (case-insensitive)
}
```
  `ClassifyTn` checks these rules in order:
  1. `NotAuthenticated`, `NotFound`, `!Ok` or `Error != null` → `Unknown`.
  2. A no-data popup → `Inactive`, with null last data.
  3. Unparseable or missing time → `Unknown`.
  4. A time more than 5 minutes in the future → `Unknown`.
  5. `now - t > TnCutoffHours` → `Inactive`.
  6. Otherwise → `Active`.

  `ClassifyApm`: null → `Inactive` (the API answered, but there is no data); future by more than 5 minutes → `Unknown`; older than the cut-off → `Inactive`; otherwise → `Active`.

- [ ] **Step 1: Write failing tests.** With `now = 2026-12-12T06:30:00Z` (12:00 IST):
  - `ParseTnTime("12-12-26 11:00:00")` equals `2026-12-12T05:30:00Z`.
  - `ParseTnTime("12-12-2026 11:00:00")` gives the same.
  - TN with last seen `"12-12-26 09:59:00"` → `Inactive` (2 h 1 m).
  - TN with last seen `"12-12-26 10:01:00"` → `Active`.
  - Popup `"No Data Received for this vehicle"` → `(Inactive, null)`.
  - `NotAuthenticated=true` together with a popup → `Unknown`.
  - `NotFound` → `Unknown`.
  - **Review Focus 2:** last seen `"12-12-26 12:10:00"` → `Unknown`.
  - APM: `null` → `Inactive`; `now-1h` → `Active`; `now-3h` → `Inactive`; `now+1h` → `Unknown`.
- [ ] **Step 2:** Run. Expected: FAIL (type missing).
- [ ] **Step 3:** Implement `StatusRules.cs`.
- [ ] **Step 4:** Run. Expected: `ALL PASSED`.
- [ ] **Step 5:** Commit: `feat: TN and APM status classification`.

### Task 4: Transition detector

**Files:**
- Create: `TransitionDetector.cs`
- Test: `tests/Contracts/TransitionTests.cs`

**Interfaces:**
- Consumes: `DeviceState`, `ServerState`, `Reading`, `MonitorSettings`, `Transition` (Task 2).
- Produces: `public sealed record DetectorResult(DeviceState Next, Transition? Transition, bool NeedsConfirm);` and `public static DetectorResult TransitionDetector.Apply(DeviceState current, Reading r, DateTimeOffset now)`.

  Rules for the server named by `r.Server`:
  - **Every reading:** set `LastCheckedAt = r.CheckedAt` and `LastReading = r.Status`. If `r.LastDataAt` is not null, set `LastDataAt = r.LastDataAt`.
  - **Unknown:** nothing else changes. The result has no transition and `NeedsConfirm=false`.
  - **Baseline** (`Confirmed == Unknown`): set `Confirmed = r.Status`. `Since` is `r.LastDataAt` if inactive, otherwise `r.CheckedAt`. No transition.
  - **Same as confirmed:** clear the suspicion (`Suspected=false`, slot and time null).
  - **Active while confirmed inactive:** a transition to `Active`. `LastDataAt = r.LastDataAt ?? r.CheckedAt`, source `"tn"` or `"apm"` (matching the server). `PreviousSince = old Since`. The new `Since = ConfirmedAt = now`.
  - **Inactive while confirmed active, not suspected:** set `Suspected=true`, `SuspectSlot = r.WorkerSlot`, `SuspectedAt = now`, and return `NeedsConfirm=true`.
  - **Inactive while suspected:**
    - For TN, it confirms only if `r.WorkerSlot != SuspectSlot`, **or** if `r.WorkerSlot` is null (the scheduler passes null when only one worker is alive; see Task 7). Otherwise it stays suspected with `NeedsConfirm=true`.
    - For APM, any second inactive reading confirms.
    - On confirm: the transition goes to `Inactive`. `DetectedAt = SuspectedAt`, `ConfirmedAt = now`, `PreviousSince = old Since`.
    - **"Went inactive at" (`LastDataAt`):** use `r.LastDataAt` with source = server. Otherwise use the server state's previous `LastDataAt` with source = server. Otherwise use the *other* server's `LastDataAt` with source `"apm"` (TN case) or `"tn"` (APM case). Otherwise use `now` with source `"detected"`.
    - The new `Since` is that `LastDataAt`. Clear the suspicion.

- [ ] **Step 1: Write failing tests** with `t0 = 2026-12-12T06:00:00Z` and IMEI `861329084271502`:
  - **Baseline:** TN Active, slot 0, at t0 → no transition. `Tn.Confirmed == Active`, `NeedsConfirm == false`.
  - **First inactive:** TN Inactive at t0+10m, slot 0, `LastDataAt = t0-130m` → no transition. `NeedsConfirm`, `Tn.Suspected`, `SuspectSlot == 0`.
  - **Same slot again** at t0+12m → no transition, `NeedsConfirm == true`.
  - **Slot 3** at t0+13m → a transition with `To == Inactive`, `LastDataAt == t0-130m`, source `"tn"`, `DetectedAt == t0+10m`. `Tn.Suspected == false`.
  - **Unknown** at t0+20m → no transition. Still `Inactive`.
  - **Active** at t0+25m, slot 2 → `To == Active`, `PreviousSince == t0-130m`.
  - **Active clears suspicion:** baseline Active → Inactive (suspected) → Active gives no transition and `Suspected == false`.
  - **Popup fallback:** baseline TN Active with `LastDataAt = t0-5m`. Then popup Inactive readings (`LastDataAt` null) on slots 0 and 1 → `LastDataAt == t0-5m`, source `"tn"`.
  - **Fallback to APM time:** start from a state where `Tn.Confirmed = Active` and `Tn.LastDataAt = null` (build the record directly), and `Apm.LastDataAt = t0-3h`. Two popup readings (`LastDataAt` null) on slots 0 and 1 → source `"apm"`, `LastDataAt == t0-3h`.
  - **Fallback to detection time:** the same setup with `Apm.LastDataAt = null` → source `"detected"`, `LastDataAt == now`.
  - **APM:** baseline Active, then Inactive (slot null) → suspected. A second Inactive → transition.
  - **Null slot confirms TN:** suspected on slot 0, then Inactive with `WorkerSlot = null` → transition.
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement `TransitionDetector.Apply`.
- [ ] **Step 4:** Run. Expected: `ALL PASSED`.
- [ ] **Step 5:** Commit: `feat: transition detection with confirmation`.

### Task 5: AIS-140 telemetry and reason engine

**Files:**
- Create: `Ais140.cs` (port of `D:\APM-DIMS\workers\check_device.py`: `parse_ais140_pvt_telemetry` lines 269-333, `AIS140_ALERTS` lines 181-200, `ais140_alerts_in_log` lines 336-350), `ReasonEngine.cs`
- Test: `tests/Contracts/ReasonTests.cs`

**Interfaces:**
- Produces:
```csharp
public sealed record PvtTelemetry(DateTimeOffset? DeviceTime, bool? GpsFix, double? Speed, bool? Ignition,
    bool? MainPowerConnected, double? MainVoltage, double? BatteryVoltage, int? Gsm, string? Tamper);
public sealed record PacketInfo(DateTimeOffset LogAt, string Raw, string? PacketType, PvtTelemetry? Pvt, string[] AlertIds);
public static class Ais140 {
    public static PvtTelemetry? ParsePvt(string packet);          // same field indexes as the Python
    public static string[] AlertIds(string raw);                  // e.g. ["03"], same matching rules as Python
    public static PacketInfo ToPacket(DateTimeOffset logAt, string raw);
}
public sealed record Evidence(Transition Transition, Status OtherStatus, DateTimeOffset? OtherSince,
    IReadOnlyList<PacketInfo> Before, IReadOnlyList<PacketInfo> After, bool ApmLogsOk);
public static class ReasonEngine { public static ReasonResult Explain(Evidence e, MonitorSettings s); }
public static class Reasons { /* const strings below, used by UI tests and reports */ }
```
  `Before` holds the packets with `LogAt <= split`, and `After` the rest, ordered by time. The split is `Transition.LastDataAt` for inactive, and `Transition.PreviousSince` for active. Rules run in spec §5.2-6 order. `Primary` is the first match. `Supporting` holds the other matches, excluding the fallback rules. `EvidenceLines` holds the raw packet text that each matched rule used. Exact rule tests:

  **Inactive** (looking at the last 5 `Before` packets; TN only for rule 1):

  | # | Condition | Reason text |
  |---|---|---|
  | 1 | `OtherStatus == Active` | `Reasons.ForwardingToTn` = "Data reaching APM but not TN — forwarding problem between APM and TN, not the device" |
  | 2 | any `MainPowerConnected == false` or alert `03` | `Reasons.MainPowerOff` = "Main power disconnected" |
  | 3 | alert `09` or `16` | `Reasons.Tamper` = "Device tampered or box opened" |
  | 4 | last packet `MainPowerConnected == false` and `BatteryVoltage < BatteryLowVolts` | `Reasons.BatteryDrained` = "Backup battery drained after power cut" |
  | 5 | any of the last 3 PVT `Gsm < GsmWeakBelow` | `Reasons.WeakNetwork` = "Poor network coverage" |
  | 6 | last PVT `Ignition == false`, `Speed <= 0.5`, power not false | `Reasons.Parked` = "Vehicle parked with ignition off; device may be sleeping" |
  | 7 | `Before` not empty, nothing above matched | `Reasons.StoppedNoClue` = "Device stopped sending; no cause visible in the last logs" |
  | 8 | `Before` empty | `Reasons.NoLogs` = "No logs in APM for this period; cannot determine" |

  **Active** (looking at the first 5 `After` packets):

  | # | Condition | Reason text |
  |---|---|---|
  | 1 | TN only: `OtherStatus == Active && OtherSince <= PreviousSince` | `Reasons.ForwardingResumed` = "Forwarding to TN resumed" |
  | 2 | `PacketType` in `{"LGN","LOGIN"}` | `Reasons.Restarted` = "Device restarted / reconnected" |
  | 3 | alert `06`, or the last `Before` PVT has power false and the first `After` PVT has power true | `Reasons.PowerRestored` = "Main power restored" |
  | 4 | ≥ 10 `After` packets whose `Pvt.DeviceTime` is ≥ 10 min older than `LogAt` | `Reasons.Backlog` = "Stored data uploaded after network came back" |
  | 5 | alert `07`, or ignition false → true | `Reasons.Started` = "Vehicle started" |
  | 6 | last `Before` Gsm < weak and first `After` Gsm ≥ weak | `Reasons.NetworkRecovered` = "Network recovered" |
  | 7 | none of the above | `Reasons.ResumedNoClue` = "Device resumed sending; no cause visible in the logs" |

  > `ponytail:` the login packet types `LGN`/`LOGIN` are a guess. Confirm them against real APM logs during the live trial (Task 14) and adjust the set.

- [ ] **Step 1: Write failing tests.** Build a PVT helper `Pvt(power: "1", battery: "4.1", gsm: "25", ignition: "1", speed: "0.0")`. It returns a 29-field `$PVT` string with the IMEI at index 6 and device time at indexes 9–10. Copy the layout from a packet in `D:\APM-DIMS\tests\ReportContract\Program.cs` if one is present, otherwise build it from the Python index comments.
  - `Ais140.ParsePvt` round-trips power, battery, GSM and ignition.
  - `AlertIds("...BD:03...")` equals `["03"]`.
  - `AlertIds("$PVT,...,861329084271502,...")` (coordinates only) is empty.
  - One test per inactive rule (1–8) and per active rule (1–7). Each asserts `Primary` equals the `Reasons` constant.
  - **Multiple matches:** power off **and** weak GSM → Primary `MainPowerOff`, Supporting contains `WeakNetwork`.
  - An APM-server transition with `OtherStatus == Active` does **not** return `ForwardingToTn`.
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement `Ais140.cs` and `ReasonEngine.cs`.
- [ ] **Step 4:** Run. Expected: `ALL PASSED`.
- [ ] **Step 5:** Commit: `feat: AIS-140 parsing and likely-reason rules`.

### Task 6: APM client and poller

**Files:**
- Create: `ApmClient.cs`, `ApmPoller.cs`
- Test: `tests/Contracts/ApmTests.cs`

**Interfaces:**
- Consumes: `CredentialVault` (key `"apmconnect"`), `MonitorOptions.ApmApiUrl`, `StatusRules.ClassifyApm`, `Reading`.
- Produces:
```csharp
public sealed record ApmLogRow(DateTimeOffset LogAt, string Data);
public sealed record ApmResult(bool Ok, int? HttpStatus, string? Error, DateTimeOffset? LatestDataAt, IReadOnlyList<ApmLogRow> Logs);
public sealed class ApmClient(HttpClient http, CredentialVault vault, IOptions<MonitorOptions> options) {
    public Task<ApmResult> GetAsync(string imei, DateTimeOffset from, DateTimeOffset to, bool includeLogs, CancellationToken ct);
    public static ApmResult Parse(int httpStatus, string body);   // pure, tested
}
public static class ApmSchedule {
    public static IReadOnlyList<string> Due(IReadOnlyList<string> imeis, IReadOnlyDictionary<string, DateTimeOffset?> lastChecked,
        DateTimeOffset now, DateTimeOffset startedAt, TimeSpan interval);
}
public sealed class ApmPoller : BackgroundService   // emits readings through MonitorService.OnReadingAsync (Task 8)
```
  `GetAsync` posts the same JSON body as `confirm_apm_data_from_api` (`check_device.py:39-46`): `username`, `password`, `imei`, `isLogNeeded`, and `fromDate`/`toDate` in UTC `Z` form. The timeout is 45 s. It reads at most 32 MB.
  - **Credentials missing:** returns `Ok:false`, `Error:"APM credentials not saved"`.
  - **401/403:** returns `Ok:false` with the `HttpStatus` set.

  `Parse` sets `LatestDataAt` to the maximum non-`0001-` value of `logs[].logAt`, `device.lastData`, `item1.deviceTime` and `item2.deviceDate`, and returns `Logs` sorted newest first. Timestamps without an offset are treated as UTC. Step 6 verifies that against the live API.

  `ApmSchedule.Due` makes device *i* first due at `startedAt + interval * i / N`, then every `interval` after its `lastChecked`.

  `ApmPoller` runs only while `Running`. Each loop picks the due devices and runs at most 4 at a time. A status poll uses `includeLogs:false` with window `now - 30 min` → `now`. A failed call becomes `Reading(Status.Unknown, Error: ...)`. A 401/403 also sets `ApmSessionError` on `MonitorService`. After an HTTP 429 or 5xx, it waits 30 s before the next request.

- [ ] **Step 1: Write failing tests:**
  - `Parse(200, sample)`: the sample has two logs (`2026-12-12T05:00:00Z` and `2026-12-12T05:30:00Z`), `device.lastData = "0001-01-01T00:00:00"` and `item1.deviceTime = 2026-12-12T05:20:00Z`. Expect `LatestDataAt == 05:30Z`, `Logs[0].LogAt == 05:30Z`, `Ok`.
  - `Parse(401, "")` → `!Ok`, `HttpStatus == 401`.
  - `Parse(200, "not json")` → `!Ok`.
  - `ApmSchedule.Due`: with 4 devices, a 300 s interval, `startedAt = now` and no `lastChecked`, only device 0 is due at `now`. At `now + 151 s`, devices 0, 1 and 2 are due. A device with `lastChecked = now - 299 s` is not due.
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement `ApmClient` (register with `AddHttpClient<ApmClient>`, with no proxy and no redirects), `ApmSchedule` and `ApmPoller`.
- [ ] **Step 4:** Run. Expected: `ALL PASSED`.
- [ ] **Step 5: Live verification** (needs the APM credentials; ask the operator to enter them through Task 10's endpoint, or run `D:\APM-DIMS\tests\apm_api_probe.py` read-only for one known IMEI). Confirm three things:
  - (a) `isLogNeeded:false` still returns `device.lastData` or `item1.deviceTime`.
  - (b) Whether the timestamps carry an offset. If they don't, find whether they are UTC or IST by comparing against the APM UI, and fix `Parse`.
  - (c) The response time.

  Record the findings in the spec, §12.
- [ ] **Step 6:** Commit: `feat: APM API client and 5-minute poller`.

### Task 7: Python TN workers and the TN queue

**Files:**
- Create: `workers/ia_config.py` (`WORKER_PORTS = tuple(9323 + i for i in range(10))`, `ENV_PREFIX = "APM_IA_"`, `TN_HOST = "stavlts.tn.gov.in"`)
- Copy, then change ports to `ia_config.WORKER_PORTS` and `APM_DIMS_` to `APM_IA_`:
  - `launch_worker_browsers.py`
  - `stop_worker_browsers.py`
  - `worker_recovery.py`
  - `launch_login_browser.py`
  - `login_lock.py`
  - `xlsx_to_csv.py`

  Also drop the MH, Odisha and Ladakh branches from `launch_login_browser.py`. Keep the TN and APM login and the `--monitor` mode.
- Create: `workers/tn_check.py`, `workers/tn_keepalive.py`, `TnQueue.cs`, `WorkerTrust.cs`
- Test: `tests/test_workers.py`, `tests/Contracts/TnQueueTests.cs`

**Interfaces:**
- `tn_check.py <imei> <slot>`: attaches to `127.0.0.1:{WORKER_PORTS[slot]}` over CDP. It runs the TN flow copied from `check_tn` (`check_device.py:443-701`): search the IMEI, select the row, Locate, read the modal. It skips screenshots and owner details. It sleeps 5 s after the search. It prints logs to **stderr**, and exactly one JSON line to **stdout** matching `TnRaw` (camelCase):
  - "Sign In" page → `notAuthenticated:true`.
  - Row not returned → `notFound:true`.
  - The dialog message goes to `popup`.
  - The `Date & Time` match goes to `lastSeenText`.
  - `#info1` text goes to `telemetryText`, and `#alertinfo1` to `alertsText`.
  - Any exception gives `ok:false` with `error`.

  The parsing helpers are top-level pure functions: `parse_last_seen(info_text) -> str|None` and `build_result(...) -> dict`.
- `tn_keepalive.py <slot>`: attaches to the slot. If a TN page exists, it reloads it (`page.reload(wait_until="commit")`). It prints `{"ok":bool,"notAuthenticated":bool}`.
- `TnQueue` (thread-safe, a lock is fine):
```csharp
public enum TnPriority { Canary = -1, Confirm = 0, ApmChanged = 1, WasInactive = 2, Rotation = 3 }
public sealed record TnWork(string Imei, TnPriority Priority, bool IsCanary);
public sealed class TnQueue {
    public void Request(string imei, TnPriority p, DateTimeOffset notBefore, int? avoidSlot = null, bool isCanary = false);
    public TnWork? Take(int slot, int aliveSlots, DateTimeOffset now, IReadOnlyList<string> imeis,
        Func<string, DateTimeOffset?> lastTnCheck, TimeSpan minRecheck);
    public void Done(string imei);   // releases in-flight
    public IReadOnlyList<(string Imei, TnPriority Priority)> Pending();
}
public sealed class WorkerTrust {
    public void MarkSuccess(int slot, DateTimeOffset now); public bool Trusted(int slot, DateTimeOffset now); // 10 min
    public void MarkBroken(int slot); public bool Broken(int slot); public void ClearBroken(int slot);
}
```
  `Take` picks the lowest-priority-value request (ties: earliest `notBefore`) that meets all of these:
  - its `notBefore <= now`;
  - it isn't in flight;
  - `avoidSlot != slot` (ignored when `aliveSlots == 1`);
  - for priorities above `Confirm`, `lastTnCheck` is older than `minRecheck` or null.

  If nothing qualifies, it returns the rotation device with the oldest `lastTnCheck` (null first) that is older than `minRecheck` and not in flight. A request for an IMEI already pending keeps the higher priority. Taking marks the IMEI in flight.

- [ ] **Step 1: Write failing Python tests** (`tests/test_workers.py`, plain asserts, imported with `sys.path` set to `workers/`):
  - `parse_last_seen("Speed: 0\nDate & Time : 12-12-26 11:00:00\n")` equals `"12-12-26 11:00:00"`.
  - `build_result(...)` keys exactly match the `TnRaw` camelCase names.
  - `ia_config.WORKER_PORTS[0] == 9323` and `[9] == 9332`.
  - Running `grep` over `workers/*.py` for `9225` or `APM_DIMS_` finds nothing. Do it with Python file reads.
- [ ] **Step 2: Write failing C# tests:**
  - A `Confirm` request with `avoidSlot: 0` is not taken by slot 0 (alive 3) but is taken by slot 1.
  - **Review Focus 1:** with `aliveSlots = 1`, slot 0 takes it.
  - A `Rotation` device checked 60 s ago is skipped. With no requests, the device with null `lastTnCheck` is returned first.
  - `ApmChanged` is preferred over rotation.
  - An in-flight IMEI isn't returned twice until `Done`.
  - `notBefore` in the future isn't returned.
  - `WorkerTrust.Trusted` is true at +9 minutes and false at +11 minutes.
- [ ] **Step 3:** Run both. Expected: FAIL.
- [ ] **Step 4:** Implement the Python files, `TnQueue.cs` and `WorkerTrust.cs`.
- [ ] **Step 5:** Run `python -m py_compile workers/*.py`, `python -B tests/test_workers.py` and `dotnet run --project tests/Contracts`. Expected: all pass.
- [ ] **Step 6:** Commit: `feat: TN worker scripts and priority queue`.

### Task 8: TN scheduler, monitor service, evidence collection

**Files:**
- Create: `TnRunner.cs`, `TnScheduler.cs`, `MonitorService.cs`, `EvidenceCollector.cs`, `SleepGuard.cs`
- Test: `tests/Contracts/MonitorTests.cs`

**Interfaces:**
- Consumes: Tasks 2–7.
- Produces:
```csharp
public interface ITnRunner { Task<TnRaw> CheckAsync(string imei, int slot, CancellationToken ct); Task<bool> KeepAliveAsync(int slot, CancellationToken ct); }
public sealed class TnRunner : ITnRunner   // spawns python -B -u <TnWorkerScript> imei slot; 120 s timeout; kills tree on timeout; parses last stdout line
public interface IApmEvidenceSource { Task<ApmResult> GetAsync(string imei, DateTimeOffset from, DateTimeOffset to, bool includeLogs, CancellationToken ct); } // ApmClient implements it
public sealed class MonitorService {
    public bool Running { get; }
    public string? ApmSessionError { get; set; }
    public string? TnSessionError { get; set; }
    public DateTimeOffset? LastReadingAt { get; }
    public Task StartAsync(CancellationToken ct); public Task StopAsync(CancellationToken ct);
    public Task OnReadingAsync(Reading r, CancellationToken ct);
    public Task RequeueSuspectedAsync(CancellationToken ct);   // called once at startup
    public event Action<MonitorEvent>? EventRaised;
}
public sealed class EvidenceCollector(IApmEvidenceSource apm) {
    public Task<(Evidence Evidence, ApmResult Window, DateTimeOffset From, DateTimeOffset To)> CollectAsync(Transition t, DeviceState state, DateTimeOffset now, CancellationToken ct);
}
public sealed class TnScheduler : BackgroundService
```
  **`OnReadingAsync`:**
  1. Append the reading to the journal.
  2. Run `UpdateAsync` with `TransitionDetector.Apply`. Use `flushNow` only when there is a transition or a confirm request.
  3. If `NeedsConfirm` is set on TN, call `TnQueue.Request(imei, Confirm, now + ConfirmDelaySeconds, avoidSlot: r.WorkerSlot)`.
  4. If an APM reading's status differs from the device's previous APM `LastReading` (ignoring `Unknown`), call `TnQueue.Request(imei, ApmChanged, now)`.
  5. If a TN reading is `Inactive`, call `TnQueue.Request(imei, WasInactive, now + TnMinRecheckSeconds)`.
  6. On a transition, `EvidenceCollector.CollectAsync` picks the window:
     - **Inactive:** `LastDataAt - 2h` → `now`.
     - **Active:** `PreviousSince - 30 min` → `now`.

     Call it with `includeLogs:true`, convert the rows with `Ais140.ToPacket`, then call `ReasonEngine.Explain`. `OtherStatus`/`OtherSince` come from the other server's confirmed state.
  7. Build a `MonitorEvent`:
     - `Id` is a GUID in `N` format.
     - `Vehicle` comes from the device.
     - `DurationOfPreviousState` is `(To==Active ? ConfirmedAt : LastDataAt) - PreviousSince`, or null.
  8. `WriteEvidenceAsync` writes `{ event, tnReading (the TnRaw if the confirming reading was TN), apmWindow:{from,to,ok,error,rowCount}, packets, reason }`. Then `AppendEventAsync`, then raise `EventRaised`.
  9. An evidence fetch failure still writes the event, with reason `NoLogs` and the APM error stored in the evidence file.

  **`StartAsync`:** sets `Running=true`, sets `RunningSince=now` (only if it wasn't already running), flushes, and calls `SleepGuard.Enable()`.

  **`StopAsync`:** clears the flag, flushes, and calls `SleepGuard.Disable()`.

  **`RequeueSuspectedAsync`:** queues `Confirm` for every device with `Tn.Suspected` set.

  **`TnScheduler`** has one loop per slot, 0–9:
  - While `Running` and the slot isn't broken: check CDP `http://127.0.0.1:{9323+slot}/json/version`. If down, skip for 10 s. Skip the check when `RequireChromeWorkers=false`.
  - Otherwise `Take` work and run `CheckAsync`.
  - **Popup safeguard:** if the result is a no-data popup and the slot isn't `Trusted`, do not report it. Request a canary (any device whose `Tn.Confirmed == Active`) on this slot with `isCanary:true`, and re-request the original IMEI as `Confirm`.
  - **Canary result:**
    - A popup or `notAuthenticated` → `MarkBroken(slot)` and set `TnSessionError` to "TN session broken on worker {slot+1} — re-login needed".
    - Success with a time → `MarkSuccess` and `ClearBroken`.
    - Canary readings are also passed to `OnReadingAsync`.
  - **Normal result:**
    - A result with a parsed time marks the slot as successful.
    - `notAuthenticated` sets `TnSessionError` and marks the slot broken.
    - Classify with `StatusRules.ClassifyTn` and build a `Reading` with `WorkerSlot = slot`. When `aliveSlots == 1`, use `WorkerSlot = null`.
    - Call `OnReadingAsync`, then `Done`.
  - **Keep-alive:** a slot with no work for 4 minutes calls `KeepAliveAsync`. This also runs when not `Running`, while the CDP port is up. Log the result to `watchdog.jsonl`.
  - `aliveSlots` is the count of slots whose CDP port answered in the last 30 s.

  **`SleepGuard`:** owns one dedicated background thread that calls `SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED)` (`0x80000000 | 0x1`) on enable, and `ES_CONTINUOUS` on disable. The call is made on that thread, because the flag is per-thread.

- [ ] **Step 1: Write failing tests** using a fake `IApmEvidenceSource` (returns fixed rows) and a temp data folder:
  - **Two confirmations produce one event:** feed TN Active (slot 0), then TN Inactive with `LastDataAt = now-3h` (slot 0), then TN Inactive (slot 1). Expect exactly one event in `ReadEventsAsync(today)`, with `Direction == Inactive`. The evidence file exists, and `ReadEvidenceAsync` gives `reason.primary == Reasons.MainPowerOff`, because the fake rows hold a PVT with power 0 before `LastDataAt`.
  - **Confirm request:** after the first Inactive reading, `TnQueue.Pending()` contains `(imei, Confirm)`.
  - **APM change requests a TN check:** APM Active then APM Inactive → `Pending()` contains `(imei, ApmChanged)`.
  - **Review Focus 3:** after the first Inactive reading, create a new `MonitorService` on the same data folder and call `RequeueSuspectedAsync`. `Pending()` contains `Confirm`, and no event has been written.
  - **Evidence fetch failure:** the fake throws `HttpRequestException` → one event with `PrimaryReason == Reasons.NoLogs`.
  - **Start/Stop:** `StartAsync` → `Running`, `RunningSince` set. `StopAsync` → not running. The state on disk matches.
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement all five files and register them in `Program.cs`: `ITnRunner`→`TnRunner`, `IApmEvidenceSource`→`ApmClient`, and singletons for `TnQueue`, `WorkerTrust`, `MonitorService`, `EvidenceCollector` and `SleepGuard`. Add hosted services `ApmPoller` and `TnScheduler`. At startup: if `Running`, call `SleepGuard.Enable()`; then call `RequeueSuspectedAsync`.
- [ ] **Step 4:** Run. Expected: `ALL PASSED`.
- [ ] **Step 5:** Commit: `feat: continuous monitor, TN scheduler and evidence capture`.

### Task 9: Watchdog and continuous-run support

**Files:**
- Create: `WatchdogService.cs` (trimmed from `D:\APM-DIMS\WatchdogService.cs`), `Start.cmd`, `Start-Supervisor.ps1`, `AutoStart.cs`
- Test: `tests/Contracts/WatchdogTests.cs`

**Interfaces:**
- Produces:
```csharp
public sealed record HealthAlert(string Category, string Severity, string Message, DateTimeOffset At);
public static class Health {
    public static IReadOnlyList<HealthAlert> Evaluate(bool running, int aliveWorkers, int configuredWorkers,
        string? tnSessionError, string? apmSessionError, DateTimeOffset? lastReadingAt, bool apmDimsRunning, bool networkDown, DateTimeOffset now);
}
public sealed class WatchdogService : BackgroundService { public IReadOnlyList<HealthAlert> Current { get; } }
public static class AutoStart { public static void Set(bool enabled, string launchCommand); public static bool IsSet(); }
```
  `Health.Evaluate` emits these categories and severities:

  | Category | Severity | Condition |
  |---|---|---|
  | `chrome` | critical | 0 workers alive |
  | `chrome` | high | some workers alive, but fewer than configured |
  | `tn-session` | critical | TN session error |
  | `apm-session` | critical | APM session error |
  | `stalled` | critical | running, and `lastReadingAt` older than 10 min (or null and running for more than 10 min) |
  | `apm-dims` | high | "APM-DIMS is running. Close it before monitoring, because both use the same TN login." |
  | `network` | critical | network down |
  | `stopped` | info | "Monitoring is stopped" |

  `WatchdogService` runs every 15 s:
  - Probes the CDP ports 9323–9332.
  - Relaunches dead workers with `workers/worker_recovery.py <slot+1> tn-suraksha`, the way APM-DIMS does: after 3 misses, at most once every 2 minutes per slot.
  - Probes `http://127.0.0.1:5187/api/health` for APM-DIMS.
  - Checks the network with a GET to `https://stavlts.tn.gov.in/` and the APM base URL.
  - Keeps the TN login monitor running: `workers/launch_login_browser.py tn-suraksha both --monitor`, with credentials passed in the environment. Copy `QueueWorker.EnsurePortalSessionMonitorAsync` (`D:\APM-DIMS\QueueWorker.cs` ~line 310–345) and rename it.
  - Reads `data/profiles/unified_profile/login_status.json`. When `tn:true`, it clears `TnSessionError` and every slot's `Broken` flag.
  - Logs state changes to `watchdog.jsonl`.

  `AutoStart.Set` writes or deletes `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\APM Inactive Automation.cmd`. That file contains `start "" <launchCommand>`.

  **`Start-Supervisor.ps1`:** adapted from APM-DIMS, with port 5188 and `ApmIa.dll`. It runs a restart loop: if the server exits and `data\exit-requested` does not exist, it waits 5 s and starts the server again. If the flag exists, it deletes the flag and stops. Pressing **Y** stops the server, then runs `workers\stop_worker_browsers.py`.

  **`Start.cmd`:** adapted from `D:\APM-DIMS\Start.cmd` with port 5188, project `ApmIa.csproj` and env prefix `APM_IA_`. It runs `py_compile` on the new worker scripts, then launches `Start-Supervisor.ps1`.

- [ ] **Step 1: Write failing tests** for `Health.Evaluate`:
  - Running, 10/10 workers, no errors, last reading 1 minute ago → empty.
  - 0/10 → one `chrome` critical.
  - Last reading 11 minutes ago while running → `stalled`.
  - Not running → only `stopped`.
  - `apmDimsRunning` → an `apm-dims` alert carrying the exact text above.
  - Also: `AutoStart.Set(true, "x")` then `IsSet()` is true, and `Set(false, "x")` makes it false. The test must restore the original state.
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement the C# files and the two scripts.
- [ ] **Step 4:** Run. Expected: `ALL PASSED`. Also check manually: run `Start.cmd`, kill the `dotnet` process in Task Manager, and see the supervisor restart it within about 10 s.
- [ ] **Step 5:** Commit: `feat: watchdog, supervisor restart loop, auto-start`.

### Task 10: HTTP API

**Files:**
- Modify: `Program.cs` (add the endpoints)
- Test: `tests/smoke_test.py` (API part; Task 13 extends it), `tests/fake_tn.py`

**Interfaces:** All endpoints from spec §7, with these response shapes:
- `GET /api/status` →
```
{ running, runningSince, workers:{alive,configured}, tnSession:{ok,error}, apmSession:{ok,error},
  counts:{devices,tnActive,tnInactive,apmActive,apmInactive,unknown,offlineToday,onlineToday},
  tnRotationMinutes, alerts:[HealthAlert], settings:MonitorSettings, autoStart:bool }
```
  `tnRotationMinutes` is the average age of `Tn.LastCheckedAt` × 2, rounded.
- `POST /api/monitor/start` and `/stop` → `{running}`.
- `POST /api/devices/import {text}` and `/api/devices/import-xlsx {contentBase64}` → `{imported}`. The Excel route copies `D:\APM-DIMS\Program.cs:216-238` and calls `xlsx_to_csv.py`.
- `DELETE /api/devices/{imei}` removes the device and its status (the IMEI must match the pattern).
- `GET /api/devices?filter=all|tn-inactive|apm-inactive|mismatch|suspected&q=&page=` → `{total, page, rows:[{imei,vehicle,tn:ServerState,apm:ServerState,eventsToday}]}`, 25 rows per page.
- `GET /api/devices/{imei}` → `{device, state, events (last 90 days, newest first), readings (last 20)}`.
- `GET /api/events?from=yyyy-MM-dd&to=&server=&direction=&since=ISO` → newest first, at most 500.
- `GET /api/events/{id}?day=yyyy-MM-dd` → the evidence JSON.
- `POST /api/credentials {portalId:"tn-suraksha"|"apmconnect", username, password}`. Validation is copied from APM-DIMS. It also clears `ApmSessionError` when APM changes.
- `GET /api/credentials` → usernames only.
- `POST /api/credentials/test {portalId}`:
  - APM: one `ApmClient.GetAsync` for the first device (or a dummy IMEI) → `{ok, message}`.
  - TN: `KeepAliveAsync(0)` → `{ok, message}`.
- `POST /api/portals/login` starts `launch_login_browser.py tn-suraksha both` (copied from the APM-DIMS login endpoint, `Program.cs:442-457`).
- `GET` / `POST /api/settings`: validates `TnCutoffHours` and `ApmCutoffHours` 0.5–24, `ApmIntervalSeconds` and `TnMinRecheckSeconds` 60–3600, `ConfirmDelaySeconds` 30–600, `GsmWeakBelow` 1–31, and `BatteryLowVolts` 2–5. **In the `Testing` environment the timing minimums drop to 1 s.** Saving `AutoStart` calls `AutoStart.Set`.
- `POST /api/app/exit` writes `data\exit-requested` and calls `IHostApplicationLifetime.StopApplication()`.
- `GET /api/storage` → `{bytes, oldestDay}`. `POST /api/storage/cleanup {olderThanDays ≥ 7}` deletes the `events`, `readings` and `logs` day files older than that.

`tests/fake_tn.py <imei> <slot>` reads `tests/.artifacts/fake_tn.json` (a map of imei → TnRaw dict) and prints the entry, or `notFound:true` if the IMEI isn't there.

- [ ] **Step 1: Write the failing smoke test** (`tests/smoke_test.py`). It is modelled on `D:\APM-DIMS\tests\smoke_test.py`: it starts `dotnet bin/Release/net10.0/ApmIa.dll` with these environment values:
  - `ASPNETCORE_ENVIRONMENT=Testing`
  - `APM_IA_TEST_PORT=5198`
  - `Monitor__DataDirectory=<temp>`
  - `Monitor__TnWorkerScript=tests/fake_tn.py`
  - `Monitor__RequireChromeWorkers=false`
  - `Monitor__ApmApiUrl=http://127.0.0.1:5199/apm`, served by an in-test fake APM `http.server` thread that answers from a dict

  API checks:
  - `/api/health` is ok.
  - A POST without `X-APM-Request` → 403.
  - A request with `Host: evil` → 403.
  - Import 3 IMEIs → `imported == 3`. Re-import → `0`.
  - `/api/devices` total is 3.
  - `/api/settings` rejects `TnCutoffHours: 100` with a 400.
  - `start` → `running:true`. `stop` → `running:false`.
  - `GET /api/events/x?day=../../` → 400 or 404, never file contents.
- [ ] **Step 2:** Run `dotnet build -c Release` and then `python -B tests/smoke_test.py`. Expected: FAIL at the first missing endpoint.
- [ ] **Step 3:** Implement the endpoints.
- [ ] **Step 4:** Run. Expected: `SMOKE PASSED`.
- [ ] **Step 5:** Commit: `feat: local HTTP API`.

### Task 11: Reports (Excel summary and logs ZIP)

**Files:**
- Create: `Xlsx.cs`, `Reports.cs`
- Modify: `Program.cs` (add `GET /api/reports/summary.xlsx?from=&to=` and `GET /api/reports/logs.zip?from=&to=`)
- Test: `tests/Contracts/ReportTests.cs`

**Interfaces:**
- Produces:
```csharp
public static class Xlsx { public static byte[] Build(IReadOnlyList<(string Name, IReadOnlyList<string[]> Rows)> sheets); }
public static class Reports {
    public static byte[] Summary(IReadOnlyList<MonitorEvent> rangeEvents, IReadOnlyList<MonitorEvent> history,
        AppState state, DateOnly from, DateOnly to, DateOnly todayIst);
    public static Task WriteLogsZipAsync(Stream output, IReadOnlyList<MonitorEvent> rangeEvents, JournalStore journal, CancellationToken ct);
    public static string EvidenceText(JsonDocument evidence);
}
```
  **`Xlsx.Build`:** a minimal OOXML package written with `ZipArchive`: `[Content_Types].xml`, `_rels/.rels`, `xl/workbook.xml`, `xl/_rels/workbook.xml.rels`, `xl/styles.xml` (one bold style for row 1) and `xl/worksheets/sheetN.xml`. All cells are `t="inlineStr"`, so no cell is ever a formula. Escape the XML. Take the package skeleton from `D:\APM-DIMS\ExcelReport.cs` `BuildProfessionalWorkbook`, without the charts or dashboard.

  **`Summary` sheets and columns** (all times IST `dd MMM yyyy HH:mm`):
  1. **`Summary`**: rows *Period*, *Devices monitored*, *TN went offline*, *TN came online*, *APM went offline*, *APM came online*, *Still offline at end of period (TN)*, *Still offline at end of period (APM)*. Then *Top reasons*: each primary reason with its count, highest first.
  2. **`Offline events`**: Time detected, IMEI, Vehicle, Server, Last data at, Last data is estimated (`Yes` when the source isn't the server itself), Likely reason, Supporting reasons, Stayed offline for. That last column is the matching next `Active` event for the same IMEI and server in `history`, formatted `Hh Mm`, or `Still offline`.
  3. **`Online events`**: Time detected, IMEI, Vehicle, Server, Was offline for (from `DurationOfPreviousState`, falling back to the previous Inactive event in `history`), Likely reason.
  4. **`Currently offline`**:
     - If `to == todayIst`: the devices whose `Tn` or `Apm` `Confirmed == Inactive` in `state`.
     - Otherwise: replay `history` events up to the end of `to` and keep the IMEI/server pairs whose last event is Inactive.

     Columns: IMEI, Vehicle, Server, Offline since, Likely reason (from the last Inactive event).

  The endpoint loads `rangeEvents` for `from..to` and `history` for `from-30d..today`.

  **ZIP layout:**
  - For each event: `<IMEI>/<yyyy-MM-dd_HHmm>_<TN|APM>_<INACTIVE|ACTIVE>.json` (the evidence file copied as-is) and a `.txt` with the same name.
  - At the root: `index.csv` with columns `time_ist,imei,vehicle,server,direction,last_data_ist,reason,file`. Cells starting with `=+-@` get a `'` prefix, as `Imports.Export` does in APM-DIMS.
  - Stream with `ZipArchive(output, Create, leaveOpen:true)`, returned through `Results.Stream`.

  **`EvidenceText`:** a readable header (IMEI, server, direction, times, reasons), then one line per packet: `logAt IST | power | battery V | GSM | ignition | alerts | raw`.

- [ ] **Step 1: Write failing tests:**
  - `Xlsx.Build` with sheets A and B: unzip and check that `xl/workbook.xml` names both sheets. A cell `=HYPERLINK("x")` appears in `sheet1.xml` as inline string text, and the file contains no `<f>`.
  - **Summary counts:** 2 TN Inactive and 1 TN Active events on 2026-12-12 → in the `Summary` sheet, *TN went offline* is 2 and *TN came online* is 1.
  - **Stayed offline for:** an inactive event at 10:00 IST is followed by an active event at 13:12 IST → `3h 12m`. With no following active event → `Still offline`.
  - **Review Focus 4:** the inactive event is on 2026-12-11, the active event on 2026-12-12 with `DurationOfPreviousState` null, and the range is the 12th only. *Was offline for* is computed from the history event.
  - **ZIP:** two events with evidence files → the entries are `861329084271502/2026-12-12_1130_TN_INACTIVE.json`, the matching `.txt`, and `index.csv` with 3 lines. No entry path contains `profiles` or `credentials`.
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement `Xlsx.cs`, `Reports.cs` and the two endpoints. Validate that `from <= to` and that the span is ≤ 366 days, otherwise return 400.
- [ ] **Step 4:** Run. Expected: `ALL PASSED`.
- [ ] **Step 5:** Commit: `feat: summary workbook and logs ZIP export`.

### Task 12: Frontend (five screens)

**Files:**
- Create: `wwwroot/index.html`, `wwwroot/app.js`, `wwwroot/styles.css` (copy `D:\APM-DIMS\wwwroot\styles.css`, then add the classes below)

**Interfaces:**
- Consumes: the Task 10/11 endpoints. Every write sends `X-APM-Request: local`. Copy the `api()`, `esc()`, `date()` (IST), `badge()` and `toast()` helpers from `D:\APM-DIMS\wwwroot\app.js:6-19`. Use one `render()` per view. **No inline scripts or styles**, because the CSP is `script-src 'self'`.
- The sidebar has five views (`data-view`): `monitor`, `devices`, `reports`, `settings`, plus the device-detail `<dialog id="detail">`.
- **Polling:** every 5 s, `GET /api/status` and `GET /api/events?since=<newest seen>`.
  - A new TN Inactive event → an error toast and, if `settings.sound`, a short beep through `AudioContext` (no audio file needed).
  - On window `focus`, poll immediately.

**Screen contents** (spec §8, with the sketch in §8.1):
- **Monitor:**
  - The header has a large `#monitor-toggle` button: `▶ START MONITORING` / `■ STOP MONITORING` (class `danger` when running). A confirm prompt appears before Stop.
  - A status line: running since, TN rotation in minutes, APM every N minutes, Chrome alive/configured, TN and APM session ✓/✗.
  - Alert banners: one `.alert-card` per `alerts[]` item with severity `critical`/`high`. TN/APM session banners have an **Open Chrome login** button. A grey banner shows when stopped.
  - Seven metric tiles, each linking to the Devices view with the matching filter.
  - A live event feed: the newest 100, with TN Inactive events from the last hour pinned on top. Rows are coloured with `.ev-tn-off` (red), `.ev-on` (green) and `.ev-apm-off` (amber). Each row shows the time, IMEI, `SERVER → DIRECTION`, last data (with "(est.)" when estimated), a `Likely: …` line, and a **View logs** button that opens the detail dialog at that event. A filter selects All / TN / APM.
- **Devices:**
  - Filter select (all, TN inactive, APM inactive, TN ≠ APM, suspected), search box and 25-row pages.
  - Columns: IMEI/vehicle, TN status (badge + "since …"), TN last data, APM status, APM last data, last TN check, events today, and a **Details** button.
  - **Upload IMEIs** opens an import dialog: a textarea or `.xlsx`/`.csv` file. Copy the APM-DIMS `importDialog` and `arrayBufferToBase64`.
  - A **Remove** button for each row, with a confirm prompt.
- **Device detail dialog:**
  - A timeline of events, each showing its reason, supporting reasons and the evidence packets table (time, power, battery, GSM, ignition, alerts, raw in `.mono`), loaded from `/api/events/{id}?day=`.
  - The last 20 readings.
- **Reports:**
  - Quick buttons for Today and Yesterday, plus a custom `<input type="date">` from–to.
  - A preview of the counts from `/api/events?from&to`.
  - Buttons **Download summary (Excel)** and **Download logs (ZIP)**, which set `window.location` to the report URLs.
- **Settings:**
  - Credential rows for TN and APM: username, password, **Save** and **Test login**.
  - **Open Chrome login**.
  - Number inputs for each `MonitorSettings` field, shown in minutes or hours in the UI and converted to the API's units.
  - Toggles for Auto-start and Sound.
  - Storage: size, oldest day, and "Delete data older than N days".
  - An **Exit application** button (calls `/api/app/exit`).

- [ ] **Step 1:** Build `index.html` (the shell, sidebar, topbar with `#connection`, `#content`, `dialog#detail`, toast, and script tags with a `?v=` cache buster) and `styles.css`.
- [ ] **Step 2:** Build `app.js` views in the order: Monitor, Devices, Detail, Reports, Settings.
- [ ] **Step 3: Verify in the browser.** Start the smoke environment (Task 13's fake mode, or run the app with `Monitor__TnWorkerScript=tests/fake_tn.py`, the fake APM and `RequireChromeWorkers=false`). Open `http://127.0.0.1:<port>/` in the built-in browser and check:
  - The start/stop toggle flips.
  - Upload accepts a pasted IMEI.
  - When the fake TN for one IMEI is flipped to a popup, a red event appears within about 15 s, with a reason. **View logs** shows the packets.
  - The Reports buttons download a `.xlsx` and a `.zip` that open.
  - A narrow window (≤ 900 px) keeps the tables scrollable.
  - No CSP errors appear in the console.
- [ ] **Step 4:** Commit: `feat: monitoring dashboard UI`.

### Task 13: End-to-end smoke run with fakes

**Files:**
- Modify: `tests/smoke_test.py`, `tests/fake_tn.py`

- [ ] **Step 1: Extend the smoke test** (Testing environment, fakes from Task 10):
  - POST settings `ApmIntervalSeconds=2`, `TnMinRecheckSeconds=2`, `ConfirmDelaySeconds=1`.
  - Import 3 IMEIs. Make all of them fresh on TN (`lastSeenText` = now IST) and APM (logs `now-5m`), then Start. Wait until `/api/status` `counts.tnActive == 3`, with a 60 s timeout.
  - Flip IMEI A on fake TN to `popup:"No Data Received"`, and make fake APM return `lastData now-3h` plus a PVT row with power 0 at `now-3h-1m`. Expect, within 60 s:
    - exactly one event A/Tn/Inactive with `primaryReason == "Main power disconnected"`;
    - one event A/Apm/Inactive;
    - an evidence file that exists.
  - Flip A back to fresh on both. Expect A/Tn/Active within 60 s.
  - Stop, then restart the server process (still Running). Expect `/api/status` `running:true` without calling start again.
  - `summary.xlsx` for today unzips, and its `Summary` sheet contains `TN went offline` with `1`. `logs.zip` contains `index.csv` and one `.json` for each event.
  - Stop, then check that no readings were appended for 5 s after stopping. Use the readings file length.
  - Finish with `SMOKE PASSED`. Clean up the temp data folder unless `--keep`.
- [ ] **Step 2:** Run `dotnet build -c Release && python -B tests/smoke_test.py`. Expected: `SMOKE PASSED`. Also run `dotnet run --project tests/Contracts` and `python -B tests/test_workers.py`.
- [ ] **Step 3:** Commit: `test: end-to-end monitoring smoke test`.

### Task 14: Desktop shell, installer, live trial

**Files:**
- Create: `ApmIa.Desktop.csproj`, `DesktopProgram.cs` (copied from APM-DIMS with the URL `http://127.0.0.1:5188/`, the title "APM Inactive Automation" and the icon `installer\APM-IA.ico`), `installer/APM-IA.iss`, `installer/build.ps1`, `installer/package.py`, `installer/README-Installed.txt`, `README.md`

- [ ] **Step 1:** Copy and adapt `DesktopProgram.cs` and `ApmIa.Desktop.csproj`. Read `DesktopProgram.cs` first and change only the port, title, icon and process names. Make sure closing the window does **not** stop monitoring: the supervisor keeps the server alive, and the window is only a viewer.
- [ ] **Step 2:** Copy and adapt `installer\*` with these changes:
  - App name "APM Inactive Automation" and a new AppId GUID.
  - Install folder `{autopf}\APM Inactive Automation`.
  - `dotnet publish ApmIa.csproj -c Release -r win-x64 --self-contained true`.
  - The embedded Python under `runtime\python` with Playwright installed. Use whatever `package.py` already does in APM-DIMS. If it doesn't embed Python, add a step that downloads the official Windows embeddable zip and `pip install playwright` into it. Note it in the README if this is done at build time, on the build machine only.
  - `PythonExecutable` set to `runtime\python\python.exe` in the installed `appsettings.json`.
  - Desktop and Start-menu shortcuts to `Start-Supervisor.ps1` (hidden window) plus the desktop shell.
  - The Startup entry is offered as a ticked option.

  Build with `powershell -File installer\build.ps1`. Expected: `dist\APM-Inactive-Automation-Setup.exe`.
- [ ] **Step 3:** Write `README.md`: requirements, first run (credentials → Chrome login → upload → Start), what Stop and Exit do, where data lives, the exports, and what to do on a TN re-login alert.
- [ ] **Step 4: Live trial** (with the operator, APM-DIMS closed):
  1. Enter credentials and complete the TN login.
  2. Upload 20 known IMEIs, including at least one known to be offline.
  3. Run for 1 hour.

  Check:
  - (a) TN `Date & Time` really is IST: compare against the TN UI for one device.
  - (b) The login packet type seen in APM logs after a restart. Update the `Restarted` rule's set.
  - (c) The TN idle logout time. Adjust the keep-alive interval if sessions drop.
  - (d) Every event matches what TN shows.

  Record the findings in spec §12, then load all 938 devices.
- [ ] **Step 5:** Commit: `feat: desktop shell, installer and README`.
