# Follow-up workflow design (19 Dec 2026)

## Intent
Other people (support staff) follow up inactive devices with customers and dealers. Today the team does this in an Excel tracker
(handover pack "APM Inactive Followup", 18 Dec 2026). This builds the follow-up into this application so one system holds the live
data (TN and APM), the device categories (A1 to B6), who works on which device, what they did, and what happened next. Success: a
support person opens the app, sees today's work, works each device through its steps, the app confirms with a fresh TN and APM check
whether the category changed, and the lead can see who did what and what is still open. Nothing is done in Excel any more.

## Goals
- Three roles (admin, team lead, support), strict server-side permissions, every action recorded.
- Assignment by category and by batch (the next 100 or 50 devices), by the lead or admin, or claimed by a support person from
  unassigned devices only.
- Per-device follow-up with the category's checklist, percentage complete, a fresh check on demand, notes and history.
- Hand-over of unfinished work, reminders, a "where you stopped" screen on the next login, escalation to a named person, and
  monitoring of devices that came back online (alert if they drop again).

## Non-goals
- No import of the existing Excel tracker's follow-ups or history (user's decision: start fresh).
- No sending of device commands, SMS, activation, recharge or SIM changes from this app (the handover forbids it too).
- No SMS or e-mail alerts in this version; alerts are inside the app (list, badge, sound).
- No customer or dealer phone numbers, owner names or addresses are read, stored or exported in this version (see Open items).
- Not replacing the existing monitor, the TN walk or the comparison report work; those continue as planned.
- No second server and no cloud database. The relay stays a thin forwarder.

## Anti-goals (a failure even if it "works")
- A support person can see or change something their role forbids, even with a hand-made request.
- Two people end up working the same device, or a claim takes devices already assigned to someone else.
- A follow-up entry or an audit line can be edited or deleted after it is saved.
- A password, session token or hash appears in a log, URL, diagnostics ZIP, report or error message.
- Logging in over plain HTTP from outside the PC. (Gate: no remote login until the relay serves HTTPS.)

## Approaches (decided with the user)
- **Data store:** SQLite inside the monitoring app (chosen) over JSON files (no atomic claims, weak audit and history) and a separate
  SQL server (a second system to install and run, too heavy).
- **Where it lives:** on the monitoring PC (chosen), reachable remotely through the existing relay, extended to carry logins and
  follow-up saves. Follow-up work pauses if the PC is off. Rejected: database on the relay server (breaks "relay stores nothing",
  needs the PC to push live state, a second large system).
