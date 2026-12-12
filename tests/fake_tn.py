"""Fake TN worker for the smoke test: fake_tn.py <imei> <slot> prints one TnRaw JSON line from tests/.artifacts/fake_tn.json."""
import json
import sys
from pathlib import Path

imei = sys.argv[1]
try:
    table = json.loads((Path(__file__).parent / ".artifacts" / "fake_tn.json").read_text(encoding="utf-8"))
except (OSError, ValueError):
    table = {}
print(json.dumps(table.get(imei) or {"imei": imei, "ok": True, "notFound": True}))
