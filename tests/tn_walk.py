"""Fake of workers/tn_walk.py for the smoke test: JSON lines in, JSON lines out, as the real helper.
Devices and readings come from tests/.artifacts/fake_tn.json (the same table fake_tn.py answers from).
Every check is appended to tests/.artifacts/walk_log.txt. An IMEI listed in tests/.artifacts/fake_walk_die makes this helper
exit without answering, once, like a hung or killed helper. Never import this from a test."""
import json
import os
import sys
import time
from pathlib import Path

ART = Path(__file__).parent / ".artifacts"


def table():
    try:
        return json.loads((ART / "fake_tn.json").read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}


def log(text):
    with open(ART / "walk_log.txt", "a", encoding="utf-8") as f:
        f.write(text + "\n")


log("start " + sys.argv[1])
for line in sys.stdin:
    ask = json.loads(line)
    if "open" in ask:
        print(json.dumps({"page": int(ask["open"]), "pages": 1, "imeis": list(table())}), flush=True)
        continue
    imei = ask["check"]
    die = ART / "fake_walk_die"
    if die.exists() and imei in die.read_text(encoding="utf-8").split():
        die.unlink()
        log("died " + imei)
        os._exit(1)
    time.sleep(0.05)
    log("check " + imei)
    print(json.dumps(table().get(imei) or {"imei": imei, "ok": True, "notFound": True, "durationSeconds": 0.05}), flush=True)