- **Claim rule (user's decision):** a support person may claim a batch only from devices nobody is assigned to; the lead is alerted.

## Strict rules (each one has a server-side check and a test)
1. Everyone logged in sees live data and logs: Monitor, Devices, device window, Events, evidence, Categories, Health log
   (read-only). Support and team lead see nothing of Settings, credentials, relay key, data clearing or diagnostics ZIP.
2. Only admin and team lead assign work. Support never assigns, except rules 3 and 5.
3. A support person may hand over their own open devices to another active member (reason required). Admin and team lead may
   reassign anyone's. The receiver, the team lead and the admin are alerted at once.
4. When a person is deactivated, their open work must be moved to a named person or to the unassigned pool in the same step;
   admin and team lead are alerted. Work is never left with an inactive account.
5. A support person may start the day by claiming "the next N devices of category X" from the unassigned list (N up to the admin's
   limit, default 100) only while they have fewer than that many open devices. A claim never takes an assigned device; two people
   claiming at once get different devices (one database transaction). The lead is alerted. Lead or admin may assign the same way
   to anyone, including "the next 50".
6. Opening a device's follow-up runs a fresh APM check and a fresh TN check at once, outside the normal rotation and queue
   (a new queue priority after Confirm, not waiting for the recheck interval; at most 2 at once), and shows: category before, category now, changed or still the same,
   with the evidence. Limit: one fresh check per device per 60 s per person.
7. Each category has a checklist of steps. The person ticks steps; percent = ticked steps / steps for that category. Each tick records
   who and when. Percent is shown per device, per person and per batch.
8. Leaving a device with steps unfinished requires a message saying why and a reminder time (15, 30, 60 minutes or a chosen time).
   The reminder alerts the owner when due; if it is more than 2 hours late the team lead is alerted too.
9. On login, a person with work left from earlier days sees "Where you stopped": batches not finished, devices in progress with the
   step reached, the last pause reason, and what is still pending.
10. Everyone logged in can read a device's full follow-up history: every earlier follow-up, entry, check, hand-over, escalation, who
    and when. History is read-only.
11. After all steps, if the device is still not online, or the person needs details or another team's help, they raise it to a named
    person with a cause. That person is alerted, works it, and writes the result; the result appears in the device's follow-up and the
    raiser is alerted. Open escalations are visible to the raiser, the receiver, the lead and the admin.
12. When a follow-up ends with the device online (for example a B4 device), the app watches it (default 7 days). If it goes offline on
    TN or APM again, or gets a category again, the follow-up owner and the team lead are alerted and the device returns to the
    owner's list as "Relapsed".
13. All data-changing actions are written to an append-only audit table (no update or delete, enforced in the database). Follow-up
    entries are append-only too; a correction is a new entry.
14. Roles are enforced on every endpoint on the server; the page hiding buttons is not security. An unknown or missing session gets
    401, a forbidden action gets 403 and is audited.
15. Login security: salted slow password hash, lockout after 5 wrong passwords for 15 minutes, session cookie HttpOnly and
    SameSite=Strict, idle timeout 8 hours, absolute 12 hours, forced password change after an admin reset, no default or shipped
    passwords, no password in any log.

## Roles (what each may do)
| Action | Support | Team lead | Admin |
|---|---|---|---|
| See live data, devices, events, evidence, categories, health log, follow-up history | yes | yes | yes |
| Download reports | no | yes | yes |
| Claim a batch from unassigned (rule 5) | yes | yes | yes |
| Assign or reassign a batch or device to someone | no | yes | yes |
| Hand over own open devices (rule 3) | yes | yes | yes |
| Work a follow-up on own devices | yes | yes (any device) | yes (any device) |
| Raise an escalation | yes | yes | yes |
| Team view (who has what, percent, overdue) | own only | all | all |
| Create, deactivate users, reset passwords | no | no | yes |
| Settings, credentials, start/stop, relay, data clearing, TN list, diagnostics ZIP, checklist editor | no | no | yes |
The handover's COO role is not in the user's list and is left out.

## Design
### Accounts and sessions
- New SQLite file `followup.db` in the data directory (WAL mode, foreign keys on). Tables: `users`, `sessions`, `login_attempts`.
- Passwords: PBKDF2-SHA256 from .NET (`Rfc2898DeriveBytes.Pbkdf2`), per-user random salt, stored as a versioned string. Session token:
  32 random bytes, only its SHA-256 stored. Cookie `__Host`-style where HTTPS is on.
- **Every** `/api` and page request needs a session except `/api/health` and the login page/endpoint. This includes the desktop
  window on the monitoring PC (no loopback bypass). The existing loopback-only host check and `X-APM-Request` header stay.
- First run: if no admin exists, the desktop window on the monitoring PC (loopback only) asks for the first admin's name and
  password. After that, the admin creates users and sets one-time passwords (shown once, change forced at first login).
- Background services (monitor, TN, APM, categories) do not use sessions and keep running while nobody is logged in.
- Test environment only: a seeded test admin, so existing smoke tests still log in. Never present in a real build.

### Relay and HTTPS
- Relay allowlist is extended, not opened: `POST /api/auth/login`, `POST /api/auth/logout`, and `/api/followup/**` (all methods the
  follow-up needs) plus today's GET list. Settings, credentials, storage, import, start/stop stay blocked at the relay and at the PC.
- Cookies: the relay forwards only the session cookie to the PC and returns only the session `Set-Cookie`. Other viewer headers
  remain dropped. Request bodies are forwarded with a size limit (256 KB).
- **HTTPS gate:** the relay serves TLS before remote login is enabled (needs a certificate; domain or IP, the user supplies it).
  Until then remote login is refused and only the desktop window on the PC can log in.
- The page shows a role badge and hides what the role cannot do; the server still enforces it.

### Assignment and batches
- Tables: `assignments(imei, category, assignee_id, batch_id, mode assigned|claimed|handover|returned, assigned_by, assigned_at,
  released_at, release_reason)`; a partial unique index allows one open assignment per IMEI. `batches(id, category, size, assignee,
  by, mode, day, status)`.
- "Next N of category X" means: unassigned devices currently in category X, in a fixed order (category start time, then IMEI), first N.
  The category list is the app's own open category periods (Categories.Open), so it follows the live data.
- A device whose category changes while assigned stays with its owner until the owner closes the follow-up; the new category is shown.
- Admin sets the per-person open-device limit for claims (default 100).

### Follow-up record
- A follow-up opens when a person starts a device. One open follow-up per IMEI (unique index). Tables: `followups`, `followup_steps`
  (tick, by, at, note), `followup_entries` (append-only: call outcome C1-C8, customer-said V1-V15, device status, pending status,
  final status, remarks, next follow-up date, by, at), `pauses` (reason, remind_at, resumed_at), `checks` (at, by, TN and APM
  result, category before/now, same or changed, evidence JSON), `escalations`, `watches`, `alerts` (to, kind, subject, created,
  read_at, due_at), `audit`.
- Codes and field lists come from the handover (call outcomes C1-C8, customer said V1-V15, device status, pending status, final
  status). Where the handover and the app's own rules differ (B6 days, flapping counts), the app's rules win.
- **Checklists** are data: `sop_steps(category, code, text, sort, version)`, edited by admin, imported once from the SOP document
  (APM-SOP-DIMS-001) or the v5.1 tracker. A follow-up uses the steps version that was current when it opened.
- Closing needs a final status. "Solved - Device Live" requires the fresh check to show the device live on both TN and APM.

### Fresh check (rule 6)
- APM: one immediate ApmClient request for the device (logs and live values). TN: a new top priority in the TN queue
  (`Followup`, ahead of Confirm) taking the next free worker. Result returned to the page as it arrives (progress, not a spinner
  forever); a TN failure shows "TN check failed, try again", never "inactive". Category-now uses `Categories.Evaluate` on the
  fresh data directly (the 2-pass rule applies only to official category periods).
- Fresh checks go into the normal reading history too, so the monitor stays consistent.

### Alerts and reminders
- Alerts live in the `alerts` table, delivered through the page's existing 5 s poll (badge, list, optional sound). An alert stays
  until read. Kinds: assigned to you, claimed (lead), handed over, handed to you, reminder due, reminder late (lead), escalation raised,
  escalation answered, relapse, unfinished work from yesterday.
- A scheduler tick every 30 s creates due reminders and the 2-hour lateness alert. Restart-safe (state is in the database).

### Pages (vanilla JS, new file `wwwroot/followup.js`)
- **My work** (support, lead, admin): today's batches, devices by status, "Where you stopped", alerts.
- **Follow-up** (device): category now and before, fresh check button, checklist with percent, entries, pause/leave dialog, history,
  escalate, hand over.
- **Team** (lead, admin): per person: open, done, percent, overdue, last activity; unassigned counts per category; assign tool.
- **Users** (admin): create, deactivate (with the move-work step), reset password, set claim limit.
- Existing pages stay, now behind login.

## Constraints
- .NET 10 server, no framework change; new package `Microsoft.Data.Sqlite` only. Vanilla JS, CSP without inline script or style.
- Existing reports, categories, TN and APM checks keep working unchanged. `state.json` stays as is.
- Smoke, contract and worker tests must still pass; each rule above gets its own contract test and the HTTP-level rules a smoke test.
- Passwords, tokens and hashes never in logs, issue log, diagnostics ZIP or test output. IMEIs and fake data only in tests.

## Delivery order (each phase can ship)
1. Accounts, sessions, roles, login everywhere, relay with POST allowlist and HTTPS gate. (After this the open-server problem is closed.)
2. Assignment, batches, claims, hand-over, deactivation rules.
3. Follow-up record, checklist, percent, fresh check, entries, close rules.
4. Pauses, reminders, alerts, "where you stopped".
5. History view, escalations, relapse watch, Team page, reports of follow-up work.

## What is left to the builder
Table column details, the exact alert wording, the layout of pages (follow the existing dashboard style), index choices, PBKDF2
iteration count (use the current .NET/OWASP recommendation), polling intervals within the limits above.

## Calls made after the builder check (mine, correct me if wrong)
1. **Several categories on one device.** The handover's rule applies: one *main* category per device, first match in the order
   A1, A2, B4, B1, B2, B3, B6, B5. Claims, assignment, the "next N" list and the checklist use the main category. Other categories
   are shown beside it. "Changed" means the main category changed; the full set is shown in the check result. If the main category
   changes while a follow-up is open, the follow-up keeps its checklist, the person is alerted, and the new category's steps can
   be added to it.
2. **After a follow-up closes.** Closed live: the device is watched (rule 12) and leaves the pool. Closed with a next follow-up
   date (customer not reachable, pending dealer): it stays with the same owner, hidden from claims until that date, then returns
   to the owner's list. Closed with nothing pending: released.
3. **Lead or admin on someone else's device.** Allowed, but the first tick or entry moves the device to them (hand-over audit line,
   alert to the old owner). One owner at a time, always.
