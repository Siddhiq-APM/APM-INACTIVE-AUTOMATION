"""Stop only Chrome browser processes owned by an exact APM-IA worker slot."""
import argparse
import json
import ntpath
import os
import re
import subprocess
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import ia_config

ROOT = Path(__file__).resolve().parents[1]
PID_FILE = ROOT / "data" / "profiles" / "unified_profile" / "worker_pids.json"
PORTS = ia_config.WORKER_PORTS


def owned_worker_slot(command: str, root: Path) -> int | None:
    """Return the zero-based slot only for a matching browser, profile and port."""
    if not re.match(r'^\s*(?:"[^"]*\\chrome\.exe"|\S*\\chrome\.exe)(?:\s|$)', command, re.I):
        return None
    if re.search(r'(?:^|\s)--type(?:=|\s)', command, re.I):
        return None
    port = re.search(r'(?:^|\s)--remote-debugging-port=(\d+)(?=\s|$)', command, re.I)
    # Windows quotes the whole argument when the folder has spaces ("--user-data-dir=C:\Program Files\..."), or only the value.
    profile = re.search(r'(?:^|\s)(?:"--user-data-dir=([^"]+)"|--user-data-dir=(?:"([^"]+)"|(\S+)))', command, re.I)
    if not port or not profile:
        return None
    try:
        slot = PORTS.index(int(port.group(1)))
    except ValueError:
        return None
    actual = ntpath.normcase(ntpath.normpath(next(g for g in profile.groups() if g)))
    parent = ntpath.normcase(ntpath.normpath(ntpath.join(str(root), "data", "profiles")))
    if ntpath.dirname(actual) != parent:
        return None
    name = ntpath.basename(actual)
    if not re.fullmatch(rf"worker_{slot + 1}_(?:visible|relogin_\d+)", name, re.I):
        return None
    return slot


def discover_workers() -> list[dict]:
    if os.name != "nt":
        return []
    script = ("Get-CimInstance Win32_Process -Filter \"Name = 'chrome.exe'\" | "
              "Select-Object ProcessId,CommandLine | ConvertTo-Json -Compress")
    result = subprocess.run(["powershell.exe", "-NoProfile", "-Command", script],
                            capture_output=True, text=True, check=True)
    if not result.stdout.strip():
        return []
    values = json.loads(result.stdout)
    return values if isinstance(values, list) else [values]


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--slot", type=int, choices=range(1, ia_config.MAX_WORKERS + 1), help="Stop this worker only (1–15)")
    args = parser.parse_args()
    wanted = None if args.slot is None else args.slot - 1
    try:
        processes = discover_workers()
    except Exception as error:
        raise SystemExit(f"Cannot safely identify worker processes: {error}")
    matches = [(int(p["ProcessId"]), owned_worker_slot(p.get("CommandLine") or "", ROOT)) for p in processes]
    matches = [(pid, slot) for pid, slot in matches if slot is not None and (wanted is None or slot == wanted)]
    stopped = []
    for pid, slot in matches:
        # Re-check current identity; neither a persisted PID nor a port alone
        # is authority to terminate another process.
        current = next((p for p in discover_workers() if int(p["ProcessId"]) == pid), None)
        if current is None or owned_worker_slot(current.get("CommandLine") or "", ROOT) != slot:
            print(f"Worker {slot + 1}: process identity changed; not stopped.", flush=True)
            continue
        result = subprocess.run(["taskkill", "/PID", str(pid), "/T", "/F"], capture_output=True, text=True)
        if result.returncode != 0:
            raise SystemExit(f"Could not stop worker {slot + 1}; Chrome process was not replaced.")
        stopped.append(pid)
    if PID_FILE.exists():
        try:
            ledger = json.loads(PID_FILE.read_text(encoding="utf-8"))
            PID_FILE.write_text(json.dumps([pid for pid in ledger if int(pid) not in stopped]), encoding="utf-8")
        except (OSError, ValueError, TypeError):
            pass
    print(f"Stopped {len(stopped)} owned Chrome worker browser(s).", flush=True)


if __name__ == "__main__":
    main()
