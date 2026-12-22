"""Fake of workers/tn_list.py for the smoke test: tn_list.py <slot> vehicles prints one TnTable JSON line from
tests/.artifacts/fake_tn_list.json (a list of rows). Never import this from a test: it shadows the real helper."""
import json
import sys
from pathlib import Path

try:
    rows = json.loads((Path(__file__).parent / ".artifacts" / "fake_tn_list.json").read_text(encoding="utf-8"))
except (OSError, ValueError):
    print(json.dumps({"ok": False, "notAuthenticated": False, "error": "no fake list", "total": 0, "refreshedText": None, "rows": []}))
    sys.exit(0)
print(json.dumps({"ok": True, "notAuthenticated": False, "error": None, "total": len(rows), "refreshedText": None, "rows": rows}))
