import glob, json, os, sys
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, "workers"))
import ia_config
from tn_check import parse_last_seen, build_result, resolve_popup

assert parse_last_seen("Speed: 0\nDate & Time : 12-12-26 11:00:00\n") == "12-12-26 11:00:00"
assert parse_last_seen("nothing here") is None
r = build_result("123", ok=True)
assert set(r) == {"imei", "ok", "notAuthenticated", "notFound", "popup", "lastSeenText",
                  "telemetryText", "alertsText", "error", "durationSeconds"}, set(r)
assert ia_config.WORKER_PORTS[0] == 9323 and ia_config.WORKER_PORTS[9] == 9332 and ia_config.WORKER_PORTS[14] == 9337
assert len(ia_config.WORKER_PORTS) == ia_config.MAX_WORKERS == 15
for f in glob.glob(os.path.join(ROOT, "workers", "*.py")):
    s = open(f, encoding="utf-8").read()
    assert "9225" not in s and "APM_DIMS_" not in s and "APM-DIMS" not in s, f
    assert not any(str(p) in s for p in range(9223, 9233)), f
info = "Speed: 0\nDate & Time : 12-12-26 11:00:00\n"
assert resolve_popup(info, "No vehicle details") is None
assert parse_last_seen(info) == "12-12-26 11:00:00"
assert resolve_popup("", "No vehicle details") == "No vehicle details"
assert resolve_popup("  ", None) is None
import asyncio
from tn_check import login_form_visible, close_stale_modal


class FakeLocator:
    def __init__(self, page, sel):
        self.page, self.sel, self.first = page, sel, self

    async def count(self):
        if self.page.raises:
            raise RuntimeError("page gone")
        return 1 if self.sel == "#info1:visible" and self.page.modal_open else 0

    async def wait_for(self, state=None, timeout=None):
        if self.page.modal_open:
            raise TimeoutError("still visible")


class FakeKeyboard:
    def __init__(self, page):
        self.page = page

    async def press(self, key):
        self.page.modal_open = self.page.modal_open and self.page.stuck


class FakePage:
    def __init__(self, raises=False, modal_open=False, stuck=False, survives_reload=False):
        self.url, self.raises, self.modal_open, self.stuck = "https://tn/vehicles", raises, modal_open, stuck
        self.survives_reload, self.reloads = survives_reload, 0
        self.keyboard = FakeKeyboard(self)

    async def goto(self, url, **kw):
        self.reloads += 1
        self.modal_open = self.modal_open and self.survives_reload

    def locator(self, sel):
        return FakeLocator(self, sel)


assert asyncio.run(login_form_visible(FakePage(raises=True))) is True, "login check fails closed"
assert asyncio.run(login_form_visible(FakePage())) is False
asyncio.run(close_stale_modal(FakePage(modal_open=True)))  # closes via Escape: no error
# A pop-up that ignores Close and Escape failed every later check on that worker (76x in 30 min, laptop
# 14 Dec 16:30): reload the TN page, which always clears it, instead of failing forever.
_p = FakePage(modal_open=True, stuck=True)
asyncio.run(close_stale_modal(_p))
assert _p.reloads == 1 and not _p.modal_open, "stuck pop-up cleared by reloading TN"
try:
    asyncio.run(close_stale_modal(FakePage(modal_open=True, stuck=True, survives_reload=True)))
    raise AssertionError("stale #info1 must raise")
except RuntimeError:
    pass
