"""Launch isolated Chrome/CDP worker sessions for the TN portal.

APM Connect is API-only and must not be opened in worker browsers.
"""
import argparse
import os
import json
import subprocess
import socket
import time
import urllib.request
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import ia_config
import tn_session

ROOT = Path(__file__).resolve().parents[1]
PROFILES = ROOT / "data" / "profiles"
PID_FILE = PROFILES / "unified_profile" / "worker_pids.json"
WORKER_NO_SANDBOX = os.environ.get(ia_config.ENV_PREFIX + "WORKER_NO_SANDBOX", "").strip() == "1"
WORKER_RUNTIME_FLAGS = [
    "--disable-gpu", "--disable-gpu-compositing", "--disable-gpu-sandbox",
    "--in-process-gpu", "--use-gl=disabled", "--disable-software-rasterizer",
    "--disable-features=Vulkan,WebGPU",
]
if WORKER_NO_SANDBOX:
    WORKER_RUNTIME_FLAGS.append("--no-sandbox")

def remember_worker_pid(pid: int) -> None:
    PID_FILE.parent.mkdir(parents=True, exist_ok=True)
    try:
        current = json.loads(PID_FILE.read_text(encoding="utf-8")) if PID_FILE.exists() else []
    except Exception:
        current = []
    values = sorted({int(x) for x in current} | {int(pid)})
    PID_FILE.write_text(json.dumps(values), encoding="utf-8")

def chrome_path() -> str:
    candidates = [
        Path(os.environ.get("PROGRAMFILES", r"C:\Program Files")) / "Google/Chrome/Application/chrome.exe",
        Path(os.environ.get("PROGRAMFILES(X86)", r"C:\Program Files (x86)")) / "Google/Chrome/Application/chrome.exe",
        Path(os.environ.get("LOCALAPPDATA", "")) / "Google/Chrome/Application/chrome.exe",
    ]
    for path in candidates:
        if path.is_file():
            return str(path)
    raise RuntimeError("Google Chrome was not found.")

def available(port: int) -> bool:
    try:
        with urllib.request.urlopen(f"http://127.0.0.1:{port}/json/version", timeout=1):
            return True
    except Exception:
        return False

ALL_WORKER_PORTS = ia_config.WORKER_PORTS
PORTAL_URLS = {
    "tn-suraksha": f"https://{ia_config.TN_HOST}/",
}


def launch_worker(slot: int, portal: str) -> None:
    exe = chrome_path()
    port = ALL_WORKER_PORTS[slot]
    profile = PROFILES / f"worker_{slot + 1}_visible"
    profile.mkdir(parents=True, exist_ok=True)
    if available(port):
        print(f"Worker {slot + 1} already running on CDP {port}", flush=True)
        return
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.settimeout(1)
        if sock.connect_ex(("127.0.0.1", port)) == 0:
            raise RuntimeError(f"Worker {slot + 1} port {port} is already occupied by an unverified process.")
    # This host denies Chrome's GPU and renderer child processes access
    # (0xC0000022). The optional no-sandbox flag (env opt-in) applies only
    # to these dedicated portal workers.
    args = [exe, f"--remote-debugging-port={port}", "--remote-debugging-address=127.0.0.1",
            "--remote-allow-origins=*", f"--user-data-dir={profile}", *WORKER_RUNTIME_FLAGS,
            "--no-first-run", "--no-default-browser-check", "--new-window", "--start-maximized",
            PORTAL_URLS[portal]]
    flags = getattr(subprocess, "CREATE_NEW_CONSOLE", 0)
    process = subprocess.Popen(args, close_fds=True, creationflags=flags)
    remember_worker_pid(process.pid)
    tn_session.launched(slot + 1)
    deadline = time.monotonic() + 20
    while time.monotonic() < deadline and not available(port):
        time.sleep(0.25)
    if not available(port):
        raise RuntimeError(f"Chrome worker {slot + 1} did not expose CDP port {port}.")
    print(f"Worker {slot + 1} opened in Google Chrome on CDP {port} using {profile}", flush=True)


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--slot", type=int, choices=range(1, ia_config.MAX_WORKERS + 1), help="Launch only this worker")
    parser.add_argument("--portal", choices=PORTAL_URLS, default="tn-suraksha")
    args = parser.parse_args()
    count = max(1, min(len(ALL_WORKER_PORTS), int(os.environ.get(ia_config.ENV_PREFIX + "PORTAL_WORKERS", "10") or 10)))
    slots = [args.slot - 1] if args.slot else range(count)
    for slot in slots:
        launch_worker(slot, args.portal)


if __name__ == "__main__":
    main()
