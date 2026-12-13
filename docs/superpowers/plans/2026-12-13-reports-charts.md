# Reports with charts and category report Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The summary .xlsx groups rows by IMEI, and adds an Overview sheet with KPIs and 4 charts, a Devices sheet, a Category summary sheet, and a Category changes sheet that gives the reason for every change and the categories after it.

**Architecture:**
- C# keeps computing all rows: `Reports.SummaryData` returns a list of sheets, including hidden chart-data sheets.
- `workers/report_xlsx.py` (openpyxl) turns that JSON into a styled workbook with charts.
- `Reports.RenderAsync` runs Python. If Python fails, it falls back to the existing `Xlsx.Build` with a Note row.

**Tech Stack:** C# .NET 10, Python 3.14 with openpyxl (already bundled).

**Spec:** docs/superpowers/specs/2026-12-13-reports-charts-design.md

## Global Constraints
- **Sheet order:**
  - `Overview`, `Devices`, `Category summary`, `Category changes`, `Offline events`, `Online events`, `Currently offline`;
  - then the hidden chart-data sheets `_events_by_time`, `_categories_now`, `_category_starts`, `_top_reasons`.
- **Sorting:** every IMEI-keyed sheet is sorted by IMEI (ordinal), then by time ascending. Currently offline: IMEI, then TN before APM.
- **Times:** IST, formatted as `dd MMM yyyy HH:mm` (the existing `Time()`).
- **Chart buckets:** hour `HH:00` when from == to, otherwise day `dd MMM`.
- **Category changes columns:** `Time (IST)`, `IMEI`, `Vehicle`, `Code`, `Category`, `Change`, `Why`, `Period started (IST)`, `Lasted`, `Categories after this change`.
  - The spec's separate "Readings at the time" column is dropped: `Why` already contains the readings (Started evidence, and the Cleared "now:" part).
- **Cleared evidence format:** `No longer met: <rule> · now: <StatusLine>`.
- **Every cell is a string**, except:
  - chart-data numbers, which are written as numbers;
  - the one style rule: a cell is never a formula. Python writes any value starting with `=+-@` as text, by setting `cell.data_type = "s"`.
- **Vehicle** is empty for all 351 devices today (the import has no vehicle). **Ruling:** the Python writer drops any column that is empty in every data row, so the blank Vehicle column disappears until the data exists.
- **Python run:** `options.PythonExecutable -B workers/report_xlsx.py`, working directory = ContentRootPath, JSON on stdin, xlsx bytes on stdout, 60 s timeout. Credentials are never passed.

## Review Focus
1. **Empty period** (no events, no changes): every sheet still has its header row, and the charts render with no data rather than crashing. Covered by the Python test with empty sheets.
2. **Device with categories already open before the period, cleared inside it:** "Categories after" starts from the pre-period set, not empty. Covered by the C# test.
3. **Reason text starting with `=` or `-`** (e.g. "-80 dBm"): stays text in the openpyxl output. Covered by the Python test.
4. **Python missing or crashing** (bad path, non-zero exit, timeout): the download still works, and the Overview says "Charts unavailable". Covered by the C# test with a bogus executable.
5. **Large period** (31 days × 4,000 devices): the report must not time out. Python gets 60 s, and the Task 4 live check records the size and time.

---

### Task 1: Why a category cleared
**Files:** modify `Categories.cs` and its caller (line ~145), and `tests/Contracts/CategoryTests.cs`.

**Interfaces:**
- Produces `public static string Rule(string code, MonitorSettings s)`.
- `Step(..., Func<string,string> clearEvidence, DateTimeOffset at)`: the parameter type changes from string. It is called with the code being cleared.

- [ ] Test in CategoryTests:
  - Step clearing B1 gives an evidence string that starts with `"No longer met: main power below 10 V"` and contains `" · now: TN "`.
  - `Rule(code, new MonitorSettings())` is non-empty for every code in `Categories.All`.