import subprocess
r = subprocess.run([sys.executable, "-B", os.path.join(ROOT, "workers", "tn_check.py"), "12x", "99"], capture_output=True, text=True)
j = json.loads(r.stdout.strip()); assert "\n" not in r.stdout.strip() and j["ok"] is False and j["error"]
# Every name a worker function reads must exist: browser code never runs here, so a missing import
# (13 Dec: async_playwright) only showed up live as 138 failed TN checks.
import builtins, symtable
for _f in glob.glob(os.path.join(ROOT, "workers", "*.py")):
    _src = open(_f, encoding="utf-8").read()
    _mod = symtable.symtable(_src, _f, "exec")
    _defined = {s.get_name() for s in _mod.get_symbols() if s.is_assigned() or s.is_imported()} | set(dir(builtins))
    def _walk(t):
        for c in t.get_children():
            if c.get_type() == "function":
                local = {s.get_name() for s in c.get_symbols() if s.is_assigned() or s.is_imported() or s.is_parameter()}
                for s in c.get_symbols():
                    if s.is_global() and s.is_referenced() and s.get_name() not in _defined and s.get_name() not in local:
                        raise AssertionError(f"{os.path.basename(_f)}: {c.get_name()}() uses undefined name {s.get_name()!r}")
            _walk(c)
    _walk(_mod)
# A hung tab is invisible to Playwright but Chrome still lists it: opening yet another tab each check
# piled up to 27 TN tabs per worker on a 15-worker laptop (14 Dec). It must be reported as a frozen tab.
from tn_check import tn_page
class _Ctx:
    def __init__(self): self.pages, self.opened = [], 0
    async def new_page(self): self.opened += 1; return "new"
_c = _Ctx()
try:
    asyncio.run(tn_page(_c, lambda: 3)); raise AssertionError("hung TN tabs must not get a new tab")
except RuntimeError as e:
    assert "frozen tab" in str(e) and _c.opened == 0, e
assert asyncio.run(tn_page(_c, lambda: 0)) == "new" and _c.opened == 1, "no TN tab at all: open one"
# The server reads login_status.json while the login monitor replaces it; on Windows that replace is
# "Access is denied" and it crashed the login monitor on the laptop (14 Dec 14:35). It must ride it out.
import tempfile, pathlib, launch_login_browser as _llb
_d = pathlib.Path(tempfile.mkdtemp()); _llb.STATUS_FILE = _d / "login_status.json"
_llb.write_status(True, True)
with open(_llb.STATUS_FILE, encoding="utf-8"):
    _llb.write_status(False, True)  # target held open by a reader: must not raise
assert not list(_d.glob("*.tmp")), "temporary status file left behind"
_llb.write_status(False, False)
assert json.loads(_llb.STATUS_FILE.read_text(encoding="utf-8"))["apm"] is False
# Logged out means TN's page shows its login form; a Chrome the monitor cannot attach to is unknown (None),
# never "logged out" (frozen workers 6 and 7 were parked for a CAPTCHA on 14 Dec).
from launch_login_browser import worker_login_state
class _Conn:
    def __init__(self, ok, pages): self.ok, self.contexts = ok, [type("C", (), {"pages": pages})()] if pages is not None else []
    def is_connected(self): return self.ok
class _Pg:
    def __init__(self, url): self.url = url
async def _auth_yes(p, mode): return True
async def _auth_no(p, mode): return False
assert asyncio.run(worker_login_state(None, "stavlts", "tn", _auth_yes)) is None, "never attached: unknown"
assert asyncio.run(worker_login_state(_Conn(False, []), "stavlts", "tn", _auth_yes)) is None, "connection lost: unknown"
assert asyncio.run(worker_login_state(_Conn(True, [_Pg("https://stavlts.tn.gov.in/#")]), "stavlts", "tn", _auth_yes)) is True
assert asyncio.run(worker_login_state(_Conn(True, [_Pg("https://stavlts.tn.gov.in/#")]), "stavlts", "tn", _auth_no)) is False
assert asyncio.run(worker_login_state(_Conn(True, [_Pg("about:blank")]), "stavlts", "tn", _auth_yes)) is False, "no TN tab: not logged in"
print("PY OK")

