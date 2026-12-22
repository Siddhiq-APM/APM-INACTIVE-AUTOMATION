# Follow-up Completion Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Support-only pages and a fast Support session, per-person reports, device data and raw data on the follow-up pages, the C and Z customer categories with worklist filters, managed commands with single and bulk send through APM Connect, and voice notes (Tamil, Hindi, English) transcribed on the monitoring PC.

**Architecture:** Keep the current stack: the .NET 10 server on the monitoring PC (loopback, default-deny `Permissions.cs` table, SQLite `followup.db` migrations, services registered in `Program.cs`, routes in `FollowupApi.cs`), the vanilla-JS pages in `wwwroot`, the relay for remote staff. New services each get their own file and a contract test in `tests/Contracts` (wired in `tests/Contracts/Program.cs`). Phases ship as separate versions 2.10.0 to 2.14.0; each phase ends green and committed.

**Tech Stack:** C# / .NET 10, Microsoft.Data.Sqlite, vanilla JS (CSP: no inline script or style), Python workers, whisper.cpp + ffmpeg (Phase 5 only), Inno Setup installer.

**Spec:** `docs/superpowers/specs/2026-12-20-followup-completion-design.md` (approved 20 Dec 2026). Sources it quotes: `APM Inactive Followup - Developer Handover.pdf`, `APM_DIMS_Inactive_Device_Categorization_SOP.docx`, `TN_Inactive_SOP_FollowUp_Tracker_v5.xlsx`, `SMS_COMMANDS_REFERENCE.pdf`.

## Global Constraints

- Test commands (run from `D:\APM-INACTIVE-AUTOMATION`): `dotnet run --project tests/Contracts -c Release` (must end `ALL PASSED`); `dotnet build ApmIa.csproj -c Release` then `python tests/smoke_test.py` (must end `SMOKE PASSED`; it runs the Release build); `python tests/test_installer.py`; `python tests/test_report_xlsx.py`; `python tests/test_workers.py`. `TreatWarningsAsErrors` is on.
- Every `/api` route needs a line in `Permissions.cs` with the same template text as its Map call (PermissionTests scans the source). Default is deny.
- Customer owner, address, mobile and raw packets: only on the follow-up page, only for devices the person holds (Lead/Admin any), each view audited without values, never in exports, lists, state.json, logs, the diagnostics ZIP, audit values or test output. Fixtures use invented values (`86000000000xxxx`, "TEST OWNER").
- The APM username and password come only from the existing DPAPI vault (`credentials.dpapi`) on the PC; never in a browser response, request, log, audit, exception text, or test output. Never use or store any password from the handover PDF or the Send-command sample.
- Device type: IMEI starting `8618500` is Neoway, every other IMEI is Quicktel; worked out, never stored. All commands are the same for both; only the FOTA file name differs.
- A command text never contains a space, tab or line break. `SETMRESET`, `MRESET`, `SET DEFAULT`, `VRESET`, `SET MOTA`, `SET DFTP` are never seeded.
- Relay request bodies are limited to 8 KB (`RelayRules.MaxBody`); anything larger goes in chunks of at most 5 KB.
- Line endings: some files are CRLF (`Api.cs`, `Relay.cs`, many `.cs`); keep each file's own endings. Stage with `git add -A -- . ':!*.zip'`; never commit `apm-ia-diagnostics_*.zip` or `dist`. Commits end with `Co-Authored-By: Claude Sonnet 5.5 <noreply@anthropic.com>`. Do not push unless the user says so.
- Match the existing look (green theme, dark sidebar). No inline scripts or styles; set bar widths with `data-w` as the current code does.
- First live call of SendDeviceCommand is made only by the user's go-ahead, on one named test device.

## Review Focus

- A Support user must get 403 on every list, setting and report route that is not theirs, through the relay as well as locally.
- A bulk send with duplicates, blank lines, 14- or 16-digit entries, CRLF or comma separators, and a 500+ list must preview correctly and never send twice to one IMEI.
- A command text with a space, tab, newline, zero-width or non-breaking space is refused when saved and again at send time.
- A device that goes offline between the preview and the send is skipped with a reason, not sent.
- Stopping a bulk batch halfway stops the rest; a server restart mid-batch leaves the batch "stopped", never resumes sending by itself.
- No password, FTP login or customer phone number appears in any log line, audit row, test output or exported file.

---

## PHASE 1: Support-only pages, speed, per-person reports (version 2.10.0)

### Task 1: Device type from the IMEI

**Files:**
- Create: `DeviceType.cs`
- Test: `tests/Contracts/DeviceTypeTests.cs` (wire after `ContactTests` in `tests/Contracts/Program.cs`)

**Interfaces:**
- Produces: `public enum DeviceKind { Quicktel, Neoway }`; `public static class DeviceType { public static DeviceKind Of(string imei); public static string Name(string imei); }` (`Name` returns "Neoway" or "Quicktel").