- [ ] Run `dotnet run --project tests/Contracts`. It must FAIL (does not compile).
- [ ] Implement `Rule`: one line per code. Thresholds come from settings; check each against `Evaluate` before writing it.
  - **A1:** "APM live and TN not live (or not listed on TN)"
  - **A2:** "went offline {CatFlapCount}+ times in the last 24 h"
  - **B1:** "main power below {CatMainVoltsBelow} V in a packet within 6 h of APM's last data, or with APM stopped"
  - **B2:** "main power on but battery 3.2–3.5 V and not charging for {CatBatteryHours} h"
  - **B3:** "APM stopped with CSQ below {CatCsqBelow} or fewer than {CatSatsBelow} satellites"
  - **B4:** "APM checked but has no packets or logs"
  - **B5:** "both servers stopped with no OTA and no earlier low CSQ/GPS"
  - **B6:** "offline on both servers for more than {CatOfflineDays} days"
- [ ] The caller passes `code => $"No longer met: {Categories.Rule(code, settings)} · now: {Categories.StatusLine(st, info)}"`.
- [ ] Tests print `ALL PASSED`. Commit.

### Task 2: Report data in C#
**Files:** modify `Reports.cs` and `tests/Contracts/ReportTests.cs`.

**Interfaces:**
- Produces `public sealed record ReportData(IReadOnlyList<(string Name, IReadOnlyList<string[]> Rows)> Sheets, string Title)`.
- Produces `public static ReportData SummaryData(<same params as Summary>)`.
- `Summary(...)` becomes `Xlsx.Build(SummaryData(...).Sheets)`, so the existing tests keep working.

- [ ] **Tests** (with the existing helpers `Sheet`/`Cell`; sheet 1 is now `Overview` and keeps the same label/value rows):
  - **Offline events:** events a@10:00, b@11:00, a@13:00 come out as rows in the order a 10:00, a 13:00, b 11:00.
  - **Category changes, with a's B1 open before the period:** changes are a B1 Cleared @12:00, a A1 Started @12:05, b B3 Started @12:01. The rows come out as a, a, b. The "Categories after" column reads `""`, `"A1"`, `"B3"`.
  - **Devices:** one row per device in `state.Devices`.
    - Columns: `IMEI`, `Vehicle`, `TN now`, `APM now`, `Times offline TN`, `Times offline APM`, `Offline time in period`, `Latest reason`, `Final categories`, `Category changes`.
    - a's `Times offline TN` = `"1"`.
  - **Category summary:** 8 rows (A1–B6) under the header.
    - Columns: `Code`, `Category`, `Rule`, `Devices now`, `Started in period`, `Cleared in period`, `Median duration`, `Longest duration`, `IMEIs now`.
  - **`_events_by_time`:**
    - for a one-day report: header `Time`, `TN offline`, `APM offline`, `TN online`, `APM online`, then 24 rows `00:00`…`23:00`;
    - for a 3-day report: 3 day rows.
  - **`_categories_now`:** `Code`, `Devices`, with 8 rows.
  - **`_category_starts`:** `Time`, A1…B6, with the same buckets as `_events_by_time`.
  - **`_top_reasons`:** `Reason`, `Count`, at most 10 rows, sorted by count descending.
