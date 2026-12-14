"""Open an operator-controlled Google Chrome session for TN and APM login.

Chrome is launched independently of Playwright so it stays open after this
helper exits. Playwright only attaches over the Chrome DevTools Protocol to
verify completed logins; it never owns or closes the browser.
"""
import asyncio
import json
import os
import re
from datetime import datetime, timezone
from pathlib import Path
import shutil
import subprocess
import sys
import time
import urllib.request

from playwright.async_api import async_playwright
import ia_config
from login_lock import LoginLock

ROOT = Path(__file__).resolve().parents[1]
TARGET_PORTAL = sys.argv[1] if len(sys.argv) > 1 else "tn-suraksha"
LOGIN_SCOPE = sys.argv[2] if len(sys.argv) > 2 else ""
MONITOR_MODE = "--monitor" in sys.argv[3:]
INCLUDE_APM = False  # APM Connect checks are API-only; never open its browser flow.
SUPPORTED_PORTALS = {"tn-suraksha"}
if TARGET_PORTAL not in SUPPORTED_PORTALS:
    raise SystemExit(f"Unsupported portal '{TARGET_PORTAL}'. Refusing to launch with fallback credentials.")
PROFILE_DIR = ROOT / "data" / "profiles" / "unified_profile"
PROFILE_DIR.mkdir(parents=True, exist_ok=True)
STATUS_FILE = PROFILE_DIR / "login_status.json"
PID_FILE = PROFILE_DIR / "worker_pids.json"
ALL_WORKER_PORTS = ia_config.WORKER_PORTS
try:
    WORKER_COUNT = max(1, min(len(ALL_WORKER_PORTS), int(os.environ.get(ia_config.ENV_PREFIX + "PORTAL_WORKERS", "10"))))
except ValueError:
    WORKER_COUNT = 10
WORKERS = [(slot, port) for slot, port in enumerate(ALL_WORKER_PORTS[:WORKER_COUNT])]
WORKER_PROFILE_PREFIX = "worker_"
WORKER_NO_SANDBOX = os.environ.get(ia_config.ENV_PREFIX + "WORKER_NO_SANDBOX", "").strip() == "1"
WORKER_RUNTIME_FLAGS = [
    "--disable-gpu", "--disable-gpu-compositing", "--disable-gpu-sandbox",
    "--in-process-gpu", "--use-gl=disabled", "--disable-software-rasterizer",
    "--disable-features=Vulkan,WebGPU",
]
if WORKER_NO_SANDBOX:
    WORKER_RUNTIME_FLAGS.append("--no-sandbox")
CDP_URL = f"http://127.0.0.1:{ALL_WORKER_PORTS[0]}"
APM_RETURN_URL = "https://apmconnect.app/Report/Reports?reportView.ReportType=DeviceSerach"

def load_credentials() -> dict:
    # Credentials come only from the launcher's environment (APM_IA_*).
    supplied = {}
    for portal in ("tn-suraksha", "apmconnect"):
        key = portal.replace("-", "_").upper()
        username = os.environ.get(f"{ia_config.ENV_PREFIX}{key}_USERNAME", "")
        password = os.environ.get(f"{ia_config.ENV_PREFIX}{key}_PASSWORD", "")
        if username and password:
            supplied[portal] = {"Username": username, "Password": password}
    if not supplied:
        print("Credentials were not supplied via environment; autofill disabled.", file=sys.stderr, flush=True)
    return supplied

async def tn_captcha_ready_for_manual_entry(page, user: str, secret: str) -> bool:
    """Avoid stealing focus after TN has rendered a populated login form."""
    try:
        captcha = page.locator("#captext:visible").first
        username = page.locator("#username:visible").first
        password = page.locator("#password:visible").first
        if not await captcha.count() or not await username.count() or not await password.count():
            return False
        return await username.input_value() == user and await password.input_value() == secret
    except Exception:
        return False