- [ ] **Step 1: Write the failing test** `DeviceTypeTests.Run()`: `Of("861850061510885") == Neoway`; `Of("8618500")` is Neoway; `Of("861329084271502") == Quicktel`; `Of("")`, `Of(null!)`, `Of(" 861850061510885 ")` (trimmed, Neoway); `Name` returns the two words.
- [ ] **Step 2: Run** `dotnet run --project tests/Contracts -c Release`. Expected: build error, `DeviceType` not defined.
- [ ] **Step 3: Implement** `DeviceType.Of`: trim, `StartsWith("8618500", Ordinal)` is Neoway, anything else (including empty) Quicktel.
- [ ] **Step 4: Run** the contracts. Expected: `ALL PASSED`.
- [ ] **Step 5: Commit** `feat: device type from the IMEI (Neoway 8618500, else Quicktel)`.

### Task 2: Support loses the lists, settings and old reports

**Files:**
- Modify: `Permissions.cs` (the table), `tests/Contracts/PermissionTests.cs`, `tests/smoke_test.py`
- Read first: which pages and routes the follow-up pages themselves call (`wwwroot/followup.js`, `app.js`) so nothing Support needs is moved.

**Interfaces:**
- Produces: routes `GET /api/status`, `/api/attention`, `/api/categories`, `/api/devices`, `/api/devices/{imei}`, `/api/events`, `/api/events/{id}`, `/api/issues` become `Access.Lead`. `GET /api/followup/contact/{imei}` and all `/api/followup/...` Support routes stay `Access.Support`.

- [ ] **Step 1: Write failing tests**: in `PermissionTests` add that a Support session gets Denied for each moved route and Lead is allowed; in `smoke_test.py` after the Support users exist, Support gets 403 on `/api/devices`, `/api/status`, `/api/events`, `/api/settings`, `/api/reports/summary.xlsx`.
- [ ] **Step 2: Run** contracts. Expected: FAIL on the new assertions.
- [ ] **Step 3: Move the routes** in the table. If a Support page still needs one of them (find by running the smoke and reading the browser console in Task 4), replace that need with a Support-safe route, not by reopening the list.
- [ ] **Step 4: Run** contracts, build Release, run smoke. Expected: both pass.
- [ ] **Step 5: Commit** `feat: Support cannot read the device lists, status, events or settings`.

### Task 3: A light "pulse" for Support, and a lighter poll

**Files:**
- Modify: `FollowupApi.cs`, `Permissions.cs`, `wwwroot/app.js` (`poll()`), `tests/Contracts/FollowupTests.cs` or a new `PulseTests.cs`

**Interfaces:**
- Produces: `GET /api/followup/pulse` (`Access.Support`) returns `{ monitoring: bool, myOpen: int, alerts: int }` for the signed-in user; response under 2 KB.
- Consumes: `AssignmentService.OpenFor`/`OpenOf(userId)`, the alerts service, the monitor running flag.

- [ ] **Step 1: Write the failing test**: a Support user with two open devices and one unread alert gets `myOpen 2, alerts 1`, the body is under 2000 bytes, and the JSON holds no IMEI or name.
- [ ] **Step 2: Run** contracts. Expected: FAIL (route missing).
- [ ] **Step 3: Implement** the route and add its `Permissions.cs` line. In `poll()`: when `ME.role === 'Support'` call only `/api/followup/pulse` (and the alerts the follow-up pages already use) and skip `/api/status`, `/api/events`, `/api/attention`, `/api/categories`; Lead and Admin keep the full poll but fetch `/api/attention` and `/api/categories` only on the pages that show them.
- [ ] **Step 4: Run** contracts and smoke. Expected: pass.
- [ ] **Step 5: Commit** `feat: light pulse poll for Support`.

### Task 4: Navigation and landing page by role

**Files:**
- Modify: `wwwroot/index.html`, `wwwroot/app.js` (nav build, `titles`, first view), `wwwroot/followup.js`

- [ ] **Step 1: Write a smoke check**: sign in as Support, GET `/` and the nav JSON the page builds is not testable in Python; instead assert in `smoke_test.py` that Support's `/api/me` role is `Support` and that the new `GET /api/followup/mine` works; the visible check is Step 4.
- [ ] **Step 2: Implement** nav by role: Support sees My work, Tracker, Team (own row), SOP guide, Reports; Lead adds Live monitor, Devices, Overview, Dealers, Team (all); Admin adds Users, Checklist, Settings. The first view after sign-in for Support is My work. Remove the "View only" pill for Support and the Health log item for non-Admin remote users.
- [ ] **Step 3: Run** build Release and smoke. Expected: pass.
- [ ] **Step 4: Check in the browser pane** (hold the smoke server, sign in as a throwaway Support user, no password reuse): nav shows only the five items, lands on My work, console has no errors, the Customer and dealer card still loads. Stop only the server you started.
- [ ] **Step 5: Commit** `feat: Support nav and landing page`.

### Task 5: Reports per person

**Files:**
- Create: `FollowupReports.cs`; Modify: `FollowupApi.cs`, `Permissions.cs`, `wwwroot/followup.js` (Reports page), `wwwroot/app.js` (nav entry), `tests/Contracts/FollowupReportTests.cs`

