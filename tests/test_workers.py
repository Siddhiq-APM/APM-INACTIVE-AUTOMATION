import glob, os, sys
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, "workers"))
import ia_config
from tn_check import parse_last_seen, build_result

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
print("PY OK")
