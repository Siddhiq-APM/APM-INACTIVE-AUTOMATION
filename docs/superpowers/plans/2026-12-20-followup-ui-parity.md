# Follow-up UI: comparison with the prototype and plan

**Source compared:** the shared prototype "APM Inactive Followup" (claude.ai artifact 7cxuHhQxnr5uwPCACxGgar), a browser-only mock-up (data kept in the browser, Excel uploads, no server), against our built app (version 2.5.1, real database, real roles, live TN/APM data).

**Goal:** bring the follow-up area up to the prototype's level of overview and speed (dashboards, tracker list, dealers, team performance, richer form) while keeping what ours already does and the prototype does not: server-side rules, audit history, reminders, escalation, relapse watch, per-person logins.

## 1. What each one has

| Area | Prototype | Ours (2.5.1) | Gap |
|---|---|---|---|
| Overview | Dashboard: KPI tiles, A/B code cards with counts and progress bars, C and V code counts, "who must act", franchisee top 10, age of last data | Team table and "nobody holds yet" chips only | **Big**: no follow-up overview at all |
| Daily summary | Smart summary in plain words, "today's work" buttons | Live monitor only | Medium |
| My work | Allocation by category and row range, what to do per category, call list, tabs | Take devices (N per category), My devices table, alerts, where you stopped | Small: add per-category "what to do" and tabs |
| Tracker | List view with inline owner and final status, many filters, sheet view, export | None: a lead sees people, not the devices | **Big** |
| Device form | Drawer with 3 layers (device, call outcome C, customer said V), sub-category and solution lists per category, voice note | Full page: checklist, note (C, V, device, pending, final lists), help, hand over, leave, close, history | Medium: sub-category and solution lists missing; ours has more rules |
| Dealers | Dealer cards, progress bar, per-dealer detail | None, although APM details already give dealer, distributor and franchisee | Medium |
| Team performance | Per person, date filters, daily summary, made live by category, meeting report text | Team table (held, in progress, closed today, average, overdue, last activity) | Medium |
| SOP guide | Quick finder (category, sub-category, solution with counts), category cards with steps | Checklist editor for admins only | Medium: a read-only guide for everyone |
| Access | Allocation by category and row range, users, passwords | Users page, assign N per category | Small |
| Upload, formats | Daily Excel uploads and templates | Not needed: data comes from TN and APM directly | Skip |
| Look | Light blue accent, white sidebar, colour-coded cards, sticky headers, one density | Green app theme, dark sidebar (matches rest of app) | Keep ours; copy density and card patterns only |

## 2. Decisions (recommended)

1. **Keep our green theme and dark sidebar.** The follow-up pages must look like the rest of this app, as you asked last time. Copy the layout ideas, not the blue.
2. **Keep the full follow-up page, not a drawer.** Ours holds more (checklist, reminders, escalation). Add a quick-open drawer later only if wanted.
3. **No uploads, no browser storage.** Everything stays server-side with roles.
4. **Do not copy their logins or sample data.** Dealer and franchisee names come from our own APM readings. Owner, address and mobile stay out of every list and export.
5. **Voice notes: not now** (needs browser speech service; raises a privacy question).

## 3. Tasks

Each task: tests first (contract tests for the server part), then the page, then the browser check at about 1024 px and 1400 px.

### Task 1: Follow-up overview page
- **Files:** `FollowupOverview.cs` (new), `FollowupApi.cs`, `Permissions.cs`, `wwwroot/followup.js`, `styles.css`, test `OverviewTests.cs`.
- **Route:** `GET /api/followup/overview` (Support and above): per category A1..B6: devices now, held, in progress, closed today, made live, free; totals; "who must act" (by bucket from the SOP); age of last data bands (under 1 day, 1-3, 3-7, over 7).
- **Page:** KPI tiles, colour-coded category cards (A blue, B orange, same as the Devices page chips) with a progress bar and click-through to the tracker filtered by category.
- **Test:** counts match a seeded set (held vs free, closed today by IST day).

### Task 2: Tracker list
- **Files:** `FollowupTracker.cs`, `FollowupApi.cs`, `Permissions.cs`, `followup.js`, `styles.css`, test `TrackerTests.cs`.
- **Route:** `GET /api/followup/tracker?category&owner&status&final&q&page` (Lead and Admin see all; Support sees own). `GET /api/followup/tracker.xlsx` for Lead and Admin.
- **Page:** table with sticky header, filters in one row, inline owner change (Lead and Admin, uses the existing assign path so audit and alerts stay), status chips, pager, row click opens the follow-up page.
- **Test:** filters, paging, Support sees only own, export has no owner name, address or mobile.

### Task 3: Sub-category and solution on the note
- **Files:** `SopDefaults.cs` (lists per category), migration 8 (`followup_entries.sub_category`, `solution`), `Followups.cs`, `FollowupApi.cs`, `followup.js`, test `FollowupTests.cs`.
- Lists come from the prototype's SOP section (they are the SOP's sub-categories and solutions; **you confirm them against the real SOP**).
- Note form gets two dropdowns that depend on the device's category. Stored on the entry, shown in notes and history.
- **Test:** a value not in the category's list is refused; saved values appear in history.

### Task 4: Dealers page
- **Files:** `DealerService.cs`, route `GET /api/followup/dealers` and `/{name}`, `followup.js`, test `DealerTests.cs`.
- Dealer and franchisee from the stored APM details and `Franchisee`. Cards: devices, open, made live, share live; detail: categories and devices (IMEI, category, owner name).
- **Test:** grouping, unknown dealer shown as "Not known", no mobile or address in the response.

### Task 5: Team performance
- **Files:** `TeamService` extended, route `GET /api/followup/team?from&to&category`, `followup.js`, test `TeamTests.cs`.
- Date and category filters; daily summary (closed and made live per IST day); made live by person and category. Meeting report text (copy button) as a small second tab.
- **Test:** date window, category filter, Support still sees only own row.

### Task 6: SOP guide (read-only for everyone)
- **Files:** `followup.js`, route reuse `GET /api/followup/sop` plus the lists from Task 3.
- Quick finder (category, sub-category, solution) with device counts from the tracker; category cards with steps. The admin editor stays on the Checklist page.

### Task 7: My work and Access polish
- Per-category "what to do" strip on My work (from the SOP bucket), tabs on the call list; lead assignment by row range (`from`, `to`) next to "how many".
- **Test:** row-range assignment takes exactly that slice of the oldest-first order and refuses overlaps with devices already held.

### Task 8: Look and checks
- Shared patterns in one CSS block (KPI tile, category card, sticky table, filter row), sidebar entries: Overview, My work, Tracker, Dealers, Team, SOP guide; admin: Users, Checklist.
- Full suites, smoke additions, installer 2.6.0, screenshots of every new page.

## 4. Order and size
Order: 1, 2, 3, 5, 4, 6, 7, 8. Tasks 1 and 2 give most of the value and could ship first as 2.6.0. Tasks 3 to 7 are about the same size as a Phase 3 task each.

## 5. Risks
- Sub-category and solution lists are from the prototype, not verified against the real SOP document.
- Dealer names depend on APM details being read; devices not yet read show "Not known".
- A tracker over all devices needs paging on the server (many thousands of rows).

## 6. Not planned
Excel upload screens, data-format pages, voice notes, the prototype's blue theme, browser-side storage.