async def autofill(page, portal: str, credentials: dict) -> None:
    # Multiple helpers can attach to the same browser. Serialize all field
    # input across those processes so their keystrokes cannot interleave.
    with LoginLock(PROFILE_DIR / "autofill.lock") as acquired:
        if acquired:
            await _autofill_locked(page, portal, credentials)


async def _autofill_locked(page, portal: str, credentials: dict) -> None:
    item = credentials.get(portal) or (credentials.get("apm-connect") if portal == "apmconnect" else None) or (credentials.get("apm") if portal == "apmconnect" else None)
    if not item: return
    user, password = item.get("Username", ""), item.get("Password", "")
    if not user or not password: return
    try:
        if portal == "apmconnect" and ("userregister" in (page.url or "").lower() or "reason=timeout" in (page.url or "").lower()):
            await page.goto("https://apmconnect.app/", wait_until="domcontentloaded", timeout=25000)
        await page.wait_for_load_state("domcontentloaded", timeout=15000)
        auth_mode = "apm" if portal == "apmconnect" else "tn"
        if await authenticated(page, auth_mode):
            return
        # TN keeps its CAPTCHA visible while the login monitor retries. Once
        # credentials are already populated, do not click either field again:
        # those clicks steal focus from the operator entering the CAPTCHA.
        if portal == "tn-suraksha" and await tn_captcha_ready_for_manual_entry(page, user, password):
            return
        # The portals use different markup between the first login and an expired
        # session. Prefer semantic selectors, then fall back to visible inputs.
        user_selectors = [
            "#userName:visible", "#username:visible", "#user-name:visible",
            "input[placeholder*='username' i]:visible", "input[placeholder*='email' i]:visible",
            "input[type='email']:visible", "input[name*='user' i]:visible",
            "input[id*='user' i]:visible", "input[name*='email' i]:visible",
            "input[id*='email' i]:visible", "input[type='text']:visible"
        ]
        user_field = None
        for selector in user_selectors:
            candidate = page.locator(selector).first
            if await candidate.count():
                user_field = candidate
                break
        password_field = page.locator("#password:visible, input[type='password']:visible, input[placeholder*='password' i]:visible").first
        if user_field is None or await password_field.count() == 0:
            print(f"Login form not ready for {portal}; will retry while Chrome remains open.", flush=True)
            return
        # TN/APM briefly place a jQuery blockUI overlay over the form while
        # loading session data. Playwright sees the input, but the overlay
        # intercepts the pointer event and a normal click retries forever.
        overlay = page.locator(".blockUI.blockOverlay:visible")
        try:
            await overlay.wait_for(state="hidden", timeout=10000)
        except Exception:
            if await overlay.count():
                print(f"Login form is still covered by a portal loading overlay for {portal}; retrying after it clears.", flush=True)
                return
        await user_field.click(timeout=8000)
        await user_field.fill(user)
        try:
            if await user_field.input_value() != user:
                await user_field.fill("")
                await user_field.press_sequentially(user, delay=20)
        except Exception:
            try:
                await user_field.fill("")
            except Exception:
                pass
            await user_field.press_sequentially(user, delay=20)
        # Both portals hydrate the password component after username input.
        # Re-query it after hydration so we never type into a detached control.
        await page.wait_for_timeout(700)
        password_field = page.locator("#password:visible, input[type='password']:visible, input[placeholder*='password' i]:visible").first
        if await password_field.count() == 0:
            print(f"Password control not ready for {portal}; will retry while Chrome remains open.", flush=True)
            return
        # APM Connect's custom password control can clear a programmatic fill
        # while it hydrates. Type it after focusing and verify the DOM value.
        overlay = page.locator(".blockUI.blockOverlay:visible")
        try:
            await overlay.wait_for(state="hidden", timeout=5000)
        except Exception:
            if await overlay.count():
                print(f"Password control is still covered by a portal loading overlay for {portal}; retrying.", flush=True)
                return
        await password_field.click(timeout=8000)
        await password_field.fill(password)
        try:
            if await password_field.input_value() != password:
                await password_field.fill("")
                await password_field.press_sequentially(password, delay=20)
        except Exception:
            try:
                await password_field.fill("")
            except Exception:
                pass
            await password_field.press_sequentially(password, delay=20)
        try:
            if await password_field.input_value() != password:
                await password_field.click()
                await password_field.fill("")
                await password_field.press_sequentially(password, delay=35)
            if await password_field.input_value() != password:
                print(f"Password verification failed for {portal}; submit skipped.", flush=True)
                return
        except Exception as error:
            print(f"Password verification failed for {portal}: {type(error).__name__}", flush=True)
            return
        if portal == "apmconnect":
            submit = page.locator("button[type='submit']:visible, input[type='submit']:visible").first
            if await submit.count() == 0:
                submit = page.get_by_role("button", name=re.compile("sign in|login|log in", re.I)).last
            if await submit.count():
                await submit.click(timeout=8000)
                print("Autofilled and submitted APM Connect login.", flush=True)
                # Allow the portal navigation/dialog state to settle before the
                # monitor checks authentication. Do not submit the same form
                # repeatedly while the portal is still hydrating.
                await page.wait_for_timeout(1500)
            else:
                raise RuntimeError("APM Connect sign-in button was not found.")
        else:
            print(f"Autofilled {portal} credentials; CAPTCHA remains manual.", flush=True)
    except Exception as error:
        print(f"Could not autofill {portal}: {type(error).__name__}", flush=True)


