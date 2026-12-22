"""Read TN's own tables: tn_list.py <slot> vehicles|report|refreshed.

vehicles  = VTU Tagging > Vehicle List, every device registered on TN.
report    = Reports > Faulty VLT Report - Manufacturer, devices TN says are not sending data.
refreshed = only the report's "Last Refreshed" time.
Logs go to stderr; exactly one JSON line goes to stdout. The vehicles table also gives owner, address and mobile when TN has
those columns: the server keeps them in followup.db for the follow-up team and nowhere else. They are never logged here.
"""
import asyncio
import json
import re
import sys

import ia_config
from tn_check import accept_dialogs, attach, close_stale_modal, log, reload_unusable
from tn_state import page_state, session_dialog

ROWS = 1000   # the most TN lists on one page
ROUNDS = 2    # a second full read only if the first was short of the total
# Optional columns of the vehicles table: a heading that contains one of these words. A table without them still reads fine.
OPTIONAL = {"owner": ["owner"], "address": ["address"], "mobile": ["mobile", "phone", "contact"]}
REFRESHED_RE = re.compile(r"Last Refreshed\s*:\s*(\d{2}/\d{2}/\d{4} \d{2}:\d{2}:\d{2})")
# what -> menu, link, table, {field: heading}
TABLES = {
    "vehicles": ("VTU Tagging", "Vehicle List", "datatable",
                 {"imei": "imei", "vehicle": "vehicle", "chassis": "chaissis no", "rto": "rto", "class": "vehicle class",
                  "status": "status", "franchisee": "franchisee"}),
    "report": ("Reports", "Faulty VLT Report", "faultyrpt",
               {"imei": "imei", "vehicle": "vehicle number", "lastDataText": "last data received on",
                "hours": "data not received for past", "rto": "rto", "class": "vehicle class", "status": "status",
                "franchisee": "franchisee name"}),
}

# Loads one page of a table through the page's own DataTable and returns only the wanted columns.
READ_PAGE = """async ({id, fields, rows, pageNo, search, optional}) => {
  const d = window.jQuery('#' + id).DataTable();
  const drawn = new Promise((ok, no) => { d.one('draw', ok); setTimeout(() => no(new Error('TN did not list the page in 60 s')), 60000); });
  if (search !== null) d.search(search);
  if (rows) d.page.len(rows).draw(); else d.page(pageNo).draw('page');
  await drawn;
  const info = d.page.info(), body = () => [...document.querySelectorAll('#' + id + ' tbody tr')].filter(r => r.cells.length > 3);
  // A search leaves TN's own counts stale, so only a plain page can be waited for by count.
  if (search !== null) await new Promise(r => setTimeout(r, 300));
  else for (let i = 0; i < 40 && body().length !== info.end - info.start; i++) await new Promise(r => setTimeout(r, 250));
  const clean = t => (t || '').replace(/\\s+/g, ' ').trim();
  const heads = [...document.querySelectorAll('#' + id + ' thead th')].map(h => clean(h.textContent).toLowerCase());
  const at = Object.entries(fields).map(([f, h]) => [f, heads.indexOf(h)]);
  for (const [f, words] of Object.entries(optional || {})) at.push([f, heads.findIndex(h => words.some(w => h.includes(w)))]);
  const lost = at.filter(x => x[1] < 0 && !(optional && x[0] in optional)).map(x => x[0]);
  if (lost.length) throw new Error('TN changed its table: no column for ' + lost.join(', '));
  return { total: info.recordsTotal, length: info.length, pages: info.pages, page: info.page,
           rows: body().map(r => Object.fromEntries(at.map(([f, i]) => [f, i < 0 ? '' : clean(r.cells[i].textContent)]))) };
}"""


def merge(rounds, total):
    """Every different IMEI over all rounds, in first-seen order, and whether that is all TN says there are."""
    seen = {}
    for rows in rounds:
        for r in rows:
            if re.fullmatch(r"\d{15}", r["imei"]):
                seen.setdefault(r["imei"], r)
    return list(seen.values()), total > 0 and len(seen) == total


async def open_table(page, what):
    menu, link, table, _ = TABLES[what]
    await page.locator(f"a:visible:has-text('{menu}')").first.click()
    await asyncio.sleep(0.5)
    await page.locator(f"a:visible:has-text('{link}')").first.click()
    await page.locator(f"#{table} tbody tr td:nth-child(4)").first.wait_for(state="visible", timeout=60000)


async def read_page(page, what, page_no=None, search=None):
    """page_no None: set 1,000 rows and read the first page, of the devices matching `search` if given."""
    _, _, table, fields = TABLES[what]
    return await page.evaluate(READ_PAGE, {"id": table, "fields": fields, "rows": ROWS if page_no is None else 0, "pageNo": page_no, "search": search, "optional": OPTIONAL if what == "vehicles" else None})


