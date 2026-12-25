"""Recover one APM-IA Chrome worker, never the entire worker set."""
import argparse
import json
import socket
import subprocess
import sys
import urllib.request
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import ia_config

ROOT = Path(__file__).resolve().parents[1]
PORTS = ia_config.WORKER_PORTS
PORTALS = ("tn-suraksha",)


def cdp_available(slot: int) -> bool:
    try:
        with urllib.request.urlopen(f"http://127.0.0.1:{PORTS[slot-1]}/json/version", timeout=2) as response:
            value = json.load(response)
            return bool(value.get("Browser") and value.get("webSocketDebuggerUrl"))
    except Exception:
        return False


def port_in_use(slot: int) -> bool:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.settimeout(1)
        return sock.connect_ex(("127.0.0.1", PORTS[slot-1])) == 0


def stop_slot(slot: int) -> None:
    subprocess.run([sys.executable, str(ROOT / "workers" / "stop_worker_browsers.py"), "--slot", str(slot)], check=True, timeout=30)


def launch_slot(slot: int, portal: str) -> None:
    subprocess.run([sys.executable, str(ROOT / "workers" / "launch_worker_browsers.py"), "--slot", str(slot), "--portal", portal], check=True, timeout=40)


def recover_slot(slot: int, portal: str, force: bool = False) -> bool:
    if slot not in range(1, ia_config.MAX_WORKERS + 1) or portal not in PORTALS:
        raise ValueError("Invalid worker slot or portal")
    if not force and cdp_available(slot):
        return True
    stop_slot(slot)
    if port_in_use(slot):
        # stderr: the server records it with the failed recovery.
        print(f"Worker {slot}: port {PORTS[slot-1]} is still in use by a process that is not this worker's Chrome; not replaced.", file=sys.stderr, flush=True)
        return False
    launch_slot(slot, portal)
    return cdp_available(slot)


def parse_args(argv=None):
    parser = argparse.ArgumentParser()
    parser.add_argument("--slot", type=int, choices=range(1, ia_config.MAX_WORKERS + 1), required=True)
    parser.add_argument("--portal", choices=PORTALS, required=True)
    parser.add_argument("--force", action="store_true", help="Restart Chrome even if its port answers (its tabs are hung)")
    return parser.parse_args(argv)


if __name__ == "__main__":
    args = parse_args()
    raise SystemExit(0 if recover_slot(args.slot, args.portal, args.force) else 1)