def write_status(tn_ok: bool, apm_ok: bool, apm_error: str | None = None,
                 portal_error: str | None = None, workers: dict | None = None) -> None:
    temporary = STATUS_FILE.with_name(f"{STATUS_FILE.name}.{os.getpid()}.tmp")
    temporary.write_text(
        json.dumps({"tn": tn_ok, "apm": apm_ok, "apmError": apm_error,
                    "governmentError": portal_error, "portal": TARGET_PORTAL,
                    "workers": workers or {},
                    "monitor": MONITOR_MODE,
                    "verifiedAt": datetime.now(timezone.utc).isoformat() if tn_ok and apm_ok else None}),
        encoding="utf-8",
    )
    # The server may be reading the file right now; Windows then refuses the replace (crashed the monitor, 14 Dec).
    for _ in range(20):
        try:
            os.replace(temporary, STATUS_FILE)
            return
        except PermissionError:
            time.sleep(0.05)
    temporary.unlink(missing_ok=True)  # still busy after 1 s: skip this write, the next check rewrites it


def chrome_path() -> Path:
    candidates = [
        Path(os.environ.get("PROGRAMFILES", r"C:\\Program Files")) / "Google" / "Chrome" / "Application" / "chrome.exe",
        Path(os.environ.get("PROGRAMFILES(X86)", r"C:\\Program Files (x86)")) / "Google" / "Chrome" / "Application" / "chrome.exe",
        Path(os.environ.get("LOCALAPPDATA", "")) / "Google" / "Chrome" / "Application" / "chrome.exe",
    ]
    found = next((candidate for candidate in candidates if candidate.is_file()), None)
    if found is None:
        raise RuntimeError("Google Chrome was not found. Install Google Chrome, then retry manual login.")
    return found


def cdp_available(port: int) -> bool:
    try:
        with urllib.request.urlopen(f"http://127.0.0.1:{port}/json/version", timeout=1) as response:
            return response.status == 200
    except Exception:
        return False

def remember_worker_pid(pid: int) -> None:
    try:
        current = json.loads(PID_FILE.read_text(encoding="utf-8")) if PID_FILE.exists() else []
        values = sorted({int(x) for x in current} | {int(pid)})
        PID_FILE.write_text(json.dumps(values), encoding="utf-8")
    except Exception as error:
        print(f"Could not record Chrome worker PID: {type(error).__name__}", flush=True)


