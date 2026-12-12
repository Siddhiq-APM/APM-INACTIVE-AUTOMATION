# APM Inactive Automation — Design

Date: 2026-12-12
Location: `D:\APM-INACTIVE-AUTOMATION` (a separate project; APM-DIMS at `D:\APM-DIMS` is not modified)

## 1. Intent

APM-DIMS checks a list of IMEIs once and reports the result. Operators need more than a snapshot. They need to know **the moment a device goes inactive on the Tamil Nadu government server (TN), and why**, and the same when it comes back online.

APM Inactive Automation watches every uploaded device continuously, on both TN and APM Connect, until the operator presses Stop. When a device changes state, the app captures the APM logs from around the change. It works out the most likely reason from those logs, shows the event on the dashboard straight away, and stores the evidence locally. Reports can be produced for any day or date range: a summary spreadsheet, plus a ZIP of the raw logs for each IMEI.

**Priority:** a device going inactive on TN matters most. TN is the government's view, and the operator is answerable for it.

## 2. Goals, non-goals, anti-goals

**Goals**
1. Upload IMEIs (paste, CSV or Excel), as in APM-DIMS.
2. Monitor every device continuously on TN (through Chrome workers) and APM Connect (through the API) until Stop is pressed manually.
3. Detect four transitions: TN → inactive, TN → active, APM → inactive, APM → active. TN → inactive gets the highest priority.
4. On each transition, fetch the APM logs before and after the change, infer the likely reason, show it on the dashboard and save it locally.
5. Export 1: an Excel summary for today or a custom date range. It shows how many devices went offline and came online, each event with its reason, and the devices still offline.
6. Export 2: a ZIP of the stored transition logs for that date range, organised by IMEI.
7. Survive crashes, reboots, Chrome hangs, network drops and expired sessions without losing data, and resume by itself.
8. Install and run on any Windows 10/11 64-bit PC that has Google Chrome.

**Non-goals (this version)**
- Other states (MH, Odisha, Ladakh). The design keeps a portal id on each device so they can be added later.
- Proving a root cause. The app gives a *likely reason* with the evidence attached. It is not a verdict.
- Changing anything on TN or APM. The app only reads.
- Solving CAPTCHAs. A TN re-login that needs a CAPTCHA stays a manual step.
- Access from other computers on the network. The app is local only (loopback), like APM-DIMS.

**Anti-goals (failure even if it "works")**
- **False inactive alerts.** An expired session, a page error or a slow page must never be recorded as a device going inactive.
- **Silent stopping.** If monitoring stalls (all workers down, TN logged out), the dashboard must say so loudly. Showing stale "all fine" numbers is not acceptable.
- **Breaking APM-DIMS.** The two apps must be able to run at the same time without sharing ports, Chrome profiles or data.

## 3. Definitions

