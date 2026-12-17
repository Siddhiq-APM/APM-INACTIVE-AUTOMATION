# New APM API, IMEI sheet cross-check, pause and resume

Date: 17 Dec 2026. Status: Stage 1 approved by the operator and built as 1.3.3, 17 Dec 2026; Stage 2 waits for Gate 1.

## Why

APM Connect changed its device API. The app runs 24/7, so it must read the new answer, use it to check faster, show the
details it now carries, and take new IMEIs or a pause without losing Chrome logins.

## What was found

- The new answer puts each device inside `devices[]`. `ApmClient.Parse` looks for `device`, `item1`, `item2` and `logs`
  at the top level only, so versions up to 1.3.2 reject it as "unrecognised response" and every APM status becomes Unknown.
  Diagnostics to 16 Dec do not show this error yet.
- The app asks for one IMEI per request, 4 requests at once.
- `item1` carries live power, battery, signal and GPS. Up to 1.3.2 these came only from log packets, fetched when 10+ min
  behind. On 15 Dec 146 of 917 APM-active devices showed values 10+ min old, 25 of them 3+ h old: many rarely log a power packet.
- `item1.noOfSatellites` is 0 in the sample while GPS is fixed, so it must not drive the weak-GPS category (B3).
- Upload already skips known IMEIs and works while running, but shows only a count, and one bad line rejects the sheet.
- Stop closes every Chrome, so Start costs a CAPTCHA per Chrome. There is no pause.

## Goals

1. Read the new and the old answer layout.
2. Ask for 4 IMEIs per request (changeable 1-20).
3. Show every field of the answer for a device, and put the useful ones in the Excel report.
4. Let the operator change the API by hand, and test it before saving.
5. Upload a sheet while running: report new, already there, repeated and invalid. New IMEIs join; all old ones keep running.
6. Pause and resume without closing Chrome.

Not included: a second APM provider at the same time; deleting IMEIs missing from a new sheet; other states
(see `2026-12-16-multi-state-design.md`, which follows this work).

## Approaches

| Question | Chosen | Not chosen |
|---|---|---|
| 4 IMEIs at a time | One request carries 4; up to 4 requests at once, as today | One request at a time: gentler on APM, but slower for about 4,000 devices |
| Manual API change | Address, request template, device list name and time fields, with Test | A plug-in per API: more code for a change that is usually a name or an address |
| All details | Useful fields named and grouped; every other field in an "All fields" table | Naming all 150+ fields: breaks whenever APM adds one |
| Pause | Separate `Paused` flag; Chromes stay open | Reusing Stop: closes Chrome and loses the logins |

## Behaviour

**APM checks.** Devices are matched by IMEI, never by position. `found: false` gives Unknown, as an IMEI APM does not
know does today: never Inactive, and not counted as a failed check. An IMEI missing from the answer is asked for once on its own. A failed request makes its own IMEIs
Unknown and no others. Log packets and event evidence are still fetched for one device at a time.

IMEIs whose shared request failed are asked alone until they succeed, so one bad IMEI cannot hold up its neighbours. A
last-data day without a time counts only once that day is more than 24 hours over; before that the status is Unknown.

**Details.** Firmware and MCU history are requested on a device's first check, then once every 24 hours, or when the
operator presses "Refresh from APM". The full answer is kept in `data/apm-details/<imei>.json`. Live power, battery,
signal and GPS update on every check (1.3.3, 17 Dec request); ignition, speed and vehicle status follow in 1.4.0.
Dashboard, reports and categories use the newest of live values and log packet. Satellites, how long the battery has been
low and OTA commands still come from packets, and B4 still means "no packets in the log".

**Device window.** Groups: Live now, Vehicle, SIMs, Firmware and MCU (with history), Dealer and owner, Today, All fields.

**Privacy.** The full details open on the monitoring PC only. The remote view, the diagnostics ZIP and the Excel report
never contain the owner's name or mobile number.

**API settings.** A card "APM API" with Address, IMEIs per request, Request (JSON), Device list name, Last-data fields,
Test, Save and Reset to default. Username and password stay in Portal logins; the request shows `{{username}}` and
`{{password}}`. Only `https` addresses are accepted, redirects are not followed, and a changed host needs a confirmation
naming the host that will receive the APM login.

**Upload.** The result shows: New, Already in the app, Repeated in the sheet, Invalid (with line numbers). Valid lines are
added even when others are invalid. A sheet with no valid IMEI changes nothing. Going over 5,000 devices changes nothing.
New IMEIs are checked first on both servers. The Devices page gets "Added in last upload", a New badge for 24 hours, and
an "Excel: last upload" download listing each uploaded IMEI as New or Already there, with its current status.

**Pause.** Buttons: Pause and Stop while running; Resume and Stop while paused. Pause starts no new check; one in progress
finishes. Chromes stay open, logged-out Chromes still raise the CAPTCHA alert, and the PC stays awake. "No reading"
alerts are off while paused, and start counting again from Resume. A restart keeps the app paused. A yellow bar shows how
long it has been paused, and an alert is raised after 60 minutes so it is not forgotten.

## Must not happen

- A password in a file, log, API answer, test or screenshot.
- An API problem reported as a device going Inactive.
- An upload, pause or update that removes devices, history or logins.
