"""Offline smoke test: starts the built app on loopback 5198 with a fake APM on 5199 and fake TN workers.
No TN, APM or network. Flags: --keep (keep temp data dir), --hold (leave server up after pass until Ctrl+C)."""
import io
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import secrets
import urllib.error
import urllib.request
import zipfile
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
BASE = "http://127.0.0.1:5198"
HTTP = urllib.request.build_opener(urllib.request.ProxyHandler({}))
IMEIS = ["861329084271502", "861329084271503", "861329084271504"]
A = IMEIS[0]
APM_DATA = {}  # imei -> response dict; the fake APM answers from this
APM_DETAILS = []  # IMEIs asked for with their full details
APM_BAD = set()
APM_BATCHES = []  # how many IMEIs each APM request carried
TN_TABLE = ROOT / "tests" / ".artifacts" / "fake_tn.json"  # fake_tn.py reads this
IST = timezone(timedelta(hours=5, minutes=30))


APM_COMMANDS = []


class FakeApm(BaseHTTPRequestHandler):
    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))) or b"{}")
        if self.path == "/cmd":  # SendDeviceCommand: record the request, answer like APM
            APM_COMMANDS.append(body)
            data = json.dumps({"success": True, "message": "Command sent.", "response": "Latitude -  11.407184 ,Longitude - 76.710976", "rawResponse": "Latitude -  11.407184\r\nLongitude - 76.710976"}).encode()
            self.send_response(200); self.send_header("Content-Type", "application/json"); self.send_header("Content-Length", str(len(data))); self.end_headers(); self.wfile.write(data)
            return
        # The 17 Dec layout: one entry per asked IMEI.
        asked = body.get("imeis") or [body.get("imei")]
        APM_BATCHES.append(len(asked))
        if body.get("isFirmwareNeeded"):
            APM_DETAILS.extend(asked)
        if APM_BAD & set(asked):  # an IMEI the server chokes on fails its whole request
            self.send_error(500)
            return
        data = json.dumps({"success": True, "count": len(asked), "devices": [
            {"imei": i, "found": True, **APM_DATA.get(i, {"device": {}, "logs": []})} for i in reversed(asked)]}).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def log_message(self, *args):
        pass


ADMIN_PASSWORD = "Smoke-" + secrets.token_urlsafe(12)   # one-off, lives only in this process and the test server's environment
SESSION = {"cookie": None}


def call(path, body=None, method=None, headers=None, local=True, session=True):
    merged = {"X-APM-Request": "local"} if local else {}
    if session and SESSION["cookie"]:
        merged["Cookie"] = "apm_session=" + SESSION["cookie"]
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
        if path == "/api/auth/login" and response.status == 200:
            for h in response.headers.get_all("Set-Cookie") or []:
                if h.startswith("apm_session="):
                    SESSION["cookie"] = h.split(";")[0].split("=", 1)[1]
                    SESSION["flags"] = h.lower()
        return response.status, (json.loads(text) if "application/json" in ctype and text else text)


def fetch_bytes(path):
    return HTTP.open(urllib.request.Request(BASE + path, headers={"Cookie": "apm_session=" + SESSION["cookie"]}), timeout=15).read()


def check(label, condition, detail=""):
    if not condition:
        raise AssertionError(f"{label} {detail}")
    print("ok  ", label)


def iso(t):
    return t.astimezone(IST).strftime("%Y-%m-%dT%H:%M:%SZ")  # APM writes India wall-clock digits


def pvt(imei, when, power="1"):
    f = [""] * 29
    f[0:11] = ["$PVT", "ABC", "V1.0", "NR", "1", "L", imei, "TN01AB1234", "1", when.strftime("%d%m%Y"), when.strftime("%H%M%S")]
    f[11:22] = ["12.9716", "N", "77.5946", "E", "0.0", "90", "9", "900", "1.2", "0.9", "Airtel"]
    f[22:29] = ["1", power, "12.4", "4.1", "0", "C", "25"]
    return ",".join(f) + "*"


def apm_fresh(imei):
    t = iso(datetime.now(timezone.utc) - timedelta(minutes=5))
    APM_DATA[imei] = {"device": {"lastData": t}, "logs": [{"logAt": t, "data": "$HBT"}]}


def apm_live(imei, volts, minutes_ago):
    """Only the live values change; the log has no power packet, as on many real devices."""
    t = iso(datetime.now(timezone.utc) - timedelta(minutes=minutes_ago))
    APM_DATA[imei]["item1"] = {"deviceTime": t, "mainPowerStatus": volts, "internalBatteryVoltage": 4.1,
                               "gsmSignalStrength": 20, "isGPSFixed": True, "noOfSatellites": 0}


def apm_dead(imei):
    now = datetime.now(timezone.utc)
    then = now - timedelta(hours=3, minutes=1)
    APM_DATA[imei] = {"device": {"lastData": iso(now - timedelta(hours=3))},
                      "logs": [{"logAt": iso(then), "data": pvt(imei, then, power="0")}]}