- [ ] Run the tests. They must FAIL.
- [ ] Implement `SummaryData`:
  - Rename the sheet `Summary` to `Overview`. Its rows are unchanged.
  - Sort the event and change sheets as in Global Constraints.
  - **"Categories after":** replay each IMEI's changes in time order, starting from the codes whose first change in the period is `Cleared`.
  - **Offline time in period:** for each Inactive event in the range, sum (next Active's LastDataAt, or the end of `to` IST / now if earlier) minus LastDataAt.
  - **Durations** come from cleared changes (At − Since) and open periods (now − Since), formatted with `Span()`.
- [ ] Tests print `ALL PASSED`. Commit.

### Task 3: Python workbook writer
**Files:**
- Create `workers/report_xlsx.py` and `tests/test_report_xlsx.py`.
- Modify `tests/test_workers.py` only if its symtable check needs the new file listed (it scans `workers/*.py` automatically).

**Interfaces:**
- Consumes: stdin JSON `{"title": str, "sheets": [{"name": str, "rows": [[str,...],...]}]}`.
- Produces: the xlsx on stdout and exit code 0. On any error, a message on stderr and exit code 1.
- Exposes `build(data: dict) -> bytes` for the test.

- [ ] **Test** `tests/test_report_xlsx.py` (plain asserts, prints `REPORT XLSX OK`). Build from a sample that has every sheet name, then load it back with openpyxl and check:
  - visible sheet order equals the Global Constraints order, and the 4 `_` sheets are `hidden`;
  - `len(wb["Overview"]._charts) == 4`;
  - every visible sheet has `freeze_panes == "A2"` and a non-empty `auto_filter.ref`;
  - the IMEI cell `861329084271502` is the str `"861329084271502"`;
  - the cell `"=1+1"` and the cell `"-80 dBm"` are text (`data_type == "s"`);
  - a column that is empty in all data rows (Vehicle) is dropped;
  - an all-empty sample (headers only) still builds.
- [ ] Run `python -B tests/test_report_xlsx.py`. It must FAIL (module missing).
- [ ] **Implement:**
  - **Header style:** bold white on `1F4E79`.
  - **Columns:** width = min(60, longest cell + 2), wrap text.
  - **Status colours:** cells equal to `Inactive` (or starting with `TN Inactive` / `APM Inactive`) get fill `F8D7DA`; `Active` cells get `D4EDDA`.
  - **IMEI separator:** a thin top border on the first row of each new IMEI, on sheets that have an `IMEI` column.
  - **Overview:** keep the KPI rows at A1, and anchor the charts at E2, E20, N2 and N20.
  - **Charts:**
    - `BarChart` clustered columns from `_events_by_time`;
    - horizontal `BarChart` from `_categories_now`;
    - stacked `BarChart` (`grouping="stacked"`, `overlap=100`) from `_category_starts`;
    - horizontal `BarChart` from `_top_reasons`.
  - **Chart-data sheets:** convert their numeric cells to `int` before writing.
- [ ] Both Python tests print OK; also `python -B tests/test_workers.py` → `PY OK`. Commit.

### Task 4: Serve the styled report, with fallback
**Files:** modify `Reports.cs`, `Api.cs` (the summary.xlsx route) and `tests/Contracts/ReportTests.cs`.

**Interfaces:**
- Produces `public static Task<byte[]> RenderAsync(ReportData data, string python, string root, CancellationToken ct)`.

- [ ] **Test:** `RenderAsync` with `python = "no-such-python.exe"` returns bytes that `Sheet(x, 1)` reads. The Overview contains a row whose first cell is `Note` and whose second cell starts with `Charts unavailable:`.
- [ ] Run the tests. They must FAIL.
- [ ] **Implement:**
  - Use `ProcessStartInfo` as in Api.cs:368: `-B`, `workers/report_xlsx.py`, redirect stdin/stdout/stderr.
  - Write the JSON and close stdin. Copy stdout to a MemoryStream while reading stderr in parallel (to avoid a deadlock).
  - Use a 60 s linked-token timeout, and kill the process tree on timeout.
  - Exit code ≠ 0, an exception, or empty output → `Xlsx.Build` with the Note row added to Overview (first line of stderr, or the exception type).
  - The route calls `RenderAsync(Reports.SummaryData(...), options.PythonExecutable, env.ContentRootPath, ct)`.
- [ ] Tests: `ALL PASSED`; `PY OK`; `REPORT XLSX OK`. Commit.
- [ ] **Live check:**
  - Restart the server: Start.cmd in a new terminal tab, close the old tab (c16).
  - Download today's report from `http://127.0.0.1:5188/api/reports/summary.xlsx?from=<today>&to=<today>`.
  - Load it with openpyxl: 4 charts, sheet order correct, Offline events grouped by IMEI. Record the size and time taken.
  - Ask the operator to open it in Excel and confirm there's no repair prompt.
