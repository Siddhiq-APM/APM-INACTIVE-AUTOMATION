# Unattended 24/7 Recovery Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The monitor keeps running day and night: the laptop does not sleep, a hung or expired TN page repairs itself, and the operator is needed only to type a CAPTCHA.

**Architecture:** One Python function decides whether a TN page is logged in, at the login form, or dead; the check, keep-alive and login monitor all use it. The server tests whether a tab answers at all and replaces it if not, whatever the login status says. Setup turns off sleep on this PC, and the watchdog detects any sleep that still happens.

**Tech Stack:** .NET 10, Python + Playwright over CDP, Inno Setup. No new dependencies.

**Spec:** The "Evidence" section below (from `apm-ia-diagnostics_2026-12-16_1715.zip` and two operator screenshots, 16 Dec 2026).

## Evidence

| # | Root cause | Proof |
|---|---|---|
| 1 | **The laptop suspends.** | 16 Dec 17:15:20 IST: 10 checks hit their 150 s limit together. TN *and* APM had both been silent for 44 min; APM does not use Chrome, so the whole PC had stopped. Strong inference: the diagnostics hold no Windows sleep events. `SleepGuard` blocks idle sleep only, not lid close, and Windows limits it on battery. |
| 2 | **TN's `Read page error` alert hangs the tab.** | Screenshot 1. Reproduced: with an alert already open, `connect_over_cdp` times out every time while `/json/version` still answers, so the watchdog counts the worker as healthy. Log: `12× connect_over_cdp: Timeout`. The alert **cannot** be dismissed afterwards (`No dialog is showing`); closing the tab over HTTP works. |
| 3 | **An expired session looks logged in.** | Screenshot 2: `Session out in 0-9:0-4`, menu still shown, table stuck on another IMEI. Reproduced: `authenticated()` returns True. `tn_check` sees the search box and never reloads. Log, 15 Dec: `alert: Read page error Unauthorized`. |
| 4 | **Workers are parked and never released.** | 16 Dec 14:01: workers 4, 6, 8, 9, 10 "not responding while logged out". `TabResetAllowed` then refuses to replace the hung tab. Worker 4's keep-alive returned ok 10 times over 37 min and it still got no work until the operator restarted monitoring. |
| 5 | **Auto-fill misses new tabs.** | `monitored_pages` is filled only when a browser is attached. A tab opened by a reset (99 resets in the log) is never added, so it is never filled. |
| 6 | **The login monitor depends on worker 1.** | It exits when worker 1's Chrome disconnects. Log, 15 Dec 17:33 and 17:59: `Login verification did not complete`. |
| 7 | **Workers 11–15 can never be relaunched.** | `worker_recovery.py` has `choices=range(1, 11)`. Log: `invalid choice: '12'`. |
| 8 | **Keep-alive can wipe a half-typed CAPTCHA.** | `tn_keepalive.py` reloads the page every 4 minutes, login form included. Found by reading the code. |

## Global Constraints

- The CAPTCHA stays manual. Never solve, bypass or auto-submit it.
- Never reload or close a tab that shows a login form and still answers.
- Repair in this order: reload page → replace tab → restart that one Chrome. Restarting Chrome may cost a CAPTCHA, so it is last.
- Never touch a Chrome outside this install's worker profiles (`stop_worker_browsers.py` already enforces this).
- Credentials go only through the child process environment, never to logs.
- Every page read has a time limit: a Playwright `count()` on a hung page otherwise waits forever.
- Tests: `dotnet run --project tests/Contracts` and `python tests/test_workers.py`.

## Review Focus

- The operator is typing a CAPTCHA when a repair is due: the tab must be left alone (Tasks 2, 3).
- TN itself is down: workers must not loop through Chrome restarts and lose their sessions (Task 5).
- The timer reads `00:00`, or is missing after a TN redesign: not treated as expired (Task 1).
- The laptop wakes before Wi-Fi reconnects: no repair until the network is back (Task 6).
- All 15 tabs hang together after a wake: each recovers without waiting for the others (Task 3).

---

### Task 1: One definition of "logged in"

**Files:** Create `workers/tn_state.py`; Test `tests/test_workers.py`

**Interfaces (produces):**
- `session_expired(text: str) -> bool`
- `session_dialog(message: str) -> bool`
- `async page_state(page, timeout: float = 5) -> str`, returning `"in"`, `"login"` or `"dead"`

- [ ] **Step 1: Write the failing tests**

```python
from tn_state import session_expired, session_dialog
assert session_expired("Session out in 0-9:0-4")      # screenshot, 16 Dec
assert session_expired("Session out in 00:0-1")
assert not session_expired("Session out in 14:59")
assert not session_expired("Session out in 00:00")
assert not session_expired("VTU Tagging")             # timer missing: not proof of expiry
assert session_dialog("Read page error Unauthorized")
assert session_dialog("Read page error")
assert not session_dialog("No Vehicle Details found")
```