# A helper must exit once the server that started it is gone (orphans froze worker tabs on restart).
import subprocess as _sp, time as _t
_W = os.path.join(ROOT, "workers")
_child = f"import sys,time; sys.path.insert(0, {_W!r}); import ia_config; ia_config.exit_with_parent(); time.sleep(60)"
_parent = _sp.Popen([sys.executable, "-c", f"import subprocess,sys,time; c=subprocess.Popen([sys.executable,'-c',{_child!r}]); print(c.pid,flush=True); time.sleep(60)"], stdout=_sp.PIPE, text=True)
_pid = _parent.stdout.readline().strip()
_t.sleep(2); _parent.kill(); _deadline = _t.monotonic() + 10
while _pid in _sp.run(["tasklist", "/FI", f"PID eq {_pid}"], capture_output=True, text=True).stdout:
    assert _t.monotonic() < _deadline, "orphaned helper did not exit"
    _t.sleep(0.5)
print("PY OK (orphan exit)")

# 16 Dec screenshots: TN keeps its menu on an expired session ("Session out in 0-9:0-4"), so the menu alone is not
# proof of a login; and "Read page error" leaves a page that is neither logged in nor the login form.
from tn_state import session_expired, session_dialog, page_state
assert session_expired("Session out in 0-9:0-4")
assert session_expired("Session out in 00:0-1")
assert not session_expired("Session out in 14:59")
assert not session_expired("Session out in 00:00")
assert not session_expired("VTU Tagging"), "timer missing: not proof of expiry"
assert session_dialog("Read page error Unauthorized") and session_dialog("Read page error")
assert not session_dialog("No Vehicle Details found") and not session_dialog(None)


class TnPage:
    """A TN tab: `login` = login form visible, `body` = its text. Loading it applies `after` (attribute changes)."""
    def __init__(self, body="", login=False, hangs=False, after=None, url="https://stavlts.tn.gov.in/#"):
        self.url, self.body, self.login, self.hangs, self.after, self.loads = url, body, login, hangs, after or {}, 0
        self.handlers = []

    def locator(self, sel):
        page = self

        class L:
            first = property(lambda s: s)
            async def count(s):
                if page.hangs: await asyncio.sleep(3600)
                return 1 if page.login and "captext" in sel else 0
            async def inner_text(s, **kw):
                if page.hangs: await asyncio.sleep(3600)
                return page.body
            async def is_visible(s): return "VTU Tagging" in sel and "VTU Tagging" in page.body
        return L()

    async def reload(self, **kw):
        self.loads += 1; self.__dict__.update(self.after)

    async def goto(self, url, **kw):
        self.loads += 1; self.__dict__.update(self.after)

    def on(self, event, handler): self.handlers.append(event)


MENU = "VTU Tagging\nSession out in 14:59"
EXPIRED = "VTU Tagging\nSession out in 0-9:0-4"
assert asyncio.run(page_state(TnPage(login=True))) == "login"
assert asyncio.run(page_state(TnPage(MENU))) == "in"
assert asyncio.run(page_state(TnPage(EXPIRED))) == "dead", "expired session still showing the menu"
assert asyncio.run(page_state(TnPage(""))) == "dead", "grey page after Read page error"
_s = _t.monotonic()
assert asyncio.run(page_state(TnPage(MENU, hangs=True), timeout=0.3)) == "unknown" and _t.monotonic() - _s < 3, "hung page is bounded"
print("PY OK (page state)")

# Keep-alive reloaded the login form every 4 minutes, wiping a half-typed CAPTCHA. It must leave that page alone.
from tn_keepalive import keep_warm, choose_page
def _warm(page): return asyncio.run(keep_warm(page, wait=0.5)), page.loads
assert _warm(TnPage(login=True)) == ("login", 0), "login form is never reloaded"
assert _warm(TnPage(MENU)) == ("in", 1), "a good session is reloaded to stay warm"
assert _warm(TnPage(EXPIRED, after={"body": MENU})) == ("in", 1), "dead page that recovers"
assert _warm(TnPage(EXPIRED, after={"body": "", "login": True})) == ("login", 1), "expired session reaches the login form"
assert _warm(TnPage("")) == ("dead", 1), "still dead"
_login, _in = TnPage(login=True), TnPage(MENU)
assert asyncio.run(choose_page([_login, _in])) is _in, "a logged-in tab wins"
assert asyncio.run(choose_page([TnPage(""), _login])) is _login, "never load over the operator's login form"

