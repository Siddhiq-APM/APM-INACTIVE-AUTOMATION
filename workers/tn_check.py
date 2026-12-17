"""Check one IMEI on the TN portal: tn_check.py <imei> <slot>.

Attaches to the slot's Chrome over CDP. Logs go to stderr; exactly one JSON
line (matching C# TnRaw) goes to stdout.
"""
import asyncio
import urllib.request
import json
import re
import sys
import time

import ia_config
from tn_state import page_state, session_dialog

LAST_SEEN_RE = re.compile(
    r"Date\s*&\s*Time\s*:\s*([0-9]{2,4}-[0-9]{2}-[0-9]{2,4}\s+[0-9]{2}:[0-9]{2}:[0-9]{2})", re.I)
POPUP_IMEI_RE = re.compile(r"IMEI\s*No\s*:\s*(\d{15})", re.I)


def log(*a):
    print(*a, file=sys.stderr, flush=True)


def parse_last_seen(info_text):
    m = LAST_SEEN_RE.search(info_text or "")
    return m.group(1).strip() if m else None


def resolve_popup(info_text, dialog_message):
    """TN can raise a no-data alert before rendering the real modal; the popup only
    counts when the modal produced no text."""
    return None if (info_text or "").strip() else (dialog_message or None)


def build_result(imei, ok=False, notAuthenticated=False, notFound=False, popup=None,
                 lastSeenText=None, telemetryText=None, alertsText=None, error=None,
                 durationSeconds=0.0) -> dict:
    return {"imei": imei, "ok": ok, "notAuthenticated": notAuthenticated, "notFound": notFound,
            "popup": popup, "lastSeenText": lastSeenText, "telemetryText": telemetryText,
            "alertsText": alertsText, "error": error, "durationSeconds": round(durationSeconds, 2)}


def listed_tn_tabs(slot: int) -> int:
    """TN tabs Chrome itself lists for this worker, attachable or not (a hung renderer is missing from Playwright)."""
    try:
        with urllib.request.urlopen(f"http://127.0.0.1:{ia_config.WORKER_PORTS[slot]}/json/list", timeout=3) as r:
            return sum(1 for t in json.load(r) if t.get("type") == "page" and ia_config.TN_HOST in (t.get("url") or "").lower())
    except Exception:
        return 0


async def tn_page(context, listed_tn=lambda: 0):
    pages = [p for p in context.pages if ia_config.is_tn_tab(p.url)]
    for p in pages:
        try:
            if "login" not in (p.url or "").lower() and not await p.locator(
                    "input[type='password']:visible, #captext:visible").count():
                return p
        except Exception:
            continue
    if pages:
        return pages[0]
    # Chrome has TN tabs Playwright cannot see: they are hung. Another tab would only add load (they piled up
    # to 27 per worker); report it so the server replaces the hung tabs instead.
    hung = listed_tn()
    if hung:
        raise RuntimeError(f"frozen tab: Chrome lists {hung} TN tab(s) that cannot be attached")
    return await context.new_page()


async def login_form_visible(page) -> bool:
    try:
        return "login" in (page.url or "").lower() or await page.locator(
            "input[type='password']:visible, #captext:visible").count() > 0
    except Exception:
        return True  # fail closed: an unreadable page must never let a popup count as a dead device


async def overlay_stuck(page, wait=20):
    """TN's blockUI "loading" overlay can stay up after a request that never finished, blocking every later
    search on that tab (11% of checks failed this way). Wait for it; still there after `wait` s = reload the page."""
    overlay = page.locator(".blockUI.blockOverlay:visible")
    for _ in range(wait):
        if not await overlay.count():
            return False
        await asyncio.sleep(1)
    log("[TN] loading overlay stuck; reloading the TN page")
    return True