| Term | Rule |
|---|---|
| **TN inactive** | The TN IMEI search/Locate shows the "No Data Received" / "No vehicle details" popup, **or** the TN last-data time is more than **2 hours** old. (Operator's rule; the 2 h cut-off is a setting.) |
| **TN active** | The TN last-data time is within the cut-off. |
| **APM inactive / active** | The APM latest data time (newest of log `logAt`, `device.lastData`, `item1.deviceTime`, as in `check_device.py`) is older / newer than the same cut-off. *Builder call: same 2 h default, separate setting.* |
| **Unknown** | The check could not produce a trustworthy reading: an expired session, a timeout, an error, a missing Chrome worker, or "device not found on server". **Unknown never causes a transition.** The last known status stays in place. |
| **Transition** | A device's confirmed status on one server changes from active to inactive, or back. |
| **Went inactive at** | The device's last data time on that server, not the time the app noticed. Both times are stored. |
| **Day** | An IST calendar day (00:00–23:59 Asia/Kolkata). All displayed times are IST. |

Note: APM-DIMS currently treats the "No Data Received" popup as *unknown*, because the popup can also appear when the automation session is broken. This app treats it as *inactive*, as the operator asked. False alarms are prevented by the confirmation rule and the popup safeguards in §5.2-4.

**"Went inactive at" when TN gives only a popup (no timestamp).** The app uses, in this order: the device's last known TN last-data time from an earlier reading; otherwise APM's last data time; otherwise the detection time. The event records which of these was used (`lastDataSource: tn | apm | detected`), and reports mark the time as *estimated* when it is not `tn`. *(Builder call.)*

## 4. Approaches considered

| | Approach | Trade-off |
|---|---|---|
| A | Every device checked on TN through Chrome every 5 minutes | Simple, but measured throughput rules it out. Past TN + APM checks took a median of 18 s (p90 43.5 s). 10 workers manage about 150 devices per 5 minutes, and there are 938 devices. |
| **B (chosen)** | **APM checked through the API for every device every 5 minutes. TN checked in a continuous priority rotation across the Chrome workers. APM logs fetched only on transitions.** | Every device is watched on APM every 5 minutes. A device whose APM status changes is pushed to the front of the TN queue and checked within minutes. Stable devices are re-checked on TN as fast as the workers allow (about 20–30 minutes for 938 devices). |
| C | Scrape TN's vehicle list page to get many devices per page load | Could make TN checks truly every 5 minutes, but it is unverified whether that page shows last-data times. Left as a later upgrade to B (§12). |

The operator chose **B**.

## 5. How it works (backend)

### 5.1 Technology (same stack as APM-DIMS)
- **C# .NET 10 minimal API** (ASP.NET), listening on **127.0.0.1:5188** only. APM-DIMS uses 5187.
- **Vanilla JS frontend** in `wwwroot/`. No framework and no build step.
- **Python 3 + Playwright** workers, attached over CDP to visible Google Chrome windows.
- **Optional WebView2 desktop shell** (copied from `DesktopProgram.cs`), so it opens as a Windows app.
- No new NuGet packages beyond what APM-DIMS already uses. ZIP export uses the built-in `System.IO.Compression`. Excel uses the same hand-written XLSX writer approach as `ExcelReport.cs`.

### 5.2 Background services

```
                 ┌──────────────────────────────────────────────┐
 Start/Stop ───► │ MonitorController (Running flag, persisted)  │
                 └───────┬───────────────────────┬──────────────┘
                         │                       │
        ┌────────────────▼───────┐   ┌───────────▼─────────────┐
        │ ApmPoller              │   │ TnScheduler             │
        │ every device / 5 min   │   │ priority queue → 10     │
        │ APM API, no Chrome     │   │ Chrome workers (CDP)    │
        └────────────┬───────────┘   └───────────┬─────────────┘
                     │  Reading(imei, server,     │
                     │  status, lastData, raw)    │
                     └──────────┬─────────────────┘
                     ┌──────────▼───────────┐
                     │ TransitionDetector   │── confirm ──► TnScheduler (priority recheck)
                     └──────────┬───────────┘
                                │ Transition
                     ┌──────────▼───────────┐
                     │ EvidenceCollector    │  APM logs for the window
                     │ + ReasonEngine       │  → likely reason(s)
                     └──────────┬───────────┘
                                │ Event (saved to disk)
                     ┌──────────▼───────────┐
                     │ Dashboard feed / API │
                     └──────────────────────┘
        WatchdogService: Chrome workers, sessions, network, stalled loops
```

1. **MonitorController.** It holds the persisted `Running` flag. **Start** sets it and **Stop** clears it. On app start, if the flag is set, monitoring resumes by itself. This is deliberately different from APM-DIMS, which pauses after a restart. Only the operator's Stop button stops monitoring.

2. **ApmPoller.** It checks every device through the APM details API once every 5 minutes, spread evenly across the 5 minutes (938 devices ≈ 3 requests a second). It runs a few requests in parallel (default 4) and backs off on HTTP 429/5xx. Each status poll asks for the smallest window that gives a last-data time (log fetching off or a short window). The large log fetch is reserved for transitions. *Builder must verify that the API returns `lastData`/`deviceTime` with `isLogNeeded: false`. If it doesn't, use a 30-minute window and keep only the newest row.* It reuses `confirm_apm_data_from_api` from `check_device.py`, ported to C# `HttpClient`, so no Python process is started per poll.

3. **TnScheduler.** It holds a priority queue of devices that need a TN check and hands them to free Chrome workers. It reuses the slot/CDP model from `QueueWorker.cs`: one stable slot per worker and one TN tab per slot. Each check runs a trimmed `check_tn` (TN only, no APM browser step) and returns a JSON reading. Priority order:
   1. **P0:** confirm a suspected TN → inactive (§5.3).
   2. **P1:** the device's APM status just changed, in either direction.
   3. **P2:** the device was TN-inactive at its last check (to catch it coming back quickly).
   4. **P3:** routine rotation, with the oldest TN check first.

   No device is checked on TN more than once every 5 minutes, except P0 confirmations. Every device gets a TN check at least once per full rotation.

4. **TransitionDetector.** It compares each new reading with the device's confirmed status on that server.
   - **Going inactive needs confirmation.** The first inactive TN reading marks the device "suspected inactive" and queues a P0 recheck about 2 minutes later. The event is raised only if the recheck also reads inactive. For APM, the next 5-minute poll is the confirmation. *(Builder call, to avoid the false alarms listed in the anti-goals.)*
   - **Popup safeguards (a broken TN session can show the same popup).** The P0 confirmation runs on a *different* Chrome worker from the first reading. A popup-only reading counts as inactive only if that worker has had a successful TN Locate (any device, with a timestamp) within the last 10 minutes. If it hasn't, the worker first checks a "canary": a device that is currently TN-active. If the canary also returns the popup, the worker is marked "TN session broken", its readings become *unknown*, and the watchdog raises the re-login alert. No device event is raised. *(Builder call.)*
   - **Coming back active needs one reading.** A fresh timestamp within the cut-off is strong evidence.
   - **Unknown readings are ignored** for transition purposes, but they are counted for the health panel.
   - **First reading of a device** sets its baseline and raises no event.

5. **EvidenceCollector.** For each confirmed transition, it fetches APM logs (`isLogNeeded: true`) for a window around the change:
   - **Went inactive:** from (last data − 2 h) to now.
   - **Came active:** from (previous last data before the gap − 30 min) to now. This covers the last packets before the gap, the gap itself and the first packets back.

   It stores the raw response rows, parsed PVT telemetry for each packet (reusing `parse_ais140_pvt_telemetry`), detected AIS-140 alerts (reusing `ais140_alerts_in_log`), and the TN reading (popup text, Locate telemetry text, last data time). Full logs go to disk (§6), and only a summary stays in memory.

6. **ReasonEngine.** It applies ordered rules to the evidence and returns a **primary reason** plus any **supporting reasons**, each with the log line(s) it is based on. The rules are a plain, editable list in one C# file. Every reason is labelled "likely".

   **Went inactive (TN):**

   | # | Evidence | Likely reason |
   |---|---|---|
   | 1 | APM still has fresh data (within cut-off) while TN is stale | **Data reaching APM but not TN.** A forwarding problem between APM and TN, not the device. |
   | 2 | Last packets show `mainPowerConnected = 0` or a Main Battery Disconnect (BD) alert | Main power disconnected |
   | 3 | Tamper / box-open alert (TA/DT) in the last packets | Device tampered or box opened |
   | 4 | Main power off and internal battery voltage falling towards cut-off | Backup battery drained after power cut |
   | 5 | GSM signal weak (default < 10) in the last packets | Poor network coverage |
   | 6 | Ignition OFF and speed 0 in the last packets, power fine | Vehicle parked with ignition off; device may be sleeping |
   | 7 | APM also has no data, and the last packets show nothing unusual | Device stopped sending; no cause visible in the last logs |
   | 8 | No APM logs at all in the window | No logs in APM for this period; cannot determine |

   **Came back active (TN):**

   | # | Evidence | Likely reason |
   |---|---|---|
   | 1 | APM had data throughout the TN gap | Forwarding to TN resumed |
   | 2 | First packets back include a login/HEL packet | Device restarted / reconnected |
   | 3 | Main Battery Reconnect (BR) alert or `mainPowerConnected` 0 → 1 | Main power restored |
   | 4 | Many packets arrive at once with old device times | Stored data uploaded after network came back |
   | 5 | Ignition ON (IN) in the first packets | Vehicle started |
   | 6 | GSM signal recovered from weak to normal | Network recovered |
   | 7 | None of the above | Device resumed sending; no cause visible in the logs |

   APM transitions use the same tables, minus the "APM vs TN" rules. Thresholds (GSM, battery voltage) are settings. *Builder call on defaults; the operator can tune them later.*

7. **WatchdogService.** Copied from APM-DIMS and extended. It probes the Chrome workers and relaunches dead ones (reusing `worker_recovery.py`). It detects TN/APM session expiry (reusing the APM-DIMS login-monitor logic, with automatic credential refill from the DPAPI vault). It detects network loss. It detects a stalled loop (no readings for 10 minutes while Running). Each of these appears as a red banner on the dashboard, plus a Windows toast notification. While TN is logged out, TN readings are *unknown*, so no false TN events are raised, and APM monitoring carries on.

8. **TN keep-alive (operator: TN logs out an idle Chrome session).** Rotation keeps busy workers active. A worker idle for 4 minutes (for example, after a short device list or while waiting on a P0 slot) gets a light no-op on its TN tab: re-opening the Vehicle List view without searching. This runs even while monitoring is stopped, as long as the Chrome workers are open, so pressing Start doesn't require a new login. Keep-alives are logged in `watchdog.jsonl`. *(Builder call: exact action and the 4-minute interval, to be confirmed against TN's real idle timeout.)*

