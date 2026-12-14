# Watchdog and Issue Log Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Record every server, worker and watchdog problem to a daily issue log automatically, add the trial's failure checks as alerts, and expose the log in Settings with a diagnostics ZIP.

**Architecture:** A new `IssueLog` singleton appends throttled JSON lines. An `ILoggerProvider` feeds it Warning+ log entries. TnRunner, WatchdogService and Reports feed it worker failures. WatchdogService also adds new alerts from `Health.Usage(...)`. The supervisor logs server output in every layout and records unexpected exits.

**Tech Stack:** .NET 10 minimal API, PowerShell supervisor, vanilla JS, Python workers (unchanged).

**Spec:** docs/superpowers/specs/2026-12-14-watchdog-issue-log-design.md

## Global Constraints
- Issue files: `data\logs\issues\yyyy-MM-dd.jsonl` (IST day), 30-day retention.
- Fields: `at, source, severity (info|warning|high|critical), message, detail?, repeats?`.
- Throttle: same source+message at most once per 10 minutes; suppressed count goes in `repeats` on the next write.
- Worker error output: last 2,000 characters.
- Thresholds: TN > 20% errors over 5 min with ≥ 20 checks; APM > 20% errors over 12 min with ≥ 5 checks; ≥ 3 tab resets in 15 min; memory > 700 MB; ≥ 5 changes of one device/code in 2 h; any orphaned TN helper.
- Supervisor keeps the newest 30 server log pairs.
- Never log credentials; the ZIP is assembled from named folders only (issues, watchdog, logs\server).

## Review Focus
- A failing TN site produces thousands of identical worker errors: the issue log must stay small (throttle test in Task 1).
- The server dies from an unhandled exception: a critical line exists afterwards, and the next start reports an unclean shutdown (Task 2 test on the marker).
- Diagnostics ZIP must not contain `credentials.dpapi`, `state.json` or `profiles\` (Task 4 test).
- Clock across midnight IST: a line written at 18:31 UTC goes to the next IST day (Task 1 test).
- An issue log that is unwritable (disk full or locked) must never crash the caller (Task 1: Write swallows IO errors).

---

### Task 1: IssueLog + logger provider
**Files:** Create `IssueLog.cs`; Test `tests/Contracts/IssueLogTests.cs`; register in `tests/Contracts/Program.cs`.
**Produces:** `public sealed class IssueLog(string dataDir, Func<DateTimeOffset>? clock = null)`:
- `void Write(string source, string severity, string message, string? detail = null)` (thread-safe, never throws);
- `IReadOnlyList<IssueEntry> Recent(int max)`, newest first, from today's and yesterday's files;
- `void Prune(int keepDays = 30)`;
- `string Directory`.

Also `public sealed record IssueEntry(DateTimeOffset At, string Source, string Severity, string Message, string? Detail, int? Repeats)`, and `IssueLoggerProvider(IssueLog)` which records Warning and above as source `server/<category>`.
- [ ] Test: two writes of the same source+message inside 10 min → 1 line. A third write at +11 min → a 2nd line with `Repeats == 1`.
- [ ] Test: a write at 18:31 UTC lands in the next IST day's file. `Prune` deletes a 31-day-old file and keeps a 29-day-old one.
- [ ] Implement, run `dotnet run --project tests/Contracts` → ALL PASSED, commit.

### Task 2: Server wiring (Program.cs, Api middleware)
- Register `IssueLog` (`StateStore.DirectoryPath`) and the provider.
- Prune on start.
- Hook `AppDomain.UnhandledException` → critical, and `TaskScheduler.UnobservedTaskException` → warning.
- Pipeline catch-all → `log.LogError` (feeds the provider).
- Marker `data\server.running`: on start, if it exists, write warning "The server did not shut down cleanly last time (crash, power cut or forced stop)". Then write info "Server started". Delete the marker on `ApplicationStopped`.
- Static helper `IssueLog.StartupMarker(string dataDir) -> bool hadUnclean` for the test.
- [ ] Test `StartupMarker`: first call false, second call (marker left) true. Commit.

### Task 3: Worker failures and new alerts
- TnRunner: keep stderr. On a non-zero exit, no output or timeout → `issues.Write("worker/tn", "warning", "TN worker failed: <error>", tail2000)`.
- WatchdogService: login monitor and recovery capture a bounded stderr tail; a non-zero exit → issue.
- Reports fallback → issue.
- `MonitorService` keeps a rolling window: `ReadingStats.Add(at, server, isError)` and `Counts(server, since) -> (total, errors)`.
- `Health.Usage(int tnTotal, int tnErrors, int apmTotal, int apmErrors, int tabResets15, int memoryMb, int churnPairs, int orphans, DateTimeOffset now) -> IReadOnlyList<HealthAlert>`. Categories: `tn-errors` high, `apm-errors` high, `tab-resets` high, `memory` high, `category-churn` warning, `orphans` warning.
- Watchdog: memory every tick; churn and orphans every 5 min while running; tab resets counted by TnScheduler through a `WatchdogService.NoteTabReset()` call. Alert start/clear → IssueLog.
- [ ] Tests on `Health.Usage` thresholds (each boundary: 20/20% not alerting, 21% alerting, 19 checks not judged) and on `ReadingStats.Counts` window. Commit.

### Task 4: API, UI, supervisor
- `GET /api/issues?limit=` (max 200).
- `GET /api/diagnostics.zip`: issues/*, watchdog/watchdog.jsonl, logs/server/* (newest 20 files) and summary.txt (version, time, alerts, counts). Static `Diagnostics.WriteZip(Stream, string dataDir, string summary)`.
- Settings: Health card with the newest 20 issues and a download button. Bump the asset version.
- Start-Supervisor.ps1: redirect output in the packaged branch too. Prune to 30 pairs. On an unexpected exit append a critical JSON line to the IST-day issue file.
- [ ] Test `Diagnostics.WriteZip` excludes credentials/state/profiles and includes the issue file. test_installer: the supervisor redirects in both branches. Commit.

### Task 5: Verify live and ship
Restart the server, check `/api/issues` shows "Server started", force a worker failure (fake worker error path) or check a real one, download the ZIP, then rebuild the installer and verify its payload.