async def logged_in_or_out(page, wait: float = 20) -> bool:
    """True once the VTU Tagging menu shows; False if the login page shows (or no menu within `wait` s
    on a page that mentions login)."""
    vtu = page.locator("text=VTU Tagging").first
    deadline = asyncio.get_running_loop().time() + wait
    while asyncio.get_running_loop().time() < deadline:
        try:
            if await vtu.is_visible():
                return True
            if await login_form_visible(page):
                return False
        except Exception:
            pass
        await asyncio.sleep(1)
    try:
        body = (await page.locator("body").inner_text(timeout=3000)).lower()
    except Exception:
        body = ""
    return not ("login" in body or "sign in" in body)


async def reload_unusable(page, out: dict) -> None:
    """TN refused this page (expired session, "Read page error") or stopped answering searches: load TN again so the
    next check starts clean. Says logged out or error, never anything about the device."""
    state = await page_state(page)
    if state == "login":  # someone may be typing the CAPTCHA
        out["notAuthenticated"] = True
        return
    if state == "unknown":
        out["error"] = "TN page did not answer"
        return
    await page.goto(ia_config.TN_URL, wait_until="commit", timeout=40000)
    if await logged_in_or_out(page):
        out["error"] = "TN page had stopped working; reloaded it"
    else:
        out["notAuthenticated"] = True


async def dismiss_locate_modal(page) -> None:
    if await page.locator("#info1:visible").first.count() == 0:
        return
    close = page.locator(
        "#info1 button.close:visible, #info1 [data-dismiss='modal']:visible, "
        ".modal:visible button.close, .modal:visible [data-dismiss='modal'], "
        ".modal:visible button:has-text('Close')").first
    try:
        if await close.count():
            await close.dispatch_event("click", timeout=5000)  # it can still be sliding in: a mouse click misses
        else:
            await page.keyboard.press("Escape")
        await page.locator("#info1:visible").first.wait_for(state="hidden", timeout=5000)
        await page.locator(".modal-backdrop").first.wait_for(state="hidden", timeout=3000)  # it would take the next click
    except Exception as e:
        log(f"[TN] modal dismissal not confirmed: {e}")


async def close_stale_modal(page) -> None:
    """A #info1 left open from an earlier check would be read as this IMEI's telemetry: raise
    (ok:false -> Unknown) when it cannot be closed."""
    await dismiss_locate_modal(page)
    if await page.locator("#info1:visible").first.count():
        # Ignored Close and Escape: left alone it failed every later check on this worker (76x in 30 min).
        # Reloading TN always clears it; the check then re-opens Vehicle List as after a logout.
        log("[TN] stale #info1 modal would not close; reloading TN")
        await page.goto(ia_config.TN_URL, wait_until="commit", timeout=40000)
        if await page.locator("#info1:visible").first.count():
            raise RuntimeError("stale #info1 modal could not be closed")


def popup_imei(info_text):
    m = POPUP_IMEI_RE.search(info_text or "")
    return m.group(1) if m else None


async def info_ready(page, imei, wait=5.0):
    """The details pop-up can appear before its text fills in, or still holding the last device's: wait until it
    shows this IMEI and a last-seen time. Never returns another device's text."""
    for _ in range(int(wait / 0.25)):
        info = await page.locator("#info1").inner_text()
        if popup_imei(info) == imei and parse_last_seen(info):
            return info
        await asyncio.sleep(0.25)
    if popup_imei(info) != imei:
        raise RuntimeError("the details pop-up did not show this IMEI")
    return info


def accept_dialogs(page):
    """Closes every TN alert as it opens and keeps its text. Returns (texts, handler to remove)."""
    dialogs = []

    def on_dialog(dialog):
        log(f"[TN DIALOG] {dialog.type}: {dialog.message}")
        dialogs.append(dialog.message)

        async def accept():
            try:
                await dialog.accept()
            except Exception as e:
                if "No dialog is showing" not in str(e):
                    log(f"[TN DIALOG] already closed: {e}")
        asyncio.create_task(accept())

    page.on("dialog", on_dialog)
    return dialogs, on_dialog