# A search on a refused session must never report the device as missing or inactive.
from tn_check import reload_unusable
for _after, _want in (({"body": "", "login": True}, (True, False)), ({"body": MENU}, (False, True))):
    _out = build_result("1")
    asyncio.run(reload_unusable(TnPage(EXPIRED, after=_after), _out))
    assert (_out["notAuthenticated"], bool(_out["error"])) == _want and not _out["ok"] and not _out["notFound"], _out
print("PY OK (dead page repair)")

# A tab opened by a reset was never auto-filled (the page list was built once, at attach), and the monitor quit
# whenever worker 1's Chrome closed (15 Dec 17:33, 17:59).
from launch_login_browser import current_tn_pages
_old, _new, _other = TnPage(MENU), TnPage(login=True), TnPage(url="about:blank")
_w1, _w2 = _Conn(False, [_old]), _Conn(True, [_old, _other])
assert current_tn_pages({9323: _w1, 9324: _w2}, "stavlts") == [_old], "worker 1 gone: the others still count"
_w2.contexts[0].pages.append(_new)
assert current_tn_pages({9323: _w1, 9324: _w2}, "stavlts") == [_old, _new], "a replaced tab is picked up"
assert asyncio.run(_llb.authenticated(TnPage(MENU), "tn")) is True
assert asyncio.run(_llb.authenticated(TnPage(EXPIRED), "tn")) is False, "expired session is not logged in"
print("PY OK (login monitor)")

# Workers 11-15 could never be relaunched: "invalid choice: '12'" (laptop, 15 Dec 17:31).
import worker_recovery as _wr
_calls = []
_wr.cdp_available = lambda slot: True
_wr.port_in_use = lambda slot: False
_wr.stop_slot = lambda slot: _calls.append(("stop", slot))
_wr.launch_slot = lambda slot, portal: _calls.append(("launch", slot))
assert _wr.parse_args(["--slot", "15", "--portal", "tn-suraksha"]).slot == 15
try:
    _wr.parse_args(["--slot", "16", "--portal", "tn-suraksha"]); raise AssertionError("slot 16 must be rejected")
except SystemExit:
    pass
assert _wr.recover_slot(12, "tn-suraksha") and _calls == [], "a Chrome that answers is left alone"
assert _wr.recover_slot(12, "tn-suraksha", force=True) and _calls == [("stop", 12), ("launch", 12)], "--force restarts a hung one"
print("PY OK (worker recovery)")

# Final review, 16 Dec. A page that could not be read in time is unknown, not dead: it may be a slow login form.
_h = TnPage(login=True, hangs=True)
import tn_state as _ts
_read = _ts.READ_TIMEOUT; _ts.READ_TIMEOUT = 0.3
assert asyncio.run(keep_warm(_h, wait=0.5)) == "unknown" and _h.loads == 0, "an unreadable page is never loaded over"
_out = build_result("1"); asyncio.run(reload_unusable(_h, _out))
assert _h.loads == 0 and _out["error"] and not _out["notAuthenticated"], _out
_ts.READ_TIMEOUT = _read
_f = TnPage(login=True); _out = build_result("1"); asyncio.run(reload_unusable(_f, _out))
assert _f.loads == 0 and _out["notAuthenticated"], "login form on screen: reported, never reloaded"
# An address with "login" but no form (a 502 page) has no CAPTCHA to type: load TN again instead of waiting forever.
_p502 = TnPage("502 Bad Gateway", url="https://stavlts.tn.gov.in/login", after={"body": MENU, "url": "https://stavlts.tn.gov.in/#"})
assert _warm(_p502) == ("in", 1), "login address without a form is repaired"
# TN down: the tab becomes chrome-error://. That is a page to load again, not a hung tab to restart Chrome for.
_err = TnPage("This site can't be reached", url="chrome-error://chromewebdata/")
assert asyncio.run(tn_page(type("C", (), {"pages": [_err]})(), lambda: 1)) is _err, "error page is a TN tab"
assert asyncio.run(page_state(_err)) == "dead"
print("PY OK (final review)")

