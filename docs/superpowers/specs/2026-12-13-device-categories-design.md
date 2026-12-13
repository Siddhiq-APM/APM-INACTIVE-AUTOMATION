# Device categories (A1–B6) — design

Approved in chat 2026-12-13. Every device carries **every** category it currently matches; each category
has its own stored period (start, end, evidence), so the UI and reports can show when a device moved
between categories.

## Rules (as coded)
"APM off" = APM status is not Active. Thresholds are in Settings → Monitoring (defaults shown).

| Code | Title | Rule |
|---|---|---|
| A1 | APM live, TN not live | APM Active and TN Inactive or "Not on TN" (TN does not list the IMEI; evidence says so). "Not on TN" also counts as TN off for B5/B6. |
| A2 | Intermittent flapping | ≥ 2 went-offline events (either server) in the last 24 h |
| B1 | Main power disconnected | Last packet main power < 10 V (APM live or not: a power cut runs on battery) |
| B2 | Internal battery not charging | Main power ≥ 10 V (APM live or not) while internal battery ≤ 3.5 V continuously for ≥ 6 h (tracked across packets) |
| B3 | Weak signal / low GPS | APM off and last packet CSQ < 12 **or** satellites < 7 |
| B4 | No data / logs on APM | APM has been checked and has no packets to read: none at all, or a last-data time (sometimes a bare date) with no packets in the 3 h before it |
| B5 | Sudden unexplained stoppage | Off on both servers, last packet shows no power/battery/signal problem (B1–B3 not met), and no OTA / parameter-change alert (AIS-140 alert 12) in the packets. The APM feed carries no OTA command log, so alert 12 is the stand-in. |
| B6 | Long-term offline | Off on both servers and newest data on either is older than 10 days |

B rules apply only to devices that have stopped (APM off), per the approved default. "Not on TN" stays a
separate label.

## How
- **Data:** the PVT parser also reads satellites (field 17). While refreshing a device's latest packet, the
  poller walks every new packet to keep `BatteryLowSince` (B2) and `OtaAt` (B5) on `DeviceInfo`.
- **Engine:** `CategoryService` re-evaluates all devices every 60 s while monitoring runs. A category starts
  only when two passes in a row see it and ends only when two passes in a row don't (no flicker).
- **Storage:** open periods live in `state.json` (`Categories[imei][code] = {since, evidence}`); every
  start/clear is appended to `data/categories/<IST day>.jsonl` with time and evidence. Covered by the
  storage cleanup like the other day files.
- **UI:** category strip with counts on Live monitor (click → device list filtered); code chips in the
  attention and device tables; "Category changes" rows in Live events; category timeline in device details;
  thresholds in Settings.
- **Reports:** Excel gets a "Category changes" sheet (IMEI, vehicle, code, title, started, ended, duration,
  evidence) and current categories on the Summary and Currently offline sheets.
- History starts when this ships; earlier days are not back-filled.