def start_chrome() -> None:
    exe = chrome_path()
    # An operator-initiated login can reset stale sessions from a previous
    # configuration. A persistent monitor must never do that: it is restarted
    # whenever its Python process exits, and resetting here would close every
    # active worker before the monitor can attach to it.
    flags = getattr(subprocess, "CREATE_NEW_CONSOLE", 0) | getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0)
    for slot, port in WORKERS:
        profile = ROOT / "data" / "profiles" / f"worker_{slot + 1}_visible"
        profile.mkdir(parents=True, exist_ok=True)
        if cdp_available(port):
            print(f"Using existing Chrome worker {slot + 1} on port {port}.", flush=True)
            continue
        primary_url = f"https://{ia_config.TN_HOST}/"
        portal_urls = [primary_url] + (["https://apmconnect.app/"] if INCLUDE_APM else [])
        # The optional no-sandbox flag applies only to these dedicated workers.
        args = [str(exe), "--remote-debugging-address=127.0.0.1",
                f"--remote-debugging-port={port}", "--remote-allow-origins=*",
                f"--user-data-dir={profile}", *WORKER_RUNTIME_FLAGS,
                "--no-first-run", "--no-default-browser-check",
                "--new-window", "--start-maximized", *portal_urls]
        process = subprocess.Popen(args, close_fds=True, creationflags=flags)
        remember_worker_pid(process.pid)
        # A previously elevated Chrome instance can leave the visible profile
        # unusable to this process (Chrome exits with a ProcessSingleton access
        # error). Retry once with an isolated runtime profile; this keeps the
        # relogin flow recoverable without deleting or modifying the user's
        # existing Chrome data.
        deadline = time.monotonic() + 3
        while time.monotonic() < deadline and not cdp_available(port):
            time.sleep(0.25)
        if not cdp_available(port):
            # Never reuse a failed relogin profile: Chrome may leave GPU/cache
            # children holding its files after the browser window disappears.
            # A unique fallback keeps CDP startup deterministic without
            # deleting the operator's existing signed-in profile.
            runtime_profile = ROOT / "data" / "profiles" / f"worker_{slot + 1}_relogin_{time.time_ns()}"
            runtime_profile.mkdir(parents=True, exist_ok=True)
            retry_args = [arg for arg in args if not arg.startswith("--user-data-dir=")]
            retry_args.insert(7, f"--user-data-dir={runtime_profile}")
            retry_process = subprocess.Popen(retry_args, close_fds=True, creationflags=flags)
            remember_worker_pid(retry_process.pid)
    deadline = time.monotonic() + 30
    while time.monotonic() < deadline:
        if all(cdp_available(port) for _, port in WORKERS):
            return
        time.sleep(0.25)
    missing = [str(port) for _, port in WORKERS if not cdp_available(port)]
    raise RuntimeError("Chrome workers not available on ports: " + ", ".join(missing))


async def front_for_captcha(page) -> bool:
    """Operator asked for the login window: show this TN tab and put the cursor in the CAPTCHA box."""
    try:
        await page.bring_to_front()
        captcha = page.locator("#captext:visible").first
        if await captcha.count():
            await captcha.focus()
        return True
    except Exception:
        return False


async def authenticated(page, portal: str) -> bool:
    try:
        url = (page.url or "").lower()
        title = (await page.title()).lower()
        body = (await page.locator("body").inner_text(timeout=2000)).lower()
        if portal == "tn":
            login_form = await page.locator("#username:visible, #password:visible, #captext:visible").count()
            return login_form == 0 and "vtu tagging" in body and "login" not in url
        return ("/home/" in url or "/report/" in url or "reports" in title or "fleet intelligence" in body) and "login" not in url and "userregister" not in url and "/auth/" not in url and "sign in" not in body
    except Exception:
        return False