### 5.3 Continuous running ("only stops when I stop it")
- **Monitoring state persists:** a crash or reboot resumes monitoring automatically if it was Running.
- **Supervisor:** `Start.cmd` launches a small PowerShell supervisor (based on `Start-Supervisor.ps1`). It restarts the server within a few seconds if the process exits for any reason other than the operator's Stop/Exit.
- **Auto-start at Windows sign-in:** an option on the Settings page (a Startup-folder shortcut). It defaults to on after installation.
- **No sleep:** while Running, the app calls `SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED)` so Windows doesn't sleep. The display may still turn off.
- **Chrome workers stay open** across app restarts, as in APM-DIMS, so TN sessions are not lost.
- **Unavoidable human step:** if TN demands a CAPTCHA to log in again, the app keeps everything else running and raises a persistent alert. TN monitoring resumes by itself after the operator logs in.

### 5.4 Isolation from APM-DIMS

Operator decisions:
- The new app uses the **same TN account and the same APM account** as APM-DIMS. The Settings page lets the operator change either username or password at any time. A change takes effect on the next login or API call without restarting the app.
- Both apps will be on the same PC during testing only, and **never run at the same time**. Even so, the app keeps separate ports and profiles (below), so a mistake costs nothing. It does not need to support both apps running together.
- The operator confirms that neither TN nor APM imposes rate limits, IP blocks or lockouts. APM polling at about 3 requests a second around the clock is acceptable. TN is checked continuously by all 10 workers with no extra throttling, apart from the 5-second gap between searches already used in APM-DIMS.

