# Check now on My work Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Check devices from My work and see each one's TN and APM status, with date and time, in its row.

**Architecture:** The page calls the existing `POST /api/followup/{imei}/check` and `GET /api/followup/check/{checkId}`. The server also saves each device's last check in `state.json`, and `GET /api/followup/mine` returns it. No new route, no permission change, no database migration.

**Tech Stack:** C# / ASP.NET Core minimal API, plain JavaScript (`wwwroot/followup.js`), console contract tests.

**Spec:** the decisions below, agreed in chat on 2026-12-31. There is no separate spec file.

1. A **Check now** button on each **My devices** row, and one **Check selected** button for ticked rows.
2. The result shows in the same row: TN status, APM status, the date and time of each one's last data, category now, and when it was checked.
3. A device found live is only shown as live. Nothing closes automatically.
4. **My devices** only, not "Continue where you left" or "Pending devices".
5. The last check is remembered after a reload or restart, shown with its "Checked" time.
6. Use our app's own check API.

## Global Constraints

- Times are IST (`Asia/Kolkata`).
- A TN that does not answer is Unknown and shown as "TN did not answer", never as inactive.
- A missing last-data time shows "no data time".
- The page runs at most **2** checks at a time (TN's limit for follow-up checks).
- Closing as "Solved – Device Live" keeps its rule: a check from the last 10 minutes, held in memory (`FreshCheckService.Latest`). The saved copy is for display only.
- No inline `style` attributes; follow the existing classes (`hpill`, `sub`, `button secondary`).
- `FreshCheck.cs` aside, the files below already have uncommitted changes. Ask the user to commit or set those aside before Task 1, so these commits hold only this feature.

## Review Focus

- **Page reloaded during a long "Check selected":** waiting devices are dropped, running ones still finish and are saved. Nothing should look as if it is still running.
- **Several people checking at once:** TN's queue is shared, so a row may end as "TN did not answer". The row must say so and allow a retry.
- **Device checked less than a minute ago** (opening a device checks it by itself): the row shows "You just checked this device. Wait a minute." and the batch carries on.
- **Leaving My work, or filtering or paging, mid-batch:** progress continues and the rows show the right state on return.
- **Login expires mid-batch:** the batch stops with one message, not one per remaining device.

---

### Task 1: Server remembers each device's last check

**Files:**
- Modify: `Models.cs` (record, plus a property on `AppState`)
- Modify: `StateStore.cs:47-52` (copy the new dictionary in `UpdateAsync`)
- Modify: `FreshCheck.cs` (save at the end of `RunAsync`)
- Modify: `Api.cs:38` and `Api.cs:283` (clear and remove with the other per-device data)
- Modify: `FollowupApi.cs:94` (add `check` to each row of `/api/followup/mine`)
- Test: `tests/Contracts/FreshCheckTests.cs`

**Interfaces:**
- Produces: `public sealed record LastCheck(DateTimeOffset At, Status Tn, Status Apm, DateTimeOffset? TnLastDataAt, DateTimeOffset? ApmLastDataAt, bool TnAnswered, IReadOnlyList<string> Categories)`
- Produces: `AppState.LastChecks` of type `Dictionary<string, LastCheck>`, keyed by IMEI, empty by default
- Produces: `/api/followup/mine` rows carry `check: LastCheck | null`

- [ ] **Step 1: Write the failing test** in `FreshCheckTests.cs`

After the first (both live) check:

```csharp
var saved = store.Read().LastChecks[A];
T.Equal(r.At, saved.At, "last check is saved");
T.True(saved.Tn == Status.Active && saved.Apm == Status.Active && saved.TnAnswered, "with both statuses");
T.Equal(r.ApmLastDataAt, saved.ApmLastDataAt, "with the APM data time");
T.True(saved.Categories.Count == 0, "with the category now");
```

After the "TN fails" check:

```csharp
T.True(!store.Read().LastChecks[A].TnAnswered && store.Read().LastChecks[A].Tn == Status.Unknown, "a failed TN read is saved as no answer");
await store.UpdateAsync(s => 0, false, default);
T.True(store.Read().LastChecks.ContainsKey(A), "an unrelated update keeps it");
```

- [ ] **Step 2: Run** `dotnet run --project tests/Contracts`. Expected: build error, `LastChecks` does not exist.

- [ ] **Step 3: Implement** the record and property, the copy in `StateStore.UpdateAsync`, and the save in `RunAsync` (only when the IMEI is still in `s.Devices`; `TnAnswered` is `tnState == "done"`). Add `s.LastChecks.Clear()` and `s.LastChecks.Remove(imei)` in `Api.cs`, and `check = ...GetValueOrDefault(a.Imei)` in the `mine` projection.

- [ ] **Step 4: Run** `dotnet run --project tests/Contracts`. Expected: all pass.

- [ ] **Step 5: Commit** `feat: remember each device's last check and return it with My devices`

### Task 2: My devices shows and runs checks

**Files:**
- Modify: `wwwroot/followup.js` (`renderMyWork` rows and card head; a small queue beside `applyMw`, around line 292)
- Modify: `wwwroot/styles.css:451` (only if the new column needs it)
- Modify: `ApmIa.csproj` and the other places holding version `2.34.1` → `2.35.0`

**Interfaces:**
- Consumes: `m.check` from Task 1; `POST /api/followup/{imei}/check` → `{ checkId }`; `GET /api/followup/check/{checkId}` → `{ stage, result, error }`

- [ ] **Step 1: Add the column and controls**
  - First column: a row checkbox. Header checkbox ticks the rows **visible on this page**.
  - New column **Last check** after "TN last data", containing:
    - `TN` + `mark(status)` + date and time, or "TN did not answer"
    - `APM` + `mark(status)` + date and time
    - category now (chips, or "none (cleared)")
    - `Checked <date, time> IST`, or "Not checked yet"
  - Row button **Check now** beside **Open**.
  - Card head: **Check selected (N)**, disabled when N is 0.
  - Empty-table `colspan` goes from 11 to 13.

- [ ] **Step 2: Add the queue**
  - `checkJobs: Map<imei, {state: 'waiting'|'running'|'failed', text: string}>` at module level, so it survives re-renders.
  - `queueChecks(imeis)`: skips IMEIs already waiting or running, then keeps at most 2 running. Each polls every `TNPOLL` ms until `result` or `error`.
  - A finished check updates that row's cell in place (no full `renderMyWork`, which would lose the filter position).
  - A refused start puts the server's message on the row and moves on. A `401` empties the queue.
  - While jobs exist, the card head shows "Checking X of Y" and a **Stop** button, which drops the waiting ones only.
  - A waiting or running row shows that state in place of the old result, and its button is disabled.
  - Do not reuse `runCheck`: it is tied to the Follow-up page's elements and cancels the previous run.

- [ ] **Step 3: Build** `dotnet build ApmIa.csproj -c Release`. Expected: 0 errors. Also `node --check wwwroot/followup.js`. Expected: no output.

- [ ] **Step 4: Verify in the running app** (needs a signed-in user with devices, and TN and APM logins)

| Do | Expect |
|---|---|
| Check now on one row | Waiting/running state, then TN and APM with date and time |
| Tick 5 rows, Check selected | No more than 2 running at once; counter reaches 5 of 5 |
| Reload the page | Results and "Checked" times are still there |
| Check the same row again within a minute | "Wait a minute." on that row only |
| Start 5, open another page, come back | Same batch still progressing |
| Start 5, press Stop | Running ones finish, waiting ones are dropped |
| A device live on both | Shown live; still open in My devices |

- [ ] **Step 5: Commit** `feat: check now from My devices; version 2.35.0`