**Interfaces:**
- Produces: `GET /api/followup/my-report?from=&to=` (Support: own only; Lead/Admin: add `&person=<userId>` or omit for everyone) returning `{ window, followedUp, madeLive, closed, pending, callsByOutcome[], byDay[], byCategory[] }`; `GET /api/followup/my-report.xlsx` with the same query returns a workbook (no owner, address, mobile or raw data).
- Consumes: `TeamService` performance data and `FollowupReport` helpers already in the code base; the 12 Dec to now window rules (IST days).

- [ ] **Step 1: Write the failing tests** with a fake clock: two Support users each with their own notes; user A's report counts only A's; a Support request with `person=B` is refused 403; a Lead request without `person` counts both; the xlsx has no column named owner, address or mobile.
- [ ] **Step 2: Run** contracts. Expected: FAIL.
- [ ] **Step 3: Implement** `FollowupReports.Build(Session, DateOnly from, DateOnly to, int? person)` reusing `TeamService`; add the two routes and their `Permissions.cs` lines (`Access.Support`; the service enforces the person rule). Add the Reports page: window picker (today, 7 days, custom), cards, by-day and by-category tables, Download Excel, and for Lead/Admin a person picker.
- [ ] **Step 4: Run** contracts, `python tests/test_report_xlsx.py`, smoke. Expected: pass.
- [ ] **Step 5: Commit** `feat: follow-up reports per person`.

### Task 6: Measure the load time and release 2.10.0

**Files:**
- Modify: `ApmIa.csproj`, `installer/APM-IA.iss`, `tests/test_installer.py` (version 2.10.0), `installer/README-Installed.txt` (section "NEW IN VERSION 2.10.0")

- [ ] **Step 1: Measure** with the smoke server: time Support's first page load requests before (git stash of Task 3 is not needed; use the Lead poll as the baseline) and after; write both numbers in the commit message. If Support through the relay is still slow, record which request is slowest and stop to tell the user.
- [ ] **Step 2: Bump** the three version pins and the README section.
- [ ] **Step 3: Run** all test commands. Expected: all pass.
- [ ] **Step 4: Commit** `feat: version 2.10.0 (Support-only pages, per-person reports)`.

---

## PHASE 2: Device data and raw data (version 2.11.0)

### Task 7: Device data endpoint

**Files:**
- Create: `FollowupDevice.cs`; Modify: `FollowupApi.cs`, `Permissions.cs`, `Program.cs` (DI), `tests/Contracts/FollowupDeviceTests.cs`

**Interfaces:**
- Produces: `public sealed class FollowupDeviceService { public object Data(Session s, string imei, DateTimeOffset now); }`; route `GET /api/followup/device/{imei}` (`Access.Support`) returning `{ imei, deviceType, mainVolts, mainOk, batteryVolts, csq, gpsFixed, sats, ignition, speed, firmware, firmwareStandard, firmwareOlder, apmLastData, tnLastData, packetAt }`.
- Consumes: `AppState.Latest(imei)` (`DeviceInfo`), `DeviceState`, `ApmDetails` (the saved details file), `DeviceType.Of`, settings (add `FirmwareStandardNeoway = "1.6.3"`, `FirmwareStandardQuicktel = "1.6.2"` to `MonitorSettings`, editable in Settings).
- Access rule identical to `ContactService.Card`: Lead/Admin any device, Support only when `assignments.OpenFor(imei).AssigneeId == userId`.

- [ ] **Step 1: Write failing tests**: held device returns the values and `firmwareOlder` true for Neoway `1.6.2` and false for `1.6.3`, true for Quicktel `1.6.1`; a Support user asking for another's device gets Forbidden; unknown IMEI gives NotFound; values compare numerically by dotted parts (`1.6.10` is newer than `1.6.9`).
- [ ] **Step 2: Run** contracts. Expected: FAIL.
- [ ] **Step 3: Implement** the service, DI line, route and permission line; the version comparison is a small helper in the same file.
- [ ] **Step 4: Run** contracts. Expected: pass.
- [ ] **Step 5: Commit** `feat: device data for the follow-up page`.

### Task 8: Raw data on demand

**Files:**
- Modify: `FollowupDevice.cs`, `FollowupApi.cs`, `Permissions.cs`, `tests/Contracts/FollowupDeviceTests.cs`

**Interfaces:**
- Produces: `Task<object> Raw(Session s, string imei, int minutes, DateTimeOffset now, CancellationToken ct)` and route `GET /api/followup/device/{imei}/raw?minutes=120` (`Access.Support`) returning at most 50 packets `{ at, type, fields, raw }`, newest first; `minutes` clamped 5 to 1440.
- Consumes: `IApmEvidenceSource` (the same log window call `EvidenceCollector` uses), `ApmLogWindow` decoding.
- Audit action `raw.view` with the IMEI only; nothing is cached to disk.

- [ ] **Step 1: Write failing tests** with a fake evidence source returning 80 packets: 50 come back; a Support user on another's device gets Forbidden; the audit row exists and its text contains no packet text; `minutes=99999` is clamped.
- [ ] **Step 2: Run** contracts. Expected: FAIL.
- [ ] **Step 3: Implement** and add the route and permission line.
- [ ] **Step 4: Run** contracts. Expected: pass.
- [ ] **Step 5: Commit** `feat: raw packets on demand for a held device`.

