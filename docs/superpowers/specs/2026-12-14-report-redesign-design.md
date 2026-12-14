# Report redesign: TN/APM summary + device timeline (short design)

**Why:** the user said the 14 Dec report is "confusing, takes more time to analyze". TN and APM numbers were mixed in one list,
and category counts overlapped (a device in B4 and B6 counted twice), so totals did not add up to the 1650 uploaded.

**Approved by the user (14 Dec, with mockup):** one loop = one full TN pass over all devices.

## Approaches considered
- Wide timeline, one row per IMEI, one column per loop (chosen: the user described it this way; one row = one device's story).
- Long timeline, one row per device per loop: easy to filter, but 1650 x 30 rows a day is hard to read. Rejected.
- Three columns per loop (category, time, why): 90+ columns a day. Rejected for one cell per loop with the loop time in the header.

## Design
1. **Loop snapshots.** When a full TN pass completes, append one line to `data/loops/yyyy-MM-dd.jsonl` (IST):
   `{At, Open: {imei: {code: evidence}}}` (devices with no category are left out). Cleared with "Clear all data".
2. **Sheet 1 "Summary"** (was "Overview"): a `Measure | TN server | APM server` table, each column on its own:
   Active / Inactive / Unknown now, Total (= devices uploaded), went offline / came online in period, newest data received.
   Then report facts (period, devices uploaded, full TN passes in period, taken at), "Category now" counted once per
   device by its main category (lowest code, A1 before B6) plus "No category" and a Total, "Cause now" as on the dashboard
   plus "Online on both" and a Total, then top reasons. Charts stay on this sheet.
3. **Sheet 2 "Device timeline"**, every device, grouped by final main category:
   Device, Vehicle, Cause (now), TN status / last data date / time, APM status / last data date / time,
   Starting category, Starting since, Why, `Loop N` (header carries the loop's date and time; cell: codes + Start / Retained /
   Updated, plus why on Start and Updated), Final category, Final status (`TN Inactive · APM Active`), Last APM packet.
   No loops yet: starting category = categories open now, no loop columns.
4. Older detailed sheets stay after these two. The category report gets the same Summary-style category overview and the
   timeline as its second sheet; the "Categorized devices" sheet is replaced by the timeline.
5. Excel: Updated loop cells amber; final status red (both off), amber (one off), green (both on); first column and
   header frozen.

## Calls I made
- Status columns are the live state ("now"), as the old "Currently offline" sheet already did for today.
- Retained cells show only the category, so the changes stand out.
- ponytail: a 31-day report reads ~900 loop snapshots and makes ~900 loop columns; cap or summarise if that is ever slow.
