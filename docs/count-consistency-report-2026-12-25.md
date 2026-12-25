# Why the numbers did not match, and what changed (version 2.29.0)

25 December 2026

## Your two questions

**12,786 (TN list read) and 12,790 (Live monitor).** Both were true, but the page did not say why.
TN's list had 12,786 devices. The app also watches devices that list does not have: 2 that TN no
longer lists, and 2 more (the app will now show which these are). Under "All devices" there is now a
line that adds up, and the last two parts open the device list:

`12,790 = 12,786 in TN's list + 2 no longer on TN + 2 not in TN's list`

**A1: 704 in the box, 672 on the button.** The button was closer to right. The box "Live on APM only"
also counted devices whose TN status had not been read ("unknown"), which is not the same as TN not
live. The button also lagged behind the box by up to two minutes. Both now use one rule: APM live, and
TN inactive or TN does not have the device. A3 follows the same pattern for "Live on TN only".

Devices with a side not read yet are now under "One side unknown". Expect "Live on APM only" to go down
and "One side unknown" to go up after you install.

## Everything found and fixed

| # | Where | What was wrong | Now |
|---|-------|----------------|-----|
| 1 | Live monitor, "Both" row and category buttons | A1 and A3 differed from their boxes | Always equal |
| 2 | Live monitor, "All devices" | No explanation of the difference from TN's total | Adds up on screen |
| 3 | Live monitor, TN row | Said "of 12,790" but counted only devices TN lists; percentages were off | Says the TN count |
| 4 | Live monitor, percentage bars | Every bar drew full width | Draws the percentage |
| 5 | Devices page, lists, Needs attention, device details | A device TN no longer has still showed its old TN status | No TN status |
| 6 | Live monitor, "Live events today" | Showed 1,000 when the list was cut off at 500 + 500 | Shows "1000+" style |
| 7 | Monitoring passes | A device TN no longer lists was never re-read, so a TN pass could not finish | Left out of the pass |
| 8 | Summary report (Excel) | TN column counted devices TN no longer lists | Matches the monitor |
| 9 | Reports and TN status workbook | Main category chosen alphabetically, so a B1 + B4 device was B1 here and B4 in follow-up pages | One order everywhere |
| 10 | Monitor category buttons against Reports, Overview, Tracker | Buttons counted unconfirmed ("confirming") categories, other pages did not | Only confirmed are counted |

## Numbers that are meant to differ

These are correct, and the page now says so.

- **Overview, Tracker, Dealers** count each device once, under its main category. The Live monitor counts
  a device in every category it matches. So B6 can be 15 on the monitor and 3 on the Overview.
- **TN row** counts devices TN still lists. **APM row** counts all devices.
- **Needs attention now** counts devices inactive on TN or APM, so it is larger than "Not live on either".

## By user role

| Role | Checked | Result |
|------|---------|--------|
| Admin | Live monitor, every tile and category against its list, Overview, Tracker, Dealers, Summary report | All match |
| Lead | The same, without the report download | All match |
| Support | Device lists are refused for Support (unchanged). Tracker shows only their own devices | As designed |

## How it was checked

- A new test runs every mix of TN status, APM status, "not on TN" and "no longer on TN" and requires
  A1 and A3 to equal their boxes.
- A test copy of the app with 900 made-up devices: 104 comparisons of a number against its list or
  another page, none different.
- All contract, worker and smoke tests pass.

## Not checked

- On your real data. The first category check after you press **Start monitoring** replaces the old A1
  and A3 entries, so allow about a minute.
- Every filter on My work, Team, Performance and the phone app. Their counts are of follow-ups and
  commands, not of device status.
- The TN report row, because the test copy had no TN report.

## One change in behaviour

A1 and A3 now start and clear as soon as the server status changes (the status itself is still confirmed
first). Before, they waited for a second check. A recovered device being watched can therefore be marked
as relapsed about a minute sooner.
