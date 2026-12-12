APM Inactive Automation for Windows (64-bit)

Start it from the Start menu or the desktop shortcut (APM-IA.exe). The shell starts the
background supervisor (Start-Supervisor.ps1, hidden) if it is not already running, and shows
the dashboard at http://127.0.0.1:5188 on this computer. The application includes its own
.NET and Python runtimes. TN checks need Google Chrome and a network connection; the TN
login (including CAPTCHA) is completed by the operator. APM Connect checks use the API with
the operator's saved credentials.

Closing the window does not stop monitoring: the server keeps running under the supervisor.
Stop pauses monitoring. Exit application (Settings) stops the server; Chrome worker windows
are preserved so the TN login survives.

Start automatically at login (installer option or Settings) uses one per-user Startup entry; the
installer and the Settings toggle share it. Credentials are encrypted per Windows user, so one
operator account should be used.

Do not run APM-DIMS at the same time: both use the same TN login.

Data (settings, journal, credentials, Chrome profiles) is stored in the "data" folder inside
the installation folder, and is retained by the uninstaller. It starts empty: nothing is copied
from another installation. Windows user-bound encrypted credentials cannot be assumed to work
when moved to another Windows account. Keep backups private.

Python: https://www.python.org/psf/license/
Playwright: https://github.com/microsoft/playwright-python/blob/main/LICENSE
openpyxl: https://openpyxl.readthedocs.io/en/stable/credits.html
Each bundled Python distribution includes its license metadata in runtime\python.
