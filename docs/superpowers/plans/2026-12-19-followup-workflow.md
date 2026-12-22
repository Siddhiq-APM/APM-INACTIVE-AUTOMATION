# Follow-up Workflow Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add accounts (admin, team lead, support) and a strict follow-up workflow (assignment, claims, checklists, fresh checks, reminders, hand-over, escalation, relapse watch) to the monitoring app, reachable remotely through the relay.

**Architecture:** One SQLite file (`followup.db`) in the data directory, opened by the existing .NET server; services and endpoints sit beside the current ones. Every `/api` request passes one authorization guard (default deny). The relay allowlist grows by login and follow-up routes only. Monitoring, TN and APM checks keep running with no session.

**Tech Stack:** .NET 10 minimal API, `Microsoft.Data.Sqlite` (only new package), vanilla JS (CSP: no inline script or style), Python fake workers for smoke tests.

**Spec:** `docs/superpowers/specs/2026-12-19-followup-workflow-design.md` (rules 1 to 15, roles table, "Calls made after the builder check"). Read it first; rule numbers below refer to it.

## Global Constraints

- Server only ever listens on loopback; the existing host check, CSP headers and `X-APM-Request` header on non-GET stay.
- Every `/api` route and page needs a session except `GET /api/health`, the login page, `POST /api/auth/login`, and `POST /api/auth/setup` (loopback only, only while no admin exists). No loopback bypass.
- Roles are `Support < Lead < Admin`. The permission table lives in one place (`Permissions`) and is default-deny: a route with no entry is refused.
- Passwords: PBKDF2-SHA256 (`Rfc2898DeriveBytes.Pbkdf2`), random 16-byte salt per user, iteration count from current OWASP guidance stored in the hash string. Session token 32 random bytes, only its SHA-256 stored. Cookie `HttpOnly; SameSite=Strict; Path=/`, `Secure` when served over HTTPS. Idle 8 h, absolute 12 h, lockout 15 min after 5 failures.
- No password, token or hash in any log, issue log, diagnostics ZIP, exception text or test output. Tests use invented values.
- Every data-changing service call writes one `audit` line through `Audit.Write`; `audit` and `followup_entries` are append-only, enforced by SQLite triggers that `RAISE(ABORT)` on UPDATE and DELETE.
- Day boundaries ("today", "yesterday", quota) use IST (`JournalStore.IstDay`).
- Test environment only (`ASPNETCORE_ENVIRONMENT=Testing`): a seeded test admin so existing smoke tests still log in. A real build contains no default account.
- TN only. No device commands, SMS, e-mail, owner names, addresses or phone numbers.
- All existing suites keep passing: `dotnet run --project tests/Contracts -c Release`, `python tests/test_workers.py`, `python tests/test_tn_pages.py`, `python tests/test_installer.py`, `python tests/test_report_xlsx.py`, `python tests/smoke_test.py`.
- Edit files preserving each file's line endings (repo mixes LF and CRLF). Build with `dotnet build ApmIa.csproj -c Release`.

## Review Focus

1. A deactivated user's open sessions must stop working at once (next request 401), and their open work must have moved (rule 4).
2. Two people claiming or being assigned the same device at the same moment: exactly one wins, never two open assignments (rule 5).
3. The session cookie through the relay: only the session cookie is forwarded and set back, with `HttpOnly` kept; no other viewer header reaches the PC; no remote login over plain HTTP.
4. The database file locked, corrupt or missing at start: login fails closed with a clear message, monitoring and checks keep running, nothing is silently recreated over a corrupt file.
5. A device removed from the app, or marked off TN, while assigned or while a follow-up is open (no orphan rows, no crash, history kept).
6. The IST midnight boundary: a reminder due at 23:59 IST, a claim at 00:01 IST, "unfinished from yesterday" on a night shift.
7. Backup: the database is now the record of who did what; a nightly consistent copy (`VACUUM INTO`, 14 kept) is part of Task 5 (my call, the design is silent).

---

## Phase 1: Accounts and the guard (version 2.0.0)

### Task 1: Database, users, sessions, password hashing

**Files:**
- Create: `FollowupDb.cs`, `Users.cs`, `PasswordHasher.cs`
- Modify: `ApmIa.csproj` (add `Microsoft.Data.Sqlite`), `Program.cs` (register services)
- Test: `tests/Contracts/AuthTests.cs`, register in `tests/Contracts/Program.cs`

