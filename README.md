# APM Inactive Automation

Watches a list of GPS devices on two sources (the TN server through Chrome, and APM Connect through its API), detects when a device goes inactive or comes back, works out the likely reason, and keeps a journal you can export. It runs locally and listens on `127.0.0.1:5188` only.

## Requirements

- Windows 10/11, 64-bit.
- Google Chrome (the TN checks drive it). Microsoft Edge WebView2 Runtime for the desktop window (present on current Windows).
- A TN server login and an APM Connect login.
- The installer (`dist\APM-Inactive-Automation-Setup.exe`) bundles .NET and Python. To run from source you need the .NET 10 SDK and Python 3.14 with `playwright` and `openpyxl`.
- **Close APM-DIMS while this runs.** Both use the same TN login; running both logs one of them out.

## Install and start

Run the installer (needs administrator rights; it installs to `Program Files\APM Inactive Automation`). Optional ticked task "Start automatically at login" writes the same per-user Startup entry as the in-app Settings toggle (one mechanism; the toggle turns it off). A single-instance lock keeps only one supervisor running. Single operator: credentials are encrypted per Windows user (DPAPI), so use one Windows account. Start it from the Start menu or desktop shortcut. From source: run `Start.cmd`.

## First run

1. Open **Settings** and save the TN and APM Connect credentials under **Portal logins** (Test login checks them).
2. Click **Open Chrome login**. Chrome opens; sign in to the TN tab (including the CAPTCHA) and leave Chrome open.
3. **Upload IMEIs** (a CSV or Excel file with one IMEI per row, up to 5,000), then **Import now**.
4. Click **START MONITORING**.

## Stop vs Exit

- **STOP MONITORING** only pauses checking. The server and the Chrome login stay up; Start resumes.
- **Closing the window** changes nothing: the window is only a viewer and the server keeps running in the background.
- **Exit application** (Settings) stops the server for good. Chrome worker windows are left open so the TN login survives the next start.

## Where data lives

Everything is under the `data\` folder in the install folder (or the project folder when run from source): `state.json`, `events\`, `readings\`, `logs\`, `watchdog\`, `profiles\` (the Chrome profiles, which hold the TN login) and `credentials.dpapi` (credentials encrypted for the current Windows user). Settings → Storage can delete old logs. The uninstaller keeps `data\`. Treat `profiles\` and `credentials.dpapi` as private; they are never part of an export.

## Exports (Reports)

- **Download summary (Excel)**: one workbook of devices and events for the chosen range.
- **Download logs (ZIP)**: the per-event evidence logs for the chosen range.

## TN re-login alert

If the TN session drops, an alert appears with an **Open Chrome login** button and TN checks pause (an unknown reading never causes a status change). Click it, sign in again in the Chrome tab (CAPTCHA included), and leave Chrome open. Checking resumes by itself. Keep Chrome open and do not use the same TN login elsewhere, including APM-DIMS.

## Development

```
dotnet build ApmIa.csproj -c Release
dotnet run --project tests/Contracts
python -B tests/smoke_test.py
python -B tests/test_workers.py
powershell -File installer\build.ps1    # installer; see below
```

`installer\build.ps1` needs Inno Setup 6, the NuGet packages for self-contained publish and WebView2 in the local cache, and the official Python 3.14.3 embeddable zip (downloaded on the build machine only, if not already at `%TEMP%\apm-dims-python-3.14.3-embed-amd64.zip`; its SHA-256 is checked). `playwright` and `openpyxl` are copied from the build machine's Python. `installer\APM-IA.ico` is currently a placeholder.

The repo's `NuGet.Config` clears all package sources, so it builds offline from the local NuGet cache (the `Microsoft.Web.WebView2` and runtime packs must already be cached).