async def attach(pw, slot):
    browser = await pw.chromium.connect_over_cdp(
        f"http://127.0.0.1:{ia_config.WORKER_PORTS[slot]}", timeout=10000)
    if not browser.contexts:
        raise RuntimeError("Chrome worker has no browser context")
    page = await tn_page(browser.contexts[0], lambda: listed_tn_tabs(slot))
    page.set_default_timeout(35000)
    return page


async def locate_row(page, imei, dialogs, out, timeout=25) -> None:
    """Selects this IMEI's row, presses Locate and reads the details pop-up into `out`. The row is on screen already."""
    try:
        headers = [t.strip().lower() for t in await page.locator("#datatable thead th").all_inner_texts()]
        col = headers.index("imei") + 1
    except Exception:
        col = 4  # current TN layout
    pattern = re.compile(rf"^\s*{re.escape(imei)}\s*$")
    err = None
    for attempt in range(3):
        cell = page.locator(
            f"#datatable_wrapper #datatable tbody tr:visible td:nth-child({col})"
        ).filter(has_text=pattern).first
        try:
            await cell.dispatch_event("click", timeout=10000)
            await page.locator(f"#datatable tbody tr.selected:has-text('{imei}')").wait_for(
                state="visible", timeout=5000)
            others = page.locator("#datatable tbody tr.selected").filter(has_not_text=imei)
            while await others.count():  # on a 1,000-row page the last device can still be selected
                await others.first.locator("td").first.dispatch_event("click", timeout=5000)
                if await page.locator(f"#datatable tbody tr.selected:has-text('{imei}')").count() != 1:
                    raise RuntimeError("row selection did not stick")
            err = None
            break
        except Exception as e:
            err = e
            log(f"[TN] row selection attempt {attempt + 1}/3 failed")
            await asyncio.sleep(1)
    if err is not None:
        raise err

    # Pressed by script: on a 1,000-row page TN's fixed footer covers the button and takes the mouse click.
    await page.locator("button:has-text('Locate'), a:has-text('Locate'), #locate").first.dispatch_event("click")
    ok_btns = page.locator("button:has-text('OK'), button:has-text('Ok'), "
                           ".swal-button--confirm, .modal-footer button:has-text('OK')")
    for _ in range(12):  # up to 3 s for the details pop-up or TN's OK prompt
        if await page.locator("#info1").is_visible() or dialogs:
            break
        if await ok_btns.count() > 0 and await ok_btns.first.is_visible():
            break
        await asyncio.sleep(0.25)
    try:
        if await ok_btns.count() > 0 and await ok_btns.first.is_visible():
            await ok_btns.first.click()
            await asyncio.sleep(0.5)
    except Exception as e:
        log(f"[TN] HTML popup check: {e}")

    try:
        await page.locator("#info1").wait_for(state="visible", timeout=timeout * 1000)
    except Exception:
        msg = dialogs[-1] if dialogs else ""
        if any(session_dialog(d) for d in dialogs):
            await reload_unusable(page, out)
            return
        if "no vehicle details" in msg.lower() or "no data received" in msg.lower():
            if await page_state(page) != "in":  # an expired session shows this pop-up for every device
                await reload_unusable(page, out)
                return
            out["popup"] = resolve_popup("", msg)
            out["ok"] = True  # completed lookup; TN returned no telemetry
            return
        raise
    info = await info_ready(page, imei)
    alerts = (await page.locator("#alertinfo1").inner_text()
              if await page.locator("#alertinfo1").is_visible() else "None")
    out.update(ok=True, telemetryText=info, alertsText=alerts, lastSeenText=parse_last_seen(info))
    out["popup"] = resolve_popup(info, dialogs[-1] if dialogs else None)
    await dismiss_locate_modal(page)


