"""Reload the slot's TN page so its session stays warm: tn_keepalive.py <slot>.

Prints {"ok":bool,"notAuthenticated":bool} on stdout.
"""
import asyncio
import json
import sys

import ia_config


async def run(slot: int) -> dict:
    from playwright.async_api import async_playwright
    async with async_playwright() as pw:
        browser = await pw.chromium.connect_over_cdp(
            f"http://127.0.0.1:{ia_config.WORKER_PORTS[slot]}", timeout=10000)
        pages = [p for ctx in browser.contexts for p in ctx.pages
                 if ia_config.TN_HOST in (p.url or "").lower()]
        if not pages:
            return {"ok": False, "notAuthenticated": False}
        page = pages[0]
        for p in pages:
            if "login" not in (p.url or "").lower() and not await p.locator(
                    "input[type='password']:visible, #captext:visible").count():
                page = p
                break
        await page.reload(wait_until="commit")
        await asyncio.sleep(2)
        login = "login" in (page.url or "").lower() or await page.locator(
            "input[type='password']:visible, #captext:visible").count() > 0
        return {"ok": not login, "notAuthenticated": login}


if __name__ == "__main__":
    ia_config.exit_with_parent(90)
    try:
        res = asyncio.run(run(int(sys.argv[1])))
    except Exception as e:
        print(f"[keepalive] {e}", file=sys.stderr)
        res = {"ok": False, "notAuthenticated": False}
    print(json.dumps(res), flush=True)
