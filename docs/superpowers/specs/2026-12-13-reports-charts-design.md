# Reports with charts, grouped by IMEI, and a category report — design

Status: draft for operator approval. The installer (2026-12-13-installer-bundle-design.md) is built after this work, so that it ships the new reports.

## Why
Operators read the Excel summary to see which devices went offline, why, and which category (A1–B6) each device is in. Today's report (checked: apm-ia-summary_2026-12-13) is hard to read:
- **Rows are sorted by time only.** One IMEI's rows are scattered:
  - Offline events: 58 IMEIs in 125 separate places.
  - Category changes: 107 IMEIs in 253 places, with up to 8 rows each.
- **No layout help:** no formatting, frozen headers, filters or charts.
- **The Vehicle column is empty.**
- **A category "Cleared" row doesn't say why it cleared.** It repeats the device's current readings. Example: "B1 Cleared … last packet power 0 V". That reads as a contradiction: the reading itself still shows 0 V, but it is now more than 6 h old while APM is live, so B1 no longer counts it.

Operator asks:
- keep the same IMEI together;
- a category report with every change, its date/time, why it changed, and the final category;
- a category summary;
- graphs.

## Approaches
- **A. Python openpyxl writes the workbook.** Recommended, and my call: the operator asked for the plan without choosing. openpyxl is already installed, bundled and verified by build.ps1, and gives real Excel charts, styles, filters and frozen panes. The server sends the report data as JSON to `workers/report_xlsx.py` and streams the .xlsx back. Python is already required for TN checks.
- **B. Extend the C# `Xlsx.cs` writer** with hand-written chart and style XML. Rejected: much more hand-written XML, and a mistake makes Excel offer to "repair" the file.
- **C. HTML/PDF report.** Rejected: operators already use Excel and filter in it.

## Design

### Data stays computed in C#
- `Reports.Summary` keeps building the rows (all existing logic and tests stay).
- It returns a `ReportData` (sheets plus chart series) instead of calling `Xlsx.Build`.
- `/api/reports/summary.xlsx` runs `python workers/report_xlsx.py`:
  - JSON goes in on stdin; the .xlsx comes out on stdout.
  - Timeout 60 s.
  - The working directory, Python path and process start follow the existing pattern in Api.cs:368.
- **If Python fails, the report still downloads** using the old `Xlsx.Build`, with one extra "Note" row: "Charts unavailable: <error>".

### Sheets
1. **Overview** (new, first):
   - Title, period, and when the report was generated (IST).
   - KPI boxes: devices monitored; offline now (TN / APM); went offline (TN / APM); came back online; devices in any category.
   - **Charts:**
     - Offline and online events per hour (per day when the period is more than 1 day): clustered columns, TN and APM.
     - Devices per category A1–B6 now: bar.
     - Category starts per hour/day: stacked columns by code.
     - Top 10 likely reasons: bar.
2. **Devices** (new): one row per IMEI. Columns:
   - IMEI, Vehicle, TN now, APM now;
   - times offline TN, times offline APM;
   - total offline time in the period;
   - latest reason;
   - **final categories** (codes and titles at the end of the period);
   - number of category changes.

   Sorted by IMEI.
3. **Category summary** (new): one row per code A1–B6. Columns:
   - title and rule;
   - devices now;
   - started in period, cleared in period;
   - median and longest duration;
   - IMEIs now (comma-separated).
4. **Category changes** (rebuilt): every start and clear, **sorted by IMEI, then time**. Columns:
   - Time (IST), IMEI, Vehicle, Code, Category;
   - Change (Started / Cleared);
   - **Why** — for Started, the evidence; for Cleared, a new rule-based reason (below);
   - Readings at the time;
   - Period started, Lasted;
   - **Categories after this change** (the device's full set straight after this row, so the last row of each IMEI block shows its final category).
5. **Offline events**, **Online events**, **Currently offline**: same columns as today, **sorted by IMEI, then time**.

### Applied to every sheet
- Bold, coloured header row, frozen at the top, with filter buttons.
- Columns sized to their content, up to 60 characters wide, with wrapped text.
- Status cells coloured: Inactive red, Active green.
- A thin line between rows of different IMEIs.
- IMEI stored as text (no 8.6E+14).

### Why a category cleared (C#, `Categories.Step`)
- A Cleared change gets `"No longer met: <rule> · now: <status line>"`.
- `<rule>` is one line per code taken from the categories spec. B1, for example: "main power below 10 V in a packet within 6 h of APM's last data, or with APM stopped".
- The existing `clearEvidence` (the status line) becomes the "now" part, and the record gets no new field. Older stored rows keep their old text.

### Vehicle
Filled from `state.Devices[imei].Vehicle`; it's empty when the import had no vehicle. The plan checks whether the import ever fills it.

## Testing
- **Contracts** (C#): `ReportData` rows are grouped by IMEI and then by time, on every sheet.
  - Cleared changes carry "No longer met:".
  - "Categories after this change" is correct over a start → start → clear sequence.
  - The fallback works when Python fails.
- **Python** `tests/test_report_xlsx.py`: builds a workbook from a sample JSON, then reopens it with openpyxl and checks:
  - the sheet names and order;
  - the 4 charts on Overview;
  - frozen panes and the auto-filter;
  - IMEI cells are text;
  - no cell starts with `=`.
- **Live:** download today's report from the running app. Check it opens in Excel without a repair prompt, and look at the charts.

## Not doing
- No PDF.
- No change to the logs ZIP.
- No per-device chart sheets (4,000 devices would mean 4,000 sheets).
