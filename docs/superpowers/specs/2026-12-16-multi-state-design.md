# Multi-state inactive checking: design

Date: 16 Dec 2026. Status: approved by the operator, 16 Dec 2026; Stage 1 (TN only) in progress.

## Why

Operators see the moment a device goes inactive on the Tamil Nadu (TN) server, and why. They want the same for every
state, at the same time, in one app. TN keeps running alone until it has passed its tests; the other states follow.

## What the operator decided

- States: TN, Maharashtra (MH), Odisha (OD). Ladakh is out for now. More states will be added later.
- 10 Chromes per state, 30 in all, checking at the same time.
- TN only now. Other states are built and switched on after TN is tested.
- Each state has its own Chromes (not one Chrome with every site, and not one app per state).

## Goals

1. Each state is checked 24/7 by its own Chromes. A logout, outage or hang in one state never stops another.
2. Same rule everywhere: inactive = no data for longer than the cut-off (2 h by default), confirmed by a second Chrome.
3. A new state needs one row in the state table and one check script, nothing else.
4. With only TN on, the app behaves exactly as 1.3.2 does.

Not goals: solving CAPTCHAs, Ladakh, one device in two states, faster TN checks.

Must never happen: a logged-out, blank or changed page reported as an inactive device.

## Limits that shaped this

| Fact | Source |
|---|---|
| One Chrome worker: ~1.5 GB RAM, ~0.9 CPU thread while checking | measured 13 Dec, scale-4000 design |
| 30 Chromes: ~45 GB RAM; ~27 CPU threads if all check at once | from the row above |
| TN: 22 checks/min with 10 Chromes | measured 13 Dec |
| MH: ~41 s per check per Chrome | APM-DIMS results, 21 Oct - 7 Nov, assuming it ran 10 Chromes |
| MH: 1,034 finished checks, 896 with a clear status, 138 without | APM-DIMS `data/` |
| OD: no saved result exists; its steps are unproven | APM-DIMS `data/` |
| MH and OD logins both have a CAPTCHA | their public login pages, 16 Dec |
| The laptop checks 3,921 TN devices with 10 Chromes today | diagnostics, 16 Dec 17:15 |

So 30 Chromes stay open and logged in, but a setting limits how many check at the same moment (default 15). Without
it the PC would be overloaded, and slow pages would look like failures.

| PC memory | Chromes that fit, keeping 8 GB for Windows |
|---|---|
| 16 GB | 5 |
| 32 GB | 16 |
| 64 GB | 30 |

If the laptop is too small, a second PC runs MH and OD with the same installer. This is why TN may be set to 0 Chromes.

**Cost to TN:** three states sharing 15 check places could cut TN from about 22 checks a minute to about 13
(estimate). A round of 3,921 devices would then take about 5 h instead of 3 h. A PC strong enough to raise the limit to
30, or a second PC, avoids this.

## Approaches

| | Trade-off |
|---|---|
| **A. Own Chromes per state, one app (chosen)** | Faults stay inside one state. 30 Chromes need a strong PC. |
| B. Every Chrome opens every site | Up to 3 CAPTCHAs per Chrome; one hung Chrome hurts all states. |
| C. One app per state | Three dashboards and alert sets; ports clash on one PC. |

## Design

**State table.** One list in C# (`States.cs`) and one in Python (`portals.py`), checked against each other by a test.

| State | Portal id | Address | Worker slots | Ports |
|---|---|---|---|---|
| TN | `tn-suraksha` | https://stavlts.tn.gov.in/ | 0-14 | 9323-9337 (unchanged) |
| MH | `mh-vahan-shakti` | https://vahanshakti.in/ | 15-24 | 9338-9347 |
| OD | `odisha-vltd` | https://vltdcp.odishatransport.gov.in/login | 25-34 | 9348-9357 |

TN keeps its 15 slots, so existing profiles and logins are untouched. All states together may use at most 30 Chromes.
A state with 0 Chromes is off: its devices stay in the list but are not checked on the state server or APM, and raise
nothing. New installs and upgrades have MH and OD off. A state whose check script is not in the installed version cannot
be turned on.

**Devices.** Each device has one state, chosen at import. Existing devices are TN. An IMEI already in the list is
skipped and its state does not change; to move it, remove it and import it again. The limit is 5,000 devices per state
(today it is 5,000 in all, and TN already uses 3,921).

**"TN" inside the code means "this device's state server".** `Server.Tn`, `DeviceState.Tn` and the stored wording stay
as they are, so old journals stay readable. The state's own name is put in only when text is shown or exported.

**Checks.** `mh_check.py` and `od_check.py` print the same JSON as `tn_check.py`, so classification does not change.
- MH: Device Inventory > All Devices > search IMEI > "Last packet Received N minute/hour/day(s) ago" > now minus N.
  This is only as exact as the unit shown, so the smallest age the wording allows is used; a device is never called
  inactive early because of rounding. A blank or missing line = Unknown.
- OD: Installed Devices > search type IMEI > search > Action > Live Tracking > "Device Time". Missing or
  unreadable = Unknown. The portal's own Active/Inactive label is never used.

**Login.** Each state that is on has its own login monitor, so slow pages in one state never delay another. It fills
that state's username and password and leaves the CAPTCHA to the operator. It never refills a form that already holds
the right values. Each state has its own logout alert.

**Test mode.** MH and OD start with alerts off: devices are checked and shown, but no device event is recorded or
sounded. Logout and health alerts still work. The operator turns alerts on per state after comparing 20 devices with the portal.

**Credentials.** A button copies the MH and OD logins from APM-DIMS's encrypted store (same PC, same Windows user).
It looks in `D:\APM-DIMS` and `%LOCALAPPDATA%\Programs\APM-DIMS`. It never overwrites a saved login, never shows a password, and lists only the state names it copied.

**Dashboard.** One tile row per state that is on, a state filter on Devices and Events, and a state tag on each device.
With only TN on, none of these additions appear.

**Reports.** One report per state, chosen when downloading, in today's layout with that state's name.

## Stages

1. TN only: 1.3.2 runs 24 h on the laptop and passes. Nothing below is built before that.
2. The shared base, still TN only. Version 1.4.0 passes the same TN test.
3. Maharashtra in test mode (1.5.0), then alerts on.
4. Odisha in test mode (1.6.0), then alerts on.
5. All 30 Chromes together for 24 h.

## Needed from the operator

- Laptop memory and CPU; which PC will run 30 Chromes.
- How many MH and OD devices there are. 10 MH Chromes do about 14 checks a minute at best: 1,000 devices take over an
  hour per round, 4,000 nearly 5 hours.
- MH login, OD login, and 20 IMEIs per state (at least 5 sending now and 5 silent for days).
- About 30 minutes per new state, signed in, so its real pages can be checked.

## Left to the builder

Test layout, helper names, and dashboard spacing within the existing style.