### Task 9: My work and follow-up page show the data

**Files:**
- Modify: `wwwroot/followup.js`, `wwwroot/app.js`/CSS file used for follow-up styles, `FollowupApi.cs` (`/api/followup/mine` gains `main`, `battery`, `csq`, `gps`, `firmware`, `firmwareOlder`, `lastData`, `deviceType` per row)

- [ ] **Step 1: Write the failing test** in `FollowupTests`: `/mine` rows include those fields and `deviceType` for a Neoway IMEI is "Neoway".
- [ ] **Step 2: Run** contracts. Expected: FAIL.
- [ ] **Step 3: Implement** the extra fields (from state, no new APM calls) and the UI: My work columns Type, Main V, Battery V, CSQ, GPS, Firmware (red "Older, FOTA required"), Last data; a Device data block on the follow-up page; a **Show raw data** button that loads `/raw` and shows time, type, fields and the raw string in a table, with a Hide button.
- [ ] **Step 4: Check in the browser pane**: values show, raw table opens and closes, console clean.
- [ ] **Step 5: Run** contracts and smoke; **Commit** `feat: device data and Show raw data on My work and the follow-up page`.

### Task 10: Release 2.11.0

- [ ] **Step 1:** Bump versions and README as in Task 6 ("NEW IN VERSION 2.11.0": device data, raw data, firmware standard setting).
- [ ] **Step 2:** Run all test commands. Expected: pass.
- [ ] **Step 3:** Commit `feat: version 2.11.0`.

---

## PHASE 3: Customer categories and worklist (version 2.12.0)

### Task 11: C and Z lists with the code mapping

**Files:**
- Modify: `FollowupLists.cs`, `Categories.cs` is NOT touched (C and Z are issue categories, not automatic ones), `FollowupApi.cs` (`/codes` returns them), `tests/Contracts/FollowupTests.cs`
- Create: `FollowupMap.cs`

