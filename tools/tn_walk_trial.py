"""Gate 1 trial on one logged-in worker Chrome: python tools/tn_walk_trial.py <slot> [devices=200]

Walks devices ten at a time and checks each ten again with today's search, then reads TN's two tables twice.
Monitoring must be stopped. Prints counts and times only: no IMEI, vehicle or owner.
"""
import asyncio
import collections
import datetime as dt
import re
import statistics
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "workers"))
import tn_check
import tn_list
import tn_walk
from playwright.async_api import async_playwright

NOTES = collections.Counter()


def note(*a):  # TN's messages can name a device: keep only their counts, without the digits
    NOTES[re.sub(r"\d{5,}", "#", " ".join(map(str, a))).split("\n")[0][:90]] += 1


tn_check.log = tn_list.log = tn_walk.log = note
CUTOFF = dt.timedelta(hours=2)


def seen(r):
    for f in ("%d-%m-%y %H:%M:%S", "%d-%m-%Y %H:%M:%S"):
        try:
            return dt.datetime.strptime(r["lastSeenText"] or "", f)
        except ValueError:
            pass


def status(r, now):
    if not r["ok"] or r["notFound"] or r["notAuthenticated"] or r["error"]:
        return "failed"
    if r["popup"] and ("no data received" in r["popup"].lower() or "no vehicle details" in r["popup"].lower()):
        return "no data"
    t = seen(r)
    return "failed" if not t else "inactive" if now - t > CUTOFF else "active"


def compare(pairs, now):
    """pairs: (walk result, search result) of the same device."""
    c = collections.Counter()
    for w, s in pairs:
        a, b = status(w, now), status(s, now)
        if "failed" in (a, b):
            c["walk failed" if a == "failed" else "search failed"] += 1
        elif a == b and seen(w) == seen(s):
            c["same"] += 1
        elif seen(w) and seen(s) and seen(s) > seen(w):
            c["newer data by the second check"] += 1
        else:
            c["DIFFERENT"] += 1
    return c


async def main(slot, devices):
    import ctypes  # a sleeping PC closes the worker Chrome: stay awake for as long as this runs
    ctypes.windll.kernel32.SetThreadExecutionState(0x80000001)  # ES_CONTINUOUS | ES_SYSTEM_REQUIRED
    async with async_playwright() as pw:
        page = await tn_check.attach(pw, slot)
        walk = tn_walk.Walk(page)
        t = time.monotonic()
        listed = await walk.open(0)
        if not listed["imeis"]:
            print("Cannot list devices:", listed.get("error") or "TN is logged out"); return
        print(f"Page of {len(listed['imeis'])} devices opened in {time.monotonic() - t:.1f} s")
        todo = listed["imeis"][:devices]
        pairs, walked, searched, reopen = [], [], [], []
        for i in range(0, len(todo), 10):
            if i:
                t = time.monotonic(); walk.listed = False
                again = await walk.open(0); reopen.append(time.monotonic() - t)
                batch = [x for x in again["imeis"] if x not in {w["imei"] for w, _ in pairs}][:10]  # rows may have moved
            else:
                batch = todo[:10]
            first = []
            for imei in batch:
                first.append(await walk.check(imei)); walked.append(first[-1]["durationSeconds"])
                await asyncio.sleep(1)
            page.remove_listener("dialog", walk.handler)
            for w in first:
                r = tn_check.build_result(w["imei"]); t = time.monotonic()
                try:
                    await tn_check.run(w["imei"], slot, r)
                except Exception as e:
                    r.update(ok=False, error=str(e))
                searched.append(time.monotonic() - t); pairs.append((w, r))
                await asyncio.sleep(1)
            walk.dialogs, walk.handler = tn_check.accept_dialogs(page)
            print(f"  {len(pairs)} devices: {dict(compare(pairs, dt.datetime.now()))}", flush=True)
        c = compare(pairs, dt.datetime.now())
        each = statistics.mean(walked) + 1
        print("\nRESULT", dict(c))
        print("What the helpers reported, counted:", dict(NOTES.most_common(12)))
        print("Walk errors:", dict(collections.Counter((w["error"] or "")[:60].split("\n")[0] for w, _ in pairs if w["error"])))
        print("Search errors:", dict(collections.Counter((r["error"] or "")[:60].split("\n")[0] for _, r in pairs if r["error"])))
        print(f"Walk: average {each:.1f} s a device with the 1 s pause, median {statistics.median(walked):.1f}, slowest {max(walked):.1f}")
        print(f"Search: average {statistics.mean(searched):.1f} s (attached once here; the app starts a helper each time)")
        print(f"Pass mark 6 s: {'PASS' if each <= 6 else 'SLOWER'}")

        await tn_check.close_stale_modal(page)
        tables = {}
        for what in ("vehicles", "report"):
            for n in (1, 2):
                t = time.monotonic(); r = await tn_list.read_table(page, what); tables[what] = r
                print(f"\n{what} read {n}: ok {r['ok']} {r['error'] or ''} TN says {r['total']}, different IMEIs {len(r['rows'])}, "
                      f"{r['rounds']} round(s), {time.monotonic() - t:.0f} s")
        v, rep = tables["vehicles"], tables["report"]
        total = v["total"]
        print(f"\nOne round of {total} on 10 Chromes: about {total * each / 10 / 3600:.1f} h; TN's report ({rep['total']}): {rep['total'] * each / 10 / 60:.0f} min")
        if rep["rows"]:
            at = dt.datetime.strptime(rep["refreshedText"], "%d/%m/%Y %H:%M:%S")
            gaps, short = [], []
            for r in rep["rows"]:
                try:
                    h = (at - dt.datetime.strptime(r["lastDataText"], "%d/%m/%Y %I:%M:%S %p")).total_seconds() / 3600
                except ValueError:
                    continue
                gaps.append(abs(h - r["hours"])); short.append(h)
            print(f"Report refreshed {rep['refreshedText']}. Shortest silence: {min(short):.2f} h by its times, {min(r['hours'] for r in rep['rows']):.0f} h as printed. "
                  f"Largest difference between its hours and its times: {max(gaps):.2f} h. Rows without a time: {len(rep['rows']) - len(gaps)}")
            listed = {r["imei"] for r in v["rows"]}
            print("On the report but not in the list:", sum(r["imei"] not in listed for r in rep["rows"]))
            for f in ("status", "class"):
                a, b = (collections.Counter(r[f] for r in x["rows"]) for x in (v, rep))
                print(f"{f}: list / report")
                for k, n in a.most_common():
                    print(f"   {k or '(blank)'}: {n} / {b[k]}")


if __name__ == "__main__":
    asyncio.run(main(int(sys.argv[1]), int(sys.argv[2]) if len(sys.argv) > 2 else 200))