async def read_by_prefix(page, what="vehicles"):
    """Every device, found by searching IMEI prefixes. TN orders ties differently on every page load, so paging through
    1,000 at a time misses some devices and repeats others; a search that fills less than a page is complete, and a
    full page is searched again one digit deeper."""
    rows = []

    async def look(prefix):
        p = await read_page(page, what, search=prefix)
        found = p["rows"]
        own = [r for r in found if r["imei"].startswith(prefix)]  # TN matches the digits anywhere in the IMEI
        rows.extend(own)
        # A full page that holds some of ours may hold only part of them. One that holds none is other devices' digits
        # (no IMEI starts with 0): searched no deeper, and the total below shows if that ever hid a device.
        if own and len(found) >= p["length"] and len(prefix) < 15:
            for d in "0123456789":
                await look(prefix + d)

    try:
        for d in "0123456789":
            await look(d)
    finally:
        await read_page(page, what, search="")  # leave the box empty for the next reader
    return rows


async def refreshed_text(page):
    for _ in range(40):  # filled in by a separate request
        m = REFRESHED_RE.search(await page.evaluate("document.body.innerText"))
        if m:
            return m.group(1)
        await asyncio.sleep(0.5)
    raise RuntimeError("TN's report shows no Last Refreshed time")


async def set_duration(page, hours_wanted):
    """Types the hours into "Data not received for (Duration)", keeps the unit on Hours and presses Get Details, so TN's list
    uses the same cutoff as the app. Never raises: returns the hours the page shows afterwards (or None if unreadable)."""
    try:
        label = page.get_by_text("Data not received for").first
        box = label.locator("xpath=following::input[1]")
        unit = label.locator("xpath=following::select[1]")
        if float(await box.input_value() or 0) != float(hours_wanted):
            await box.fill(str(hours_wanted).rstrip("0").rstrip(".") if "." in str(hours_wanted) else str(hours_wanted))
            try:
                await unit.select_option(label="Hours")
            except Exception:
                pass
            await page.get_by_role("button", name="Get Details").click()
            await asyncio.sleep(3)
            await page.locator("#faultyrpt tbody tr td:nth-child(4)").first.wait_for(state="visible", timeout=60000)
        return float(await box.input_value())
    except Exception as e:
        log(f"[TN] could not set the report duration: {e}")
        return None


def hours(text):
    m = re.search(r"[\d.]+", text or "")
    return float(m.group(0)) if m else 0.0


async def read_table(page, what, want_hours=None):
    out = {"ok": False, "notAuthenticated": False, "error": None, "total": 0, "refreshedText": None, "rounds": 0, "rows": []}
    if what != "vehicles":
        await open_table(page, "report")
        out["refreshedText"] = await refreshed_text(page)
        if what == "refreshed":
            out["ok"] = True
            return out
        if what == "report" and want_hours:
            out["durationHours"] = await set_duration(page, want_hours)
    rounds, done = [], False
    while not done and len(rounds) < ROUNDS:
        if what == "vehicles" and not rounds:
            await open_table(page, what)
        p = await read_page(page, what)
        if what == "vehicles":
            rows = await read_by_prefix(page)
        else:
            rows = p["rows"]
            for n in range(1, p["pages"]):
                await asyncio.sleep(1)
                rows += (await read_page(page, what, n))["rows"]
        rounds.append(rows)
        out["total"] = p["total"]
        out["rows"], done = merge(rounds, p["total"])
    out["rounds"] = len(rounds)
    if what == "vehicles" and not done:
        out.update(error=f"TN's list is incomplete: {len(out['rows'])} of {out['total']} devices found")
        return out
    if what == "report":
        for r in out["rows"]:
            r["hours"] = hours(r["hours"])
        await open_table(page, what)  # a fresh load: the time on screen is from before the rows were read
        if await refreshed_text(page) != out["refreshedText"]:
            out.update(rows=[], error="refreshed while reading")
            return out
    out["ok"] = True
    return out


async def run(slot, what, out, want_hours=None):
    from playwright.async_api import async_playwright
    async with async_playwright() as pw:
        page = await attach(pw, slot)
        dialogs, handler = accept_dialogs(page)
        try:
            if await page_state(page) != "in":
                await reload_unusable(page, out)
                if out["notAuthenticated"] or await page_state(page) != "in":
                    return
                out["error"] = None  # TN was loaded again and is logged in
            await close_stale_modal(page)
            out.update(await read_table(page, what, want_hours))
        except Exception:
            if any(session_dialog(d) for d in dialogs):
                await reload_unusable(page, out)
                return
            raise
        finally:
            page.remove_listener("dialog", handler)


def main() -> int:
    out = {"ok": False, "notAuthenticated": False, "error": None, "total": 0, "refreshedText": None, "rows": []}
    try:
        slot = int(sys.argv[1])
        what, _, want = sys.argv[2].partition(":")  # "report:2" = list devices silent for 2 hours
        ia_config.exit_with_parent(7500 if what == "vehicles" else 330)  # the server stops it after 120 min / 5 min
        if what not in ("vehicles", "report", "refreshed") or not 0 <= slot < len(ia_config.WORKER_PORTS):
            raise ValueError("usage: tn_list.py <slot> vehicles|report|refreshed")
        asyncio.run(run(slot, what, out, float(want) if want else None))
    except Exception as e:
        log(f"[TN] error: {e}")
        out.update(ok=False, error=str(e) or type(e).__name__, rows=[])
    print(json.dumps(out), flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