**Interfaces:**
- Produces: `FollowupLists.Subs["C"]` (C.1 to C.11 with the workbook's names) and `["Z"]` (Z.1 to Z.3); `Solutions["C"]`, `["Z"]` from the "Solution & Action Master" sheet; `public static class FollowupMap { public static (string? Outcome, string? Said) FromSub(string sub); public static string? SubFor(string said); }` using the handover mapping (C.1 to V6, C.2 to V10, C.3 to V5, C.4 to V11, C.5 to V7, C.6 to C7, C.7 to C4, C.8 to C2, C.9 to V3, C.10 to V1, C.11 to V12, A1.f to V12, B6.a to V11, B6.b to V10, B6.c to V13, B6.d to C5, B6.e to V6). `Outcome` is a C-code, `Said` a V-code.

- [ ] **Step 1: Write failing tests**: `FromSub("C.8")` gives outcome `C2`; `FromSub("C.1")` gives said `V6`; `FromSub("B6.d")` gives outcome `C5`; `SubFor("V10")` gives `C.2`; `/api/followup/codes` has 11 C entries and 3 Z entries; smoke count checks that say 9 categories stay unchanged (A3 already added).
- [ ] **Step 2: Run** contracts. Expected: FAIL.
- [ ] **Step 3: Implement** the lists (text exactly as in the workbook, read from it with a throwaway script, not retyped from memory), the map, and the `/codes` fields `codes.call` (C1 to C8 names) and `codes.said` (V1 to V15 names) from the handover tables.
- [ ] **Step 4: Run** contracts and smoke. Expected: pass. Diff the workbook v5 lists against the handover's v5.1 mentions and list any difference in the commit body for the user.
- [ ] **Step 5: Commit** `feat: C and Z issue categories and the call/said code map`.

### Task 12: Note fields, confirmed category, letter status

**Files:**
- Modify: `FollowupDb.cs` (next migration), `FollowupService.cs` (entry save), `FollowupApi.cs`, `Permissions.cs`, `wwwroot/followup.js`, `tests/Contracts/FollowupTests.cs`

**Interfaces:**
- Produces: migration adds to the entries table `action_bucket TEXT, letter_status TEXT, letter_date TEXT, call_outcome TEXT, said TEXT`; table `category_confirm(imei TEXT PRIMARY KEY, category TEXT NOT NULL, by_user INTEGER NOT NULL, at TEXT NOT NULL)`; `POST /api/followup/{imei}/confirm-category` (`Access.Lead`) body `{ category }` (one of A1..B6 or A3); `GET /api/followup/{imei}` includes `confirmedCategory`.
- Action buckets: `Call Follow-Up (Customer / Dealer)`, `SMS Commands`, `Firmware Command (FOTA)`, `Escalate to Technical Solutions Head`, `Field Service / RMA`, `Letter to Person`, `Not Called` (the workbook's list). Letter status: `none`, `prepared`, `sent` (with date), only for B6.

- [ ] **Step 1: Write failing tests**: saving a note with sub-category `C.8` and no outcome fills outcome `C2` automatically; an invalid bucket is refused; Support cannot confirm a category (403), Lead can, and the original auto category stays in the view; letter fields are accepted only when the device's main category is B6.
- [ ] **Step 2: Run** contracts. Expected: FAIL.
- [ ] **Step 3: Implement** migration, service, route, permission line and the form fields (Action bucket, Call outcome, Customer said, Letter block for B6; picking a sub-category fills outcome and said through `FollowupMap`, editable).
- [ ] **Step 4: Run** contracts and smoke. Expected: pass.
- [ ] **Step 5: Commit** `feat: action bucket, outcome, customer said, letter status, confirmed category`.

### Task 13: My work filters and chips

**Files:**
- Modify: `TrackerService`/`AssignmentService` query code, `FollowupApi.cs` (`/mine`, `/tracker` accept the filters), `wwwroot/followup.js`, `tests/Contracts/FollowupTests.cs`

**Interfaces:**
- Produces: query parameters `view=never|callbacks|pending`, `dealer`, `bucket`, `outcome`, `said` on `GET /api/followup/mine` and `GET /api/followup/tracker`. `never` = held with no note yet; `callbacks` = next follow-up date today or earlier (IST day); `pending` = not resolved. A Support caller is always limited to own rows whatever the query says.

- [ ] **Step 1: Write failing tests** for each chip and filter with a fixed clock; a Support caller passing another user's id still gets only own rows.
- [ ] **Step 2: Run** contracts. Expected: FAIL.
- [ ] **Step 3: Implement** and add the chips and filter selects to My work.
- [ ] **Step 4: Run** contracts and smoke. Expected: pass.
- [ ] **Step 5: Commit** `feat: My work chips and filters`.

### Task 14: Extra APM evidence on the follow-up page

**Files:**
- Modify: `ApmClient.cs` (or the file that holds `IApmEvidenceSource`), `FollowupDevice.cs`, `FollowupApi.cs`, `Permissions.cs`, `wwwroot/followup.js`, `tests/Contracts/ApmEvidenceTests.cs`

**Interfaces:**
- Produces: `GET /api/followup/device/{imei}/evidence?kind=alerts|sim|commands|battery` (`Access.Support`, held devices) returning small lists: alerts (ExternalBatteryDisconnect, InternalBatteryLowVoltage, TamperAlert, BoxOpen) for the last 7 days; SIM status and plan expiry; command history (last 20, text and reply); battery voltage readings for the last 4 hours with a "rising / flat" verdict for B2.
- Consumes: the APM endpoints in handover section 8 A (`AlertsByDate`, `GetSimStatusByIccid`, `GetCommandHistory`, `getdevicereports`). Response shapes are undocumented: parse defensively, show "not available" on any failure, and record one sample per endpoint (with no personal data) in `tests/Contracts/apm-evidence.json` for the tests.

- [ ] **Step 1: Write failing tests** against the sample file: each kind returns its list; a malformed answer gives `available:false` and not an exception; the battery verdict says "flat" for 4 equal readings at 3.3 V.
- [ ] **Step 2: Run** contracts. Expected: FAIL.
- [ ] **Step 3: Implement**; one device per call, no loops over devices; add the four on-demand blocks to the follow-up page.
- [ ] **Step 4: Run** contracts. Expected: pass. **Step 5: Commit** `feat: on-demand APM evidence (alerts, SIM, commands, battery trend)`.

### Task 15: Release 2.12.0

- [ ] **Step 1:** Bump versions and README ("NEW IN VERSION 2.12.0"). **Step 2:** Run all test commands. **Step 3:** Commit `feat: version 2.12.0`.

---

## PHASE 4: Commands, single and bulk send (version 2.13.0)

### Task 16: Command list and validation

**Files:**
- Create: `Commands.cs`; Modify: `FollowupDb.cs` (next migrations), `Program.cs` (DI), `FollowupApi.cs`, `Permissions.cs`, `tests/Contracts/CommandTests.cs`

**Interfaces:**
- Produces: tables `allowed_commands(id INTEGER PRIMARY KEY AUTOINCREMENT, label TEXT NOT NULL UNIQUE, text TEXT NOT NULL, who INTEGER NOT NULL, takes_file INTEGER NOT NULL, active INTEGER NOT NULL)`, `command_log(id INTEGER PRIMARY KEY AUTOINCREMENT, imei TEXT, user_id INTEGER, batch_id INTEGER, command_id INTEGER, label TEXT, at TEXT, outcome TEXT)`, `command_batches(id INTEGER PRIMARY KEY AUTOINCREMENT, user_id INTEGER, command_id INTEGER, at TEXT, total INTEGER, sent INTEGER, skipped INTEGER, state TEXT)`. `public static class CommandText { public static string? Check(string text); }` returns an error message or null: refuses empty, any whitespace character (including `\u00A0`, `\u200B`, tab, CR, LF), longer than 160 characters, control characters, and for `takes_file` requires exactly one `{file}` mark. `public sealed class CommandStore(FollowupDb db, AuditLog audit)` with `List<AllowedCommand> List(Role viewer)`, `AllowedCommand Save(Session s, AllowedCommand c)` (add or edit by id), `void Delete(Session s, int id)`, `void SetActive(Session s, int id, bool on)`.
- Routes: `GET /api/followup/commands` (`Access.Support`; returns only active commands the caller's role may send, label and id only, no text for Support), `GET /api/followup/commands/all` (`Access.Lead`, with text), `POST /api/followup/commands` (`Access.Lead`), `DELETE /api/followup/commands/{id}` (`Access.Lead`), `POST /api/followup/commands/{id}/active` (`Access.Lead`). Only Admin may set `who` to Admin-only or save a free-text command; Lead may create Support or Lead commands.
- Seed (switched off, migration data): the reads and fixes in the spec, label and text as the PDF gives them with spaces removed; the builder reads the PDF sections to confirm each before seeding, and the seed rows for `SET FOTA` and `SET APN` are Lead/Admin only.

- [ ] **Step 1: Write failing tests**: `Check("GETVSTATUS")` is null; `Check("GET VSTATUS")`, a text with a tab, with `\u00A0`, with a newline, an empty text, a text of 161 characters all give an error; a `takes_file` text without or with two `{file}` marks is refused; saving twice with the same label is refused; Support's `commands` list has no `text` field; every edit and delete writes an audit row with the label and no text; a Lead cannot save an Admin-only command.
- [ ] **Step 2: Run** contracts. Expected: FAIL.
- [ ] **Step 3: Implement** the migrations, `CommandText.Check`, `CommandStore`, routes and permission lines.
- [ ] **Step 4: Run** contracts. Expected: pass.
- [ ] **Step 5: Commit** `feat: managed command list with no-spaces rule`.

### Task 17: Settings page for commands

**Files:**
- Modify: `wwwroot/app.js` (Settings > Commands card), `wwwroot/index.html` only if a nav entry is needed

- [ ] **Step 1: Implement** a Commands card (Lead and Admin): table of label, who may send, FOTA flag, active; Add and Edit form (label, command text, who, takes file); the text field strips nothing and shows "Command cannot contain spaces." from the server's message; Delete asks to confirm; two fields "Neoway firmware file" and "Quicktel firmware file" (`.bin` names, saved in `MonitorSettings` as `FotaFileNeoway`, `FotaFileQuicktel`; the server refuses a name without `.bin` or with a space or path separator).
- [ ] **Step 2: Add a contract test** for the two file settings (valid, no `.bin`, with a space, with `..\`).
- [ ] **Step 3: Check in the browser pane**: add, edit, switch off, delete a command with a throwaway name; the space error shows; console clean.
- [ ] **Step 4: Run** contracts and smoke. **Step 5: Commit** `feat: Settings page for commands and firmware file names`.

### Task 18: Single send

**Files:**
- Create: `CommandService.cs`; Modify: `Program.cs`, `FollowupApi.cs`, `Permissions.cs`, `tests/Contracts/CommandSendTests.cs`

**Interfaces:**
- Produces: `public interface IApmCommandApi { Task<CommandReply> SendAsync(string imei, string command, CancellationToken ct); }` (the real one posts `{ username, password, imei, command }` to `https://apmconnect.app/api/AdminAPI/SendDeviceCommand` with the vault's APM login read inside the implementation only); `public record CommandReply(bool Ok, int Status, string Message);` `public sealed class CommandService { Task<SendResult> SendOneAsync(Session s, string imei, int commandId, DateTimeOffset now, CancellationToken ct); }`; route `POST /api/followup/command/send` (`Access.Support`) body `{ imei, commandId }`.
- Rules in `SendOneAsync`, in this order, each returning a named refusal: command active and allowed for the caller's role; `CommandText.Check` again; the sender holds the device (Lead/Admin any); the device is online on APM Connect now (a fresh APM check made for this send, last data within the live threshold) else "Device is not online on APM Connect. Try again when it is."; not sent to this IMEI by anyone in the last 60 seconds; the caller has sent fewer than 20 in the last hour (Support; counted per device) ; build the final text: replace `{file}` with `FotaFileNeoway` or `FotaFileQuicktel` by `DeviceType.Of(imei)` (refuse if that setting is empty); for `SET FOTA` style commands the FTP host, port, user and password are filled from the vault entry `fota-ftp` (Admin sets it in Settings > Credentials; refuse with a clear message if missing). The reply message is trimmed to 500 characters and never includes the request body. One `command_log` row and one follow-up entry "Command sent: <label> to <IMEI> -> <reply or 'sent, no answer yet'>" per send. No retry.

- [ ] **Step 1: Write failing tests** with a fake `IApmCommandApi` and a fake clock covering every refusal above, the file-name choice (Neoway IMEI gets the Neoway file, others the Quicktel file, both with the same command text), that the text passed to the fake is the final text, that the audit row and the log hold the label but never the text, never the FTP password, and that the fake's recorded request has the username and password but no exception message, log line or return value contains them.
- [ ] **Step 2: Run** contracts. Expected: FAIL.
- [ ] **Step 3: Implement** `CommandService`, the real `IApmCommandApi` (with a 15 second timeout and the standard HTTP client the app already uses), DI, route, permission line.
- [ ] **Step 4: Run** contracts. Expected: pass.
- [ ] **Step 5: Commit** `feat: send a command through APM Connect to one online device`.

### Task 19: Bulk send

**Files:**
- Modify: `CommandService.cs`, `FollowupApi.cs`, `Permissions.cs`, `tests/Contracts/CommandBulkTests.cs`

**Interfaces:**
- Produces: `public static class ImeiList { public static (List<string> Valid, List<string> Bad) Parse(string text); }` accepting 15-digit IMEIs separated by newlines, commas, semicolons, spaces or tabs, de-duplicated in order, max 500 (the rest reported); `Task<BulkPreview> PreviewAsync(Session s, int commandId, IReadOnlyList<string> imeis, DateTimeOffset now, CancellationToken ct)` returning per IMEI `{ imei, willSend, reason }` using the same checks as `SendOneAsync` except the 60-second and hourly counters are applied across the list; `int StartBatch(Session s, int commandId, IReadOnlyList<string> imeis, int confirmCount, DateTimeOffset now)`; `BatchState Batch(Session s, int id)`; `void StopBatch(Session s, int id)`.
- Routes: `POST /api/followup/command/preview` body `{ commandId, imeis: string[] | text: string }`, `POST /api/followup/command/batch` body `{ commandId, imeis, confirmCount }`, `GET /api/followup/command/batch/{id}`, `POST /api/followup/command/batch/{id}/stop` (all `Access.Support`; the service enforces role rules). Batch caps: Support 50 devices, Lead/Admin 500. `confirmCount` must equal the number the preview marked `willSend`, else refused.
- The batch runs on a single background worker: one device at a time, 2 second gap, re-checks online status immediately before each send (a device that went offline is skipped with "went offline"), a batch left running when the server stops is marked `stopped` on next start and never resumes.

- [ ] **Step 1: Write failing tests**: `Parse` handles CRLF, commas, duplicates, 14- and 16-digit entries (Bad), and 600 entries (500 valid, 100 reported); a Support preview marks a device not held as "not yours" and never `willSend`; a Support list of 51 is refused; `confirmCount` mismatch refused; a fake API sees each IMEI at most once and in order; stopping after the second device leaves the rest unsent with reason "stopped"; a device flipped offline after the preview is skipped; the restart test marks a running batch `stopped`; the audit has one row per device and no command text.
- [ ] **Step 2: Run** contracts. Expected: FAIL.
- [ ] **Step 3: Implement** with a fake clock and a delay function injected so tests do not wait.
- [ ] **Step 4: Run** contracts. Expected: pass.
- [ ] **Step 5: Commit** `feat: bulk command send with preview, confirm, progress and stop`.

### Task 20: Send command screens

**Files:**
- Modify: `wwwroot/followup.js`, `wwwroot/app.js` (nav entry "Send command" for all roles), CSS used by the follow-up pages

- [ ] **Step 1: Implement** the follow-up page's "Send command" block (pick a command by label, confirmation naming device, command label and the word SEND, result line) and a Send command page: pick a command; choose devices by ticking rows from My work, or paste IMEIs, or upload a `.txt` or `.csv` of IMEIs (read in the browser, sent as text); a Check list button shows the preview table (will send or the reason); the user types `SEND <n>`; a progress table with Stop. The page shows "Device must be online on APM Connect" in plain words and never displays the command text to Support (label only).
- [ ] **Step 2: Check in the browser pane** against a fake APM API started with the smoke server: single send, preview with a mixed list, bulk of three, Stop; throwaway Support login; console clean.
- [ ] **Step 3: Extend the smoke** with a fake `SendDeviceCommand` endpoint (record the body; assert a username and password were sent and the browser-facing responses contain neither) and a bulk of two.
- [ ] **Step 4: Run** contracts, build Release, smoke. Expected: pass.
- [ ] **Step 5: Commit** `feat: Send command screens (single and bulk)`.

### Task 21: Live check on one named device, then release 2.13.0

- [ ] **Step 1:** Ask the user for one named test IMEI and a harmless read command (for example the status read) and their go-ahead. Do not send anything before that.
- [ ] **Step 2:** On the go-ahead, send once; record APM's reply shape and whether the no-space text is accepted; if it is not, ask the user for the correct text and edit the seed rows (never loosen the no-space rule without the user's say).
- [ ] **Step 3:** Switch the verified seed commands on by migration or by the user in Settings, as the user prefers.
- [ ] **Step 4:** Bump versions and README ("NEW IN VERSION 2.13.0"); run all test commands; commit `feat: version 2.13.0`.

---

## PHASE 5: Voice notes (version 2.14.0)

### Task 22: Spike on real recordings (throwaway)

- [ ] **Step 1:** Ask the user for 5 Tamil and 5 Hindi recordings (any format ffmpeg reads) and the PC's free disk and RAM. Do not download a model before the user agrees to the size.
- [ ] **Step 2:** Outside the repo, run whisper.cpp with the small and medium multilingual models on the recordings, task translate for Tamil and Hindi and transcribe for English; record time per minute of audio and the English text next to the user's own reading of it.
- [ ] **Step 3:** Report to the user: model chosen, CPU time, and whether Tamil to English is good enough. If Tamil translation is poor, the user decides between "Tamil transcription only" and a bigger model. No product code is kept from the spike.

### Task 23: Voice upload and queue

**Files:**
- Create: `Voice.cs`; Modify: `FollowupDb.cs` (migration), `Program.cs`, `FollowupApi.cs`, `Permissions.cs`, `tests/Contracts/VoiceTests.cs`

**Interfaces:**
- Produces: table `voice_notes(id TEXT PRIMARY KEY, user_id INTEGER, imei TEXT, lang TEXT, state TEXT, created_at TEXT, seconds INTEGER, text_en TEXT, text_orig TEXT)`; `public interface IVoiceEngine { Task<VoiceText> TranscribeAsync(string audioPath, string lang, CancellationToken ct); }` with `VoiceText(string English, string Original)`; `public sealed class VoiceService` with `string Begin(Session s, string imei, string lang)`, `void Chunk(Session s, string id, int index, byte[] data)` (max 5 KB, in order, max 3 minutes of audio, bad or missing chunks refused), `void Finish(Session s, string id, int chunkCount)` (queues it), `VoiceState State(Session s, string id)`. Languages: `ta`, `hi`, `en`. One job at a time at low priority; unfinished uploads older than 10 minutes are dropped. Routes `POST /api/followup/voice`, `POST /api/followup/voice/{id}/chunk`, `POST /api/followup/voice/{id}/finish`, `GET /api/followup/voice/{id}` (all `Access.Support`, held devices only).
- Audio is deleted after transcription unless the Lead setting `KeepRecordingsDays` (default 0, max 30) says otherwise; a daily sweep deletes older ones.

- [ ] **Step 1: Write failing tests** with a fake engine: chunks out of order refused; a 6 KB chunk refused; a missing chunk refused at finish; two notes queued run one after the other; audio file gone after success; a Support user cannot read another's voice note; an old unfinished upload is dropped; the fake engine's English and Original texts come back from `State`.
- [ ] **Step 2: Run** contracts. Expected: FAIL.
- [ ] **Step 3: Implement** and add routes and permission lines.
- [ ] **Step 4: Run** contracts. Expected: pass. **Step 5: Commit** `feat: voice note upload and queue`.

### Task 24: Whisper engine and "Install voice model"

**Files:**
- Create: `WhisperEngine.cs`; Modify: `Program.cs`, `FollowupApi.cs` (`POST /api/followup/voice/install`, `GET /api/followup/voice/install`, `Access.Admin`), `Permissions.cs`, `wwwroot/app.js` (Settings card), `tests/Contracts/VoiceEngineTests.cs`

**Interfaces:**
- Produces: `WhisperEngine : IVoiceEngine` running the whisper.cpp program and `ffmpeg` from `data\voice\` with the model chosen in Task 22; for `ta` and `hi` it makes the English text with the translate task and the original text with transcribe in that language; for `en` both are the same text. Install downloads the program, ffmpeg and the model to `data\voice\` with progress, a SHA-256 check against a hash written in the code from the verified download, and an Admin-visible state (`absent`, `downloading n%`, `ready`, `failed: reason`). The PC must not start a job while a TN or APM check round is in its busiest phase if the Task 22 CPU numbers say so.
- Settings shows the size to download before the Admin clicks Install.

- [ ] **Step 1: Write failing tests** with a fake process runner: the right arguments for each language (translate vs transcribe), a non-zero exit gives `failed` with a short message and no audio left behind, a hash mismatch deletes the download and reports it.
- [ ] **Step 2: Run** contracts. Expected: FAIL. **Step 3: Implement.** **Step 4: Run** contracts. Expected: pass.
- [ ] **Step 5: Commit** `feat: Whisper engine and voice model install`.

### Task 25: Record button on the note form

**Files:**
- Modify: `wwwroot/followup.js`, CSS

- [ ] **Step 1: Implement** a Record button with a language picker (Tamil, Hindi, English; remembers the last), a timer and a 3-minute stop, `MediaRecorder` with Opus about 16 kbit/s, upload in 5 KB chunks, "Transcribing..." while polling the state, then the English text fills the note box for the person to edit before saving; the saved note keeps the original-language text and language with it (`voice_en`, `voice_orig`, `voice_lang` columns added by a migration in this task, with a contract test that a saved note returns them and that exports do not).
- [ ] **Step 2: Message when the microphone is blocked or the page is not secure:** "Allow the microphone, and open the page with https." in plain words.
- [ ] **Step 3: Check in the browser pane** with a fake engine started by the smoke server (a canned English text): record, upload, text appears, edit, save, reload shows it.
- [ ] **Step 4: Run** contracts and smoke. **Step 5: Commit** `feat: voice notes on the follow-up note`.

### Task 26: Release 2.14.0 and the final review

- [ ] **Step 1:** Bump versions and README ("NEW IN VERSION 2.14.0"); run every test command; build the installer (`installer/build.ps1`, about 5 minutes) and confirm `dist\APM-Inactive-Automation-Setup.exe` is the new version.
- [ ] **Step 2:** Request one fresh-context review of the whole branch with the Review Focus list above; fix Critical and Important findings with a failing test first.
- [ ] **Step 3:** Commit `feat: version 2.14.0`. Tell the user what is untested against real systems (live SendDeviceCommand, Whisper quality on real audio, remote speed through the relay) and wait for their word before pushing.
