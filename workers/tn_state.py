"""What a TN tab is showing. Every worker script uses this one definition of "logged in"."""
import asyncio
import re

TIMER_RE = re.compile(r"Session out in\s*([\d-]+)\s*:\s*([\d-]+)", re.I)
LOGIN_FORM = "#username:visible, #password:visible, #captext:visible, input[type='password']:visible"

READ_TIMEOUT = 10  # seconds; a laptop running 15 workers is slow


def session_expired(text) -> bool:
    """TN's countdown runs below zero ("0-9:0-4") when the session is over, with the menu still on screen."""
    m = TIMER_RE.search(text or "")
    return bool(m) and "-" in m.group(1) + m.group(2)


def session_dialog(message) -> bool:
    """TN's alert when the server refused the page: "Read page error", often with "Unauthorized"."""
    return "read page error" in (message or "").lower()


async def page_state(page, timeout: float | None = None) -> str:
    """"in" = logged in and usable, "login" = login form on screen, "dead" = read and neither (expired, blank, error
    page), "unknown" = could not be read in time. Never load over "unknown": it may be a slow login form."""
    async def read() -> str:
        if await page.locator(LOGIN_FORM).count():
            return "login"
        body = await page.locator("body").inner_text()
        return "in" if "vtu tagging" in body.lower() and not session_expired(body) else "dead"
    try:
        return await asyncio.wait_for(read(), timeout or READ_TIMEOUT)  # count() has no limit of its own
    except Exception:
        return "unknown"