On startup, the app checks whether APM-DIMS is listening on port 5187. If it is, the dashboard warns "APM-DIMS is running. Close it before monitoring, because both use the same TN login." It doesn't block, it only warns.

| Resource | APM-DIMS | APM Inactive Automation |
|---|---|---|
| Web port | 5187 | **5188** |
| Chrome CDP ports | 9223–9232 | **9323–9332** |
| Chrome profiles / data | `D:\APM-DIMS\data` | `<install>\data` |
| Credential vault | its own | its own (entered separately) |
| Env var prefix | `APM_DIMS_` | `APM_IA_` |

## 6. Data storage (all local, under `data\`)

```
data\
  state.json                 devices, current status per server, settings, Running flag
  events\2026-12-12.jsonl    one line per confirmed transition (append-only)
  readings\2026-12-12.jsonl  every check result in short form (for audit / debugging)
  logs\2026-12-12\<IMEI>\<eventId>.json   full evidence for one event
  watchdog\watchdog.jsonl    health log (as APM-DIMS)
  profiles\                  Chrome worker profiles (sensitive; never exported)
  vault.bin                  DPAPI-encrypted credentials
```

- `state.json` uses the APM-DIMS `StateStore` pattern: atomic replace and serialised writes. It holds only current state, never history, so it stays small (about 1 MB for 1,000 devices).
- **Event record:** `id, imei, vehicle, server (TN|APM), direction (inactive|active), lastDataAt, detectedAt, confirmedAt, previousStatusSince, durationOfPreviousState, primaryReason, supportingReasons[], evidenceFile`.
- **Evidence file:** the event record plus the TN reading, the APM log window (raw rows), parsed telemetry for each packet, and the alerts found. A readable `.txt` version is generated when the ZIP is built, not stored twice.
- JSONL files are only ever appended to, so a crash can lose at most the line being written. On startup, a cut-off final line is ignored.
- **Retention:** kept indefinitely by default. The Settings page shows disk use and offers "delete data older than N days". *Builder call.*

