# Live monitor: a "Both servers" row (design and plan)

## Why
The Live monitor shows TN and APM separately. People subtract the two (APM active 7955 minus TN active 7575 = 380) and then
find that category A1 says 837. Both are right: 380 is the net gap, A1 is one side of it (A3 is the other). Nothing on the
screen shows how the two servers line up, so the numbers look wrong.

## What
A third row under TN and APM, same tile style. Every device is in exactly one tile (TN and APM each: active, inactive, unknown):

| Tile | Rule | Matches |
|---|---|---|
| Live on both | TN active and APM active | all good |
| Live on APM only | APM active, TN inactive or unknown | contains A1 (A1 needs TN inactive; TN unknown is here too) |
| Live on TN only | TN active, APM inactive or unknown | contains A3 |
| Not live on either | TN inactive and APM inactive | really inactive |
| One side unknown | everything left (an unknown with no live server on the other side) | not checked yet |

Under the row, one line that adds up: the five tiles sum to all devices, and `APM active - TN active = APM only - TN only`.
Each tile is clickable and opens Devices with that filter. Mockup: shown in the chat (sample numbers).

## Not changing
TN and APM tiles, the category rules (A1 to B6), the Categories line, who sees the Live monitor.

## Approaches
1. Cross row from the same device states the tiles already use (chosen): exact, one pass, same data as TN and APM tiles.
2. Count from categories A1/A3 only: wrong, A1 needs "TN not live" including unknown and categories only run once checked.
3. A 3x3 grid (TN by APM): complete but harder to read than one row; can be added behind a "details" toggle later.

## Plan
1. `Models.cs`: add `CrossCounts` (both, apmOnly, tnOnly, neither, unclear) and `CrossCounts.Of(states)`; add `CrossCounts.Matches(filter, state)`
   for filters `both-live`, `apm-only`, `tn-only`, `neither`, `unclear`. Test: a table of all nine TN/APM status pairs lands in exactly one tile; sum equals device count.
2. `Api.cs`: add `cross` to `/api/status` counts next to `tn` and `apm`; accept the five filters in `/api/devices`
   (before the existing `ServerCounts.Matches`). Test: filter total equals the tile.
3. `app.js` + `styles.css`: render the third row and the "adds up" line; tiles link to the Devices filter; the Devices filter dropdown gets the five entries.
4. Relay: no change (`/api/status` and `/api/devices` are already allowed; Support still cannot open Devices).
5. Version 2.18.0, README note, `?v=` bump, contracts + smoke, rebuild installer.

## Open decisions
- "One side unknown" is a catch-all of 130 devices in the mockup. Alternative: split it into "TN unknown" and "APM unknown" (6 tiles).
- Names: "Live on APM only" / "Live on TN only" (shown with A1 / A3 as a small caption).