Add `page_state` tests with fake pages: login form visible → `"login"`; menu and `14:59` → `"in"`; menu and `0-9:0-4` → `"dead"`; blank grey page → `"dead"`; a page whose reads never return → `"dead"` within the timeout.

- [ ] **Step 2:** Run `python tests/test_workers.py`. Expected: `No module named 'tn_state'`.
- [ ] **Step 3: Implement.** Expired means a `-` in either half of `Session out in\s*([\d-]+)\s*:\s*([\d-]+)`. Check the login form first (`#username`, `#password`, `#captext`, or `login` in the URL), then the menu text `VTU Tagging` and the timer. Wrap the whole read in `asyncio.wait_for`.
- [ ] **Step 4:** Run again. Expected: `PY OK`.
- [ ] **Step 5:** Commit `fix: recognise expired and dead TN pages`.

### Task 2: Checks and keep-alive repair a dead page

**Files:** Modify `workers/tn_check.py` (`run`), `workers/tn_keepalive.py`, `workers/ia_config.py` (only if a shared constant is needed); Test `tests/test_workers.py`

**Interfaces:** Consumes Task 1. Keep-alive output stays `{"ok", "notAuthenticated"}`; `ok` now means `page_state == "in"`.

- [ ] **Step 1: Write failing tests** with a fake page that counts reloads:
  - keep-alive on `"login"`: 0 reloads, `ok` false, `notAuthenticated` true;
  - keep-alive on `"dead"` that becomes `"in"`: 1 reload, `ok` true;
  - keep-alive on `"in"`: 1 reload, as today.
- [ ] **Step 2:** Run; expected: the login-form case fails with 1 reload.
- [ ] **Step 3: Implement.**
  - `tn_check`: use the existing search box only when `page_state` is `"in"`; otherwise take the existing `goto` path, which ends in `notAuthenticated` if the login form appears.
  - `tn_check`: when a search gives no result in 60 s, or a dialog satisfies `session_dialog`, load TN once and read the state. `"login"` → `notAuthenticated`; anything else → an error. **Never** report the device inactive or not found from such a page.
- [ ] **Step 4:** Run both test suites. Expected: pass.
- [ ] **Step 5:** Commit `fix: reload expired TN pages; keep-alive never wipes a CAPTCHA`.

### Task 3: Replace hung tabs and release parked workers

**Files:** Modify `TnScheduler.cs`, `WorkerTrust.cs` (if a release helper fits there); Test `tests/Contracts/WatchdogTests.cs`

**Interfaces (produces):**
- `static Task<bool> TabAnswersAsync(string webSocketUrl, TimeSpan timeout, CancellationToken ct)`: sends `Runtime.evaluate` with `1` over `ClientWebSocket`; true on a reply.
- `Task<bool> ResetTabAsync(int slot, CancellationToken ct)`: true when the tab was replaced.

- [ ] **Step 1: Write failing tests** for `TabAnswersAsync` against a local WebSocket listener: replies → true; accepts but stays silent → false within the timeout; connection refused → false.
- [ ] **Step 2:** Run `dotnet run --project tests/Contracts`. Expected: build error, method missing.
- [ ] **Step 3: Implement.**
  - Delete `TabResetAllowed` and its tests. `ResetTabAsync` instead closes only the TN tabs that do not answer within 5 s. An answering tab is kept, so a CAPTCHA being typed is safe even when the login status is wrong.
  - In `SlotLoop`, when a slot is broken, every 30 s under `slotGate`: reset the tab if it does not answer, otherwise run keep-alive. If keep-alive returns ok, clear the broken mark and refresh `TnSessionError` so it names only the workers still broken.
- [ ] **Step 4:** Run. Expected: pass.
- [ ] **Step 5: Reproduce the real fault.** In a throwaway Chrome profile on a spare port, open a page that calls `alert('Read page error')` with nothing attached. Confirm the tab is replaced and `connect_over_cdp` then succeeds.
- [ ] **Step 6:** Commit `fix: replace hung TN tabs and release recovered workers`.

### Task 4: Login monitor fills every login page and survives worker 1

**Files:** Modify `workers/launch_login_browser.py`; Test `tests/test_workers.py`

**Interfaces:** Produces `current_tn_pages(browsers: dict, host: str) -> list`, the live TN pages of every connected browser.

- [ ] **Step 1: Write failing tests:** a page added to a context after attach appears in `current_tn_pages`; a disconnected browser contributes none; with worker 1 disconnected, workers 2 and 3 are still returned.
- [ ] **Step 2:** Run; expected: import error.
- [ ] **Step 3: Implement.**
  - Rebuild the page list from `current_tn_pages` on every pass, and install the dialog handler on new pages.
  - Attach worker 1 the same way as the others. In `--monitor` mode the loop runs until the server stops it, whichever Chrome closes.
  - In `--monitor` mode a missing Chrome is printed, not raised.
  - `authenticated()` returns `page_state(page) == "in"` for TN. Auto-fill runs only on `"login"`. Reloading `"dead"` pages belongs to Task 3, which holds the slot lock.
