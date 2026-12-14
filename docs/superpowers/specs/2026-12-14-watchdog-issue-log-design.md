# Watchdog and automatic issue log: design

Approved by the operator on 14 Dec 2026 ("Approve, build it").

## Intent
The operator wants every crash, failure or bug in the app and in its Chrome/Python workers recorded on disk
automatically, on every PC the installer is used on, so a problem can be explained after the fact without anyone
watching. The live monitor must also flag the failure patterns found during the trial.

## Goals
- Daily issue log `data\logs\issues\yyyy-MM-dd.jsonl` (IST day), kept 30 days. One JSON line per issue:
  `at, source, severity (info|warning|high|critical), message, detail?, repeats?`.
- Recorded automatically:
  - every server warning/error (`ILogger` Warning and above), including the unhandled exceptions that the
    request pipeline currently swallows;
  - an unhandled exception that kills the server, written before the process ends;
  - a server start, and whether the previous run ended without a clean shutdown;
  - every alert when it starts and when it clears;
  - every Python worker failure (TN check, keep-alive, worker recovery, login monitor, report writer), with the
    exit code and the last 2,000 characters of its error output;
  - every unexpected server exit seen by the supervisor, with its exit code.
- Server output is saved to `data\logs\server` on installed PCs too, not only on the development PC.
  The supervisor keeps the newest 30 output/error log pairs.
- New watchdog alerts:
  - TN checks failing > 20% over 5 min (at least 20 checks);
  - APM checks failing > 20% over 12 min (at least 5 checks);
  - 3+ frozen-tab resets in 15 min;
  - server memory over 700 MB;
  - a device/category pair that started or cleared 5+ times in 2 h;
  - leftover TN helper processes whose parent server is gone.
- Settings shows a Health section with the newest issues, plus "Download diagnostics (ZIP)". The ZIP holds
  the issue logs, the watchdog log, the server logs and a summary. It never holds credentials, Chrome
  profiles or state.

## Non-goals
- No new background program: the existing WatchdogService and supervisor do the work.
- No auto-fixing beyond what the watchdog already does (relaunching dead workers).
- No e-mail or remote reporting: logs stay on the PC (privacy; loopback-only server).

## Anti-goals
- A flood: the same issue repeated thousands of times (for example every failed TN check). The same
  source+message is written at most once per 10 minutes, with a `repeats` count.
- Secrets in logs: worker credentials travel only in the environment and are never logged; the ZIP is
  assembled from named folders only.

## Approaches
1. **Extend the in-app watchdog and supervisor (chosen).** It reuses the existing 15 s watchdog loop, alert
   pipeline, journal and supervisor, so the only new part is the issue log itself.
2. A separate watchdog process (like the trial's `watcher.py`). It would survive a server crash, but the
   supervisor already restarts the server. It would also add a second program to install, start and keep alive.
3. The Windows Event Log. Normal users can't create a source, and the logs couldn't be zipped from the UI.

## Builder calls
- Leftover-helper detection runs a CIM query at most every 5 minutes, only while monitoring runs.
- A clean shutdown is tracked by the marker `data\server.running`, written at start and deleted on graceful stop.
