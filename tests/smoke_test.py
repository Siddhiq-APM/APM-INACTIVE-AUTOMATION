"""Offline smoke test: starts the built app on loopback 5198 with a fake APM on 5199. No TN, APM or network."""
import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
BASE = "http://127.0.0.1:5198"
HTTP = urllib.request.build_opener(urllib.request.ProxyHandler({}))
IMEIS = ["861329084271502", "861329084271503", "861329084271504"]
APM_DATA = {}  # imei -> response dict; the fake APM answers from this


class FakeApm(BaseHTTPRequestHandler):
    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))) or b"{}")
        data = json.dumps(APM_DATA.get(body.get("imei"), {"device": {}, "logs": []})).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def log_message(self, *args):
        pass


def call(path, body=None, method=None, headers=None, local=True):
    merged = {"X-APM-Request": "local"} if local else {}
    merged.update(headers or {})
    payload = None if body is None else json.dumps(body).encode()
    if payload is not None:
        merged["Content-Type"] = "application/json"
    request = urllib.request.Request(BASE + path, data=payload, method=method, headers=merged)
    try:
        response = HTTP.open(request, timeout=15)
    except urllib.error.HTTPError as error:
        response = error
    with response:
        text = response.read().decode()
        ctype = response.headers.get("Content-Type", "")
        return response.status, (json.loads(text) if "application/json" in ctype and text else text)


def check(label, condition, detail=""):
    if not condition:
        raise AssertionError(f"{label} {detail}")
    print("ok  ", label)


def main():
    fake = HTTPServer(("127.0.0.1", 5199), FakeApm)
    threading.Thread(target=fake.serve_forever, daemon=True).start()
    data_dir = Path(tempfile.mkdtemp(prefix="apmia-smoke-"))
    env = os.environ.copy()
    env.update({
        "ASPNETCORE_ENVIRONMENT": "Testing", "APM_IA_TEST_PORT": "5198",
        "Monitor__DataDirectory": str(data_dir), "Monitor__TnWorkerScript": "tests/fake_tn.py",
        "Monitor__RequireChromeWorkers": "false", "Monitor__ApmApiUrl": "http://127.0.0.1:5199/apm",
    })
    log = (data_dir / "server.log").open("w", encoding="utf-8")
    server = subprocess.Popen(["dotnet", str(ROOT / "bin" / "Release" / "net10.0" / "ApmIa.dll")],
                              cwd=ROOT, env=env, stdout=log, stderr=log)
    try:
        deadline = time.monotonic() + 30
        while True:
            if server.poll() is not None:
                raise RuntimeError("server exited: " + (data_dir / "server.log").read_text(errors="replace"))
            try:
                if call("/api/health")[0] == 200:
                    break
            except urllib.error.URLError:
                pass
            if time.monotonic() > deadline:
                raise RuntimeError("server did not start")
            time.sleep(0.3)

        code, body = call("/api/health")
        check("health ok", code == 200 and body["status"] == "ok", body)
        check("POST without X-APM-Request -> 403", call("/api/monitor/start", {}, "POST", local=False)[0] == 403)
        check("Host: evil -> 403", call("/api/health", headers={"Host": "evil"})[0] == 403)

        code, body = call("/api/devices/import", {"text": "\n".join(IMEIS)})
        check("import 3", code == 200 and body["imported"] == 3, (code, body))
        code, body = call("/api/devices/import", {"text": "\n".join(IMEIS)})
        check("re-import 0", code == 200 and body["imported"] == 0, (code, body))
        check("import invalid -> 400", call("/api/devices/import", {"text": "123"})[0] == 400)
        code, body = call("/api/devices")
        check("devices total 3", code == 200 and body["total"] == 3 and len(body["rows"]) == 3, body)
        check("devices filter", call("/api/devices?filter=tn-inactive")[1]["total"] == 0)
        check("devices q", call("/api/devices?q=" + IMEIS[0])[1]["total"] == 1)
        code, body = call("/api/devices/" + IMEIS[0])
        check("device detail", code == 200 and body["device"]["imei"] == IMEIS[0] and body["events"] == [], body)
        check("device detail bad imei -> 400", call("/api/devices/abc")[0] == 400)
        check("device detail unknown -> 404", call("/api/devices/861329084279999")[0] == 404)

        code, body = call("/api/status")
        check("status shape", code == 200 and body["running"] is False and body["counts"]["devices"] == 3
              and body["workers"]["configured"] == 10 and "alerts" in body and "settings" in body, body)

        check("settings reject 100h", call("/api/settings", {"TnCutoffHours": 100}, "POST")[0] == 400)
        code, body = call("/api/settings")
        check("settings get", code == 200 and body["tnCutoffHours"] == 2, body)
        body["apmIntervalSeconds"] = 1
        body["autoStart"] = False
        saved = call("/api/settings", body, "POST")
        check("settings save (Testing allows 1 s)", saved[0] == 200, saved)

        code, body = call("/api/monitor/start", {}, "POST")
        check("start", code == 200 and body["running"] is True, body)
        code, body = call("/api/monitor/stop", {}, "POST")
        check("stop", code == 200 and body["running"] is False, body)

        check("traversal day -> 400/404", call("/api/events/x?day=../../")[0] in (400, 404))
        check("traversal id -> 400/404", call("/api/events/..%2f..%2fstate.json?day=2026-12-12")[0] in (400, 404))
        check("unknown event -> 404", call("/api/events/" + "a" * 32 + "?day=2026-12-12")[0] == 404)
        code, body = call("/api/events")
        check("events empty", code == 200 and body == [], body)
        check("delete bad imei -> 400", call("/api/devices/abc", method="DELETE")[0] == 400)
        check("delete device", call("/api/devices/" + IMEIS[2], method="DELETE")[0] == 200
              and call("/api/devices")[1]["total"] == 2)

        check("credentials save", call("/api/credentials", {"portalId": "apmconnect", "username": "smoke", "password": "not-real"}, "POST")[0] == 200)
        check("credentials bad portal -> 400", call("/api/credentials", {"portalId": "x", "username": "a", "password": "b"}, "POST")[0] == 400)
        code, body = call("/api/credentials")
        check("credentials usernames only", code == 200 and body == {"apmconnect": "smoke"}, body)
        check("credentials stay in temp data", (data_dir / "credentials.dpapi").exists())

        old = data_dir / "events" / "2000-01-01.jsonl"
        old.parent.mkdir(exist_ok=True)
        old.write_text("{}\n")
        code, body = call("/api/storage")
        check("storage", code == 200 and body["bytes"] > 0 and body["oldestDay"] == "2000-01-01", body)
        check("cleanup <7 -> 400", call("/api/storage/cleanup", {"olderThanDays": 3}, "POST")[0] == 400)
        check("cleanup", call("/api/storage/cleanup", {"olderThanDays": 7}, "POST")[0] == 200 and not old.exists())
        check("cleanup keeps credentials", (data_dir / "credentials.dpapi").exists())

        code, _ = call("/api/app/exit", {}, "POST")
        check("exit", code == 200 and (data_dir / "exit-requested").exists())
        server.wait(timeout=20)
        print("SMOKE PASSED")
    finally:
        if server.poll() is None:
            subprocess.run(["taskkill", "/PID", str(server.pid), "/T", "/F"], check=False,
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            server.wait(timeout=10)
        log.close()
        fake.shutdown()
        shutil.rmtree(data_dir, ignore_errors=True)


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        print("SMOKE FAILED:", error)
        sys.exit(1)
