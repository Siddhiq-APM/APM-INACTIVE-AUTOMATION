"""A server that stops answering (alive but hung) must be restarted by the supervisor.

Needs `dotnet build ApmIa.csproj -c Release` and port 5188 free. The hang is real: the server process is suspended.
"""
import ctypes, json, os, shutil, subprocess, sys, tempfile, time, urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent


def healthy():
    try:
        with urllib.request.urlopen("http://127.0.0.1:5188/api/health", timeout=2) as r:
            return r.status == 200
    except OSError:
        return False


def listener():
    out = subprocess.run(["netstat", "-ano", "-p", "tcp"], capture_output=True, text=True).stdout
    for line in out.splitlines():
        p = line.split()
        if len(p) == 5 and p[1] == "127.0.0.1:5188" and p[3] == "LISTENING":
            return int(p[4])
    return None


def wait(condition, seconds, label):
    end = time.monotonic() + seconds
    while not condition():
        if time.monotonic() > end:
            raise AssertionError(f"timeout ({seconds}s): {label}")
        time.sleep(0.5)


def main():
    assert listener() is None, "port 5188 is in use: close APM Inactive Automation first"
    tmp = Path(tempfile.mkdtemp(prefix="apmia-sup-"))
    shutil.copy(ROOT / "Start-Supervisor.ps1", tmp)
    shutil.copytree(ROOT / "bin" / "Release" / "net10.0", tmp / "bin" / "Release" / "net10.0")
    env = dict(os.environ, Monitor__RequireChromeWorkers="false", APM_IA_PROBE_SECONDS="2")
    sup = subprocess.Popen(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                            str(tmp / "Start-Supervisor.ps1"), "-NoBrowser"],
                           env=env, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL)
    try:
        wait(healthy, 60, "first start")
        first = listener()
        handle = ctypes.windll.kernel32.OpenProcess(0x0800, False, first)  # PROCESS_SUSPEND_RESUME
        assert handle and ctypes.windll.ntdll.NtSuspendProcess(handle) == 0, "could not freeze the server"
        ctypes.windll.kernel32.CloseHandle(handle)
        assert not healthy(), "frozen server still answers"
        wait(lambda: healthy() and listener() != first, 90, "hung server was not replaced")
        issues = "".join(p.read_text(encoding="utf-8") for p in (tmp / "data" / "logs" / "issues").glob("*.jsonl"))
        assert any("stopped answering" in json.loads(l)["message"] for l in issues.splitlines()), "no issue recorded"
        print("SUPERVISOR TEST OK")
    finally:
        sup.kill()
        sup.wait()
        for pid in [listener()]:
            if pid:
                subprocess.run(["taskkill", "/F", "/PID", str(pid)], capture_output=True)
        time.sleep(1)
        shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
