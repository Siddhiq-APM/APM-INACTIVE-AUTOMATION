"""Static checks on the Inno Setup script: Chrome and WebView2 are installed only when missing, a failure never aborts
setup, and the uninstaller never touches them (installer design, 13 Dec)."""
import os, re

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
iss = open(os.path.join(ROOT, "installer", "APM-IA.iss"), encoding="utf-8-sig").read()

def section(name):
    m = re.search(r"^\[" + re.escape(name) + r"\]\s*$(.*?)(?=^\[|\Z)", iss, re.M | re.S)
    return m.group(1) if m else ""

for d in ("ChromeMsi", "WebView2Exe"):
    assert f"#ifndef {d}" in iss and "#error" in iss.split(f"#ifndef {d}", 1)[1].split("#endif", 1)[0], f"{d} guard"
files = section("Files")
for d in ("ChromeMsi", "WebView2Exe"):
    line = next((l for l in files.splitlines() if "{#" + d + "}" in l), "")
    # dontcopy: extracted to {tmp} (deleted when setup ends) only when needed, via ExtractTemporaryFile.
    assert "dontcopy" in line, f"{d} is never copied into the app folder: {line!r}"
    name = re.search(r'DestName: "([^"]+)"', line).group(1)
    assert f"ExtractTemporaryFile('{name}')" in iss, f"{name} extracted on demand"
for path in (r"{commonpf64}\Google\Chrome\Application\chrome.exe", r"{commonpf32}\Google\Chrome\Application\chrome.exe",
             r"{localappdata}\Google\Chrome\Application\chrome.exe"):
    assert path in iss, f"Chrome path {path}"
assert "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}" in iss and "'0.0.0.0'" in iss, "WebView2 detection incl. 0.0.0.0"
assert "msiexec.exe" in iss and "/qn /norestart" in iss, "silent Chrome MSI"
assert "/silent /install" in iss, "silent WebView2"
assert re.search(r"ResultCode\s*<>\s*0", iss) and "3010" in iss, "exit codes checked (3010 = success, reboot needed)"
assert "ssInstall" in iss and "InstallPrereqs" in iss, "prerequisites run during install"
assert re.search(r"^AppVersion=2\.15\.10\s*$", iss, re.M), "version 2.15.10"
assert "function PrepareToInstall" in iss and "Stop-Process" in iss.split("PrepareToInstall")[1], "setup stops a running copy before replacing files"
# 24/7 running: the laptop slept on 16 Dec. Setup turns sleep off; lid close on battery is left alone (heat in a bag).
assert re.search(r'^Name: "keepawake";(?!.*unchecked)', section("Tasks"), re.M), "keep-awake task, ticked by default"
awake = [l for l in section("Run").splitlines() if "Tasks: keepawake" in l]
for cmd in ("/change standby-timeout-ac 0", "/change standby-timeout-dc 0", "/change hibernate-timeout-ac 0",
            "/setacvalueindex SCHEME_CURRENT SUB_BUTTONS LIDACTION 0", "/setactive SCHEME_CURRENT"):
    assert any(f'Parameters: "{cmd}"' in l and "powercfg.exe" in l and "runhidden" in l for l in awake), cmd
assert "/setdcvalueindex" not in iss, "lid close on battery unchanged"
un = section("UninstallRun")
assert "{tmp}" not in un and "Chrome" not in un.replace("Chrome workers", "") and "WebView2" not in un, "uninstall leaves Chrome/WebView2"
sup = open(os.path.join(ROOT, "Start-Supervisor.ps1"), encoding="utf-8-sig").read()
start = sup.split("function Start-Server", 1)[1].split("\n}", 1)[0]
assert start.count("-RedirectStandardOutput $out") == 2, "server output logged in both the installed and the development layout"
assert "Select-Object -Skip 29" in start, "newest 30 server log pairs kept"
assert "Write-Issue 'critical'" in sup, "unexpected server exit recorded in the issue log"
print("INSTALLER TEST OK")
