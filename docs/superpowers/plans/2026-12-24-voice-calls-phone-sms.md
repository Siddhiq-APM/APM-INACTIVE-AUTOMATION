# Customer calls from the app, with recording, and SMS commands from a company phone: Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A Support person presses **Call** on a follow-up card, talks to the customer through the browser (headset), the whole call is recorded and saved on the device's follow-up, and a Lead can send SMS commands to devices from a company Android phone.

**Architecture:** Two separate pieces. (1) Calls: the browser softphone uses a licensed telephony provider's browser SDK; the provider dials the customer's mobile and records. The monitoring PC (not the browser, not the relay) holds the provider key, starts calls, polls the provider for finished calls, downloads the recordings and serves them with an audit entry per listen. (2) SMS: a small private Android app polls our server for queued SMS commands and sends them from its SIM. Calls cannot be recorded on a phone, so they never go through the phone.

**Tech Stack:** .NET 10 loopback server (existing), SQLite `followup.db` migrations, vanilla JS (CSP: no inline script; the provider SDK host must be added to `script-src` and `connect-src`/`media-src`), a provider REST API behind one interface, Kotlin Android app (new `phone/` folder).

**Spec:** this document (design agreed in conversation on 2026-12-24: click on card, browser call with headset, always record, hide the customer's number, Lead/Admin hear all, Support own, 12 months, outbound only first; SMS commands via a company Android phone).

## Decisions already made (from the user)
- Recording every call is a must, so calls go through a provider, never through a phone.
- Outbound calls only in version one. No inbound, campaigns or transcripts yet.
- The customer's number is never shown to Support or returned to the browser: the server looks it up and dials.
- "This call may be recorded" is played to the customer at the start of every call, configured in the provider's call flow and not switchable from the app.
- Lead and Admin may hear any recording, Support only their own calls, every listen audited, kept 12 months then deleted.
- SMS commands through the company phone's SIM (Android only, private install).

## Still open (Task 0 closes them; nothing is built before)
- **Provider** (not chosen) and **call volume** (calls per day, average minutes). They set cost and storage.
- **Telecom rules** for a browser-to-mobile call and the caller ID shown. Must be confirmed with the provider.
- **Whether devices accept SMS commands only from allowed numbers** (then the phone's number must be on that list), and the SIM plan's SMS cost and limits.
- **Trusted certificate for browsers over the relay.** The relay uses a self-signed certificate; the microphone needs a secure page. On the monitoring PC (`localhost`) it works; over the relay each browser must trust the relay certificate (already the rule today) and we test the microphone prompt there.

## Global Constraints
- Customer owner/mobile/address and raw packets only on the follow-up card for held devices (Lead/Admin any), audited; never in lists, exports, logs, diagnostics, test output or a browser response for the dial number. Tests use invented numbers only.
- Provider key lives only in `CredentialVault` (portal id `call-provider`), never shown, logged or in diagnostics.
- Every start of a call, end of a call, listen, delete and phone pairing is written to the audit with labels only (never a number, never recording content).
- Recordings are stored outside `wwwroot`, not in Excel, not in diagnostics, not in backups unless the user chooses.
- Commands sent by SMS obey the existing rules: no whitespace except the fixed `SET FOTA ` / `SET MOTA ` words, `SETMRESET`, `MRESET`, `SET DEFAULT`, `VRESET`, `SET DFTP` never sent, only after the one-device live test.
- Times are IST. Keep file line endings. Version bump recipe as in earlier releases (csproj, iss, test_installer, README, `?v=`).
- TDD: a failing test first for every server task; the Android app has unit tests for its queue and rule checks.

## Review Focus
- A call that drops before the provider finishes the recording: the call is shown as "recording missing" (never silently absent), and a Lead sees the count.
- Provider down or key wrong: the Call button says why and nothing is dialled; no half-created call row.
- Two people or two tabs pressing Call on the same device at once: only one call at a time per device and per agent.
- Customer number missing (not in TN or APM) or malformed: refused with a plain message; the number never appears in the reply or the logs.
- A Support person asking for another person's recording (by guessing an id): refused and audited.
- Retention: recordings older than 12 months are deleted with their file, and the call row keeps only who/when/duration.
- Phone offline or SMS not delivered: the queued command expires after a short time and says so, and is never sent twice.
- Provider's recording link needs the provider key to download: the PC downloads and stores it once; links are never given to the browser.

## File Structure
- Create `Calls.cs` (CallService, `ICallProvider`, provider adapter), `CallRecordings.cs` (download, store, listen, retention), `SmsQueue.cs` (queue, phone pairing and tokens), `tests/Contracts/CallTests.cs`, `tests/Contracts/SmsQueueTests.cs`, `wwwroot/calls.js` (card UI, softphone), `phone/` (Android app).
- Modify `FollowupDb.cs` (migrations), `FollowupApi.cs` and `Permissions.cs` (routes), `Program.cs` (wiring, CSP), `wwwroot/followup.js` and `wwwroot/app.js` (Call button, Settings > Calls), `Contacts.cs` (a server-only `DialNumber(imei)`), `AuthGuard.cs` or CSP header code (provider hosts), README, both guides.

---

### Task 0: Choose the provider and close the open points (no code)

**Files:** Create `docs/superpowers/specs/2026-12-24-calls-provider-notes.md` (answers and the chosen provider).

- [ ] **Step 1:** Ask 2 to 3 India-licensed providers the same list: browser (WebRTC) SDK for agents, outbound to Indian mobiles allowed and under which rules, recording on every call with a start announcement, which number or caller ID the customer sees, a call-detail API we can poll (so no public webhook is needed), recording download API and retention, price per minute and per month, test account.
- [ ] **Step 2:** Ask the device vendor whether SMS commands are accepted only from allowed numbers, and check the SIM plan's SMS limits.
- [ ] **Step 3:** Record the answers and the choice in the notes file; the user approves it. Expected: a chosen provider, a price estimate for the stated volume, and a yes or no on each open point above.

### Task 1: Data, settings and the provider interface

**Files:** Modify `FollowupDb.cs`, `Models.cs`, `Api.cs` (settings validation); Create `Calls.cs`; Test `tests/Contracts/CallTests.cs`.

**Interfaces:**
- Produces: `interface ICallProvider { Task<CallStart> StartAsync(string agentRef, string customerNumber, string reference, CancellationToken ct); Task<IReadOnlyList<ProviderCall>> FinishedSinceAsync(DateTimeOffset since, CancellationToken ct); Task<Stream?> RecordingAsync(string providerCallId, CancellationToken ct); }`; tables `calls(id, imei, user_id, started_at, ended_at, seconds, state, provider_call_id, recording_file, outcome)` and `call_listens(id, call_id, user_id, at)`; settings `CallRetentionDays = 365`, `CallsOn = false`.

- [ ] **Step 1:** Failing tests: migration creates both tables; settings validation refuses retention below 30 or above 3650; a `FakeCallProvider` is usable in tests.
- [ ] **Step 2:** Run `dotnet run --project tests/Contracts -c Release`. Expected: FAIL on missing tables and fields.
- [ ] **Step 3:** Add the migration, the settings fields with validation, and the interface plus the fake. The real adapter is written after Task 0 names the provider.
- [ ] **Step 4:** Run the tests. Expected: ALL PASSED. Commit.

### Task 2: CallService, the call rules, and number hiding

**Files:** Modify `Contacts.cs`, `FollowupApi.cs`, `Permissions.cs`; Create CallService in `Calls.cs`; Test `CallTests.cs`.

**Interfaces:**
- Consumes: `ICallProvider`, `ContactStore`/`ApmDetails` (owner mobile, server-side only), `AssignmentService` (who holds the device), `Audit`.
- Produces: `Task<CallStartResult> CallService.StartAsync(Session s, string imei, CancellationToken ct)` returning `{ callId, token }` for the browser SDK (never a number); `POST /api/calls/start`, `POST /api/calls/{id}/end`, `GET /api/calls/imei/{imei}` (calls for a device, without numbers); `Contacts.DialNumber(imei)` is `internal` and has no endpoint.

- [ ] **Step 1:** Failing tests: Support must hold the device, Lead/Admin any; refused when `CallsOn` is false, the provider key is missing, or no valid mobile number exists; the response and every audit/log row contain no number (assert against an invented number); one active call per device and per agent; the call row is created only after the provider accepts; a follow-up note "Call: connected 4 min" is added on end with no number.
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement `StartAsync`, `DialNumber` (digits only, India format check, `internal`), the three routes and their `Permissions` entries (Support and above).
- [ ] **Step 4:** Run. Expected: ALL PASSED. Commit.

### Task 3: Finished calls and recordings

**Files:** Create `CallRecordings.cs`; Modify `Program.cs` (hosted poller), `FollowupApi.cs`; Test `CallTests.cs`.

**Interfaces:**
- Produces: a poller that every 30 s asks `FinishedSinceAsync`, updates `calls` (ended_at, seconds, state `done`, `missed`, `recording missing`), downloads each recording once to `<data>\call-recordings\<id>.<ext>`; `GET /api/calls/{id}/recording` streams it and writes `call_listens`; nightly retention delete.

- [ ] **Step 1:** Failing tests: a finished call without a recording becomes `recording missing`; a recording is stored once and not re-downloaded; a Support person can stream only their own call, a Lead any, anyone else gets a refusal and an audit entry; each stream writes one `call_listens` row; calls older than the retention have the file deleted and the row kept; the folder is not under `wwwroot` and not included in diagnostics.
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement the poller, storage, route and retention; exclude the folder from the diagnostics ZIP and the report workbooks.
- [ ] **Step 4:** Run. Expected: ALL PASSED. Commit.

### Task 4: The Call button and softphone on the follow-up card

**Files:** Create `wwwroot/calls.js`; Modify `wwwroot/followup.js`, `wwwroot/index.html`, the CSP header code; Test: contract test for the CSP header, then a manual acceptance on the practice copy.

- [ ] **Step 1:** Failing test: the CSP header allows only the chosen provider's hosts for script, connect and media, and nothing else changes.
- [ ] **Step 2:** Implement the card block: Call button (disabled with the reason when not allowed), a microphone check, state (calling, connected, ended), Hang up, and a list of this device's calls with a Play button. The customer number is never in the page.
- [ ] **Step 3:** Acceptance on the practice copy with a provider test account and an invented number: the call connects, the announcement plays, the call appears with its recording, a Support person cannot play another person's call. Also test the microphone prompt over the relay with the relay certificate installed.
- [ ] **Step 4:** Commit.

### Task 5: Settings, reports and guides

**Files:** Modify `wwwroot/app.js` (Settings > Calls: on/off, provider key, retention), `Reports.cs` or `MyReports.cs` (counts and minutes only), README, both guide scripts.

- [ ] **Step 1:** Failing tests: the call report holds counts, minutes, outcome and `recording missing`, and no number, no recording; the saved key is never returned by `GET /api/settings`.
- [ ] **Step 2:** Implement, update the guides with screenshots from the practice copy, bump the version, rebuild the installer. Expected: tests ALL PASSED, installer ProductVersion bumped. Commit.

### Task 6: SMS commands from a company Android phone

**Files:** Create `SmsQueue.cs`, `tests/Contracts/SmsQueueTests.cs`, `phone/` (Kotlin app); Modify `FollowupApi.cs`, `Permissions.cs`, `wwwroot/followup.js` (a "Send by SMS (phone)" choice next to the existing Send).

**Interfaces:**
- Produces: tables `phones(id, name, token_hash, paired_by, paired_at, last_seen)` and `sms_queue(id, imei, user_id, command_id, created_at, expires_at, state, delivered_at, reply)`; phone routes `POST /api/phone/pair` (one-time code), `GET /api/phone/next`, `POST /api/phone/{id}/result` with a bearer token; the command text is built on the server with the same rules and checks as `CommandService` and is given to the phone only when it fetches the job.

- [ ] **Step 1:** Failing tests: only Lead/Admin may queue an SMS command; the same refusals as today (not switched on, not held, forbidden commands, whitespace rule); the text never appears in the audit or logs, only the label; a job expires after 10 minutes and is never handed out twice; a phone token cannot call any other route; a wrong or reused pairing code is refused; the device's SIM number comes from APM details server-side and is never returned to the browser.
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement the server side. Then the Android app: pair with a code, poll over HTTPS (the relay address and its pinned fingerprint, as the PC does), send with `SmsManager`, read the device's reply SMS from its number, post the result. Unit-test the queue handling and the rule check in the app.
- [ ] **Step 4:** Run the server tests, then the one-device live test on a device you name before the command is switched on. Commit. Expected: ALL PASSED, and the live test result recorded.

---

## Order and size
Task 0 first (needs the user and the provider). Tasks 1 to 5 are one release (call feature, about a week of work once the provider is known); Task 6 is a second release. Nothing is built before Task 0 is approved.

## Not verified (from the diagnosis)
No provider's rules, price or API has been checked. The microphone prompt over the relay's self-signed certificate is untested. Whether devices accept SMS commands from any number is unknown.
