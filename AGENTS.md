# APM Inactive Automation: guide for AI agents

Read this first. It describes version 2.35.7 (1 Jan 2027). The code wins over this file: check before you rely on a detail, and update this file when you change what it describes.

## 1. What this is

A Windows application for a GPS tracker fleet (about 13,000 vehicle devices, identified by 15-digit IMEI). Each device should report to two servers:

| Server | How the app reads it |
|---|---|
| **TN** (state government portal) | Drives real Google Chrome with Playwright. A person types the CAPTCHA. No API. |
| **APM** (APM Connect) | HTTP API, several IMEIs per request. |

It finds devices that stopped reporting, works out the likely reason, sorts them into categories, and runs the support team's follow-up work (calls, checklists, notes, commands to devices).

One monitoring PC runs everything. Other people reach it through a small relay server.

```
Browser (staff, anywhere) ──https──> Relay server (relay/) <──outgoing WebSocket── Monitoring PC
Other teams' programs ─────https──> /api/v1 on the relay ─────────────────────────> same PC
Android phone (phone/) <── polls for SMS jobs ── Monitoring PC (directly or through the relay)
Desktop window (WebView2) ──> http://127.0.0.1:5188 on the PC
```

## 2. Stack

- .NET 10, ASP.NET Core minimal API, C#. `Nullable` on, **warnings are errors**. One NuGet package: `Microsoft.Data.Sqlite`.
- Front end: plain HTML, CSS and JavaScript in `wwwroot/`. No framework, no build step.
- Workers: Python 3.14 with `playwright` and `openpyxl`, in `workers/`.
- Android app: Kotlin and Jetpack Compose, in `phone/`.
- Installer: Inno Setup 6, in `installer/`. It bundles .NET and Python.
- All C# files are in the repository root, one namespace, `ApmIa`. There is no `src/` folder.

## 3. Where things are

`Program.cs` wires up every service and the security middleware. Start there.

| Area | Files |
|---|---|
| HTTP routes | `Api.cs` (monitor, settings, reports, data API mapping), `AuthApi.cs`, `FollowupApi.cs` |
| Access control | `Permissions.cs` (the one route table), `AuthGuard.cs`, `AuthFlow.cs`, `Users.cs`, `PasswordHasher.cs` |
| State and storage | `StateStore.cs` (`state.json`), `JournalStore.cs` (daily JSONL), `FollowupDb.cs` (SQLite and migrations), `Models.cs`, `FollowupBackup.cs`, `IssueLog.cs` |
| APM | `ApmClient.cs`, `ApmPoller.cs`, `ApmDetails.cs`, `Ais140.cs` (packet parsing) |
| TN | `TnScheduler.cs`, `TnQueue.cs`, `TnRunner.cs`, `TnList*.cs`, `TnReport.cs`, `WorkerTrust.cs` |
| Deciding device state | `StatusRules.cs`, `TransitionDetector.cs`, `MonitorService.cs`, `ReasonEngine.cs`, `EvidenceCollector.cs`, `Categories.cs`, `DeviceType.cs` |
| Follow-up work | `Assignments.cs`, `Followups.cs`, `FreshCheck.cs`, `Sop*.cs`, `Reminders.cs`, `Stopped.cs`, `Escalations.cs`, `Watches.cs`, `Snapshots.cs`, `Alerts.cs`, `FollowupOverview.cs`, `FollowupReport.cs`, `MyReports.cs`, `Dealers.cs`, `DropdownOptions.cs`, `FollowupCodes.cs`, `FollowupLists.cs`, `FollowupMap.cs`, `Contacts.cs` |
| Commands to devices | `Commands.cs`, `CommandService.cs`, `SmsQueue.cs`, `FirmwareRuns.cs`, `SimMake.cs` |
| Data API for other teams | `DataApi.cs`, `docs/api/` |
| Relay | `Relay.cs` (compiled into both the app and the relay), `RelayAgentService.cs`, `relay/` |
| Voice notes | `Voice.cs`, `WhisperEngine.cs` |
| Reports and Excel | `Reports.cs`, `Xlsx.cs`, `workers/report_xlsx.py`, `workers/status_xlsx.py` |
| Health and process | `WatchdogService.cs`, `SleepGuard.cs`, `AutoStart.cs`, `DesktopProgram.cs`, `Start-Supervisor.ps1` |
| Screens | `wwwroot/login.js` (loads first), `app.js` (dashboard and settings), `followup.js` (My work, Follow-up) |
| TN browser scripts | `workers/tn_check.py`, `tn_keepalive.py`, `tn_list.py`, `tn_walk.py`, `tn_state.py`, `launch_*.py`, `worker_recovery.py` |