**Interfaces:**
- Produces: `enum Role { Support = 0, Lead = 1, Admin = 2 }`
- Produces: `sealed class FollowupDb(IOptions<MonitorOptions>, IWebHostEnvironment)` with `SqliteConnection Open()` (WAL, `foreign_keys=ON`, busy timeout 5 s), `void Migrate()` (idempotent, `PRAGMA user_version`), property `string Path`.
- Produces: `static class PasswordHasher { string Hash(string password); bool Verify(string password, string stored); }`
- Produces: `sealed class Audit(FollowupDb db) { void Write(long? userId, string action, string? imei, string? detail); }` and a `settings(key, value)` table read through `FollowupDb.Setting(string key, string fallback)` (`ClaimLimit` 100, `WatchDays` 7).
- Produces: `sealed record User(long Id, string Username, string DisplayName, Role Role, bool Active, bool MustChange)`
- Produces: `sealed class UserService(FollowupDb db)`: `User Create(string username, string displayName, Role role, string oneTimePassword)`, `User? Authenticate(string username, string password, DateTimeOffset now)` (null on wrong password, inactive or locked), `void ChangePassword(long id, string newPassword)`, `void ResetPassword(long id, string oneTimePassword)` (sets MustChange), `void Deactivate(long id)` (also deletes the user's sessions), `bool AnyAdmin()`, `IReadOnlyList<User> List()`.
- Produces: `sealed class SessionService(FollowupDb db)`: `string Start(long userId, DateTimeOffset now)` returns the raw token; `Session? Find(string token, DateTimeOffset now)` (slides idle expiry, enforces absolute 12 h, rejects inactive users); `void End(string token)`. `sealed record Session(long UserId, string Username, string DisplayName, Role Role, bool MustChange)`.

- [ ] **Step 1: Failing tests** in `AuthTests.cs`, each with a name that states the rule: `hash_is_salted_and_verifies` (same password twice gives different strings, both verify, a wrong one fails, a malformed stored string fails without throwing); `password_never_stored_in_clear` (after `Create`, no byte of `followup.db` contains the password); `lockout_after_five_failures` (5 wrong then the right password within 15 min returns null, after 15 min returns the user); `session_idle_and_absolute_expiry` (7 h 59 m idle ok, 8 h 1 m idle gone; activity every hour still dies at 12 h); `token_stored_hashed` (raw token not in the file; `Find` with a changed character returns null); `deactivate_kills_sessions` (rule 14, Review Focus 1); `reset_forces_change`; `audit_is_append_only` (UPDATE and DELETE on `audit` throw).
- [ ] **Step 2:** `dotnet run --project tests/Contracts -c Release`. Expected: compile errors for the missing types, then FAIL.
- [ ] **Step 3:** Implement the types above. Schema v1: `users`, `sessions(token_hash PK, user_id, created_at, last_seen_at)`, `login_attempts(username, at, ok)`, `audit(id, at, user_id, action, imei, detail)` with the two triggers, `settings(key PK, value)`. Migrations are numbered scripts applied in order inside a transaction.
- [ ] **Step 4:** Run the contract tests. Expected: ALL PASSED.
- [ ] **Step 5:** Commit `feat: accounts database, password hashing, sessions`.

### Task 2: Permissions and the guard

**Files:**
- Create: `Permissions.cs`, `AuthGuard.cs`
- Modify: `Program.cs` (guard in the middleware pipeline after the existing checks, before `next`), `Api.cs` (nothing changes in handlers)
- Test: `tests/Contracts/PermissionTests.cs`

**Interfaces:**
- Consumes: `SessionService.Find`, `Role`.
- Produces: `static class Permissions { Role? MinimumRole(string method, string path); }` returning `null` for "no session needed", and throwing nothing for unknown routes (unknown means default deny, see test). Also `static bool Public(string method, string path)`.
- Produces: middleware that reads the `apm_session` cookie, calls `Find`, puts `Session` in `HttpContext.Items["session"]`, answers 401 (no or bad session), 403 (role too low, writes an `audit` line `denied`), 428 (`MustChange` and the route is not `/api/auth/*`).

- [ ] **Step 1: Failing tests:** `every_route_has_a_policy` (enumerate `app.Services.GetRequiredService<EndpointDataSource>()` routes from `Api.Map` and the relay routes; each `/api` route must have an explicit entry in `Permissions`, so adding a route without a policy fails this test); `matrix_matches_the_design` (table-driven over the design's roles table: Support gets `GET /api/status`, `/api/devices`, `/api/events`, `/api/categories`, `/api/issues`; is refused `/api/settings` POST, `/api/credentials`, `/api/monitor/start`, `/api/data/clear`, `/api/diagnostics.zip`, `/api/reports/*.xlsx`; Lead gets reports, refused settings and users; Admin gets all); `no_session_is_401`; `must_change_blocks_everything_else_428`; `denied_is_audited`; `unlisted_route_is_denied` (a made-up `/api/zzz` returns 403 for Admin).
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement. Default deny: any `/api` route with no entry needs `Admin`.
- [ ] **Step 4:** Run. Expected: ALL PASSED.
- [ ] **Step 5:** Commit `feat: role guard on every api route`.

### Task 3: Login endpoints, first admin, page login, `/api/me`

**Files:**
- Create: `AuthApi.cs`, `wwwroot/login.js`
- Modify: `Api.cs` (call `AuthApi.Map`), `wwwroot/index.html` and `wwwroot/app.js` (login gate, role badge, hide controls the role cannot use, logout), `DesktopProgram.cs` if the first-admin form needs the desktop window (it does not: the page is loaded in the same WebView).
- Test: `tests/Contracts/AuthApiTests.cs`, smoke steps in `tests/smoke_test.py`

**Interfaces:**
- Produces: `POST /api/auth/setup {username, displayName, password}` (loopback, only while `AnyAdmin()` is false, else 409), `POST /api/auth/login {username, password}` returns `{role, displayName, mustChange}` and sets the cookie (generic error text for wrong user and wrong password, 429 when locked), `POST /api/auth/logout`, `POST /api/auth/password {current, next}`, `GET /api/me`, admin-only `GET/POST /api/users`, `POST /api/users/{id}/reset`, `POST /api/users/{id}/deactivate` (this task: deactivate without the move-work rule, Task 7 adds it).
- Password policy: at least 12 characters, not equal to the username; one failing message, no list of which rule.

- [ ] **Step 1: Failing tests:** `setup_works_once_then_409`; `setup_refused_from_non_loopback`; `login_sets_httponly_samesite_cookie`; `login_error_is_generic` (wrong user and wrong password give the same body and similar time budget); `logout_ends_session`; `me_returns_role`; `users_endpoints_admin_only`; `password_policy_enforced`; smoke: Testing build seeds one admin from the test harness (never in a real build), existing smoke steps call through a logged-in `call()`.
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement endpoints and the page: a login view shown when `/api/me` is 401, the first-admin form when `GET /api/auth/state` says `{setupNeeded:true}`; app.js keeps working but hides Settings/Upload/Start-Stop and similar controls by role (the guard is the real protection).
- [ ] **Step 4:** Contract and smoke suites. Expected: ALL PASSED, SMOKE PASSED.
- [ ] **Step 5:** Commit `feat: login, first admin, users, role-aware page`.

### Task 4: Relay carries login and follow-up routes; HTTPS gate

**Files:**
- Modify: `Relay.cs` (`RelayRules.Allowed` and the agent's forwarding), `RelayAgentService.cs`, `relay/Program.cs`, `Models.cs` or `RelayConfig` (a `RemoteLogin` switch)
- Test: `tests/Contracts/RelayTests.cs` (extend), smoke relay steps if present

**Interfaces:**
- Produces: `RelayRules.Allowed(method, target)` additionally allows `POST /api/auth/login`, `POST /api/auth/logout`, `POST /api/auth/password`, and every `/api/followup/**` (any method). Everything else stays GET/HEAD allowlist only. Body limit 256 KB.
- Forwarding: the relay passes only the `Cookie` request header reduced to `apm_session=...`, and returns only a `Set-Cookie` for `apm_session`. The agent sends `X-ApmIa-Remote: 1` as today; the PC refuses `POST /api/auth/setup` and every `/api/users*` route when that header is present.
- HTTPS gate: `RelayConfig.RemoteLogin` can only be switched on when the configured relay address is `wss://`. While off, a remote login attempt gets 403 `remote login not enabled`.

- [ ] **Step 1: Failing tests:** `login_route_allowed_for_post_only`; `settings_and_credentials_still_blocked_on_relay`; `followup_routes_allowed`; `only_session_cookie_forwarded` (a request with `Cookie: a=1; apm_session=x; b=2` reaches the PC as `apm_session=x`); `set_cookie_other_than_session_dropped`; `setup_and_users_refused_when_remote`; `remote_login_refused_on_plain_ws` (Review Focus 3).
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement in the shared `Relay.cs` so both sides use one rule set; update the relay README note about HTTPS.
- [ ] **Step 4:** Run contract suite. Expected: ALL PASSED.
- [ ] **Step 5:** Commit `feat: relay carries login and follow-up requests behind an https gate`.

### Task 5: Phase sweep, backup, release 2.0.0

**Files:**
- Create: `FollowupBackup.cs` (hosted service)
- Modify: `ApmIa.csproj`, `installer/APM-IA.iss`, `tests/test_installer.py` (version 2.0.0), `installer/README-Installed.txt` (first admin, roles), `Program.cs`
- Test: `tests/Contracts/BackupTests.cs`; all suites

**Interfaces:**
- Produces: `FollowupBackup` writes `data/backups/followup-YYYY-MM-DD.db` once a day (IST) with `VACUUM INTO`, keeps 14, refuses to overwrite an existing day.

- [ ] **Step 1: Failing tests:** `backup_is_consistent_copy` (open the copy, same user count), `keeps_fourteen`, `locked_or_corrupt_database_fails_closed` (Review Focus 4: login returns 503 with a clear message; monitor still starts; the corrupt file is renamed `.corrupt-<time>` only after a copy is kept).
- [ ] **Step 2 to 4:** run, implement, run. Then all suites; build installer (keep 1.4.0 as `-1.4.0.exe`).
- [ ] **Step 5:** Commit `feat: nightly database backup; version 2.0.0`.

**GATE 1.** The operator installs 2.0.0 on the monitoring PC, creates the first admin, and confirms the relay certificate (HTTPS) before `RemoteLogin` is switched on. Record: login works on the PC, a support test user cannot reach settings, remote login works only over HTTPS. Go on with the operator's OK.

---

## Phase 2: Assignment (version 2.1.0)

### Task 6: Main category, batches, claims, assignment

**Files:**
- Create: `Assignments.cs`, `Alerts.cs`
- Modify: `Categories.cs` (add `Main`), `FollowupDb.cs` (migration 2: assignments, batches, alerts)
- Test: `tests/Contracts/AssignmentTests.cs`

**Interfaces:**
- Produces: `static string? Categories.Main(IEnumerable<string> codes)` using the order A1, A2, B4, B1, B2, B3, B6, B5.
- Produces: `sealed class AlertService(FollowupDb db)`: `void Raise(long toUserId, string kind, string subject, string? imei = null, DateTimeOffset? dueAt = null)`, `IReadOnlyList<Alert> For(long userId, bool unreadOnly)`, `void MarkRead(long userId, long alertId)` (only own alerts); kinds are constants in `AlertKind`; table `alerts(id, to_user_id, kind, subject, imei, created_at, due_at, read_at)`.
- Produces: `sealed class AssignmentService(FollowupDb db, StateStore store, AlertService alerts)`:
  `IReadOnlyList<string> Unassigned(string category, int take)` (open category periods whose main category is `category` and that have no open assignment; ordered by category start time then IMEI);
  `Batch Claim(Session by, string category, int n, DateTimeOffset now)` (any role; one transaction; refuses above the person's open limit, default 100, `settings` row `ClaimLimit`);
  `Batch Assign(Session by, long assigneeId, string category, int n)` (Lead or Admin only, else `Forbidden`);
  `void AssignDevice(Session by, string imei, long assigneeId)`.
  `sealed record Batch(long Id, string Category, long AssigneeId, string Mode, IReadOnlyList<string> Imeis)`.
- Schema: `assignments(id, imei, category, assignee_id, batch_id, mode, assigned_by, assigned_at, released_at, release_reason, hold_until)` with `CREATE UNIQUE INDEX one_open_per_imei ON assignments(imei) WHERE released_at IS NULL`; `batches(id, category, assignee_id, by_id, mode, day, size)`.

- [ ] **Step 1: Failing tests:** `main_category_order`; `claim_takes_only_unassigned` (rule 5: devices assigned to someone else are never returned); `two_parallel_claims_get_different_devices` (20 tasks, a pool of 100, N=10 each: no IMEI twice; Review Focus 2); `claim_refused_over_limit`; `support_cannot_assign` (rule 2); `lead_and_admin_can_assign_next_50`; `claim_alerts_lead`; `device_removed_from_app_releases_assignment` (Review Focus 5); `unassigned_excludes_devices_with_an_open_assignment_even_on_hold`.
- [ ] **Step 2 to 4:** run (FAIL), implement, run (ALL PASSED).
- [ ] **Step 5:** Commit `feat: batches, claims and assignment`.

### Task 7: Hand-over, deactivation rule, alerts table, endpoints

**Files:**
- Create: `FollowupApi.cs`
- Modify: `Alerts.cs`, `AuthApi.cs` (deactivation needs a target), `Permissions.cs`
- Test: `tests/Contracts/HandoverTests.cs`, `tests/Contracts/AlertTests.cs`

**Interfaces:**
- Consumes: `AlertService` from Task 6.
- Produces on `AssignmentService`: `void HandOver(Session by, string imei, long toUserId, string reason)` (owner, Lead or Admin only; reason required; alerts the receiver, all Leads and Admins), `void Deactivate(Session by, long userId, long? moveToUserId)` (Admin only; open work moves to `moveToUserId` or is released to the pool with mode `returned`; alerts Leads and Admins).
- Produces routes: `POST /api/followup/claim`, `/assign`, `/handover`, `POST /api/users/{id}/deactivate {moveTo}`, `GET /api/followup/alerts`, `POST /api/followup/alerts/{id}/read`, `GET /api/followup/mine`.

- [ ] **Step 1: Failing tests:** `support_hands_over_own_only` (rule 3); `handover_needs_reason`; `receiver_lead_admin_alerted`; `cannot_hand_to_inactive_user`; `deactivate_moves_all_open_work` (rule 4); `deactivate_without_target_returns_to_pool`; `alerts_readable_by_owner_only`; HTTP: `claim_endpoint_403_for_assign_as_support`.
- [ ] **Step 2 to 4:** run, implement, run.
- [ ] **Step 5:** Commit `feat: hand-over, deactivation rule, alerts, follow-up routes`.

**GATE 2.** Admin creates a lead and two support users, assigns and claims on a real category, checks alerts. Go on with the operator's OK.

---

## Phase 3: The follow-up (version 2.2.0)

### Task 8: Checklist data and percent

**Files:**
- Create: `Sop.cs`, `wwwroot/sop.js` (admin editor)
- Modify: `FollowupDb.cs` (migration 3), `Permissions.cs`
- Test: `tests/Contracts/SopTests.cs`

**Interfaces:**
- Schema: `sop_steps(version, category, code, text, sort)`, `sop_versions(version, created_at, created_by, note)`.
- Produces: `sealed class SopService(FollowupDb db)`: `int Current()`, `IReadOnlyList<SopStep> Steps(string category, int version)`, `int Publish(Session admin, IReadOnlyList<SopStep> steps, string note)` (Admin only, new version, old versions kept), `static double Percent(int done, int total)` (0 when total is 0).
- Blocked on the SOP document (APM-SOP-DIMS-001) or the v5.1 workbook for the real step text. Until it arrives, tests use invented steps (`B1.a`, `B1.b`).

- [ ] **Step 1: Failing tests:** `publish_creates_new_version_keeps_old`; `only_admin_publishes`; `percent_rounds_and_handles_zero`; `follow_up_keeps_its_version_after_republish`.
- [ ] **Step 2 to 4:** run, implement, run.
- [ ] **Step 5:** Commit `feat: checklist steps with versions`.

### Task 9: Follow-up record

**Files:**
- Create: `Followups.cs`
- Modify: `FollowupDb.cs` (migration 4: `followups`, `followup_steps`, `followup_entries` with append-only triggers, unique open follow-up per IMEI), `FollowupApi.cs`
- Test: `tests/Contracts/FollowupTests.cs`

**Interfaces:**
- Produces: `sealed class FollowupService(FollowupDb db, AssignmentService assignments, SopService sop, AlertService alerts)`: `Followup Open(Session by, string imei)` (owner, or Lead/Admin who then takes over the device, Calls 3), `void Tick(Session by, long followupId, string stepCode, bool done, string? note)`, `long AddEntry(Session by, long followupId, FollowupEntry entry)`, `void Close(Session by, long followupId, string finalStatus, DateOnly? nextFollowup, FreshCheckResult? check)`, `FollowupView Get(string imei)` (read for everyone).
- `FollowupEntry` fields from the handover: call outcome C1 to C8, customer said V1 to V15, device status, pending status, final status, remarks, next follow-up date (today or later). Value lists live in `FollowupCodes.cs`.
- Close rules: `Solved - Device Live` needs a `FreshCheckResult` with TN and APM both live and taken in the last 10 minutes; a next follow-up date keeps the assignment open with `hold_until` set, so the device stays with its owner, off the owner's list and out of claims until then (Calls 2); closed with nothing pending releases it.

- [ ] **Step 1: Failing tests:** `one_open_followup_per_device`; `support_cannot_open_others_device` (rule 14); `lead_open_takes_over_device_and_alerts_owner` (Calls 3); `tick_records_who_and_when`; `entries_are_append_only` (UPDATE throws); `next_followup_date_in_past_rejected`; `live_close_needs_fresh_check`; `main_category_change_alerts_and_keeps_steps` (Calls 1); `percent_from_ticks`.
- [ ] **Step 2 to 4:** run, implement, run.
- [ ] **Step 5:** Commit `feat: follow-up record, ticks, entries, close rules`.

### Task 10: Fresh check

**Files:**
- Create: `FreshCheck.cs`
- Modify: `TnQueue.cs` (`TnPriority.Followup`), `TnScheduler.cs` (cap of 2 at once), `FollowupApi.cs`, `Permissions.cs`
- Test: `tests/Contracts/FreshCheckTests.cs`, extend `tests/Contracts/TnQueueTests.cs`

**Interfaces:**
- Produces: `TnPriority.Followup` between `Confirm` and `ApmChanged` (enum values shift: update every comparison that uses numeric order, `TnQueueTests` pins the order).
- Produces: `sealed class FreshCheckService(ApmClient apm, TnQueue queue, StateStore store, JournalStore journal, FollowupDb db)`: `Task<FreshCheckResult> RunAsync(Session by, string imei, CancellationToken ct)`; one per device per 60 s per person (`TooSoon`); `sealed record FreshCheckResult(DateTimeOffset At, Status Tn, Status Apm, IReadOnlyList<string> CategoriesBefore, IReadOnlyList<string> CategoriesNow, string? MainBefore, string? MainNow, bool Changed, string? TnState /* done|queued N|failed */)`.
- APM: `ApmClient.GetAsync(imei, from, to, includeLogs: true)`; TN: `queue.Request(imei, TnPriority.Followup, now)` and await the stored reading; categories now via `Categories.Evaluate` on the fresh data (no 2-pass rule). A TN failure returns `TnState = "failed"` and the TN status stays Unknown, never Inactive. Readings are written to the normal history.
- Route: `POST /api/followup/{imei}/check` returns at once with a `checkId`; `GET /api/followup/check/{checkId}` returns progress and the result.

- [ ] **Step 1: Failing tests:** `followup_priority_after_confirm_before_rest` (queue order); `cap_two_fresh_checks_at_once_third_is_queued_with_position`; `confirm_and_canary_never_wait_for_fresh_checks`; `tn_failure_is_unknown_not_inactive`; `rate_limit_per_device_per_person`; `changed_when_main_category_differs`; `reading_written_to_history`.
- [ ] **Step 2 to 4:** run, implement, run.
- [ ] **Step 5:** Commit `feat: fresh check ahead of the rotation, capped`.

### Task 11: Follow-up pages

**Files:**
- Create: `wwwroot/followup.js`
- Modify: `wwwroot/index.html`, `wwwroot/styles.css`, `wwwroot/app.js` (menu entries "My work", "Follow-up")
- Test: smoke steps (end to end with the fake portal and fake APM)

- [ ] **Step 1: Smoke steps (write first):** support claims 3 of category B4 (fake devices), opens one, runs the fresh check, sees category now, ticks steps and the percentage changes, saves an entry, closes live only after a live fresh check; a second support user cannot open that device; lead can.
- [ ] **Step 2:** `python tests/smoke_test.py`. Expected: the new steps FAIL.
- [ ] **Step 3:** Build **My work** (batches, devices by status, alerts) and the **Follow-up** view (category now/before, fresh check with progress, checklist with percent, entries form with cascading lists, history list). Follow the dashboard's existing style; no inline script or style.
- [ ] **Step 4:** Smoke and all suites. Expected: SMOKE PASSED. Open the pages in the built-in browser against a local test server and look for console errors.
- [ ] **Step 5:** Commit `feat: my work and follow-up pages`. Version 2.2.0, installer.

**GATE 3.** Real checklist text imported (needs the SOP document), one support user works five real B4 devices end to end. Go on with the operator's OK.

---

## Phase 4: Pauses, reminders, where you stopped (version 2.3.0)

### Task 12: Leave with a reason, reminders, late alert

**Files:**
- Create: `Reminders.cs` (BackgroundService, 30 s tick)
- Modify: `Followups.cs`, `FollowupApi.cs`, `FollowupDb.cs` (migration 5: `pauses`)
- Test: `tests/Contracts/ReminderTests.cs`

**Interfaces:**
- Produces: `FollowupService.Leave(Session by, long followupId, string reason, DateTimeOffset remindAt)` (refused without a reason, `remindAt` in the future and within 7 days); `ReminderService.TickAsync(DateTimeOffset now)` (testable without waiting): alerts the owner when due; alerts all Leads once more than 2 hours late; one alert per pause per level (no repeats).
- Opening another device while one has unticked steps is allowed only through `Leave` (the endpoint refuses `Open` while the person has a follow-up with unfinished steps and no open pause).

- [ ] **Step 1: Failing tests:** `leave_needs_reason_and_time`; `open_other_device_requires_leave_first`; `reminder_fires_once_when_due`; `late_two_hours_alerts_lead_once`; `reminders_survive_restart`; `ist_midnight_reminder` (Review Focus 6); `resuming_closes_the_pause`.
- [ ] **Step 2 to 4:** run, implement, run.
- [ ] **Step 5:** Commit `feat: leave with reason, reminders, late alert`.

### Task 13: Where you stopped, alerts in the page

**Files:**
- Modify: `FollowupApi.cs`, `wwwroot/followup.js`, `wwwroot/app.js` (alert badge in the header, list, sound), `Reminders.cs` (a daily "unfinished from yesterday" alert at first login of the IST day)
- Test: `tests/Contracts/StoppedTests.cs`, smoke steps

**Interfaces:**
- Produces: `GET /api/followup/stopped` returns batches not finished, devices in progress with the step reached and percent, the last pause reason, and counts still pending. Alert `unfinished-yesterday` is raised once per person per IST day when they have work left from an earlier day.

- [ ] **Step 1: Failing tests:** `stopped_lists_unfinished_from_earlier_days`; `stopped_shows_step_and_last_reason`; `one_yesterday_alert_per_day`; `night_shift_across_midnight`.
- [ ] **Step 2 to 4:** run, implement, run; smoke: login the next day (clock injected through `TimeProvider`) shows the alert.
- [ ] **Step 5:** Commit `feat: where you stopped and the alert badge`. Version 2.3.0.

---

## Phase 5: History, escalation, relapse, team (version 2.4.0)

### Task 14: History view

**Files:** Modify `FollowupApi.cs`, `wwwroot/followup.js`. Test: `tests/Contracts/HistoryTests.cs`

- Produces: `GET /api/followup/history/{imei}` (all roles): earlier follow-ups, entries, ticks, checks, hand-overs, pauses, escalations, with who and when, newest first, read-only.
- [ ] **Step 1: Failing tests:** `history_readable_by_support`; `history_has_every_action_with_user_and_time`; `history_survives_device_removal` (Review Focus 5); `no_edit_or_delete_routes_exist` (no PUT, PATCH or DELETE under `/api/followup`).
- [ ] **Step 2 to 4:** run, implement, run. **Step 5:** Commit `feat: device follow-up history`.

### Task 15: Escalation

**Files:** Create `Escalations.cs`; modify `FollowupDb.cs` (migration 6), `FollowupApi.cs`, `Permissions.cs`, `wwwroot/followup.js`. Test: `tests/Contracts/EscalationTests.cs`

- Produces: `sealed class EscalationService(FollowupDb db, AlertService alerts)`: `long Raise(Session by, string imei, long toUserId, string cause, string message)` (to an active user; causes from a fixed list: technical, field service, letter, SIM or plan, dealer, other), `void Answer(Session by, long id, string result)` (only the receiver, Lead or Admin), `void RecordOutside(Session by, long followupId, string who, string answer)` (Calls 4), `IReadOnlyList<Escalation> Open(Session viewer)` (raiser, receiver, Leads, Admins).
- The result is also written as a follow-up entry on the device (append-only) and alerts the raiser.
- [ ] **Step 1: Failing tests:** `receiver_alerted`; `only_receiver_lead_admin_answer`; `answer_appears_in_device_history_and_alerts_raiser`; `cannot_escalate_to_inactive_user`; `outside_answer_recorded`; `open_visible_to_the_right_people_only`.
- [ ] **Step 2 to 4:** run, implement, run. **Step 5:** Commit `feat: escalation to a named person`.

### Task 16: Relapse watch

**Files:** Create `Watches.cs`; modify `MonitorService.cs` (subscribe to `EventRaised`), `Categories.cs` (`CategoryService.PassAsync` reports new periods), `FollowupDb.cs` (migration 7), `Reminders.cs` (next-follow-up-date return). Test: `tests/Contracts/WatchTests.cs`

- Produces: `WatchService`: `void Start(string imei, long ownerId, DateTimeOffset now)` when a follow-up closes live (default 7 days, `settings` row `WatchDays`); `void OnEvent(MonitorEvent e)` and `void OnCategory(string imei, string code)`: if the device is watched and went Inactive on TN or APM, or got any category, alert the owner and all Leads, and reopen the device in the owner's list as `Relapsed`. A device whose next follow-up date arrives returns to its owner's list with an alert.
- [ ] **Step 1: Failing tests:** `online_again_then_offline_alerts_owner_and_lead` (rule 12); `watch_expires_after_days`; `relapse_reopens_in_owner_list`; `unwatched_device_raises_nothing`; `next_followup_date_returns_device`; `deactivated_owner_alert_goes_to_leads`.
- [ ] **Step 2 to 4:** run, implement, run. **Step 5:** Commit `feat: watch recovered devices and alert on relapse`.

### Task 17: Team page and follow-up report

**Files:** Create `wwwroot/team.js`, `FollowupReport.cs`; modify `FollowupApi.cs`, `Permissions.cs`, `ApmIa.Desktop` none. Test: `tests/Contracts/TeamTests.cs`, extend `tests/test_report_xlsx.py` only if a sheet is added to the styled report

- Produces: `GET /api/followup/team` (Lead and Admin: per person open, done, percent, overdue, last activity; unassigned counts per category; open escalations; Support get only their own row), and `GET /api/followup/report.xlsx` (Lead and Admin) built through the existing `Xlsx.Build`, one sheet per view with no personal data.
- [ ] **Step 1: Failing tests:** `support_sees_only_own_row`; `lead_sees_all`; `counts_match_assignments`; `report_roles` (Support 403).
- [ ] **Step 2 to 4:** run, implement, run. **Step 5:** Commit `feat: team page and follow-up report`.

### Task 18: Whole-branch review and release 2.4.0

- [ ] **Step 1:** All suites green. Build the installer (keep 2.0.0 to 2.3.0 as `-x.y.z.exe`).
- [ ] **Step 2:** One fresh reviewer on the most capable model reads the whole branch against the design's 15 rules and the Review Focus list; fix Critical and Important findings test first; list the rest as deferred minors.
- [ ] **Step 3:** Commit and report: round-trip test with real users (admin, lead, two support), relapse watch on a real recovered device, backup file present.

**GATE 4.** The operator runs a full day with the real team. Go on with the operator's OK.
