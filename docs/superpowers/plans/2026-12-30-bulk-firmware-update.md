# Bulk firmware update Implementation Plan

**Goal:** The lead's Firmware update page (mockup A): bulk FOTA/MOTA with per-device progress, retry and report.

**Architecture:** `FirmwareRuns` (one background engine, state in SQLite) drives each device through read, ask, send,
confirm, reusing `SmsQueue` and `CommandService` for every send. The page only polls.

**Tech Stack:** .NET 10 minimal API, SQLite, vanilla JS, Kotlin phone app. No new packages.

**Spec:** `docs/superpowers/specs/2026-12-30-bulk-firmware-update-design.md` (approved 30 Dec 2026, with
`GETVDETAILS` and the SIM picker).

## Global Constraints

- 500 devices a run, one run at a time, 10 in progress at once; online = APM data within 15 minutes.
- Ask again at 10 and 20 minutes after the send; give up at 30.
- FTP password never stored, logged, audited, reported or returned.
- Every `/api` route is in `Permissions.cs`, Lead. No inline scripts or styles.
- No commits: the branch carries an open PR and the folder is shared. Version 2.33.0, phone app 1.4.

## Review Focus

- A file name such as `FV_TN1_1.6.4_GND.bin` in a reply must not read as version 1.6.4.
- After FOTA the device reboots and looks offline: MOTA waits, it is not skipped.
- The sending phone is off: the queued SMS expires and the row says so.
- Server restart mid-run: nothing is sent again without Retry.
- A manual SMS already waiting for the device: the run waits for it.

## Task 1: Engine (`FirmwareRuns.cs`, migration, targets)

**Files:** create `FirmwareRuns.cs`, `tests/Contracts/FirmwareRunTests.cs`; modify `FollowupDb.cs` (tables `update_runs`,
`update_devices`, `update_events`, `device_versions`; commands `GETVDETAILS`, `GETMCU`), `Models.cs` (`McuNeoway`,
`McuQuicktel`), `Api.cs` (validation), `tests/Contracts/Program.cs`.

**Produces:**
- `static bool ReplyRules.Failed(string reply)`, `static string? ReplyRules.Version(string reply)`
- `interface IVersionSource { Task<IReadOnlyDictionary<string, ApmVersions>> ReadAsync(IReadOnlyList<string> imeis, DateTimeOffset now, CancellationToken ct); }`
- `FirmwareRuns.CheckAsync(Session, FirmwareRequest, DateTimeOffset, CancellationToken)`, `StartAsync`, `Run(int)`,
  `Events(int, string)`, `Retry(Session, int, string[]?, DateTimeOffset)`, `Stop`, `Report(int)`, `TickAsync`

- [ ] Write tests: reply rules; check and skip reasons; APM confirms; ask then SMS confirms; error reply fails; timeout
      gives unconfirmed / review; FOTA then MOTA; retry; stop; restart; expired SMS; no password in any table.
- [ ] Run `dotnet run --project tests/Contracts`; expected: fails to compile.
- [ ] Implement; run again until the new class passes.

## Task 2: SMS replies and routes

**Files:** `SmsQueue.cs` (keep line breaks, replies for 30 min, `OnReply` hook, no alert for `fw-` batches, `SimChoices`),
`CommandService.cs` (keep line breaks), `FollowupApi.cs`, `Permissions.cs`, `Program.cs`.

- [ ] Add tests to `SmsQueueTests.cs`: line breaks kept, second reply within 30 minutes accepted.
- [ ] Implement and run the contract tests.

## Task 3: Page

**Files:** create `wwwroot/firmware.js`; modify `index.html`, `login.js`, `app.js` (title, view, settings targets),
`styles.css`.

- [ ] Build the page; check it in a browser against a test server.

## Task 4: Phone app and version

**Files:** `phone/.../Sms.kt`, `PollService.kt`, `Rules.kt`, `RulesTest.kt`, `build.gradle.kts`, `ApmIa.csproj`,
`installer/APM-IA.iss`, `README.md`.

- [ ] Forward every reply for 30 minutes; test the reply filter; build the APK if the Android SDK is here.
- [ ] Release build, `python tests/smoke_test.py`, contract tests.