async def worker_login_state(connection, host: str, mode: str, check=None):
    """True/False when the worker's TN tab could be read; None when its Chrome cannot be attached (frozen or
    restarting). A frozen worker is not logged out: calling it that parked it for a CAPTCHA nobody could type."""
    if not connection or not connection.is_connected() or not connection.contexts:
        return None
    pages = [p for p in connection.contexts[0].pages if host in (p.url or "").lower()]
    if not pages:
        return False
    return any(await asyncio.gather(*((check or authenticated)(p, mode) for p in pages)))


async def restore_apm_report(page) -> bool:
    """Return an authenticated APM tab to the workflow's original report URL."""
    try:
        if not await authenticated(page, "apm"):
            return False
        if APM_RETURN_URL.lower() not in (page.url or "").lower():
            await page.goto(APM_RETURN_URL, wait_until="domcontentloaded", timeout=30000)
        return await authenticated(page, "apm")
    except Exception as error:
        print(f"APM login verified but report URL could not be restored: {type(error).__name__}", flush=True)
        return False

async def apm_login_error(page) -> str | None:
    """Return a user-facing APM failure reason when the portal rejects login."""
    try:
        body = (await page.locator("body").inner_text(timeout=2000)).lower()
        for phrase in ("invalid password", "incorrect password", "wrong password", "invalid credentials", "invalid username", "login failed"):
            if phrase in body:
                return "APM Connect rejected the username or password. Update the saved APM credential and retry."
        if "reason=timeout" in (page.url or "").lower():
            return "APM Connect session timed out. Re-login was not completed."
    except Exception:
        pass
    return None

async def autofill_with_retries(page, portal: str, credentials: dict) -> None:
    auth_mode = "apm" if portal == "apmconnect" else "tn"
    for attempt in range(5):
        await autofill(page, portal, credentials)
        if await authenticated(page, auth_mode):
            return
        if attempt < 4:
            await asyncio.sleep(2)


def install_safe_dialog_handler(page) -> None:
    """Accept each native dialog at most once without killing the CDP session."""
    if getattr(page, "_apm_safe_dialog_handler", False):
        return
    page._apm_safe_dialog_handler = True
    handled = set()

    async def handle(dialog) -> None:
        marker = id(dialog)
        if marker in handled:
            return
        handled.add(marker)
        try:
            print(f"[APM DIALOG] {dialog.message}", flush=True)
            await dialog.accept()
        except Exception as error:
            # The portal can close a dialog while another navigation callback
            # is processing it. That is harmless and must not crash Playwright.
            if "No dialog is showing" not in str(error):
                print(f"[APM DIALOG] already closed: {type(error).__name__}", flush=True)

    page.on("dialog", lambda dialog: asyncio.create_task(handle(dialog)))

async def wait_for_portal_pages(context, host: str, timeout: float = 45.0) -> list:
    """Wait for this worker's own portal tabs, not whichever tab is ready first."""
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        pages = [page for page in context.pages if host in (page.url or "").lower()]
        if pages:
            for page in pages:
                try:
                    await page.wait_for_load_state("domcontentloaded", timeout=5000)
                except Exception:
                    pass
            return pages
        await asyncio.sleep(0.5)
    return []


