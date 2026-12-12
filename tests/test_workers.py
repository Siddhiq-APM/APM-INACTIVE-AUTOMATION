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
assert ia_config.WORKER_PORTS[0] == 9323 and ia_config.WORKER_PORTS[9] == 9332
for f in glob.glob(os.path.join(ROOT, "workers", "*.py")):
    s = open(f, encoding="utf-8").read()
    assert "9225" not in s and "APM_DIMS_" not in s and "APM-DIMS" not in s, f
    assert not any(str(p) in s for p in range(9223, 9233)), f
info = "Speed: 0\nDate & Time : 12-12-26 11:00:00\n"
assert resolve_popup(info, "No vehicle details") is None
assert parse_last_seen(info) == "12-12-26 11:00:00"
assert resolve_popup("", "No vehicle details") == "No vehicle details"
assert resolve_popup("  ", None) is None
import subprocess
r = subprocess.run([sys.executable, "-B", os.path.join(ROOT, "workers", "tn_check.py"), "12x", "99"], capture_output=True, text=True)
j = json.loads(r.stdout.strip()); assert "\n" not in r.stdout.strip() and j["ok"] is False and j["error"]
print("PY OK")