4. **Escalations go to app users only.** The raiser picks any active user. Help from someone without an account (a SIM or dealer
   team) is recorded by the raiser as an "outside answer" entry. No extra role is added.
5. **TN only**, as decided earlier. One database on one PC. Other states are a later design.
6. **Fresh checks cannot starve the monitor.** New queue priority `Followup` sits after Confirm and before the rest, at most 2 fresh
   TN checks run at once; beyond that the page says "queued, position N". Confirm checks and canaries always go first.

7. **Excel tracker: start fresh (user's decision).** No importer; the app begins empty. The tracker stays as a reference file.

## Open items
- **Checklist text:** the step lists are not in the handover PDF. Phase 3 needs the SOP document or the v5.1 workbook.
- **Contacts (decided 20 Dec 2026, version 2.8.0):** the user asked that every follow-up device shows who to call. A "Customer and
  dealer" card on the follow-up page shows what APM holds (details file per IMEI) and what TN's Vehicle List holds (owner, address, mobile,
  kept in followup.db table tn_contacts). Lead/Admin see any device, Support only devices they hold; each view is audited without the
  values; nothing goes into exports, reports, lists, state.json or the diagnostics ZIP; remote users get it only through a signed-in
  session (sign-in over the relay needs wss://). The older "none stored" rule above no longer applies to this card.
- **HTTPS certificate** for the relay (user supplies a domain or certificate).
- **Order against the TN comparison work (1.5.0):** both are large; this design does not depend on that work.
- The handover's preview passwords are treated as exposed and must not be reused for real accounts.
