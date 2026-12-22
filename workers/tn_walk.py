"""Walk TN's Vehicle List on one worker: tn_walk.py <slot>, one JSON line in, one out, until the input ends.

{"open": page}  -> {"page", "pages", "imeis"}: lists 1,000 devices.   {"check": imei} -> one TnRaw line, as tn_check.py.
The server picks the next IMEI and the pause between devices. Logs go to stderr.
"""
import asyncio
import json
import sys
import time

import ia_config
import tn_list
from tn_check import accept_dialogs, attach, build_result, close_stale_modal, locate_row, log, reload_unusable
from tn_state import page_state


class Walk:
    def __init__(self, page, locate_timeout=25):
        self.page, self.timeout, self.listed = page, locate_timeout, False
        self.dialogs, self.handler = accept_dialogs(page)

    async def open(self, page_no):
        try:
            self.dialogs.clear()
            if await page_state(self.page) != "in":
                out = {"notAuthenticated": False, "error": None}
                await reload_unusable(self.page, out)
                if out["notAuthenticated"] or await page_state(self.page) != "in":
                    return {"page": page_no, "pages": 0, "imeis": [], **out}
                self.listed = False
            await close_stale_modal(self.page)
            if not self.listed or not await self.page.locator("#datatable").count():
                await tn_list.open_table(self.page, "vehicles")
                p = await tn_list.read_page(self.page, "vehicles")
                self.listed = True
                if page_no and page_no < p["pages"]:
                    p = await tn_list.read_page(self.page, "vehicles", page_no)
            else:
                p = await tn_list.read_page(self.page, "vehicles", page_no)
            return {"page": p["page"], "pages": p["pages"], "imeis": [r["imei"] for r in p["rows"]]}
        except Exception as e:
            self.listed = False
            return {"page": page_no, "pages": 0, "imeis": [], "notAuthenticated": False, "error": str(e) or type(e).__name__}

    async def check(self, imei):
        start, out = time.monotonic(), build_result(imei)
        try:
            await close_stale_modal(self.page)  # reloads TN if it will not close: then the row is gone, below
            row = self.page.locator("#datatable tbody tr").filter(has_text=imei)
            if not await row.count():
                raise RuntimeError("not on this page")
            self.dialogs.clear()
            await locate_row(self.page, imei, self.dialogs, out, self.timeout)
        except Exception as e:
            log(f"[TN] error: {e}")
            out.update(ok=False, error=str(e) or type(e).__name__)
        out["durationSeconds"] = round(time.monotonic() - start, 2)
        return out


async def serve(slot):
    from playwright.async_api import async_playwright
    async with async_playwright() as pw:
        walk = Walk(await attach(pw, slot))
        while line := await asyncio.to_thread(sys.stdin.readline):
            ask = json.loads(line)
            print(json.dumps(await (walk.check(ask["check"]) if "check" in ask else walk.open(int(ask["open"])))), flush=True)


def main() -> int:
    ia_config.exit_with_parent()
    try:
        asyncio.run(serve(int(sys.argv[1])))
        return 0
    except Exception as e:
        log(f"[TN] walk ended: {e}")
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