Design documents and plans: `docs/superpowers/specs/` and `docs/superpowers/plans/`, named by date. User guides: `docs/*.docx`. `README.md` and `installer/README-Installed.txt` cover installation; parts of `README.md` are older than the current version.

## 4. How a device's state is decided

1. Each server gives `Active`, `Inactive` or `Unknown` (`StatusRules.cs`). The default cutoff is 2 hours since last data. A failed or unreadable check is `Unknown`, never `Inactive`.
2. A change to inactive is confirmed by a second reading before it becomes an event.
3. `Categories.cs` gives every category that matches:

| Code | Meaning |
|---|---|
| A1 | Live on APM, not live on TN |
| A2 | Flapping (3 or more offline events in 48 h) |
| A3 | Live on TN, not live on APM |
| B1 | Main power disconnected |
| B2 | Internal battery not charging |
| B3 | Weak signal or few satellites |
| B4 | No data or logs on APM |
| B5 | Stopped with no visible cause |
| B6 | Offline longer than 10 days |
| C1 | Untagged on TN: not checked, left out of counts |

A device is followed up under one main category, in the order in `Categories.MainOrder`. Thresholds are in `MonitorSettings` (`Models.cs`). Counts on every screen must follow the same rule (`tests/Contracts/CountTests.cs`).

Device type comes from the IMEI only: `8618500…` is Neoway, everything else Quicktel.

All times shown to people are India time (IST). Times from TN and APM are India time.

## 5. Accounts and access

Roles: `Support` < `Lead` < `Admin`. An admin can grant a Support person extra pages (devices, reports, dealers, overview).

- **Every `/api` route needs a line in `Permissions.cs`**, written with the same template as its `Map` call. An unlisted route is refused to everyone, and a test fails.
- Services check ownership again (for example, Support sees contact details only for devices they hold). Hiding a button is not security.
- Non-GET requests need the header `X-APM-Request: local`.
- The server listens on loopback only and rejects other hosts.
- Through the relay, only what `RelayRules.Allowed` in `Relay.cs` lists gets through. A new remote screen or route may need a line there, and then the relay server must be updated too.

## 6. Rules you must not break

1. **Customer owner, address and mobile** appear only in the follow-up "Customer and dealer" card, and each view is audited without the values. Never put them in reports, Excel exports, lists, `state.json`, logs, diagnostics, audit rows, the data API or test fixtures.
2. **The data API is read-only** and never returns owner, address, mobile, notes or raw packets. Every call needs a key; only a hash of the key is stored.
3. **Commands reach real vehicles.** Never send a command, SMS or firmware update to a real device while developing or testing. Use the fakes.
4. **Secrets** (TN and APM logins, FTP password, API keys, tokens) are never logged or committed. Saved logins are encrypted per Windows user (`CredentialVault.cs`).
5. **The CAPTCHA is typed by a person.** Do not automate it.
6. **Database changes are new entries at the end of `Migrations` in `FollowupDb.cs`.** Never edit an existing one. Audit rows, follow-up entries and checklist versions are append-only.
7. A damaged `followup.db` is left as it is; monitoring must keep running.
8. `data/` on a development PC can hold real credentials and real fleet data. Do not read it into outputs, copy it or delete it. The repository is public.

