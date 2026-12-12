# UI/UX Design Review — APM Inactive Automation (12 Dec 2026)

Reviewed live at http://127.0.0.1:5188 with 351 devices running: Live monitor, Devices (table + Details dialog), Reports, Settings.
Goal for every screen: an operator must see **which devices are down, on which server, and why** in a few seconds.

## Overall impression
The base is clean and calm (dark sidebar, white cards, green/red status colours, IST everywhere). The main gap: the data is all there,
but it is shown as **long sentences of equal weight**. The eye cannot tell "this needs action" from "this is fine". The live feed reads
like a log file; the device table is wide and needs sideways scrolling to reach the newest columns.

## Usability
| Finding | Severity | Recommendation |
|---|---|---|
| Live event cards are 5–6 lines of plain text (Now, Latest, findings, Likely). The issue is buried mid-card. | 🔴 Critical | Lead each card with ONE bold issue line in large type ("TN not receiving — APM live"), then a compact chip row (Power · CSQ · GPS · Battery), then a collapsed "More" for Now / Latest / Likely. |
| Events that already recovered (event says TN → INACTIVE, "Now: TN Active") stay red and PINNED. Looks like an open problem. | 🔴 Critical | Mark resolved events: grey them out with a green "Recovered at 11:21 pm" tag; pin only events still inactive now. |
| 50 TN-inactive devices, but the feed only shows changes since start. There is no single "what is broken right now" list on the Monitor page. | 🔴 Critical | Add an "Needs attention now" panel above the feed: devices inactive now, grouped by cause (TN/forwarding issue · power cut · weak signal · no GPS · no data anywhere), each group with a count. |
| Tiles are not all clickable (TN active / Devices / Unknown / today counts). Users click them expecting a list. | 🟡 Moderate | Make every tile a filter link; add hover state and "View →" affordance. |
| Device table needs horizontal scroll at ~1000 px; Details/Remove are at the far end. Status "since" text wraps to 3 lines. | 🟡 Moderate | Merge TN status + last data into one cell ("● Active · 10:26 pm"), same for APM; show CSQ/power/battery as small coloured chips in one "Health" cell; move Details to clicking the row; put Remove inside Details. |
| Remove button sits next to Details on every row, same size, red outline. Easy mis-click on a 351-row list. | 🟡 Moderate | Move Remove into the Details dialog with a confirm. |
| Details dialog has no device health (CSQ, power, SIM, firmware) and the readings table repeats "12 Dec 2026" on every row, 4 lines tall. | 🟡 Moderate | Top of dialog: health chips + both servers' last data; readings table with time only ("11:20 pm") and date as a group header. |
| Event filter is only All/TN/APM. Can't filter "went inactive" vs "came online" or by cause. | 🟡 Moderate | Segmented control: All · Went offline · Came online; second control by cause. |
| Reports page counts are shown, but no preview of who/why; date inputs use dd-mm-yyyy while the rest uses "12 Dec 2026". | 🟢 Minor | Add a small table preview (top 10 offline with issue) and quick ranges "Last 7 days". |
| Settings: logins, thresholds, storage, all one long page; "Delete" (data) is an outlined red button with no description of what is lost. | 🟢 Minor | Group into tabs (Logins · Monitoring · Storage); explain "Deletes saved logs and readings older than N days. Events in reports will be lost." |
| Settings shows the saved TN login name in clear text on screen. | 🟢 Minor | Mask it (show last 3 characters) — it appears on screen-shares and screenshots. |

## Visual hierarchy
- **What draws the eye first:** the big "STOP MONITORING" button and the 8 equal tiles. Wrong priority: the first thing should be
  "how many are down and why". Stop is a rare action and should be smaller/secondary in the header.
- **Reading flow:** title → status sentence (two lines of small grey text with Chrome/TN/APM health) → tiles → feed. The health line
  holds critical info (Chrome 10/10, sessions OK) in the least visible style.
- **Emphasis:** every tile has the same size and weight; "TN inactive" (the #1 priority per the requirement) looks the same as
  "Devices 351". In event cards, red is used for the whole card, the pin label and the issue chip, so nothing stands out.

## Consistency
| Element | Issue | Recommendation |
|---|---|---|
| Dates | "12 Dec 2026, 10:26 pm IST" repeated on every row and line; reports page uses 12-12-2026. | Today's times as "10:26 pm"; older as "11 Dec, 10:26 pm"; show "IST" once in the page header. |
| Status colours | Green = active, red = TN inactive, amber = APM inactive, blue = unknown — but red is also used for Remove, pin labels, and finding chips. | Reserve red for "inactive/problem now"; use neutral for destructive buttons until hover. |
| Buttons | Primary green, outlined white, outlined red, text links, mixed sizes. | Three styles only: primary, secondary, danger (only inside confirms). |
| Labels | "Main batt"/"Int batt" in table, "Main power"/"Internal battery" in events. | Pick one: "Main power", "Battery". |

## Accessibility
- **Colour contrast:** body text and grey secondary text on white pass AA (≈6:1). Small grey 11 px "since…" text on tinted rows is borderline — raise to 12 px / darker.
- **Colour alone:** tile top-borders and red/green cards rely on colour; add icons (▲ offline, ▼ online, ⚠ issue) — already partly done with ⚠.
- **Targets:** buttons ≥ 32 px high — OK. Row actions are close together (Details/Remove) — spacing ≥ 8 px plus moving Remove fixes it.
- **Sound alert:** good; add a visible "sound on/off" toggle in the header so operators know whether alerts are audible.

## What works well
- Consistent IST times and clear server labels (TN / APM) everywhere.
- Findings with exact values (CSQ 19, 27.8 V, GPS Fixed) — the right data, just needs layout.
- "Now: TN … · APM …" answers the most common follow-up question in place.
- Sidebar navigation is simple (4 pages) and the active page is obvious.
- Reports page is short and does one job.

## Priority recommendations
1. **"Needs attention now" panel on Live monitor** — devices inactive right now, grouped by cause with counts, each row: IMEI · since · issue chip. This is the screen operators should live on.
2. **Redesign event cards: one-line issue headline + health chips; resolved events greyed and unpinned** — cuts reading time per event from ~10 s to ~2 s.
3. **Compact device table: combined status cells, one Health cell with coloured chips, row click opens Details, Remove moved into Details** — no sideways scroll, no accidental removes.
4. **Header health bar:** Chrome 10/10 · TN login ✓ · APM login ✓ · Sound on · Monitoring running, as coloured pills at the top of every page; shrink Stop into it.
5. **Tiles as filters, with TN inactive visually dominant** (larger, first), and every tile clickable.