## 7. API (local only, same security middleware as APM-DIMS)

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/status` | Running flag, since, workers, sessions, counts, health alerts |
| POST | `/api/monitor/start` · `/api/monitor/stop` | Start / stop monitoring |
| POST | `/api/devices/import` · `/api/devices/import-xlsx` | Upload IMEIs (reuse APM-DIMS import validation) |
| DELETE | `/api/devices/{imei}` | Stop watching one device |
| GET | `/api/devices?filter=&q=&page=` | Device table with current TN/APM status |
| GET | `/api/devices/{imei}` | Timeline of a device's events and readings |
| GET | `/api/events?from=&to=&server=&direction=` | Event feed |
| GET | `/api/events/{id}` | Full evidence for one event |
| GET | `/api/reports/summary.xlsx?from=&to=` | Export 1 |
| GET | `/api/reports/logs.zip?from=&to=` | Export 2 |
| POST | `/api/portals/login` · `/api/credentials` | Chrome login / saved credentials (as APM-DIMS) |
| GET/POST | `/api/settings` | Cut-off hours, APM interval, thresholds, auto-start |

The dashboard polls `/api/status` and `/api/events?since=` every 5 s. *Builder call: polling rather than WebSockets/SSE, matching APM-DIMS.*

## 8. Screens (frontend)

The visual style is the same as APM-DIMS (sidebar, cards, pills, IST times), so operators recognise it. There are five pages in the sidebar.

**8.1 Live monitor (home)**
```
┌ APM INACTIVE AUTOMATION ─────────────────────────────── [■ STOP MONITORING] ┐
│ ● Running since 12 Dec 09:14 · TN rotation 24 min · APM every 5 min         │
│ Chrome 10/10 · TN session ✓ · APM session ✓                                 │
├─────────────────────────────────────────────────────────────────────────────┤
│ [Devices 938] [TN active 871] [TN inactive 67] [APM active 902]             │
│ [APM inactive 36] [Went offline today 23] [Came online today 19]            │
├─────────────────────────────────────────────────────────────────────────────┤
│ LIVE EVENTS                                   filter: [All ▾] [TN|APM]       │
│ 🔴 11:42  861329084271502  TN → INACTIVE   last data 09:38                  │
│          Likely: Main power disconnected (BD alert 09:37)   [View logs]     │
│ 🟢 11:39  861329082961641  TN → ACTIVE     offline 3h 12m                   │
│          Likely: Main power restored (BR alert 11:31)       [View logs]     │
│ 🟠 11:35  861329081191216  APM → INACTIVE  last data 09:30                  │
│          Likely: Poor network coverage (GSM 4)              [View logs]     │
└─────────────────────────────────────────────────────────────────────────────┘
```
- TN → inactive events are red, pinned to the top for 1 hour, and trigger a toast and a sound (sound can be turned off).
- When monitoring is stopped, the big button reads **▶ START MONITORING**, and a grey banner reads "Monitoring is stopped".
- Health problems show as red banners above the counters ("TN logged out — re-login needed", "3/10 Chrome workers down").

**8.2 Devices**: a table with columns IMEI/vehicle, TN status (since when), TN last data, APM status (since when), APM last data, last TN check, events today. Filters: TN inactive, APM inactive, mismatched (TN ≠ APM), suspected. It has search and pagination (25 per page), plus an **Upload IMEIs** button (paste/CSV/Excel dialog, as APM-DIMS).

**8.3 Device detail** (dialog): a timeline of every transition for the device, each with its reason and evidence. Below that: the last 20 readings, and a parsed view of the last packets (power, battery, GSM, ignition, alerts) next to the raw packet text.

**8.4 Reports**: a date control (Today / Yesterday / Custom from–to), a preview of the counts, and two buttons:
- **Download summary (Excel)**, with these sheets:
  1. *Summary*: devices monitored; went offline (TN, APM); came online (TN, APM); still offline at end of period; top reasons with counts.
  2. *Offline events*: time, IMEI, vehicle, server, last data, likely reason, supporting reasons, how long it stayed offline (or "still offline").
  3. *Online events*: time, IMEI, vehicle, server, how long it was offline, likely reason.
  4. *Currently offline*: the devices inactive at the end of the period, since when, and their reason.
- **Download logs (ZIP)**: `<IMEI>\<date>_<time>_<TN|APM>_<INACTIVE|ACTIVE>.json` plus a matching readable `.txt`, and `index.csv` at the root listing every event. Chrome profiles and credentials are never included.

**8.5 Settings & connection**: open Chrome login (TN), TN and APM username/password (stored in the DPAPI vault, changeable at any time, with a "Test login" button for each), cut-off hours (default 2), APM poll interval (default 5 min), TN minimum re-check (default 5 min), reason thresholds, auto-start at sign-in, sound on/off, disk use and cleanup.

## 9. Install and run on any PC
- **Requirements:** Windows 10/11 64-bit and Google Chrome. Nothing else needs to be installed beforehand.
- **Package:** a self-contained `dotnet publish` (no .NET install needed) plus an embedded Python with Playwright pre-installed in `runtime\python`. It is wrapped in an Inno Setup installer, adapted from `installer\APM-DIMS.iss` and `build.ps1`. The installer creates a desktop shortcut and the optional Startup entry.
- **First run:** enter TN and APM credentials, open Chrome login, complete the TN CAPTCHA once, upload IMEIs, press Start.
- **Development:** `Start.cmd` builds and runs from source, as in APM-DIMS.

## 10. Code reuse (copied, not shared)

The two projects stay separate. These parts are copied and trimmed: `CredentialVault.cs`, the `StateStore.cs` pattern, the security middleware from `Program.cs`, `Imports.cs` (device paste/Excel validation), the slot/CDP logic in `QueueWorker.cs`, `WatchdogService.cs`, `DesktopProgram.cs`, the XLSX writer from `ExcelReport.cs`, `workers/check_device.py` (`check_tn`, `parse_ais140_pvt_telemetry`, `ais140_alerts_in_log`, `compact_apm_log`), `launch_worker_browsers.py`, `stop_worker_browsers.py`, `worker_recovery.py`, `launch_login_browser.py`, `xlsx_to_csv.py`, and the installer scripts. All ports, paths and env var names change per §5.4. The MH, Odisha and Ladakh code paths are left out.

## 11. Testing
- **Unit-style checks (no portals):** the transition rules (confirmation, unknown ignored, first reading = baseline), every ReasonEngine rule against recorded APM log samples, the report counts for a known event file, and the ZIP layout.
- **Smoke test:** like `tests/smoke_test.py` in APM-DIMS. It starts an isolated instance on a test port with a temporary data folder and fake TN/APM responders, runs monitoring for a few cycles, and forces one device inactive and active again. It then checks for one event each way, the correct reason, the evidence file, and both exports.
- **Live trial:** 20 devices for a day, then all 938. Compare events against what operators see on TN.

## 12. Left to the builder / later
- Exact APM API call for cheap status polling (§5.2-2), to be verified live.
- TN timestamp zone: TN `Date & Time` (`dd-mm-yy HH:MM:SS`) is assumed to be IST. Verify against a known device before trusting the 2 h rule.
- Reason thresholds (GSM, battery) defaults.
- Approach C (bulk TN vehicle list) as a later speed-up, if that page shows last-data times.
