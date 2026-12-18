# Check every TN device and compare with TN's offline report

Date: 17 Dec 2026. Status: approved by the operator, 17 Dec 2026. The operator chose "walk the list pages".

## Why

TN publishes a report of devices it says are not sending data. The operator must answer it to management with real data:
how many of those devices are live, on TN and on APM, and which are really down. For that the app must watch every device
registered on TN, not only an uploaded sheet.

## What was found (read-only, operator's own login, 17 Dec)

| Fact | Detail |
|---|---|
| Vehicle List | VTU Tagging → Vehicle List. 12,289 devices. Up to 1,000 rows a page: 13 pages, about 7 s for one |
| Its columns | Vehicle, chassis, IMEI, owner, address, mobile, RTO, state, class, VLT model, manufacturer, status, franchisee. No live status |
| Row order | Row 1 was a different vehicle in two views of the same list: order is not stable between loads |
| Live status | Only from Locate: one small request, 3.5 s in the one time it was measured |
| TN report | Reports → Faulty VLT Report - Manufacturer. 3,989 devices, "Last Refreshed : 17/12/2026 13:16:12", 1,000 rows in 2.6 s |
| Its columns | Vehicle, IMEI, complaint date, last data received on, hours without data, class, status, RTO, model, franchisee |
| Its rule | Only devices silent for 8 hours or more. A 2 hour filter returned the same 3,989, smallest value on the page 9 h |
| Its hours | In the 7 rows compared, hours = refresh time minus last data, rounded: "Last Refreshed" is when TN worked the report out |
| Its types | "Data Not Received" 3,989; "No Data Received" (never sent) 0 |
| Alerts | Locate can raise "Improper Device Fitment! Critical Alerts..." before the details open. It is not a no-data answer |
| App limits | 5,000 devices (`Imports.MaxDevices`). One Python process and one search per check: 22-29 checks/min with 10 Chromes |
| State file | 2.0 MB for 1,650 devices, rewritten whole up to every 2 s: about 15 MB at 12,289 |

## Goals

1. Keep the device list equal to TN's Vehicle List, without an upload.
2. Check every listed device on TN and APM all day; a TN round in about 2 hours with 10 Chromes (estimate, see Trial).
3. Notice each new TN report by itself and compare it with our data, for TN and for APM.
4. A Comparison page, and an Excel report fit for management.
5. Upload becomes a lookup of chosen IMEIs against our data.

**Must not happen:** a removed or changed current report; a device called live or not live without a check to prove it;
a device dropped because a page failed to load; TN overloaded; owner details in any report.

Not included: other states; typing the CAPTCHA; sending the report by mail; changing anything on TN.

## Approaches