# A Chrome that restarts loses TN's session cookie. The login monitor keeps each worker's cookies, encrypted for this
# Windows user, and puts them back once into a freshly launched Chrome.
import tn_session as _tns
_tns.FOLDER = pathlib.Path(tempfile.mkdtemp())
_cookie = {"name": "JSESSIONID", "value": "SECRET-SESSION", "domain": "stavlts.tn.gov.in", "path": "/", "expires": -1}


class _Jar:
    def __init__(self, cookies=()): self.jar, self.added = list(cookies), []
    async def cookies(self, *_): return self.jar
    async def add_cookies(self, c): self.added += c


_live = _Jar([_cookie])
asyncio.run(_tns.keep(_live, TnPage(MENU), 1, "in"))
_file = _tns.FOLDER / "session_1.dpapi"
assert _file.is_file() and b"SECRET-SESSION" not in _file.read_bytes(), "saved, and not readable on disk"
_saved = _file.read_bytes()
asyncio.run(_tns.keep(_Jar([dict(_cookie, value="LOGIN-PAGE")]), TnPage(login=True), 1, "login"))
assert _file.read_bytes() == _saved, "a logged-out page never overwrites a good session"
_fresh, _page = _Jar(), TnPage(login=True)
asyncio.run(_tns.keep(_fresh, _page, 1, "login"))
assert _fresh.added == [] and _page.loads == 0, "a Chrome we did not just launch is left alone (someone may be typing the CAPTCHA)"
_tns.launched(1)
asyncio.run(_tns.keep(_fresh, _page, 1, "unknown"))
assert _fresh.added == [], "a page still loading is waited for"
asyncio.run(_tns.keep(_fresh, _page, 1, "login"))
assert _fresh.added == [_cookie] and _page.loads == 1, "a fresh Chrome gets the session back and loads TN"
asyncio.run(_tns.keep(_fresh, _page, 1, "login"))
assert len(_fresh.added) == 1 and _page.loads == 1, "tried once only: TN may have ended the session"
print("PY OK (saved sessions)")

# Installed under C:\Program Files the whole --user-data-dir argument is quoted; the stop script then recognised no
# worker, so a hung Chrome was never restarted (25 failures for worker 6 on 25 Dec).
import subprocess as _sub2, stop_worker_browsers as _stop
for _root in (r"C:\Program Files\APM Inactive Automation", r"D:\APMIA"):
    _args = [r"C:\Program Files\Google\Chrome\Application\chrome.exe", "--remote-debugging-port=9328",
             "--user-data-dir=" + _root + r"\data\profiles\worker_6_visible", "https://stavlts.tn.gov.in/"]
    assert _stop.owned_worker_slot(_sub2.list2cmdline(_args), pathlib.Path(_root)) == 5, _root
    _quoted = _sub2.list2cmdline(_args[:2]) + ' --user-data-dir="' + _root + r'\data\profiles\worker_6_visible"'
    assert _stop.owned_worker_slot(_quoted, pathlib.Path(_root)) == 5, "value quoted on its own"
    assert _stop.owned_worker_slot(_sub2.list2cmdline(_args + ["--type=renderer"]), pathlib.Path(_root)) is None
assert _stop.owned_worker_slot(_sub2.list2cmdline(_args), pathlib.Path(r"C:\Somewhere Else")) is None, "not ours"
print("PY OK (stop a worker installed in a folder with spaces)")