async def main() -> None:
    # A monitor is launched only after a successful interactive login. Do not
    # overwrite that valid receipt with a false status during monitor startup.
    if not MONITOR_MODE:
        write_status(False, False)
    start_chrome()
    credentials = load_credentials()
    primary_host = ia_config.TN_HOST
    primary_mode = "tn"
    primary_label = "TN"
    print(f"{len(WORKERS)} Google Chrome workers are open for {primary_label}. APM Connect is API-only; CAPTCHA remains manual.", flush=True)
    async with async_playwright() as playwright:
        browser = await playwright.chromium.connect_over_cdp(CDP_URL, timeout=10000)
        if not browser.contexts:
            raise RuntimeError("Chrome worker has no browser context; it may need a manual restart.")
        context = browser.contexts[0]
        tn_pages = await wait_for_portal_pages(context, primary_host)
        apm_pages = await wait_for_portal_pages(context, "apmconnect.app") if INCLUDE_APM else []
        tn_page = tn_pages[0] if tn_pages else None
        apm_page = apm_pages[0] if apm_pages else None
        if tn_page is None:
            tn_page = await context.new_page()
            try:
                primary_url = f"https://{ia_config.TN_HOST}/"
                await tn_page.goto(primary_url, wait_until="commit", timeout=25000)
            except Exception as error:
                print(f"{primary_label} tab opened; navigation will be completed manually: {type(error).__name__}", flush=True)
        if INCLUDE_APM and apm_page is None:
            apm_page = await context.new_page()
            try:
                await apm_page.goto("https://apmconnect.app/", wait_until="commit", timeout=25000)
            except Exception as error:
                print(f"APM tab opened; navigation will be completed manually: {type(error).__name__}", flush=True)
        install_safe_dialog_handler(tn_page)
        if apm_page is not None:
            install_safe_dialog_handler(apm_page)
        if MONITOR_MODE:
            await autofill(tn_page, TARGET_PORTAL, credentials)
        else:
            await autofill_with_retries(tn_page, TARGET_PORTAL, credentials)
        if apm_page is not None:
            await autofill_with_retries(apm_page, "apmconnect", credentials)
        # Keep the selected portal identity attached to every page. A previous
        # hard-coded label could refill a page with the wrong portal's
        # credentials during the monitor loop.
        monitored_pages = [(tn_page, TARGET_PORTAL)] + ([(apm_page, "apmconnect")] if apm_page is not None else [])
        monitored_browsers = {ALL_WORKER_PORTS[0]: browser}
        async def attach_worker(worker_port):
            try:
                worker_browser = await playwright.chromium.connect_over_cdp(f"http://127.0.0.1:{worker_port}", timeout=10000)
                worker_context = worker_browser.contexts[0] if worker_browser.contexts else None
                if worker_context:
                    worker_tn_pages = await wait_for_portal_pages(worker_context, primary_host)
                    worker_apm_pages = await wait_for_portal_pages(worker_context, "apmconnect.app") if INCLUDE_APM else []
                    for worker_tn in worker_tn_pages:
                        install_safe_dialog_handler(worker_tn)
                        if MONITOR_MODE:
                            await autofill(worker_tn, TARGET_PORTAL, credentials)
                        else:
                            await autofill_with_retries(worker_tn, TARGET_PORTAL, credentials)
                        monitored_pages.append((worker_tn, TARGET_PORTAL))
                    for worker_apm in worker_apm_pages:
                        install_safe_dialog_handler(worker_apm)
                        await autofill_with_retries(worker_apm, "apmconnect", credentials)
                        monitored_pages.append((worker_apm, "apmconnect"))
                    monitored_browsers[worker_port] = worker_browser
            except asyncio.CancelledError:
                raise
            except Exception as error:
                print(f"Worker {worker_port} autofill skipped: {type(error).__name__}", flush=True)
        await asyncio.gather(*(attach_worker(port) for _, port in WORKERS if port != ALL_WORKER_PORTS[0]))

        deadline = time.monotonic() + 300
        last_health = None
        fronted = None  # manual mode: the logged-out TN tab currently shown to the operator
        while browser.is_connected() and (MONITOR_MODE or time.monotonic() < deadline):
            # A recovered secondary worker has a new CDP connection and page.
            # Reattach it without disturbing the remaining browser sessions.
            for _, worker_port in WORKERS:
                previous = monitored_browsers.get(worker_port)
                if previous is not None and previous.is_connected():
                    continue
                try:
                    replacement = await playwright.chromium.connect_over_cdp(f"http://127.0.0.1:{worker_port}", timeout=2000)
                    replacement_context = replacement.contexts[0] if replacement.contexts else None
                    if not replacement_context:
                        continue
                    pages = await wait_for_portal_pages(replacement_context, primary_host, timeout=2)
                    for replacement_page in pages:
                        install_safe_dialog_handler(replacement_page)
                        await autofill(replacement_page, TARGET_PORTAL, credentials)
                        monitored_pages.append((replacement_page, TARGET_PORTAL))
                    if pages:
                        monitored_browsers[worker_port] = replacement
                except Exception:
                    pass
            # Keep login fields populated while the portal hydrates or refreshes
            # its CAPTCHA widget. APM pages already authenticated are skipped.
            for monitored_page, portal in monitored_pages:
                if not await authenticated(monitored_page, "apm" if portal == "apmconnect" else "tn"):
                    await autofill(monitored_page, portal, credentials)
            async def worker_authenticated(worker_port):
                return await worker_login_state(monitored_browsers.get(worker_port), primary_host, primary_mode)
            if not MONITOR_MODE and (fronted is None or await authenticated(fronted, "tn")):
                # Walk the operator through each logged-out worker in turn: one CAPTCHA per tab.
                fronted = None
                for candidate, portal in monitored_pages:
                    if portal == TARGET_PORTAL and not candidate.is_closed() and not await authenticated(candidate, "tn"):
                        if await front_for_captcha(candidate):
                            fronted = candidate
                            print("Showing the next TN tab that needs its CAPTCHA.", flush=True)
                        break
            checks = await asyncio.gather(*(worker_authenticated(port) for _, port in WORKERS), return_exceptions=True)
            # true / false / null (could not attach: unknown, not logged out)
            worker_status = {str(slot + 1): result if result is None or isinstance(result, bool) else None
                             for (slot, _), result in zip(WORKERS, checks)}
            tn_ok = any(v is True for v in worker_status.values())
            apm_ok = await authenticated(apm_page, "apm") if INCLUDE_APM and apm_page is not None else True
            if apm_ok and INCLUDE_APM:
                # The queue retries the original job immediately after this
                # helper exits. Keep every connected APM tab on the same
                # workflow entry point so a stale /Auth/UserRegister tab
                # cannot become the next worker's starting page.
                restored_pages = []
                for monitored_page, portal in monitored_pages:
                    if portal == "apmconnect":
                        restored_pages.append(await restore_apm_report(monitored_page))
                apm_ok = bool(restored_pages) and all(restored_pages)
            apm_error = None if apm_ok else await apm_login_error(apm_page)
            portal_error = None if tn_ok else (
                f"{primary_label} worker session is not authenticated. "
                "Credentials were autofilled; complete any CAPTCHA or portal prompt in Chrome."
            )
            write_status(tn_ok, apm_ok, apm_error, portal_error, worker_status)
            health = (tn_ok, apm_ok, portal_error)
            if health != last_health:
                if portal_error:
                    print(f"GOVERNMENT PORTAL LOGIN ALERT: {portal_error}", flush=True)
                last_health = health
            if apm_error:
                print(f"APM LOGIN ALERT: {apm_error}", flush=True)
                raise RuntimeError(apm_error)
            if tn_ok and apm_ok:
                print(f"{primary_label} login verified. Google Chrome remains open for checks.", flush=True)
                # Manual mode stays until every worker is logged in (or the 5-minute deadline), so the
                # operator is shown each remaining CAPTCHA instead of only the first one.
                if not MONITOR_MODE and (fronted is None or all(worker_status.values())):
                    return
            await asyncio.sleep(3 if MONITOR_MODE else 2)
    raise RuntimeError("Login verification did not complete. Keep the APM-IA Google Chrome window open and retry.")


if __name__ == "__main__":
    try:
        asyncio.run(main())
    except (asyncio.CancelledError, KeyboardInterrupt):
        write_status(False, False)
        print("Chrome login helper stopped cleanly.", flush=True)
        raise SystemExit(0)
    except Exception as error:
        print(f"Error: {error}", file=sys.stderr, flush=True)
        raise SystemExit(2)
