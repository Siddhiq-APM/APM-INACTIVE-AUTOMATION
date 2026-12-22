# TN inactive report: read it twice a day, cross-check it, show it on the Live monitor (design and plan)

## Why
TN's own "Manufacturer-Offline VLT Report" (Reports > Faulty VLT Report - Manufacturer) is TN's official list of inactive devices.
It only changes when TN refreshes it ("Last Refreshed", seen 22 Dec as 17/12/2026 13:16:12: five days old, 4,027 devices at an 8-hour
setting). The app counts a device as inactive after 2 hours (TnCutoffHours), so the two numbers cannot match today, and nobody can see
how old TN's report is. The user wants it read automatically, compared with the app's own data, and shown on the Live monitor.

## Decisions (agreed 22 Dec 2026)
1. The app sets the report to Duration 2 Hours, Complaint type All, RTO All (same cutoff as the app).
2. It checks at 09:00 and 21:00 IST, plus a "Check TN report now" button.
3. Cross-check shows: inactive in TN's report; of those live again now (app reading newer than TN's refresh); still inactive;
   inactive in the app but not in the report (went quiet after TN's refresh).
4. A report refreshed within 24 hours was to set "TN inactive" for devices the app has not read since that refresh. CHANGED while building:
   a reading fed to the monitor starts confirmation rechecks, TN queue requests and events (with APM evidence calls) for every device, so
   thousands at once would flood TN and the alerts. The report is therefore a separate comparison: it never changes a device's own TN status;
   its numbers (inactive in the report, back live since, still inactive, not in the report) sit in their own row and the Excel.
5. Live monitor gets a "TN report" row (mockup agreed); amber when TN's refresh is over 24 hours old. The "Status now" Excel gets a
   cross-check sheet: IMEI, vehicle number, last data, hours not received, franchisee, the app's TN status now. No owner details.

## How it works
- One worker Chrome, already logged in by the operator (login and CAPTCHA stay manual; read-only on TN), opens the report page.
- Step 1 reads "Last Refreshed". Same as the stored value: nothing is downloaded; the row says "TN has not refreshed since ...".
  Changed: set Duration 2 Hours, press Get Details, press Excel, read the downloaded file, store it, run the cross-check.
- Stored: last refresh stamp, when we checked, the device rows (IMEI, vehicle number, complaint date, last data, hours, franchisee).
- The download goes to a private folder under data/, is parsed, then deleted. It is never uploaded anywhere.
- Runs between the normal TN checks and never blocks them; if TN is logged out it says so and tries again at the next time.

## Out of scope
- Changing anything on TN. Uploading TN's Excel by hand (the app downloads it itself).
- Per-device live checks of all 4,000 devices (a full TN pass already takes hours).

## Approaches considered
- Read the report with a worker Chrome (chosen): same session, same login, no new credentials.
- Call TN's report API directly: needs the session cookie outside the browser; rejected.
- Ask the user to upload the Excel each morning: the user asked for it to be automatic.

## Plan (version 2.18.4)
1. Python worker `workers/tn_report.py`: open report, read Last Refreshed, optionally set filters, download Excel, write rows as JSON.
2. `TnReportService` (C#): schedule 09:00 and 21:00 IST, Check-now route, compare stamp, store in state (`TnReport`), cross-check with
   `AppState.Status`, fill gaps when fresh (source "from TN report").
3. `/api/status` gets `tnReport`; Live monitor row in app.js/styles.css; stale colour at over 24 h.
4. Reports page: "Status now" Excel with Summary, Devices, TN report cross-check sheets.
5. Tests: stamp unchanged / changed, parse of a sample file (invented rows), fresh vs stale gap fill, cross-check counts.
