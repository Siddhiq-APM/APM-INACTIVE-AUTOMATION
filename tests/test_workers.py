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