def tn_set(imei, popup=None):
    try:
        table = json.loads(TN_TABLE.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        table = {}
    seen = None if popup else datetime.now(IST).strftime("%d-%m-%y %H:%M:%S")
    table[imei] = {"imei": imei, "ok": True, "notAuthenticated": False, "notFound": False, "popup": popup,
                   "lastSeenText": seen, "telemetryText": None, "alertsText": None, "error": None, "durationSeconds": 0.1}
    TN_TABLE.parent.mkdir(exist_ok=True)
    tmp = TN_TABLE.with_suffix(".tmp")
    tmp.write_text(json.dumps(table), encoding="utf-8")
    os.replace(tmp, TN_TABLE)  # atomic: a worker never reads a half-written table


def wait_for(label, fn, timeout=60):
    start = time.monotonic()
    while True:
        value = fn()
        if value:
            print(f"ok   {label} ({time.monotonic() - start:.0f}s)")
            return value
        if time.monotonic() - start > timeout:
            raise AssertionError(f"timeout ({timeout}s): {label}")
        time.sleep(1)


def events(imei, server, direction):
    return [e for e in call("/api/events")[1] if e["imei"] == imei and e["server"] == server and e["direction"] == direction]


def readings_size(data_dir):
    return sum(f.stat().st_size for f in (data_dir / "readings").glob("*.jsonl"))


def launch(data_dir, log):
    env = os.environ.copy()
    env.update({
        "ASPNETCORE_ENVIRONMENT": "Testing", "APM_IA_TEST_PORT": "5198",
        "Monitor__DataDirectory": str(data_dir), "Monitor__TnWorkerScript": "tests/fake_tn.py",
        "APM_IA_TEST_ADMIN_PASSWORD": ADMIN_PASSWORD, "Monitor__RequireChromeWorkers": "false", "Monitor__ApmApiUrl": "http://127.0.0.1:5199/apm", "APM_IA_FAKE_VOICE": "1", "Monitor__CommandApiUrl": "http://127.0.0.1:5199/cmd",
    })
    server = subprocess.Popen(["dotnet", str(ROOT / "bin" / "Release" / "net10.0" / "ApmIa.dll")],
                              cwd=ROOT, env=env, stdout=log, stderr=log)
    deadline = time.monotonic() + 30
    while True:
        if server.poll() is not None:
            raise RuntimeError("server exited: " + (data_dir / "server.log").read_text(errors="replace"))
        try:
            if call("/api/health")[0] == 200:
                login = call("/api/auth/login", {"username": "test-admin", "password": ADMIN_PASSWORD}, session=False)
                if login[0] != 200:
                    raise RuntimeError("smoke login failed: HTTP %s" % login[0])
                return server
        except urllib.error.URLError:
            pass
        if time.monotonic() > deadline:
            server.kill()
            raise RuntimeError("server did not start")
        time.sleep(0.3)


def scenario(data_dir, restart):
    day = datetime.now(IST).strftime("%Y-%m-%d")
    settings = call("/api/settings")[1]
    settings.update(apmIntervalSeconds=2, tnMinRecheckSeconds=2, confirmDelaySeconds=1, autoStart=False, catFlapCount=2)  # two drops (one per server) make the test device flap
    check("scenario settings", call("/api/settings", settings, "POST")[0] == 200)
    check("re-import deleted device", call("/api/devices/import", {"text": IMEIS[2]})[1]["imported"] == 1)
    for imei in IMEIS:
        tn_set(imei)
        apm_fresh(imei)
    check("start", call("/api/monitor/start", {}, "POST")[1]["running"] is True)
    wait_for("3 devices TN Active", lambda: call("/api/status")[1]["counts"]["tnActive"] == 3)
    # Unknown -> first reading is a baseline, not a transition: APM must be baselined Active before it flips.
    wait_for("3 devices APM Active", lambda: call("/api/status")[1]["counts"]["apmActive"] == 3)

    code, found = call("/api/followup/lookup/" + A[-7:])
    check("overall search by the last digits finds one device with details", code == 200 and found["count"] == 1 and found["device"]["imei"] == A and found["device"]["tn"]["status"] == "Active")
    check("overall search says nothing for an unknown IMEI", call("/api/followup/lookup/999999999999999")[1]["count"] == 0)
    check("several IMEIs in one APM request", max(APM_BATCHES) == 3, APM_BATCHES[:10])
    # Devices whose logs hold no readable position packet are named in the issue log, with what APM returned and never the packets.
    wait_for("issue log says what APM returned", lambda: any("no readable position packet" in i["message"] and "HBT x1" in (i.get("detail") or "")
                                                        for i in call("/api/issues")[1]), 40)
    b = IMEIS[1]
    volts = lambda: (call("/api/devices/" + b)[1]["info"] or {}).get("mainVolts")
    apm_live(b, 12.7, 3)
    wait_for("live power shown", lambda: volts() == 12.7)
    apm_live(b, 26.4, 2)  # a minute newer: the old code waited for a log packet 10+ minutes newer
    wait_for("live power updates on the next check", lambda: volts() == 26.4)
    full = call(f"/api/devices/{b}/apm")[1]
    check("full APM details saved on the first check", full["device"]["imei"] == b and full["at"], full)
    check("details asked for once, not on every check", APM_DETAILS.count(b) == 1, APM_DETAILS)
    APM_DATA[b]["device"]["plateNo"] = "TN00XX0000"
    full = call(f"/api/devices/{b}/apm/refresh", {}, "POST")[1]
    check("Refresh from APM reads them again", full["device"]["device"]["plateNo"] == "TN00XX0000", full)
    check("details of an unknown device -> 404", call("/api/devices/861329084279999/apm")[0] == 404)
    APM_BAD.add(IMEIS[2])
    apm_live(b, 24.1, 1)
    wait_for("one bad IMEI does not block the others in its request", lambda: volts() == 24.1, 120)
    APM_BAD.clear()

    apm_dead(A)
    tn_set(A, popup="No Data Received")
    wait_for("A/Apm/Inactive event", lambda: events(A, "Apm", "Inactive"))
    evs = wait_for("A/Tn/Inactive event", lambda: events(A, "Tn", "Inactive"))
    check("exactly one A/Tn/Inactive", len(evs) == 1, evs)
    check("reason main power", evs[0]["primaryReason"] == "Main power disconnected", evs[0]["primaryReason"])
    check("evidence file on disk", evs[0]["evidenceFile"] and (data_dir / evs[0]["evidenceFile"]).is_file(), evs[0])
    check("evidence via API", call(f"/api/events/{evs[0]['id']}?day={day}")[0] == 200)
    check("one A/Apm/Inactive", len(events(A, "Apm", "Inactive")) == 1)

    tn_set(A)
    apm_fresh(A)
    wait_for("A/Tn/Active event", lambda: events(A, "Tn", "Active"))
    wait_for("A/Apm/Active event", lambda: events(A, "Apm", "Active"))

    # follow-up end to end: a support user takes a flapping (A2) device, checks it now, works the checklist, writes a note and closes it live
    admin_cookie = SESSION["cookie"]

    def new_user(name, role):
        SESSION["cookie"] = admin_cookie
        made = call("/api/users", {"username": name, "displayName": name, "role": role})[1]
        SESSION["cookie"] = None
        call("/api/auth/login", {"username": name, "password": made["oneTimePassword"]})
        call("/api/auth/password", {"current": made["oneTimePassword"], "next": "Smoke-" + name + "-Pass-91"}, "POST")
        cookie = SESSION["cookie"]; SESSION["cookie"] = admin_cookie
        return cookie
    sup2, sup3, lead = new_user("smoke-sup2", "Support"), new_user("smoke-sup3", "Support"), new_user("smoke-lead", "Lead")
    SESSION["cookie"] = sup2
    wait_for("a A2 device is waiting in the pool", lambda: next((p for p in call("/api/followup/pool")[1] if p["code"] == "A2" and p["free"] >= 1), None), 240)
    code, claim = call("/api/followup/claim", {"category": "A2", "count": 1}, "POST")
    check("support takes one A2 device", code == 200 and claim["count"] == 1, (code, claim))
    dev = claim["imeis"][0]
    code, opened = call(f"/api/followup/{dev}/open", {}, "POST")
    check("support opens its follow-up", code == 200 and opened["category"] == "A2", (code, opened))
    SESSION["cookie"] = sup3
    check("another support user cannot open it (403)", call(f"/api/followup/{dev}/open", {}, "POST")[0] == 403)
    check("but may look at its data", call(f"/api/followup/device/{dev}")[0] == 200 and call(f"/api/followup/contact/{dev}")[0] == 200)
    code, got = call("/api/followup/claim-imeis", {"imeis": [dev, "999999999999999"]}, "POST")
    check("take by IMEI refuses a held and an unknown device", code == 200 and got["taken"] == [] and len(got["refused"]) == 2, (code, got))
    code, team = call("/api/followup/team")
    check("team page data carries progress and closed-by-status lists", code == 200 and team["progress"] == [] and call("/api/followup/performance")[1]["byStatus"] == [], team)
    code, shut = call("/api/followup/closed")
    check("closed-by-me list answers", code == 200 and shut == [], (code, shut))
    SESSION["cookie"] = sup2
    view = call(f"/api/followup/{dev}")[1]
    code, dd = call(f"/api/followup/device/{dev}")
    check("support reads the data of a held device", code == 200 and dd["deviceType"] in ("Neoway", "Quicktel") and "firmwareOlder" in dd, (code, dd))
    code, rw = call(f"/api/followup/device/{dev}/raw?minutes=120")
    check("support reads raw packets of a held device", code == 200 and isinstance(rw["packets"], list), (code, rw))
    mine_rows = call("/api/followup/mine")[1]
    check("My work rows carry the note summary", mine_rows and mine_rows[0]["notes"] == 0 and mine_rows[0]["outcome"] is None, mine_rows)
    check("My work rows carry the device data", mine_rows and "mainVolts" in mine_rows[0]["data"], mine_rows)
    # ---- commands: the list, one send, a bulk of two ----
    SESSION["cookie"] = lead
    code, made = call("/api/followup/commands", {"label": "Smoke read", "text": "SMOKEREAD", "who": 0, "takesFile": False, "active": True}, "POST")
    check("a lead saves a command", code == 200 and made["id"] > 0, (code, made))
    code, bad = call("/api/followup/commands", {"label": "Spaced", "text": "SMOKE READ", "who": 0, "takesFile": False, "active": True}, "POST")
    check("a command with an ordinary space is saved", code == 200, (code, bad))
    code, bad = call("/api/followup/commands", {"label": "Tabbed", "text": "SMOKE\tREAD", "who": 0, "takesFile": False, "active": True}, "POST")
    check("a command with a tab is refused (400)", code == 400, (code, bad))
    SESSION["cookie"] = sup3
    code, sl = call("/api/followup/commands")
    check("support sees the label but never the command text", code == 200 and any(c["label"] == "Smoke read" for c in sl) and "SMOKEREAD" not in json.dumps(sl), (code, sl))
    check("support cannot read the full list or save one (403)", call("/api/followup/commands/all")[0] == 403 and call("/api/followup/commands", {"label": "x", "text": "X"}, "POST")[0] == 403)
    check("support cannot send to a device it does not hold", call("/api/followup/command/send", {"imei": b, "commandId": made["id"]}, "POST")[0] == 400)
    SESSION["cookie"] = lead
    code, one = call("/api/followup/command/send", {"imei": b, "commandId": made["id"]}, "POST")
    sent_one = APM_COMMANDS[-1] if APM_COMMANDS else {}
    check("a lead sends one command", code == 200 and one["sent"] is True and sent_one.get("command") == "SMOKEREAD" and sent_one.get("imei") == b, (code, one, sent_one))
    check("the device answer is shown with APM's message", "Command sent." in one["message"] and "Latitude - 11.407184" in " ".join(one["message"].split()), one)
    check("the APM login went to APM, not to the browser", sent_one.get("username") == "smoke" and sent_one.get("password") == "not-real" and "not-real" not in json.dumps(one), one)
    code, pv = call("/api/followup/command/preview", {"commandId": made["id"], "text": f"{IMEIS[0]}\n{b}\n12345"}, "POST")
    check("preview names who will get it and what was not an IMEI", code == 200 and [r["willSend"] for r in pv["rows"]] == [True, False] and pv["bad"] == ["12345"], (code, pv))
    code, bat = call("/api/followup/command/batch", {"commandId": made["id"], "text": f"{IMEIS[0]}", "confirmCount": 2}, "POST")
    check("a wrong confirm number is refused (400)", code == 400, (code, bat))
    code, bat = call("/api/followup/command/batch", {"commandId": made["id"], "imeis": [IMEIS[0]], "confirmCount": 1}, "POST")
    check("a batch starts", code == 200 and bat["id"] > 0, (code, bat))
    wait_for("the batch finishes", lambda: call(f"/api/followup/command/batch/{bat['id']}")[1]["state"] == "done", 30)
    check("the batch sent to the device once", [c["imei"] for c in APM_COMMANDS].count(IMEIS[0]) == 1, APM_COMMANDS)
    SESSION["cookie"] = sup2
    check("follow-up shows A2 steps at 0 percent", view["open"]["category"] == "A2" and view["percent"] == 0 and len(view["steps"]) >= 3, view)
    code, refused = call(f"/api/followup/{view['open']['id']}/close", {"finalStatus": "Solved \u2013 Device Live"}, "POST")
    check("closing as live without a fresh check is refused (400)", code == 400, (code, refused))
    check_id = call(f"/api/followup/{dev}/check", {}, "POST")[1]["checkId"]
    result = wait_for("fresh check finishes", lambda: call(f"/api/followup/check/{check_id}")[1].get("result"), 90)
    check("fresh check: TN and APM both live", result["tn"] == "Active" and result["apm"] == "Active", result)
    check("fresh check again within a minute is refused (400)", call(f"/api/followup/{dev}/check", {}, "POST")[0] == 400)
    check("the team page lists it as in progress", [p["imei"] for p in call("/api/followup/team")[1]["progress"]] == [dev])
    first = view["steps"][0]["code"]
    check("tick a step", call(f"/api/followup/{view['open']['id']}/tick", {"step": first, "done": True}, "POST")[0] == 200)
    view = call(f"/api/followup/{dev}")[1]
    check("percent moves after a tick", view["percent"] > 0, view["percent"])
    code, _ = call(f"/api/followup/{view['open']['id']}/entry", {"callOutcome": "C1", "customerSaid": "V3", "tomorrowCategory": "B1", "remarks": "spoke to dealer"}, "POST")
    ents = call(f"/api/followup/{dev}")[1]["entries"]
    cmd_notes = [e for e in ents if (e["remarks"] or "").startswith("Command sent: Smoke read to ")]
    check("save a note", code == 200 and len(ents) - len(cmd_notes) == 1, (code, len(ents)))
    check("the tomorrow category is saved with the note", any(e.get("tomorrowCategory") == "B1" for e in ents), ents[-1:])
    check("an invalid tomorrow category is refused (400)", call(f"/api/followup/{view['open']['id']}/entry", {"tomorrowCategory": "Q9"}, "POST")[0] == 400)
    trk = call("/api/followup/tracker?outcome=C1&size=200")
    check("the tracker filters by the call outcome of the latest note", trk[0] == 200 and dev in [r["imei"] for r in trk[1]["rows"]] and all(r.get("outcome") == "C1" for r in trk[1]["rows"]), trk[0])
    check("the tracker filters by action bucket without error", call("/api/followup/tracker?bucket=SMS%20Commands&dealer=x&said=V3")[0] == 200)
    check("a command sent to a device with an open follow-up is noted there", bool(cmd_notes) == (dev in (b, IMEIS[0])) and all("SMOKEREAD" not in e["remarks"] for e in cmd_notes), cmd_notes)
    # ---- voice note: record, upload in parts, text back, saved with the note ----
    import base64
    code, vb = call("/api/followup/voice", {"imei": dev, "lang": "ta"}, "POST")
    check("support starts a voice note on a held device", code == 200 and vb["id"], (code, vb))
    check("a 5 KB part is accepted", call(f"/api/followup/voice/{vb['id']}/chunk", {"index": 0, "data": base64.b64encode(b"\x1a\x45\xdf\xa3" + b"A" * 5116).decode()}, "POST")[0] == 200)
    check("a part out of order is refused (400)", call(f"/api/followup/voice/{vb['id']}/chunk", {"index": 5, "data": base64.b64encode(b"A").decode()}, "POST")[0] == 400)
    code, vs = call(f"/api/followup/voice/{vb['id']}/finish", {"count": 1}, "POST")
    wait_for("the voice note is written down", lambda: call(f"/api/followup/voice/{vb['id']}")[1]["state"] == "done", 20)
    vs = call(f"/api/followup/voice/{vb['id']}")[1]
    check("the English and original text come back", vs["english"].startswith("Customer says") and "(ta)" in vs["original"], vs)
    code, _ = call(f"/api/followup/{view['open']['id']}/entry", {"remarks": vs["english"], "voiceEn": vs["english"], "voiceOrig": vs["original"], "voiceLang": "ta"}, "POST")
    saved = [e for e in call(f"/api/followup/{dev}")[1]["entries"] if e.get("voiceLang") == "ta"]
    check("the voice text is saved with the note", code == 200 and len(saved) == 1 and saved[0]["voiceOrig"] == vs["original"], saved)
    SESSION["cookie"] = sup3
    check("another support user cannot read or add to it (403)", call(f"/api/followup/voice/{vb['id']}")[0] == 403 and call("/api/followup/voice", {"imei": dev, "lang": "ta"}, "POST")[0] == 403)
    fid = view["open"]["id"]
    check("another support user cannot read the notes of a follow-up it does not hold", call(f"/api/followup/{fid}/entries")[0] == 403)
    other_view = call(f"/api/followup/{dev}")[1]
    check("nor see its entries or history on the follow-up page", other_view["entries"] == [] and call(f"/api/followup/history/{dev}")[1] == [], other_view["entries"])
    check("support cannot install the voice engine (403)", call("/api/followup/voice/install", {}, "POST")[0] == 403 and call("/api/followup/voice/install")[0] == 403)
    SESSION["cookie"] = sup2
    check("an invalid code is refused (400)", call(f"/api/followup/{view['open']['id']}/entry", {"callOutcome": "C9"}, "POST")[0] == 400)
    code, closed = call(f"/api/followup/{view['open']['id']}/close", {"finalStatus": "Solved \u2013 Device Live"}, "POST")
    check("close as live after the fresh check", code == 200, (code, closed))
    after = call(f"/api/followup/{dev}")[1]
    check("history keeps the closed follow-up", after["open"] is None and len(after["history"]) == 1, after)
    SESSION["cookie"] = lead
    st = call("/api/followup/stopped")[1]
    check("where you stopped answers (nothing left from earlier days today)", isinstance(st["items"], list) and st["pending"] == 0, st)
    SESSION["cookie"] = sup2
    opened = call(f"/api/followup/{dev}/open", {}, "POST")
    check("a released device cannot be opened again by support (400)", opened[0] == 400, opened)
    SESSION["cookie"] = lead
    check("a team lead opens a free device", call(f"/api/followup/{dev}/open", {}, "POST")[0] == 200)
    check("lead reads the team page", len(call("/api/followup/team")[1]["rows"]) >= 4)
    check("lead downloads the follow-up report", fetch_bytes("/api/followup/report.xlsx")[:2] == b"PK")
    ov = call("/api/followup/overview")[1]
    check("lead reads the overview (10 categories, devices counted)", len(ov["categories"]) == 10 and ov["totalDevices"] >= 1, ov)
    tk = call("/api/followup/tracker?size=5")[1]
    check("lead reads the tracker", tk["total"] >= 1 and len(tk["rows"]) <= 5 and "imei" in tk["rows"][0], tk)
    check("tracker filter by a category with no devices is empty", call("/api/followup/tracker?category=A2&status=watching")[1]["total"] == 0)
    check("lead downloads the tracker sheet", fetch_bytes("/api/followup/tracker.xlsx")[:2] == b"PK")
    dl = call("/api/followup/dealers")
    check("lead reads the dealers page", dl[0] == 200 and isinstance(dl[1], list), dl)
    pf = call("/api/followup/performance")[1]
    check("lead reads team performance", "madeLive" in pf and isinstance(pf["daily"], list), pf)
    check("lead gets the meeting text", "Follow-up report" in call("/api/followup/meeting")[1]["text"])
    cd = call("/api/followup/codes")[1]
    check("codes carry sub-categories and solutions for every category", len(cd["subCategories"]) == 11 and len(cd["solutions"]) == 11)
    check("codes carry what to do per category", len(cd["actions"]) == 9)
    SESSION["cookie"] = sup3
    check("support sees one row on the team page", len(call("/api/followup/team")[1]["rows"]) == 1)
    check("support cannot download the follow-up report (403)", call("/api/followup/report.xlsx")[0] == 403)
    check("support cannot download the tracker sheet (403)", call("/api/followup/tracker.xlsx")[0] == 403)
    check("support cannot read dealers (403)", call("/api/followup/dealers")[0] == 403)
    check("support cannot get the meeting text (403)", call("/api/followup/meeting")[0] == 403)
    check("support reads performance (own only)", call("/api/followup/performance")[0] == 200)
    check("support reads the tracker (only their own)", call("/api/followup/tracker")[0] == 200)
    check("history is readable by support", call(f"/api/followup/history/{dev}")[0] == 200)
    SESSION["cookie"] = lead
    SESSION["cookie"] = admin_cookie

    restart()  # graceful exit + relaunch; start is NOT called again
    body = call("/api/status")[1]
    check("the status reports how the category check is doing", "categoryCheck" in body and "lastPassAt" in body["categoryCheck"], body.get("categoryCheck"))
    rc = call("/api/categories/recalculate", {})
    check("Admin can recalculate every category now", rc[0] == 200 and rc[1].get("devices") is not None, rc)
    check("running after restart", body["running"] is True and body["counts"]["devices"] == 3, body)
    check("events survive restart", len(call("/api/events")[1]) >= 4)

    with zipfile.ZipFile(io.BytesIO(fetch_bytes(f"/api/reports/summary.xlsx?from={day}&to={day}"))) as z:
        book, sheet = z.read("xl/workbook.xml").decode(), z.read("xl/worksheets/sheet1.xml").decode()
    check("report has the device details", 'name="Device details"' in book)
    check("summary sheet name", 'name="Summary"' in book)
    # One row, separate TN and APM columns: one device (A) went offline on each server.
    row = next((r for r in re.findall(r"<row .*?</row>", sheet, re.S) if "Went offline in period" in r), "")
    cells = re.findall(r"<(?:t|v)(?: [^>]*)?>([^<]*)</(?:t|v)>", row)
    check("summary: went offline, TN 1 and APM 1", cells[-3:] == ["Went offline in period", "1", "1"], (cells, row[:600]))
    with zipfile.ZipFile(io.BytesIO(fetch_bytes(f"/api/reports/logs.zip?from={day}&to={day}"))) as z:
        names = z.namelist()
    jsons = [n for n in names if n.endswith(".json")]
    total = len(call(f"/api/events?from={day}&to={day}")[1])
    check("logs.zip has index.csv", "index.csv" in names, names)
    check("logs.zip one json per event", len(jsons) == total, (jsons, total))

    check("stop", call("/api/monitor/stop", {}, "POST")[1]["running"] is False)
    time.sleep(2)  # a check already in flight may still land
    size = readings_size(data_dir)
    time.sleep(5)
    check("no readings 5 s after stop", readings_size(data_dir) == size, (size, readings_size(data_dir)))


def main():
    hold, keep = "--hold" in sys.argv, "--keep" in sys.argv
    fake = HTTPServer(("127.0.0.1", 5199), FakeApm)
    threading.Thread(target=fake.serve_forever, daemon=True).start()
    data_dir = Path(tempfile.mkdtemp(prefix="apmia-smoke-"))
    log = (data_dir / "server.log").open("w", encoding="utf-8")
    holder = []

    def restart():
        call("/api/app/exit", {}, "POST")
        holder[0].wait(timeout=20)
        (data_dir / "exit-requested").unlink(missing_ok=True)
        holder[0] = launch(data_dir, log)

    try:
        holder.append(launch(data_dir, log))

        code, body = call("/api/health")
        check("health ok", code == 200 and body["status"] == "ok", body)
        check("POST without X-APM-Request -> 403", call("/api/monitor/start", {}, "POST", local=False)[0] == 403)
        # accounts and roles (follow-up spec rules 14 and 15)
        flags = SESSION.get("flags", "")
        check("login cookie is HttpOnly and SameSite=Strict", "httponly" in flags and "samesite=strict" in flags, flags.split(";", 1)[-1])
        check("no session -> 401", call("/api/status", session=False)[0] == 401)
        check("health needs no session", call("/api/health", session=False)[0] == 200)
        check("auth state says setup is done", call("/api/auth/state", session=False)[1]["setupNeeded"] is False)
        check("setup refused once an admin exists -> 409", call("/api/auth/setup", {"username": "x", "displayName": "x", "password": "Some-Long-Password-1"}, "POST", session=False)[0] == 409)
        code, me = call("/api/me")
        check("me says Admin", code == 200 and me["role"] == "Admin" and me["username"] == "test-admin", (code, me))
        check("wrong password and unknown user give the same answer",
              call("/api/auth/login", {"username": "test-admin", "password": "wrong-wrong-wrong"}, session=False)[1]
              == call("/api/auth/login", {"username": "ghost", "password": "wrong-wrong-wrong"}, session=False)[1])
        check("a password is never echoed back", ADMIN_PASSWORD not in json.dumps(call("/api/users")[1]))
        code, made = call("/api/users", {"username": "smoke-support", "displayName": "Smoke Support", "role": "Support"})
        check("admin creates a support user", code == 200 and len(made["oneTimePassword"]) >= 14, (code,))
        saved = SESSION["cookie"]; SESSION["cookie"] = None
        code, mine = call("/api/auth/login", {"username": "smoke-support", "password": made["oneTimePassword"]})
        check("support logs in and must change the password", code == 200 and mine["mustChange"] is True and mine["role"] == "Support", (code, mine))
        check("must-change blocks data (428)", call("/api/devices")[0] == 428)
        code, _ = call("/api/auth/password", {"current": made["oneTimePassword"], "next": "Smoke-Support-Pass-77"})
        check("support changes the password", code == 200, code)
        check("support cannot read the device list or the health log (403)", all(call(u)[0] == 403 for u in ("/api/devices", "/api/issues")))
        check("support reads the live monitor data (200)", all(call(u)[0] == 200 for u in ("/api/status", "/api/events", "/api/attention", "/api/categories")))
        check("support cannot download reports (403)", call("/api/reports/summary.xlsx")[0] == 403)
        check("support cannot change settings (403)", call("/api/settings", {}, "POST")[0] == 403)
        check("support cannot list users (403)", call("/api/users")[0] == 403)
        check("support still cannot list users through the relay (403: role, not the relay)", call("/api/users", headers={"X-ApmIa-Remote": "1"})[0] == 403)
        code, claim = call("/api/followup/claim", {"category": "A2", "count": 1}, "POST")
        check("support can claim (nothing categorised yet gives an empty batch)", code == 200 and claim["count"] == 0, (code, claim))
        check("support cannot assign (403)", call("/api/followup/assign", {"assigneeId": 1, "category": "A2", "count": 1}, "POST")[0] == 403)
        check("support sees the pool", call("/api/followup/pool")[0] == 200)
        code, rep = call("/api/followup/my-report")
        check("support reads their own follow-up report", code == 200 and "notes" in rep and rep["people"] == [], (code, rep))
        check("support cannot ask for another person's report (403)", call("/api/followup/my-report?person=1")[0] == 403)
        code, pulse = call("/api/followup/pulse")
        check("support pulse is three small numbers", code == 200 and set(pulse) == {"monitoring", "myOpen", "alerts"} and len(json.dumps(pulse)) < 200, (code, pulse))
        check("support reads own alerts", call("/api/followup/alerts")[0] == 200)
        check("support cannot open raw APM details (403)", call("/api/devices/" + IMEIS[0] + "/apm")[0] == 403)
        check("an unlisted route is refused (403)", call("/api/zzz")[0] == 403)
        call("/api/auth/logout", {}, "POST")
        check("after logout the old cookie is dead (401)", call("/api/followup/mine")[0] == 401)
        SESSION["cookie"] = saved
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

        scenario(data_dir, restart)

        # TN's own device list: two devices appear without an import, and the Devices page loses Import (the switch).
        before = call("/api/devices")[1]["total"]
        (ROOT / "tests" / ".artifacts" / "fake_tn_list.json").write_text(json.dumps([
            {"imei": "860000000000101", "vehicle": "TN00XX0101", "chassis": "CH0101", "rto": "RTO, Test", "class": "Goods Carrier", "status": "VAHAN Uploaded", "franchisee": "TEST DEALER", "owner": "SMOKE OWNER", "address": "1 Smoke Street", "mobile": "9000000101"},
            {"imei": "860000000000102", "vehicle": "TN00XX0102", "chassis": "CH0102", "rto": "RTO, Test", "class": "Bus", "status": "VAHAN Uploaded", "franchisee": "TEST DEALER"}]), encoding="utf-8")
        check("tn list refused while the switch is off", call("/api/tn-list/read", {}, "POST")[0] == 400)
        cfg = call("/api/settings")[1]
        check("switch is off by default", cfg["useTnList"] is False, cfg)
        cfg["useTnList"] = True
        check("turn the switch on", call("/api/settings", cfg, "POST")[1]["useTnList"] is True)
        code, body = call("/api/tn-list/read", {}, "POST")
        check("tn list read", code == 200 and body["ok"] and body["added"] == 2 and body["total"] == 2, (code, body))
        check("two devices appeared without an import", call("/api/devices")[1]["total"] == before + 2)
        code, who = call("/api/followup/contact/860000000000101")
        check("the follow-up card has TN's customer details", code == 200 and who["tn"]["owner"] == "SMOKE OWNER" and who["tn"]["mobile"] == "9000000101" and who["tn"]["address"] == "1 Smoke Street", (code, who))
        check("the device list and status never carry them", "SMOKE OWNER" not in json.dumps(call("/api/devices")[1]) + json.dumps(call("/api/status")[1]) + json.dumps(call("/api/devices/860000000000101")[1]))
        check("state.json never holds them", "SMOKE OWNER" not in (Path(data_dir) / "state.json").read_text(encoding="utf-8"))
        pin = "AB" * 32
        check("a bad certificate fingerprint is refused (400)", call("/api/relay", {"address": "wss://127.0.0.1:9/relay/connect", "key": "0123456789abcdef", "certSha256": "12:34"}, "POST")[0] == 400)
        check("a fingerprint is saved", call("/api/relay", {"address": "wss://127.0.0.1:9/relay/connect", "key": "0123456789abcdef", "certSha256": ":".join(pin[i:i + 2] for i in range(0, 64, 2))}, "POST")[0] == 200)
        check("and read back without separators", call("/api/relay")[1]["certSha256"] == pin)
        call("/api/relay", {"off": True}, "POST")
        st = call("/api/status")[1]["tnList"]
        check("status reports the read", st["on"] and st["total"] == 2 and st["at"] and not st["reading"], st)
        cfg["useTnList"] = False
        call("/api/settings", cfg, "POST")
        check("import still works with the switch off", call("/api/devices/import", {"text": "860000000000103"})[1]["imported"] == 1)

        # Walking: with the switch on the Chromes check devices from TN's page, and a helper that dies costs one device only.
        walk_log = ROOT / "tests" / ".artifacts" / "walk_log.txt"
        walk_log.unlink(missing_ok=True)
        walkers = ["860000000000101", "860000000000102", "860000000000103"]
        for w in walkers:
            tn_set(w)
        cfg = call("/api/settings")[1]
        cfg.update(useTnList=True, tnMinRecheckSeconds=2)
        check("switch on for walking", call("/api/settings", cfg, "POST")[1]["useTnList"] is True)
        call("/api/monitor/start", {}, "POST")
        def walked():
            return walk_log.read_text().split("\n") if walk_log.exists() else []
        wait_for("all three devices checked by walking", lambda: all("check " + w in walked() for w in walkers), 60)
        (ROOT / "tests" / ".artifacts" / "fake_walk_die").write_text(walkers[1], encoding="utf-8")
        wait_for("a walker died on one device", lambda: "died " + walkers[1] in walked(), 60)
        wait_for("the walk starts again and the rest are still checked", lambda: sum(1 for l in walked() if l.startswith("start ")) >= 2
                 and walked().count("check " + walkers[0]) >= 2 and walked().count("check " + walkers[2]) >= 2, 90)
        check("the dead device stays Unknown or Active, never Inactive",
              call("/api/devices?q=" + walkers[1])[1]["rows"][0]["tn"]["confirmed"] != "Inactive")
        cfg.update(useTnList=False)
        call("/api/settings", cfg, "POST")

        if hold:
            print("SMOKE PASSED")
            print(f"HOLD: server up at {BASE} (fakes running). Ctrl+C to stop.", flush=True)
            try:
                while True:
                    time.sleep(1)
            except KeyboardInterrupt:
                return
        code, _ = call("/api/app/exit", {}, "POST")
        check("exit", code == 200 and (data_dir / "exit-requested").exists())
        holder[0].wait(timeout=20)
        print("SMOKE PASSED")
    finally:
        server = holder[0] if holder else None
        if server is not None and server.poll() is None:
            subprocess.run(["taskkill", "/PID", str(server.pid), "/T", "/F"], check=False,
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            server.wait(timeout=10)
        log.close()
        fake.shutdown()
        TN_TABLE.unlink(missing_ok=True)
        if keep:
            print("kept", data_dir)
        else:
            shutil.rmtree(data_dir, ignore_errors=True)


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        print("SMOKE FAILED:", error)
        sys.exit(1)