- [ ] **Step 4:** Run. Expected: `PY OK`.
- [ ] **Step 5:** Commit `fix: auto-fill replaced TN tabs; login monitor no longer depends on worker 1`.

### Task 5: Restart one Chrome as the last step

**Files:** Modify `workers/worker_recovery.py`, `WatchdogService.cs`, `TnScheduler.cs`; Test `tests/test_workers.py`, `tests/Contracts/WatchdogTests.cs`

**Interfaces (produces):**
- `worker_recovery.py --slot 1..15 --portal tn-suraksha [--force]`; `--force` restarts Chrome even if its port answers.
- `static bool RestartDue(int failedRepairs, bool tnReachable, DateTimeOffset? lastRestart, DateTimeOffset now)`

- [ ] **Step 1: Write failing tests**

```csharp
T.True(WatchdogService.RestartDue(3, true, null, Now), "3 failed repairs");
T.False(WatchdogService.RestartDue(2, true, null, Now), "2 is not enough");
T.False(WatchdogService.RestartDue(3, false, null, Now), "TN down: keep the session");
T.False(WatchdogService.RestartDue(3, true, Now.AddMinutes(-29), Now), "at most one per 30 min");
```

Python: slot 15 is accepted, slot 16 is rejected.

- [ ] **Step 2:** Run both suites; expected: missing method, and slot 15 rejected.
- [ ] **Step 3: Implement.** Use `ia_config.MAX_WORKERS` for the slot range. A failed repair is a reset after which the next attach still fails; a successful attach sets the count to 0. A page at the login form is not a failed repair. Write each restart to the issue log as `worker/recovery`.
- [ ] **Step 4:** Run. Expected: pass.
- [ ] **Step 5:** Commit `fix: recover workers 11-15 and restart a Chrome that stays hung`.

### Task 6: No sleep, and recovery if it sleeps anyway

**Files:** Modify `installer/APM-IA.iss`, `installer/README-Installed.txt`, `WatchdogService.cs`; Test `tests/Contracts/WatchdogTests.cs`, `tests/test_installer.py`

**Interfaces (produces):**
- `static TimeSpan? SleptFor(DateTimeOffset lastTick, DateTimeOffset now)`: the gap when it exceeds 2 minutes, else null.
- Alert category `battery`, severity `critical`: `The laptop is running on battery. Connect the charger, or Windows may put it to sleep.`

- [ ] **Step 1: Write failing tests:** `SleptFor` with a 60 s gap → null, 44 min → 44 min. The installer test checks for the task and each command below.
- [ ] **Step 2:** Run; expected: fail.
- [ ] **Step 3: Implement the setup task** "Keep this PC awake for 24/7 monitoring", ticked by default, running hidden:

```
powercfg /change standby-timeout-ac 0
powercfg /change standby-timeout-dc 0
powercfg /change hibernate-timeout-ac 0
powercfg /setacvalueindex SCHEME_CURRENT SUB_BUTTONS LIDACTION 0
powercfg /setactive SCHEME_CURRENT
```

  Lid close on battery keeps its current action, so a laptop in a bag does not overheat. State in the README that uninstalling does not restore these settings.
- [ ] **Step 4: Implement wake handling.** On a gap, write the issue `The PC was asleep from HH:mm to HH:mm (N min)`. Once the network answers, restart the login monitor and test every slot's tab at once. Read the battery state with `GetSystemPowerStatus`.
- [ ] **Step 5:** Run both suites. Expected: pass.
- [ ] **Step 6:** Commit `feat: keep the PC awake and recover after sleep`.

### Task 7: Prove it on the monitoring laptop

**Files:** Modify the version in `Directory.Build.props` and `installer/APM-IA.iss` to 1.3.2

- [ ] Build the installer with `installer/build.ps1` and install it on the laptop, with the operator's go-ahead.
- [ ] Plugged in, close the lid for 20 minutes. Expected: checks continue, no "was asleep" issue.
- [ ] Leave the screen off for 30 minutes. Expected: the same. If it sleeps, add `ES_DISPLAY_REQUIRED` (0x2) to `SleepGuard.Enable`, which keeps the screen on.
- [ ] Put it to sleep by hand for 10 minutes and wake it. Expected: a "was asleep" issue, and every worker checking again or at a filled login form within 3 minutes.
- [ ] Log one worker out. Expected: username and password filled within 30 s; after the CAPTCHA it resumes with no Stop/Start.
- [ ] Run 24 hours, then export diagnostics. Expected: no gap over 5 minutes outside TN outages, and no worker parked while its page is logged in.
- [ ] Record how long TN sessions last before a CAPTCHA is needed.

## Not covered

- **CAPTCHA:** when TN ends a session, someone must type it. The last check in Task 7 shows how often.
- **Reboots:** monitoring resumes only after someone signs in to Windows. Set Windows Update active hours; automatic sign-in is the owner's security decision.
