# Scaling to 4,000+ IMEIs — plan

Status: operator chose A + B (1–2 h TN delay is acceptable). C and the APM load test (D) are not being done.

## Results so far (13 Dec)

- **Where a check's time goes** (step timings, 9:50 pm):
  - TN's own search took 14.8 s (slowest 66 s); every other step took ≤ 2.3 s.
  - Earlier in the day the same search took ~3–4 s. TN is slower in the evening: the median check was 13 s at 3 pm and 24 s at 9:30 pm, on all workers at once.
- **B, page waits instead of 10.3 s of fixed sleeps:** a 45-min A/B with 2 workers on the new waits against 8 on the old ones:
  - Speed: +24% checks per worker per minute (2.90 vs 2.33); median check 12.1 s vs 17.1 s.
  - Errors: 0.4% vs 0.6%.
  - Accuracy: 198 of 206 same-device pairs agreed. All 8 differences were genuine changes between the two checks (the same last-data time crossing the cut-off, or newer data).
  - Rolled out to all workers.
- **A, scheduling:** no change needed. The queue already lets a device unchecked for 3× the minimum re-check interval (15 min) go ahead of inactive re-checks, so at 4,000 devices those re-checks cannot starve the round. The earlier "5× what workers can do" concern was wrong. A reduces to the worker count (Settings, max 15).
- **Estimate for 4,000 IMEIs** (evening TN speed, ~2.9 checks/worker/min): 10 workers ≈ 2.3 h, 14 workers ≈ 1.6 h. Daytime TN is faster.
- **Unknown risk:** whether TN's search slows down further with more of our own workers. Measure when raising the worker count.

## Goal

Monitor 4,000+ IMEIs and still notice a device that stops reporting to TN or APM quickly enough to act the same day.
Today, with 351 IMEIs, a full TN round takes 13–17 minutes and APM is polled every 5 minutes.

## Measured today (13 Dec, 8:40–9:30 pm IST)

| Item | Measured |
|---|---|
| TN throughput, 10 workers | 857 checks in 38.6 min = **22 checks/min** |
| One TN check | median 18 s, slowest 10% ≥ 29 s (search → click row → Locate → read pop-up) |
| APM throughput | 2,574 checks in 38.6 min = 67/min, 4 at a time; today's load (351 devices every 5 min) only needs ~70/min, so the limit is unknown |
| One worker (Chrome) | ~1.5 GB RAM, ~0.9 CPU thread while checking |
| This PC | i7-11850H, 16 threads, 64 GB RAM (32 GB free), 199 GB free on D: |
| PC load now | ~91% CPU: workers ~8.5 threads, plus other programs (build tools, a `dotnet run … QueueContract` test, Node) |
| Server process | ~3% of one thread, 180 MB — not a bottleneck |
| TN table for this login | **12,159 devices**; page size options 10 → 1,000; columns: Vehicle, Chassis, IMEI, Owner, RTO, Status, … — **no last-data time** |
| Storage | state.json 444 KB; readings journal 14 MB/day; evidence 116 MB/day |

## What happens at 4,000 IMEIs with no changes

| | Now (351) | 4,000, unchanged |
|---|---|---|
| TN full round | 13–17 min | **~3–3.5 h** |
| Delay before a TN stop is noticed | ≤ ~17 min | **up to ~3.5 h** |
| APM round | 5 min | 5 min needs ~800 checks/min — unknown whether APM allows it; at today's 67/min it is **~60 min** |
| Inactive TN devices | re-checked every 5 min | each re-check request competes with the round; at ~15% inactive (600 devices) they alone would ask for ~120 checks/min, 5× what the workers can do |
| state.json | 0.4 MB | ~5 MB, saved at most every 2 s — fine |
| Journals | 14 MB + 116 MB/day | ~160 MB + ~1.3 GB/day — fine on 199 GB with retention, but reports that read whole days get slower |

**TN is the bottleneck.** Every TN check drives a full Chrome page through four steps.

## Options

### A. More workers + smarter TN scheduling (safe, known)
- Raise workers from 10 to 14–15 (code limit is 15). RAM allows ~25; **CPU is the real limit** on this PC (~0.9 thread each, already ~91% busy).
- TN scheduling for big lists:
  - Re-check TN-inactive devices every 30 min instead of 5 (setting, scaled to list size).
  - Order the round by risk: devices APM shows live but TN hasn't confirmed recently first.
- Result: ~33 checks/min → **TN round ~2 h**. Uses ~4 more CPU threads; other programs on this PC would have to be closed.

### B. Lighter TN checks (moderate, needs measuring)
- Workers block images, fonts and map tiles on the TN page (the Locate pop-up draws a map).
- Skip re-opening the Vehicle List when it's already open.
- Expected: check time 18 s → ~8–10 s and much lower CPU, so more workers fit. Combined with A: **~1 h round**. Must be measured before promising.

### C. Read TN's data the way its own page does (fastest, needs a spike)
- The Locate button makes the TN page request that vehicle's live data. A worker could make the same request from its own logged-in page, for one IMEI after another, without clicking through the UI.
- Expected: ~1–2 s per device and little CPU → **4,000 in ~10–20 min with today's 10 workers**.
- Must be throttled (a government server; same login): e.g. ≤ 1 request/s per worker, backing off on errors.
- Risks:
  - It depends on an internal TN request that can change without notice; the current UI check stays as the fallback.
  - It still uses only the operator's own session, typed CAPTCHA and the same data the page shows. No credentials or CAPTCHA handling change.

### D. APM (independent of A–C)
- Short, careful capacity test: 4 → 8 → 16 requests at a time for 2 minutes each. Stop at the first 429/5xx or when responses slow down.
- Then set APM parallelism and interval from the result. If APM can't take 800/min, poll every 10–15 min, with devices that just changed polled first.

## Recommendation

1. **Now (low risk):**
   - D, the APM capacity test.
   - A's scheduling changes: inactive re-check interval, risk-ordered round.
   - Raise workers to 14 if the PC can be freed of other heavy programs.
2. **Next:** B, measured on 2 workers for an hour against the current method. Then roll out if it's faster with no loss of accuracy.
3. **Spike C** on one worker, alongside the UI check. Compare results for the same IMEIs for a few hours. Adopt it only if results match 100% and TN shows no errors or blocking.
4. **Before loading 4,000 IMEIs:**
   - A dry run with the 4,000 list on a copy of the state, checking import, UI paging, report generation time and disk use.
   - Raise evidence retention limits if needed.

## Decisions needed from the operator

1. Is a TN delay of ~1–2 h acceptable (A+B), or is near-real-time (≤ 20 min) needed (C)?
2. May the APM capacity test run against the live APM API (short, stops at first refusal)?
3. Can this PC be dedicated to the monitor (close build tools / other heavy programs), or should a second PC run half the workers?
4. Is spiking C acceptable on a government site? It uses the same session and data, only skipping the UI clicks, and is throttled.

## Not changing

- Loopback-only server.
- Credentials only through the environment.
- CAPTCHA always typed by the operator.
- Commits local, never pushed.