## 7. Build, test, run

Run from the repository root (PowerShell).

```powershell
dotnet build ApmIa.csproj -c Release
```

```powershell
dotnet run --project tests/Contracts
```

Other checks, each run on its own:

| Command | Covers |
|---|---|
| `python -B tests/smoke_test.py` | Built app on port 5198 with a fake APM (5199) and fake TN |
| `python -B tests/test_workers.py` | Worker logic with fake pages |
| `python -B tests/test_tn_pages.py` | TN page helpers against `tests/fake_portal.html` in headless Chrome |
| `python -B tests/test_firmware_xlsx.py` | Excel upload on Firmware update, in headless Chrome |
| `python -B tests/test_installer.py` | Installer script |
| `python -B tests/test_report_xlsx.py`, `tests/test_status_xlsx.py` | Excel writers |
| `python -B tests/test_supervisor.py` | A hung server is restarted |

About the contract tests:

- They are a plain console program, not xUnit. Each class has `Run()` and throws on failure. Add one `XTests.Run();` line to `tests/Contracts/Program.cs`.
- `FinishTests` and `OverviewTests` depend on the date and currently fail; the first failure stops the run. To run the rest, comment those two lines out, then restore them. Do not commit them commented out.

**Running the app safely:** `Start.cmd` uses port 5188 and the real `data\` folder, and can log the real monitoring out of TN. To try changes, run a throwaway instance instead:

```powershell
$env:ASPNETCORE_ENVIRONMENT='Testing'; $env:APM_IA_TEST_PORT='5298'; $env:Monitor__DataDirectory="$env:TEMP\apmia-dev"; $env:Monitor__RequireChromeWorkers='false'; $env:Monitor__ApmApiUrl='http://127.0.0.1:9/apm'; $env:Monitor__CommandApiUrl='http://127.0.0.1:9/cmd'; $env:APM_IA_TEST_ADMIN_PASSWORD='dev-only-password-123'; dotnet run --project ApmIa.csproj
```

Sign in as `test-admin`. That account and password work only in the `Testing` environment. Leave the logins in Settings empty.

## 8. Release

1. Set the same version in `ApmIa.csproj`, `installer/APM-IA.iss` and the `?v=` tags in `wwwroot/index.html` and `wwwroot/login.js`. Browsers cache `?v=` files for a day, so a stale tag hides new screens; a test enforces the match.
2. Add a note to `installer/README-Installed.txt`.
3. Run the tests, then build the installer (needs Inno Setup 6 and the cached vendor installers it names):

```powershell
powershell -File installer\build.ps1
```

4. Output: `dist\APM-Inactive-Automation-Setup.exe` (not in git). A built installer is not installed: someone runs it on the monitoring PC.
5. The relay is deployed separately (`relay/README.md`, `docs/Relay-Update-Steps-2.34.0.md`).

## 9. How to work here

- Change as little as the task needs, and follow the pattern already in the neighbouring code.
- Write the test first for behaviour changes; each feature has a matching file in `tests/Contracts/`.
- Screen changes: show a mockup and get the owner's approval. Do not change colours or layout that were not approved.
- Commit, push, open or merge pull requests only when asked. Branch from `main`.
- Other sessions or people may share a working folder: read `git diff --stat` before you commit.
- Do not commit diagnostics ZIPs or `.opencode/`.
- Report plainly what was not tried against real TN, APM, devices or a phone.

## 10. Known gaps (31 Dec 2026)

- Two date-dependent test groups fail (section 7). Two watched-device tests were also reported failing by an earlier session.
- The cause of a server freeze (handled by a restart since 2.29.1) is unknown.
- Check now on My devices and bulk firmware update have not been tried with real logins, devices or a phone.
- Firmware reply rules in `FirmwareRuns.cs` should be tightened once real replies are seen.
- Checking other states' portals was planned (`2026-12-16-multi-state`) and never built.
