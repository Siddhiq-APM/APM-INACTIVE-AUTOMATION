"""Reload the slot's TN page so its session stays warm, and repair a dead one: tn_keepalive.py <slot>.

Prints {"ok":bool,"notAuthenticated":bool,"attached":bool} on stdout. attached:false = Chrome did not let us in.
"""
import asyncio
import json
import sys
import time

import ia_config
from tn_check import listed_tn_tabs, tn_page
from tn_state import page_state


async def choose_page(pages):
    """The logged-in tab, else the login form, else the first one."""
    states = [await page_state(p) for p in pages]
    for wanted in ("in", "login", "unknown"):
        if wanted in states:
            return pages[states.index(wanted)]
    return pages[0]


async def keep_warm(page, wait: float = 20) -> str:
    """Returns the page's state after the reload. The login form is left alone: someone may be typing the CAPTCHA."""
    deadline = time.monotonic() + min(wait, 5)
    while (state := await page_state(page)) == "dead" and time.monotonic() < deadline:
        await asyncio.sleep(0.5)  # may be loading, such as just after the operator pressed Login
    if state in ("login", "unknown"):
        return state
    try:
        if state == "in":
            await page.reload(wait_until="commit")
        else:
            await page.goto(ia_config.TN_URL, wait_until="commit", timeout=40000)
    except Exception as e:
        print(f"[keepalive] load failed: {e}", file=sys.stderr)
        return "dead"
    deadline = time.monotonic() + wait
    while (state := await page_state(page)) == "dead" and time.monotonic() < deadline:
        await asyncio.sleep(0.5)  # still loading
    return state


async def run(slot: int) -> dict:
    from playwright.async_api import async_playwright
    async with async_playwright() as pw:
        browser = await pw.chromium.connect_over_cdp(
            f"http://127.0.0.1:{ia_config.WORKER_PORTS[slot]}", timeout=10000)
        context = browser.contexts[0]
        pages = [p for p in context.pages if ia_config.is_tn_tab(p.url)]
        page = await choose_page(pages) if pages else await tn_page(context, lambda: listed_tn_tabs(slot))
        state = await keep_warm(page)
        return {"ok": state == "in", "notAuthenticated": state == "login", "attached": True}


if __name__ == "__main__":
    ia_config.exit_with_parent(110)  # server timeout is 120 s
    try:
        res = asyncio.run(run(int(sys.argv[1])))
    except Exception as e:
        print(f"[keepalive] {e}", file=sys.stderr)
        res = {"ok": False, "notAuthenticated": False, "attached": False}
    print(json.dumps(res), flush=True)