async def run(imei: str, slot: int, out: dict) -> None:
    from playwright.async_api import async_playwright  # lazy: tests import this module without a browser
    async with async_playwright() as pw:
        page = await attach(pw, slot)
        dialogs, on_dialog = accept_dialogs(page)
        try:
            state = await page_state(page)
            if state in ("login", "unknown"):
                await reload_unusable(page, out)  # reports it; never loads over a login form
                return
            await close_stale_modal(page)
            search_box = page.locator("#datatable_wrapper input[type='search']:visible").first
            # An expired session keeps the menu and search box on screen but never answers a search.
            if (await search_box.count() and await search_box.is_visible() and state == "in"
                    and not await overlay_stuck(page)):
                await search_box.fill("")
                await asyncio.sleep(0.3)
            else:
                await page.goto(ia_config.TN_URL, wait_until="commit", timeout=40000)
                # Wait for the menu (logged in) or the login form (logged out). The TN login page shows a
                # CAPTCHA box and "Login", not "Sign In", so text alone missed it and timed out on the menu.
                if not await logged_in_or_out(page):
                    out["notAuthenticated"] = True
                    return
                await page.locator("text=VTU Tagging").first.click()
                await asyncio.sleep(1)
                await page.locator("a:visible:has-text('Vehicle List')").first.click()
                await page.locator("#datatable_wrapper").wait_for(state="visible", timeout=30000)
                search_box = page.locator("#datatable_wrapper input[type='search']:visible").first
                await search_box.wait_for(state="visible", timeout=30000)
                await page.locator("#datatable_wrapper #datatable tbody tr:visible").first.wait_for(
                    state="visible", timeout=60000)

            dialogs.clear()  # an alert from loading the page says nothing about this search
            await search_box.fill(imei)
            actions = page.locator("#datatable_wrapper .dt-search.dataTables_filter button:visible")
            for i in range(await actions.count()):
                if (await actions.nth(i).inner_text()).strip().lower() == "search":
                    await actions.nth(i).click()  # never click Clear
                    break
            # Waits for the page, not fixed sleeps: +24% checks/min with the same accuracy (A/B, 13 Dec).
            await asyncio.sleep(1)  # brief gap after each TN search; the loop below waits for the result

            row = page.locator(f"#datatable_wrapper #datatable tbody tr:visible:has-text('{imei}')").first
            # DataTables shows a "No matching records" cell for an empty search (dataTables_empty in v1, dt-empty in v2).
            empty = page.locator("#datatable_wrapper #datatable tbody td.dataTables_empty:visible, "
                                 "#datatable_wrapper #datatable tbody td.dt-empty:visible")
            # The table can still show the previous search (often an empty one) for a few seconds, so "not found"
            # needs the empty row to stay for 10 s with this IMEI never appearing (2% of checks were false before).
            step = 0.5
            found, empty_for = False, 0.0
            for _ in range(int(60 / step)):
                if any(session_dialog(d) for d in dialogs):
                    break
                if await row.count() and await row.is_visible():
                    found = True
                    break
                empty_for = empty_for + step if await empty.count() else 0.0
                if empty_for >= 10:
                    break
                await asyncio.sleep(step)
            if not found:
                if (any(session_dialog(d) for d in dialogs) or not await empty.count()
                        or await page_state(page) != "in"):
                    # Refused, session over, or neither the device nor TN's empty-result row: not proof it is missing.
                    await reload_unusable(page, out)
                    return
                out["notFound"] = True
                out["ok"] = True  # TN completed the lookup and listed no such IMEI
                return

            await locate_row(page, imei, dialogs, out)
        finally:
            try:
                page.remove_listener("dialog", on_dialog)
            except Exception:
                pass


def main() -> int:
    ia_config.exit_with_parent(150)  # server timeout is 120 s
    start = time.monotonic()
    imei = sys.argv[1] if len(sys.argv) > 1 else ""
    out = build_result(imei)
    try:
        slot = int(sys.argv[2])
        if not imei.isdigit() or not 0 <= slot < len(ia_config.WORKER_PORTS):
            raise ValueError("usage: tn_check.py <digits-only imei> <slot 0-9>")
        asyncio.run(run(imei, slot, out))
    except Exception as e:
        log(f"[TN] error: {e}")
        out["ok"] = False
        out["error"] = str(e)
    out["durationSeconds"] = round(time.monotonic() - start, 2)
    print(json.dumps(out), flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
