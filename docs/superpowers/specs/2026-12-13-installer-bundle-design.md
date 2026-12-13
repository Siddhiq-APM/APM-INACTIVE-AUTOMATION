# Installer for other computers — design

Status: draft for operator approval. Reports with charts are a separate design, done next; the final installer is built after it so that it includes them.

## Why
APM Inactive Automation must run on other Windows computers that may not have Chrome, WebView2, .NET or Python. One installer must set up everything.

## What exists (installer/build.ps1 → dist/APM-Inactive-Automation-Setup.exe)
- **Bundled already:** .NET 10 (self-contained server and desktop window), Python 3.14 embeddable with Playwright and openpyxl.
- **Installer behaviour:** Start-menu/desktop shortcuts, a "start at login" option, and an uninstaller that keeps `data\`.
- **Missing:** Google Chrome (the workers only use an installed Google Chrome) and the WebView2 runtime (the desktop window needs it).
- **Out of date:** the last build was 12 Dec 7:50 pm.

## Approaches (operator chose A)
- **A. Include the official installers, run only if missing** — chosen. The real Chrome the workers already use; Chrome and WebView2 keep updating themselves. ~430 MB installer.
- **B. Bundle Playwright's Chromium in the app folder** — rejected. TN login has not been tested in it; it never updates by itself; the workers would need changes.

## Design
1. **Inputs, downloaded once on the build PC** after operator approval and cached in %TEMP% like the Python archive:
   - `GoogleChromeStandaloneEnterprise64.msi` — Google's offline Chrome for business, ~130 MB, from dl.google.com.
   - `MicrosoftEdgeWebView2RuntimeInstallerX64.exe` — Microsoft's standalone ("Evergreen Standalone") WebView2 installer, ~180 MB, from Microsoft's WebView2 download link.

   build.ps1 refuses to build unless each file carries a valid Authenticode signature from Google LLC / Microsoft Corporation. A fixed hash can't be used because both companies replace these files with each new version.
2. **During setup** (Inno Setup, already elevated):
   - Both installers are copied to `{tmp}` and deleted after use.
   - **Chrome:** if `chrome.exe` is in none of the paths the workers search (Program Files, Program Files (x86), %LOCALAPPDATA%), run `msiexec /i <msi> /qn /norestart`.
   - **WebView2:** if its EdgeUpdate client registry key (`{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}`, HKLM 32/64-bit or HKCU) has no version, run `<exe> /silent /install`.
   - **If either install fails:** setup still finishes, but shows a message naming what failed and what to do. The app's existing "Google Chrome was not found" message covers anything left over.
3. **Version** 1.1.0, built from the current `build/initial` (categories, TN fixes, faster checks, and the reports work once done).
4. **README-Installed.txt** gains:
   - a first-run checklist: import the IMEI list, save the APM credentials, log in to TN with CAPTCHA;
   - the bundled Chrome/WebView2 note;
   - the **TN login warning**: each computer should use its own TN login, because computers sharing one TN login can log each other out (the same reason APM-DIMS can't run alongside).
5. **Unchanged:**
   - a new install starts with empty data (nothing is copied from this PC);
   - credentials are encrypted for the Windows user;
   - loopback-only server;
   - the uninstaller keeps data and leaves Chrome and WebView2 installed (other programs may use them).

## Testing
- Build on this PC, checking the build log for signature results and installer size.
- On this PC, inspect the built setup without installing over the running copy:
  - list its files;
  - simulate the "is Chrome/WebView2 missing?" checks against this PC (both present → both skipped).
- **Not testable here:** the clean-PC path (Chrome or WebView2 actually missing). Windows Sandbox isn't enabled on this PC. The operator runs the first install on a target computer and checks:
  - Chrome and WebView2 appear;
  - the window opens;
  - the TN login works.

## Not doing
- No bundled Chromium.
- No moving of this PC's data.
- No code signing of our own setup.exe: there is no certificate, so Windows SmartScreen will warn on first run, and the README says so.