| Way | Round, 10 Chromes | Why / why not |
|---|---|---|
| Search each IMEI (today) | about 7 h | Proven, too slow for 12,289. Stays as the fallback and for single checks |
| **Walk the list pages (operator's choice)** | about 2 h | Same buttons and pop-up as today, no search per device |
| Send TN's internal request directly | about 1.5 h | Little faster, and breaks or is refused if TN changes it |

## How it works

### 1. Device list from TN

- One logged-in Chrome reads all pages at 1,000 rows once a day, first at Start, and on a "Read TN list now" button.
- A read counts only when the number of different IMEIs equals TN's total. Because row order moves, pages are read again
  and merged, up to 3 rounds; still short, the new IMEIs found are added, nothing is marked missing, and the page says
  "12,250 of 12,289 read".
- New IMEIs are added and checked first. An IMEI missing from two complete reads in a row is marked "No longer on TN" and
  is no longer checked on TN; its history stays. It returns to normal when listed again.
- Devices already in the app but not on TN stay in the app and on APM, shown as "Not on TN", as today.
- Saved per device: vehicle, chassis, RTO, class, TN status, franchisee. Owner, address and mobile are not saved.
- The limit becomes 20,000 devices.

### 2. Walking the pages

- A Chrome opens Vehicle List at 1,000 rows and keeps it open. For each row that is due it selects the row, confirms the
  selected row holds that exact IMEI, presses Locate, reads the pop-up and closes it. Then the next row.
- The server decides which IMEIs on that page are due and gives each to one Chrome only, so two Chromes never check the
  same device. A page with nothing due is left for another.
- One helper process per Chrome walks many rows and reports each device as it finishes. A hang loses one device, not a page.
- Today's rules stay: a no-data pop-up needs a healthy session (canary), an Inactive change is confirmed later by another
  Chrome, an error is Unknown and never Inactive, an expired session or login form stops that Chrome and asks for the CAPTCHA.
- Urgent work goes first: confirmations, canaries, and devices on a new TN report. Single IMEIs use today's search.
- At least 1 s between devices on a Chrome. If over 20% of checks fail in 5 minutes, the gap grows to 5 s until it clears.
- If walking fails on a Chrome 3 times in a row, that Chrome goes back to searching for an hour, and the issue log says so.

### 3. Watching TN's report

- Every 10 minutes, day and night, one Chrome reads "Last Refreshed". The operator expects changes around 12 noon and
  7 pm; the app does not depend on those times.
- When it changes, the app reads all rows with type All, and reads "Last Refreshed" again. The copy is kept only when the
  time is the same before and after and the different IMEIs equal TN's total. Otherwise it tries again in 2 minutes.
- Each copy is kept as its own file with its refresh time, and is never changed. Copies are kept as long as other data.
- Not refreshed: normal checking goes on, and the page shows the last report and its age.
- After a new copy, its devices are checked first on TN and APM, if not checked since the refresh.

### 4. Comparison rules

`R` = TN's refresh time. "Data time" = the device's own last-data time, not when we looked. TN times are IST.
The report proves what TN claimed at `R`; a reading of ours can disprove it, or show data since. Each device on the report
gets exactly one result per server (TN, APM), tested in this order:

| # | Result | Rule |
|---|---|---|
| 1 | **Live at refresh: TN report wrong** | A saved reading has a data time later than `R - 8 h` and not later than `R` |
| 2 | **Sent data after refresh** | A data time later than `R`. TN may have been right at `R`, so this never counts as a wrong report |
| 3 | **Still not live** | A successful check after `R` whose newest data time is `R - 8 h` or older, or TN's no-data answer |
| 4 | **No data time** | A successful check after `R` with no usable time: IMEI not found, APM does not know it, or a wrong device clock |
| 5 | **Not checked yet** | No successful check since `R` |

- For APM, result 1 reads "Live on APM at refresh": APM live does not by itself make TN's report wrong.
- The five results always add up to TN's total.
- A failed check never changes a result. Data times over 5 minutes in the future count as "no usable time" on both servers;
  today only TN does this, so the APM side is corrected. An APM date without a time can never prove result 1 or 2.
- **Checked since the refresh** is counted per server: devices with a successful check after `R`, whatever the result. The
  "not finished" warning stays until both servers reach 95%.
- **Live now** is a separate figure: the last successful check is under 4 hours old and its data was within the app's cutoff
  (2 hours today) at that check. Older than 4 hours shows "Not known". The check time is always shown.
- **APM live, TN not:** devices on the report with TN result "Still not live" and APM live now.
- **Missed by TN:** not on the report, checked after `R`, newest TN data time 9 h or more before `R` (one hour of margin, as
  the smallest value seen was 9). Devices that never sent data are listed apart, as "Never sent data to TN".
- Devices on the report but not in the Vehicle List are still checked on TN.
- Every device row: IMEI, vehicle, RTO, class, franchisee, TN report last data and hours, our TN last data and check time,
  TN result, our APM last data and check time, APM result, live now TN and APM, categories, likely cause.
- The likely cause uses the app's existing causes (TN not receiving, power cut, weak signal and so on).

### 5. Comparison page

A new menu item, "TN report check", beside Reports. It also opens in the remote view, read-only.

```
TN report of 17 Dec 2026, 13:16        [17 Dec 13:16 v]   [Download Excel]
Checked since the refresh: TN 99%, APM 100%      Next look: 2 min

                              TN        APM
TN says not live           3,989      3,989
  Live at refresh            ...        ...
  Sent data after refresh    ...        ...
  Still not live             ...        ...
  No data time               ...        ...
  Not checked yet            ...        ...
Live now                     ...        ...
Missed by TN                 ...

[All] [Report wrong] [Sent after] [Still not live] [APM live, TN not] [Not checked] [Missed]
IMEI | Vehicle | RTO | TN report: last data | Our TN: last data, checked | Our APM | Result
```

Until both servers reach 95% the page and the Excel say "Checking is not finished".

### 6. Excel for management

A new download, `apm-ia-tn-comparison_<refresh time>.xlsx`. The two current workbooks and the ZIP
keep their sheets and layout. Because every TN device is now watched, their totals grow to the full list; "No longer on TN"
devices leave the totals but keep their history.

1. **Management summary:** title, refresh time, report made at, coverage, the table above, one plain sentence such as
   "Of 3,989 devices TN lists as not live, N were already sending data when TN refreshed", counts by RTO and by franchisee,
   a chart, and a note with the rules.
2. **TN report vs our data:** every device on the report, filterable.
3. **Sending but reported not live:** TN results 1 and 2 in two marked groups, with both times as proof. Only group 1 is called
   a wrong report.
4. **Still not live:** with last data on both servers and likely cause, longest silence first.
5. **APM live, TN not live**
6. **Missed by TN**
7. **Summary:** the Summary sheet of the current report for that day.

Figures are worked out from our data at the moment of download. When a newer TN report arrives, the older one is frozen
with its results at that moment, so a past report opened later shows the same numbers.

### 7. Upload as a lookup

- Reports page: upload or paste IMEIs, then "Show status". The result lists each one with the same columns as above, with
  an Excel download. The sheet may have a title row and the IMEI in any column.
- It never adds, removes or pauses a device. An IMEI not on TN says "Not on TN". Repeated and invalid entries are counted.
- With "Use TN's device list" on, "Import devices" on the Devices page goes. With it off, Import stays and works as now. This replaces Task 5 of the 17 Dec APM plan. Pause and API settings stay planned.

### 8. Size

- `state.json` at 12,289 devices must not be rewritten every 2 s: save at most every 15 s. Events are still saved at once.
- APM: 12,289 devices are about 3,070 requests a round. The 5 minute interval becomes a target; the app never runs more
  than today's 4 requests at once unless a measured test allows it. The page always shows when APM was last checked.
- Existing Excel reports must still finish with 12,289 devices; the 120 s limit and the sheet sizes are tested.
- The Devices page already loads 25 at a time.

## Trial before building the rest

One Chrome, the operator logs in. Walk 200 devices in batches of 10, checking each batch
with today's search straight after, so each device is checked twice within a few minutes.

- Every status must agree, apart from devices whose data time moved between the two checks.
- 6 s a device or less gives the 2 hour round: go on. Slower: the operator decides with the measured round time (10 s a
  device is about 3.4 hours).
- Read the full list and the report twice, to prove the totals match. Over all report rows, compare TN's hours
  with `R` minus last data and note the smallest: this confirms the 8 hour rule and the 9 hour margin.
- Check which Vehicle List statuses and classes appear on the report. A kind TN never reports must not appear as "Missed by TN".
- If it fails, stop and bring the numbers back; the rest of the design does not depend on how a device is checked.

## Trial results (18 Dec, one Chrome, real TN)

- **Walking vs today's search:** over 3 runs (200, 100 and 40 devices) no device differed. About a fifth to a sixth had newer
  data by the second check. Walking is 2.2 to 3.1 s a device with the 1 s pause (search 10.5 to 12.2 s): a round of 12,289 on
  10 Chromes is about 1 hour. Passes the 6 s mark.
- **Failed walks** ("not on this page") come in runs: TN's pop-up would not close, the helper reloaded TN, and the page's rows
  were gone. The server must reopen the page and requeue those devices. They stay Unknown, never Inactive.
- **Paging the Vehicle List does not work:** TN orders ties differently on every page load (11,579 and 12,230 of 12,289 devices).
  Sorting by any column does not fix it. **Searching by IMEI prefix does**: 12,289 of 12,289 on both reads, 1 round each. TN
  matches digits anywhere in the IMEI and keeps no count of matches, so a prefix is searched deeper only when a full page holds
  devices that start with it. It took about 45 minutes on one Chrome (a search takes 10 to 20 s): split the prefixes over the
  Chromes, and read the list a few times a day, not every round.
- **TN's report is not a snapshot at "Last Refreshed".** Its total rose while "Last Refreshed" stayed 13:16:12 (3,989, 4,004,
  4,006, 4,010, 4,029 over 17 Dec 13:00 to 18 Dec 14:30), and some rows have last data after that time (up to 3.9 h). Its printed
  hours disagree with its own times by up to 696 h (2,070 of 4,006 within 1 hour). It lists devices of every class and status
  that the Vehicle List has except Franchisee Untagged, Installed and Rejected. 0 report devices are missing from the list.
  The comparison rules in section 4 must not call a device "TN report wrong" from `R` alone: **to be reworked before Stage C.**

## Order and gates

1. The 1.3.3 laptop test proves the new APM API live. The comparison needs it.
2. Trial. Gate: the operator sees the numbers.
3. Device list, walking, limits. Gate: one full round on the laptop.
4. TN report, comparison page, Excel, lookup. Gate: one noon and one 7 pm report checked by hand for 20 devices.

Upgrading keeps all devices and history. With "Use TN's device list" off in Settings, the app works as it does now; it is
off after an upgrade until the operator turns it on.

## Left to the builder

File formats and names, how the helper process talks to the server, the search fallback's details, sheet styling within
the current report style, and test structure. Tests use invented IMEIs, plates and names only.
