"""The TN page helpers against a fake portal in a real headless Chrome. No TN, no network, invented data."""
import asyncio
import os
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "workers"))
import tn_list
import tn_walk
import ia_config
from playwright.async_api import async_playwright

URL = (ROOT / "tests" / "fake_portal.html").as_uri()
ia_config.TN_URL = URL  # a reload must never leave this PC
I = [str(860000000000000 + n) for n in range(60)]
SEEN = "17-12-26 12:00:00"

rows, done = tn_list.merge([[{"imei": I[1]}, {"imei": I[2]}], [{"imei": I[2]}, {"imei": I[3]}]], 3)
assert [r["imei"] for r in rows] == I[1:4] and done
assert tn_list.merge([[{"imei": I[1]}]], 2)[1] is False, "a short read is never complete"
assert tn_list.merge([[{"imei": "junk"}, {"imei": I[1]}]], 1) == ([{"imei": I[1]}], True), "only 15-digit IMEIs"


async def main():
    async with async_playwright() as pw:
        browser = await pw.chromium.launch(channel="chrome", headless=True)

        async def portal(**f):
            page = await browser.new_page()
            page.set_default_timeout(5000)
            await page.goto(URL)
            await page.evaluate("f => Object.assign(window.F, f)", f)
            return page

        # ---- reading the tables
        t = await tn_list.read_table(await portal(size=100), "vehicles")
        assert t["ok"] and t["total"] == 25 and len(t["rows"]) == 25, t
        assert set(t["rows"][0]) == {"imei", "vehicle", "chassis", "rto", "class", "status", "franchisee", "owner", "address", "mobile"}
        assert (t["rows"][0]["owner"], t["rows"][0]["address"], t["rows"][0]["mobile"]) == ("SECRET OWNER", "SECRET ADDRESS", "0000000000"), "the vehicle list gives the customer details"
        t = await tn_list.read_table(await portal(size=100, bare=True), "vehicles")
        assert t["ok"] and len(t["rows"]) == 25 and t["rows"][0]["owner"] == "" and t["rows"][0]["mobile"] == "", "a table without those columns still reads"
        t = await tn_list.read_table(await portal(shuffle=True, gap=10 ** 11), "vehicles")
        assert len({r["imei"] for r in t["rows"]}) == len(t["rows"]) == 25 and t["ok"], "rows that move cannot hide a device"
        assert t["rounds"] == 1, "searching by IMEI prefix needs no second read"
        p = await portal(shuffle=True, gap=10 ** 11)
        await tn_list.read_table(p, "vehicles")
        s = await p.evaluate("window.F.searches")
        assert s[-1] == "" and all(len(x) <= 15 for x in s) and len(s) < 60, ("the search box is cleared and the walk is short", s)
        t = await tn_list.read_table(await portal(hide=7, size=100), "vehicles")
        assert not t["ok"] and len(t["rows"]) == 24 and "24 of 25" in t["error"], ("a missing device is an incomplete list", t["ok"], t["error"])
        t = await tn_list.read_table(await portal(), "report")
        assert t["ok"] and t["refreshedText"] == "17/12/2026 13:16:12" and len(t["rows"]) == 25, t
        assert t["rows"][0]["lastDataText"] == "11/12/2026 07:26:00 PM" and t["rows"][0]["hours"] == 138.0, t["rows"][0]
        t = await tn_list.read_table(await portal(refreshed=["17/12/2026 13:16:12", "17/12/2026 19:02:00"]), "report")
        assert not t["ok"] and "refreshed while reading" in t["error"], t
        t = await tn_list.read_table(await portal(), "refreshed")
        assert t["ok"] and t["refreshedText"] == "17/12/2026 13:16:12" and t["rows"] == []

        # ---- walking a page
        page = await portal(popup={I[3]: "No Vehicle Details found"}, hang={I[6]: True},
                            alert={I[4]: "Improper Device Fitment! Critical Alerts received from device."})
        walk = tn_walk.Walk(page, locate_timeout=2)
        first = await walk.open(0)
        assert first["page"] == 0 and first["pages"] == 3 and first["imeis"] == I[1:11], first
        a = await walk.check(I[1])
        assert a["ok"] and a["lastSeenText"] == SEEN and I[1] in a["telemetryText"], a
        b = await walk.check(I[2])
        assert b["ok"] and I[2] in b["telemetryText"] and I[1] not in b["telemetryText"], "never the previous device's pop-up"
        c = await walk.check(I[3])
        assert c["ok"] and c["popup"] == "No Vehicle Details found" and c["lastSeenText"] is None, c
        d = await walk.check(I[4])
        assert d["ok"] and d["lastSeenText"] == SEEN and d["popup"] is None, "a fitment alert is not a no-data answer"
        assert (await walk.check(I[20]))["error"] == "not on this page"
        h = await walk.check(I[6])
        assert not h["ok"] and h["error"], "no answer is a failed check, not a dead device"
        assert (await walk.check(I[5]))["ok"], "the next device still works"
        assert "several" not in await page.evaluate("window.F.located"), "Locate is pressed with one row selected"
        await page.evaluate("window.F.stale = true")
        e = await walk.check(I[7])
        assert not e["ok"] and e["lastSeenText"] is None, ("another device's pop-up is refused", e)
        await page.evaluate("window.F.stale = false")
        assert (await walk.open(2))["imeis"] == I[21:26], "last, short page"
        assert (await walk.check(I[25]))["ok"]
        await page.evaluate("document.querySelector('div').textContent = 'Session out in 0-9:0-4'")
        await page.evaluate("i => window.F.popup[i] = 'No Vehicle Details found'", I[24])
        x = await walk.check(I[24])
        assert not x["ok"] and not x["popup"], ("an expired session's no-data pop-up says nothing about the device", x)
        await browser.close()


asyncio.run(main())
print("TN PAGES OK")

# The trial's verdict must call a real mismatch by its name.
sys.path.insert(0, str(ROOT / "tools"))
import datetime as dt
import tn_walk_trial as trial
NOW = dt.datetime(2026, 12, 17, 13, 0)
def _r(t=None, **k): return {"ok": True, "notFound": False, "notAuthenticated": False, "error": None, "popup": None, "lastSeenText": t, **k}
assert trial.compare([(_r(SEEN), _r(SEEN))], NOW) == {"same": 1}
assert trial.compare([(_r("17-12-26 09:00:00"), _r(SEEN))], NOW) == {"newer data by the second check": 1}
assert trial.compare([(_r(SEEN), _r("17-12-26 09:00:00"))], NOW) == {"DIFFERENT": 1}
assert trial.compare([(_r(popup="No Vehicle Details found"), _r(SEEN))], NOW) == {"DIFFERENT": 1}
assert trial.compare([(_r(error="x"), _r(SEEN))], NOW) == {"walk failed": 1}
print("TN PAGES OK (trial)")
