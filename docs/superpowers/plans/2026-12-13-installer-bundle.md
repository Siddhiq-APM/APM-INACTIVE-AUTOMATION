# Installer bundle (Chrome + WebView2) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The Windows installer also installs Google Chrome and the WebView2 runtime, but only when the target PC lacks them.

**Architecture:**
- build.ps1 takes the two signed vendor installers (cached in %TEMP%) and checks their Authenticode signers.
- It hands their paths to ISCC as defines.
- APM-IA.iss copies them to {tmp}, and Pascal Script decides whether to run each one.

**Tech Stack:** PowerShell 5.1, Inno Setup 6 (Pascal Script), Python 3 (static test).

**Spec:** docs/superpowers/specs/2026-12-13-installer-bundle-design.md

## Global Constraints
- **Inputs:**
  - `%TEMP%\apm-ia-GoogleChromeStandaloneEnterprise64.msi`, signer `CN=Google LLC`.
  - `%TEMP%\apm-ia-MicrosoftEdgeWebView2RuntimeInstallerX64.exe`, signer `CN=Microsoft Corporation`.
  - Both need `Get-AuthenticodeSignature` status `Valid`.
- **No downloads at build time:** build.ps1 throws if either file is missing.
- **Chrome is "present" if `chrome.exe` exists in any of:**
  - `{commonpf64}\Google\Chrome\Application`
  - `{commonpf32}\Google\Chrome\Application`
  - `{localappdata}\Google\Chrome\Application`

  These are the same three paths `workers/launch_login_browser.py` searches.
- **Chrome install command:** `msiexec.exe /i "<msi>" /qn /norestart`.
- **WebView2 is "present" if the `pv` value is non-empty and not `0.0.0.0`** under client `{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}`, at any of:
  - `HKLM\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\…`
  - `HKLM\SOFTWARE\Microsoft\EdgeUpdate\Clients\…`
  - `HKCU\Software\Microsoft\EdgeUpdate\Clients\…`
- **WebView2 install command:** `<exe> /silent /install`.
- **A failed prerequisite never aborts setup.** It shows one message naming what failed (Chrome / WebView2) and the exit code.
- AppVersion `1.1.0`.
- The uninstaller must not remove Chrome or WebView2.

## Review Focus
1. **Chrome per-user only** (%LOCALAPPDATA%): no reinstall. The static test asserts all 3 paths appear in the .iss.
2. **WebView2 key with `pv` = `0.0.0.0`** (left behind by an uninstall): treated as missing. The static test asserts the `0.0.0.0` check.
3. **Installer exits non-zero** (e.g. MSI 1603, no network needed): setup completes and shows a message. The static test asserts the `ResultCode` handling.
4. **Unsigned or tampered input file:** the build fails. Verified by running the signature function on an unsigned file.
5. **The default uninstall** leaves Chrome and WebView2 installed. The test asserts the prerequisites are under `{tmp}` with `deleteafterinstall` and appear in no `[UninstallRun]`.

---

### Task 1: build.ps1 inputs and signature check
**Files:** Modify `installer/build.ps1`.
- [ ] Add params `-ChromeMsi` and `-WebView2Installer`, defaulting to the %TEMP% paths above.
- [ ] Add `function Assert-VendorFile([string]$Path, [string]$Signer)`: throw unless the file exists, the status is `Valid`, and `SignerCertificate.Subject` starts with `CN=$Signer,`.
- [ ] Call it for both files before publishing.
- [ ] Pass `/DChromeMsi=…` and `/DWebView2Exe=…` to ISCC.
- [ ] **Verify** by dot-sourcing the function in a scratch PowerShell:
  - both real files pass;
  - a copy of `installer/APM-IA.ico` fails with "not signed".

### Task 2: APM-IA.iss prerequisites
**Files:** Modify `installer/APM-IA.iss`. Test: create `tests/test_installer.py`.
- [ ] Write the test (plain asserts, prints `INSTALLER TEST OK`). It reads the .iss and asserts:
  - `#error` guards for `ChromeMsi` / `WebView2Exe`;
  - both `Source:` lines with `DestDir: "{tmp}"` and `Flags: deleteafterinstall`;
  - the 3 Chrome paths, the WebView2 GUID, and `0.0.0.0`;
  - `msiexec.exe` with `/qn /norestart`, and `/silent /install`;
  - `ResultCode` checked against 0 (also 3010 for MSI);
  - `AppVersion=1.1.0`;
  - no `{tmp}` or prerequisite name inside `[UninstallRun]`.
- [ ] Run `python -B tests/test_installer.py`; it fails first.
- [ ] Implement in the .iss:
  - functions `ChromeInstalled: Boolean` and `WebView2Installed: Boolean`;
  - `procedure InstallPrereqs` called from `CurStepChanged(ssInstall)`. It runs the installers with `Exec(..., SW_HIDE, ewWaitUntilTerminated, ResultCode)` and collects failures into one `MsgBox`, skipped when silent.
  - Set the wizard's status label while each prerequisite runs: "Installing Google Chrome…" / "Installing WebView2…".
- [ ] The test passes. Commit.

### Task 3: README and version
**Files:** Modify `installer/README-Installed.txt`.
- [ ] Add:
  - the first-run checklist (import IMEIs → save APM credentials → TN login with CAPTCHA);
  - the bundled Chrome/WebView2 note (installed only if missing; they keep updating and stay after uninstall);
  - the TN login per-computer warning;
  - the SmartScreen note (the setup is unsigned: More info → Run anyway).
- [ ] Commit.

### Task 4: build and verify (after the reports work lands)
- [ ] Run all tests:
  - `dotnet run --project tests/Contracts` → `ALL PASSED`;
  - `python -B tests/test_workers.py` → `PY OK (orphan exit)`;
  - `python -B tests/test_installer.py` → `INSTALLER TEST OK`.
- [ ] Run `powershell -File installer/build.ps1`. It prints `INSTALLER=` and the setup is ≈ 580 MB.
- [ ] Check the payload `server/` contains today's assemblies, by timestamp.
- [ ] Run `ISCC /O- ...` (syntax only) once with a bogus `ChromeMsi` path to confirm the `#error` guard.
- [ ] Hand the setup to the operator for the first clean-PC install. Report what was not tested here.
