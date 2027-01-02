APM Inactive Automation for Windows (64-bit)

SIGNING IN (version 2.0 and later)
Everyone signs in. The first time, the page asks you to create the first administrator on this PC (it cannot be done
from the remote page). The administrator then creates a user for each person and gives them a one-time password,
shown once; the person must choose their own password at their first sign-in. Roles:
  Support    sees the live monitor, devices, events and logs (view only).
  Team lead  everything Support sees, plus report downloads.
  Admin      everything, including settings, credentials, users and the remote viewer.
Passwords need at least 6 characters. Five wrong attempts lock an account for 15 minutes. Sessions end after 8 hours
without use. There are no default accounts or passwords. If no one can sign in, the follow-up database is damaged or
locked: monitoring is not affected, and the newest copy is in the "data\backups" folder (one copy a day, 14 kept).
Remote sign-in works only through a relay with a certificate (a wss:// address); see the relay notes.

FOLLOW-UP (version 2.2 and later)
"My work" in the left menu: take a number of devices from a category (only devices nobody holds), or - for a team lead
or admin - give some to a person. Open a device to see its follow-up: "Check now" reads APM and TN right away and shows
the category today; tick the checklist steps (the percentage follows), write notes, and close it. "Solved - Device Live"
is accepted only after a check from the last 10 minutes shows TN and APM both live. A next follow-up date keeps the
device with you, out of the pool, until that day. The app never sends SMS or commands: steps marked "done in APM DIMS"
are ticked by hand after you do them there.

FIRST RUN ON A NEW COMPUTER
1. Windows may show "Windows protected your PC" when setup starts: the setup file is not code-signed.
   Click "More info", then "Run anyway".
2. Open APM Inactive Automation and import the IMEI list (Devices).
3. Save the APM Connect credentials (Settings).
4. Log in to TN in the worker Chrome window and type the CAPTCHA yourself.
5. Press Start on the Live monitor page.

24/7 RUNNING: keep the charger connected. The setup option "Keep this PC awake" turns off sleep and makes
closing the lid do nothing while plugged in. Uninstalling does not restore these settings: change them in
Windows Settings > System > Power. Hung or expired TN pages repair themselves; only the CAPTCHA needs you.
After a Windows restart, sign in to Windows so monitoring can resume.

TN LOGIN: give each computer its own TN login. Computers that share one TN login can log each other
out, so monitoring stops on one of them.

INCLUDED PROGRAMS: setup installs Google Chrome and Microsoft WebView2 only if this computer does
not have them already. Both keep updating themselves and stay installed if this app is uninstalled
(other programs may use them).

Start it from the Start menu or the desktop shortcut (APM-IA.exe). The shell starts the
background supervisor (Start-Supervisor.ps1, hidden) if it is not already running, and shows
the dashboard at http://127.0.0.1:5188 on this computer. The application includes its own
.NET and Python runtimes. TN checks need Google Chrome (installed by setup if missing) and a network connection; the TN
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

LEAVING A DEVICE (version 2.3 and later)
If a device still has steps to do, "Leave for now" asks why and when to remind you (15, 30, 60 minutes or a time you
choose, up to 7 days). Another device cannot be started until you do. The reminder appears in the bell at the top; if it
is over 2 hours late your team lead and the admins are told. Next day, "Where you stopped" in My work lists what was left,
the step you reached and why you left it, and you get one alert a day while work is left.

HISTORY, HELP, RECOVERED DEVICES, TEAM (version 2.4 and later)
Every device page lists everything done on it (who, what, when); nothing can be edited or deleted. "Ask someone for help"
sends a request to a named person in the app; their answer is written on the device and alerts you. Help from outside the
app (a SIM vendor) is recorded by hand. A device closed as live is watched for 7 days: if it goes offline again or gets a
category, its owner and the team leads are alerted and the device returns to the owner's list marked Relapsed. A device
with a next follow-up date comes back to its owner's list that day. "Team" shows each person's numbers (support sees only
their own); leads and admins can download a report.

FINAL SET-UP PAGES (version 2.5)
Administrators have two extra pages. "Users": add a person (you get a one-time password to hand over privately; they choose their
own at first sign-in), issue a new one-time password, or deactivate someone and move their open devices to another person.
Team leads also have "Users", for Support accounts only: add a person, approve or reject an account request, and give a new
one-time password to someone who forgot theirs (it also lifts the 15-minute lock). Deactivating and "Access" stay with admins.
"Checklist": edit, add or remove the steps people tick, set which are optional, and publish a new version (follow-ups already
started keep the version they began with). The same page sets the most open devices one person may hold and how many days a
recovered device is watched. Opening a device now starts its fresh APM and TN check at once. A lead or admin who ticks, notes,
closes or leaves someone else's device takes it over, and the old holder is told. If followup.db goes missing while backups exist
in data\backups, the app refuses to start a new empty one and says so: restore the newest copy.

NEW IN VERSION 2.6.0
  Overview: counts per category (free, held, in progress, made live today) and how long each category has been open. Click a category to open it in the Tracker.
  Tracker: every device that needs follow-up, with search, filters (category, person, status), paging and a sheet download. Leads and admins can hand a device to someone else from the list. Support sees only their own devices.

NEW IN VERSION 2.7.0
  Notes: pick a sub-category and a solution for the device's category (lists from the SOP issue list; please check them against your SOP).
  Team: closed and made live by day, by person and by category, with a date window; a button prepares the daily meeting text (leads and admins).
  Dealers (leads and admins): devices needing follow-up per dealer, with a device list per dealer.
  SOP guide (everyone): steps, sub-categories and solutions for each category.

NEW IN VERSION 2.7.1
  My work: a "What to do in my categories" card, and leads can assign by rows (for example B1 rows 1 to 100) as well as by number. Rows follow the category list oldest first; a range that includes a device someone already holds is refused and nothing is given.

NEW IN VERSION 2.7.2
  Fixes from the review: the Overview no longer counts devices that left a category as still held; "closed today" is exact; very large page numbers on the Tracker give an empty page; dealers that differ only by spaces or capitals are one dealer; the assign form asks for a number or a From row.

NEW IN VERSION 2.7.3
  Tracker: a Row column (place in the category list, oldest first). Use these numbers in "Assign by rows" on My work.

NEW IN VERSION 2.7.4
  Devices: when "Use TN's device list" is on and nothing has been read yet, the page says it is waiting for TN's list (first read about 45 minutes) and shows what to do.

NEW IN VERSION 2.8.0
  Follow-up: a "Customer and dealer" card on every device page, so the team knows who to call. It shows everything APM holds (owner, owner mobile, dealer, sub-distributor, distributor, plate, chassis, SIMs and every other field) next to what TN holds (owner, mobile, address, dealer), and warns when the two differ. Mobile numbers are tap-to-call links.
  Who sees it: a lead or admin for any device, a support person only for devices they hold. Every view is recorded (who, which device, when; never the numbers). It is not in the Excel tracker, reports, Overview, Dealers or the diagnostics ZIP.
  TN: reading TN's list now also keeps owner, address and mobile (on this PC, in followup.db). If TN has no such columns the read still works. The first read after installing takes the usual 45 minutes.
  With the remote viewer on HTTPS, signed-in follow-up users see the card through it too; the raw APM page and Settings stay on this PC.

NEW IN VERSION 2.9.0
  Remote viewer over HTTPS with no domain: Settings > Remote viewer has a new "Relay certificate fingerprint" box. A relay that makes its own certificate (new relay build, see relay\README.md) is trusted only if its fingerprint matches the one saved here, so sign-in and the Customer and dealer card can go through the relay without a domain or an outside certificate. Staff install the relay's certificate file once. Leave the box empty for a relay with a normal certificate.

NEW IN VERSION 2.9.1
  Passwords now need at least 6 characters (was 12), and still not the user name. Passwords already set keep working.

NEW IN VERSION 2.9.2
  New category A3 "Live on TN, APM not live": a device TN shows live while APM shows unknown, inactive or no data is no longer B4. It needs the standard SMS command to check that the device points to APM (IP and Port). B4 is now only for devices live on neither server, and never for a device that is live on APM or TN.

NEW IN VERSION 2.10.0
  Support staff now see only their follow-up pages: My work, Tracker, Team, Follow-up report and the SOP guide. The monitor, device lists, events, reports and settings are for Lead and Admin only, and the server refuses them for Support. Support pages load faster because they ask only for three small numbers. New Follow-up report page: each person sees their own notes, devices followed up, calls by outcome, by day and by category; Lead and Admin see everyone or pick one person.

NEW IN VERSION 2.11.0
  Device data on My work and on the follow-up page: type (Neoway or Quicktel, told by the IMEI: 8618500... is Neoway, all others Quicktel), main power, battery, signal, GPS, firmware and last data. Firmware older than the standard (Neoway 1.6.3, Quicktel 1.6.2) shows "Older, FOTA required". A Show raw data button on the follow-up page lists the newest 50 packets APM holds for the device. Only for devices the person holds.

NEW IN VERSION 2.12.0
  Customer and call categories C (C.1 to C.11) and Z (Z.1 to Z.3) can be chosen as the sub-category of any device; the call outcome and what the customer said are filled in from it when left blank. Notes have an Action (call, SMS commands, FOTA, escalate, field service, letter) and, for B6 devices, a letter status and date. A team lead or admin can confirm the category of a device. My work shows the last note, a Never called flag and a filter (never called, call-back due, older firmware, low main power).

NEW IN VERSION 2.13.0
  Send command: a team lead or admin keeps a list of commands in Settings > Commands (one word, no spaces; firmware commands use {file}, chosen by device type: IMEI starting 8618500 is Neoway, others Quicktel). Support, lead and admin send a command to one device from the follow-up page, or to a list of IMEIs (pasted, uploaded or ticked) from Send command, one device at a time. The device must be online on APM Connect. Every command ships switched off until a lead has tried it on one device. The command text, the APM login and the FTP login are never shown, logged or audited; only the label is.

NEW IN VERSION 2.14.0
  Voice notes: on the follow-up page a person records a note in Tamil, Hindi or English; it is written down as English on the monitoring PC (original text kept beside it) and put in the note box to check and save. An admin installs the voice engine once in Settings > Commands (about 1.55 GB, checked file by file). Nothing leaves the PC. The recording is deleted as soon as the text is made. Staff computers need a microphone and the page opened over https (or on the monitoring PC itself).

NEW IN VERSION 2.15.0
  APM look: blue and white with the APM logo. Voice notes: the voice engine now installs itself the first time the app starts (about 1.5 GB, needs internet once; progress shows in Settings > Commands). New choice when recording: Tamil to Tamil text, or Hindi to Hindi text, besides English text.

NEW IN VERSION 2.15.1
  The left menu now scrolls, so every item (Users, Send command and more) can be reached. The follow-up overview shows the customer categories C and Z. Passwords cannot be viewed (they are stored scrambled); an admin uses Users > New one-time password.

NEW IN VERSION 2.15.2
  The APM logo now also shows for staff who sign in through the relay (Chrome on another PC).

NEW IN VERSION 2.15.3
  Device data, customer/dealer details and the APM fields are shown as tables (ids and repeated history removed). Show raw data now looks back 24 hours and says so when APM has no packets.

NEW IN VERSION 2.15.4
  Tidier forms and lists: the Send command device picker is a neat grid, tick boxes sit beside their text, and headings and lists in cards are spaced properly.

NEW IN VERSION 2.15.5
  Show raw data: when a device has sent nothing lately, the page now looks back from the last time it was heard (up to 14 days before) and shows what it sent before it stopped.

NEW IN VERSION 2.15.6
  Tamil to Tamil text now keeps the whole spoken note (it used to stop after the first phrase). The voice install was checked end to end with the real files.

NEW IN VERSION 2.15.7
  The footer now shows the real version number.

NEW IN VERSION 2.15.8
  Support staff can now see the Live monitor (read-only). Devices, Reports, Settings and the health log stay with leads and admins.

NEW IN VERSION 2.15.9
  Upgrading over a running copy no longer fails with "Access is denied" on ApmIa.dll: setup now stops the running app (not the Chrome workers) before it replaces files. Open the app again afterwards to restart monitoring.

NEW IN VERSION 2.15.10
  Categories can no longer freeze: if a history file cannot be written or one device cannot be judged, the categories still update, and the Live monitor says what went wrong. It also warns when the category check is more than 5 minutes behind.

NEW IN VERSION 2.16.0
  Voice notes now use Google Chrome dictation (Tamil, Hindi or English): press Dictate and speak, the words appear in the note as you speak. Chrome sends the audio to Google, so it needs internet and a microphone, and the page must be opened over https (or on the monitoring PC itself). The 1.5 GB local voice download is no longer started.

NEW IN VERSION 2.16.1
  The pages are snappier: the browser asks for the small status every 5 seconds but the large lists (events, categories) only every 30 seconds, never stacks requests on a slow link, pauses while the tab is hidden, and no longer redraws a table that has not changed.

NEW IN VERSION 2.16.2
  On My work: click an alert to open its device, and a new "Find a device" box opens any device by full or partial IMEI, vehicle or dealer.

NEW IN VERSION 2.16.3
  Check now shows when it started, when it finished and how long it took, split into APM, TN, and time waiting for a free Chrome. While it runs it shows the time so far.

NEW IN VERSION 2.16.4
  Settings > Remote viewer now says why it is Offline (certificate fingerprint mismatch, relay not running or port blocked, no answer, wrong key).

NEW IN VERSION 2.16.5
  My work: the heading now counts your devices per category (for example A1 x 50 · B1 x 50), and "Where you stopped" shows only the first 8 so it no longer pushes the rest of your list off the screen.

NEW IN VERSION 2.16.6
  When another device still has steps to do and blocks starting a new follow-up, the page now says which device and gives a button that goes straight to it.

NEW IN VERSION 2.16.7
  In the device details, the "Live now" box is labelled as APM's own status reading, so it is clear it can differ from the latest packet shown above it (signal and battery change from one reading to the next).

NEW IN VERSION 2.16.8
  Categories: B1, B2 and B3 clear on the first check after a device sends a good reading (they used to need two). The Devices list, its category filter and the tile counts now use the same set of categories. A banner on the Devices list and the follow-up page says when categories are out of date or monitoring is stopped, and Admin gets a "Recalculate now" button.

NEW IN VERSION 2.17.0  (from the developer handover)
  Flapping (A2) is now 3 offline events in 48 hours (was 2 in 24); a saved setting of 2 is raised to 3 once. Tracker: new filters for dealer, call outcome and customer said, and action chips (Customer calls, SMS & logs, FOTA, Field, Escalation, Letter). Follow-up note: new "Tomorrow category". The follow-up page shows when the device was first seen inactive. The six read commands in Send command (GETVSTATUS, GETVDETAIL, GETVINFO, GETSERVERDETAIL, GETLOCATION, GETOPERATOR) are switched on for Support and above; firmware and reset commands stay off.

NEW IN VERSION 2.17.1
  Ticking a checklist step, saving a note or any other change on the follow-up page no longer blanks the page: it stays on screen, keeps your scroll place, and loads faster (the parts load together). Dictate: Stop works at once and says when nothing was heard. Send command now shows the device answer (for example the location) next to APM Connect Command sent. My work: filter My devices by category (A1, B1...) and page through them 25 at a time; the Where you stopped box is removed (the alert stays).

NEW IN VERSION 2.17.2
  A spinner shows while a page opens, and a slim moving bar at the top shows while the page you are on refreshes.

NEW IN VERSION 2.17.3  (found by testing the Support pages)
  FIXED: saving a note without dictation failed on every device (the page sent a wrong value for the voice text). Check now now keeps the fresh power, battery, signal and GPS, so Device data matches what it just read. The SOP guide says its device counts are by main category. A refused request now says why.

NEW IN VERSION 2.17.4
  After Check now finishes, the Device data card updates itself with the fresh power, battery, signal and GPS (before, you had to reopen the device).

NEW IN VERSION 2.17.5  (from the Admin and Support audit)
  My work and the lists now show the device current category; if it changed since you took it, the old one is shown as (was B1). The Users page says clearly when it is opened through the remote link (users are managed on the monitoring PC) instead of loading forever.

NEW IN VERSION 2.17.6
  Alerts now show the full 15-digit IMEI (before: the last six digits). Alerts already in the list keep their old text.
  Earlier follow-ups open on a click and show every note of that follow-up. A note saved with a next follow-up date after today now closes the follow-up for now; the device stays with the person and shows as Pending in My work until that day. Alerts show the full IMEI.

NEW IN VERSION 2.17.7
  Admin: Send command has a "Custom command..." choice (one device or a list) - type any command without spaces; resets are still refused. Firmware: two commands, GSM (SETFOTA) and GPS (SETMOTA), each with its own firmware file per device type in Settings > Commands; both are off until switched on. The sign-in and password forms have a Show/Hide button.

NEW IN VERSION 2.17.8
  Fix: times from APM are India time. Before this, Check now, Device data, raw data and the live/not-live decision read APM 5 hours 30 minutes off, so a device that sent new data (for example after a firmware update) kept showing old firmware and old packets. Alerts: Support see only their own work alerts, team alerts stay with leads and admins, and only the newest "you left devices unfinished" notice shows.

NEW IN VERSION 2.17.9
  Follow-up report: Download Excel (own report for Support, everyone or one person for Lead and Admin) with a Days sheet - first sign-in, sign-out or last activity, time on the app, notes, devices, closed - and a Notes sheet with every note for the dates chosen. Sign-out time is recorded from this version. Device data shows the MCU version and, when the device is online on APM, the network operator. The Devices page shows the MCU version.

NEW IN VERSION 2.18.0
  Live monitor: a third row "Both" under TN and APM puts every device in one box - live on both, live on APM only, live on TN only, not live on either, one side unknown - and a line shows they add up to all devices and why APM active and TN active differ. Each box opens the Devices list with that filter.

NEW IN VERSION 2.18.1
  New logo: on the sign-in page, the sidebar, the browser tab, and the app and installer icon.

NEW IN VERSION 2.18.2
  Fix: the new logo now shows as the icon of the installer and the app (the icon file is rewritten in the older format Windows setup tools read).

NEW IN VERSION 2.18.3
  Alerts open from any page (the bell in the header), always show the full IMEI, and Support no longer gets the red TN-inactive pop-up.
  Firmware now follows the newest packet when you press Check now (it stayed at the old version before).
  My work: Pending devices box and pending first in My devices; TN last data column; table fits the screen.
  A note with a Final status closes the follow-up; new status "Solved - Device Live on TN".
  Skip to another device: close the device you are on with a final status and go on.
  Follow-up report: opens with your name and totals, sign-off lines, and the file name starts with your name.

NEW IN VERSION 2.18.4
  Live monitor: a "TN report" row. Twice a day (9:00 and 21:00) the app reads TN's own inactive report (Reports > Faulty VLT Report), first only its Last Refreshed time, and reads the list only when TN has refreshed it. The row shows how many TN lists, when TN refreshed it, when we checked, how many are live again since, and turns amber when TN has not refreshed for over 24 hours. Button: Check TN report now.
  Reports: Download status now (Excel): TN and APM counts with how old each reading is, every device, and TN's report set against the app's later readings.

NEW IN VERSION 2.19.0
  Before and after: when a device is closed as live, the 10 newest packets of that check are saved. If it goes offline on APM again, the last 10 packets before it stopped are saved too, and when it comes online by itself the first 10 after. The follow-up card shows them side by side (Before and after) for whoever holds the device; Lead and Admin can open any. Raw packets are shown only there, never in lists or Excel, and are deleted after 30 days. The holder is told when a held device comes online by itself.
  Follow-up report for Lead and Admin: new sheets "Per person" (devices worked, made live, went offline again, came online by themselves, commands sent, still inactive now) and "Devices" (result, commands sent by name with the APM answer, offline again, why still inactive). Command text is never shown. Support still gets only their own.

NEW IN VERSION 2.20.0
  TN report summary. Under the TN report row on the Live monitor, a second row "Of those, today" sorts the devices in TN's inactive report by where they stand now on both servers: live on both, live on APM only, live on TN only, not live on either, not checked yet, plus the ones that went quiet after TN refreshed. Click a box to open that device list. Button "Re-check these devices" asks the TN rotation to read the report's devices again (APM already reads every device on its own interval).
  Status now Excel: the Summary now also counts the report's devices by the category they started in and the category they are in now, in each box. New sheet "TN report timeline" (starting category, one column per TN loop, final category, same as the Summary report). The cross-check sheet adds APM now, APM last data, box, starting category and category now.


NEW IN VERSION 2.20.1
Live monitor: the "Of those, today" row now shows five cards that line up with the rows above. The count of devices that went quiet after TN refreshed its report is a link in the sentence below the row.

NEW IN VERSION 2.21.0
Signed in for 30 days: nobody is signed out after 8 or 12 hours any more; a session ends after 30 days without use, or on Sign out. The Sign in box lets Chrome offer to save the password (the app itself never stores it).
Admin on the web: add people, give a new one-time password and deactivate from the Users page through the remote link (https only). This needs the new relay on the server.
Access page (Admin): tick the extra pages a Support person may open: Devices, Reports, Dealers, Overview.
Status now Excel: only TN's inactive report, in soft colours with three charts: Summary, TN inactive devices and TN report timeline. The all-devices sheet is gone.
Downloads show "Preparing... N s" with a spinner, then "Downloaded", or a clear reason if it fails. Pages that take over a second show Loading.
Customer category: counts each device's latest C or Z answer, including pending devices and those closed in the last 7 days, and the Tracker has a Customer said column.
My work no longer shows the Alerts card (the bell stays). The Sign in button is centred.

NEW IN VERSION 2.21.1
Follow-up Check now shows the date and time of the last data received on TN and on APM.
Live monitor: the TN report row says when the readings behind the five boxes were taken (oldest and newest, TN and APM).
Remote link: no Recalculate now button; blocked actions say they are not available through the remote link.

NEW IN VERSION 2.22.0
Overall search: a box in the middle of the top bar on every page (Ctrl K or / to jump to it). Type a full IMEI, the last 6 or more digits, or a vehicle number. One match opens a popup with TN and APM status and the date and time of last data, today's box, category, who holds it and the last note. Several matches give a short list. Power, signal, GPS and firmware show to leads, admins and the person holding the device. Owner, address and mobile are never shown.

NEW IN VERSION 2.23.0
Smart summary: a new page in the menu that explains today in plain sentences: devices right now, TN's inactive report, follow-up, and today's work as buttons. It refreshes every 30 seconds and has a Copy as text button for the daily meeting. Support sees their own work; leads and admins see the team.
Sign in: a Remember me box hands the password to the browser's own password manager (Chrome asks once, then signs in by itself). The app never keeps the password. Sign out stops the automatic sign-in.

NEW IN VERSION 2.23.1
Follow-up page: the header now shows the category the device has today next to the one the follow-up started in. When a check shows both servers live and the category cleared, it says so and a button fills in "Solved - Device Live" in the close form; you still add the remarks and press Close. In My work, devices whose category has cleared show a green "live now" tag.

NEW IN VERSION 2.23.2
- Smart summary now says "about every 1 minute" instead of "1 minutes".

NEW IN VERSION 2.24.0
- Firmware commands are now sent as "SET FOTA ..." and "SET MOTA ..." (with the space the device wants). Stored commands are updated; they stay on or off as they were.
- Neoway GSM firmware (SET FOTA): the file now depends on the SIM make. The app reads the SIM number (ICCID) from the device details, asks the SIM make service (address in Settings > Commands) and uses the file listed for that make (IDEMIA3P and GND to start; an Administrator edits the list). An unknown make, no SIM number or a failed lookup refuses the send and says why. Only the SIM make is written to the log; the SIM number is never logged. Quicktel and GPS (SET MOTA) files still come from the device type. A device page shows "SIM make ... -> firmware file ..." before you send.

NEW IN VERSION 2.25.0
- Commands by SMS from a company Android phone. A team lead or admin can press "Send by SMS (phone)" next to Send on a device's follow-up card. A small private Android app on one company phone (the phone folder in the source; installed by hand) fetches the job, sends it from its SIM and brings the device's SMS answer back to the follow-up note. An admin pairs the phone in Settings > Commands > SMS phone with a one-time code.
- The same rules as a normal send apply (switched on, device held, one command a minute, one word with no spaces, no reset-type commands). Firmware commands (SET FOTA / SET MOTA) can be sent by SMS too (for devices that are off APM): the FTP login goes in the text, in clear text over SMS, and stays out of every log, note and audit line. They stay switched off until you try one on one named device. A job the phone does not pick up within 10 minutes is dropped and never sent late. The command text and the device's SIM number go only to the phone, never into a log or the audit.
- The Android app has not been built or tried on a phone yet. Try it on one named device with a harmless command before relying on it.

NEW IN VERSION 2.25.1
- Pairing the SMS phone by scanning. Settings > Commands > SMS phone > Make a pairing code now shows a QR code (when the remote viewer is saved with its certificate fingerprint). In the phone app press Scan and point the camera at it: it brings the relay address, the fingerprint and the one-time code, and pairs. The code alone still works.

NEW IN VERSION 2.25.2: SMS commands go to the number of the SIM the device is latched on (the network from its last packet), or the SIM a lead picks on the card. The phone app has a SIM choice, a last-job line and keeps running with the screen off.

NEW IN VERSION 2.25.3: the card lists the recent SMS commands with their state and the reason when one failed; the phone app shows what happened (jobs, errors, crashes) and retries a result the relay drops.

NEW IN VERSION 2.25.4: faster remote viewing. The dashboard files are compressed and kept by the browser; a plain page request that loses the PC link is asked again; the PC reconnects after 1 s; the phone reuses its connection. Install the new relay on the server too (see relay\README.md).

NEW IN VERSION 2.25.5: an SMS command the phone never reports on no longer blocks the device (failed after 5 minutes), and a lead can cancel a waiting SMS command. The phone app picks up a new pairing without Stop and Start and says clearly when the PC does not know it.


NEW IN VERSION 2.25.6: commands may contain spaces. Everyone with the app can send commands by SMS (firmware commands by SMS stay with team leads and admins), and there is a bulk send by SMS for up to 50 devices (one SMS every 5 seconds, each device on its own SIM, a table of the answers). A second PC no longer pushes the first one off the relay: it shows "Another PC is already connected" with a Take over button. The phone app is rebuilt: Home, Activity with an icon and the reply for every command, command details, bulk progress, history of the last 200 jobs.

NEW IN VERSION 2.25.7: every user pairs their own phone (Send command > My phone, with a code or QR, also through the remote website) and their SMS commands, single or bulk, leave only from that phone. One active phone per user; pairing again replaces the old one; an admin sees and can remove every phone. A user who is switched off loses their phone and their waiting SMS commands.

NEW IN VERSION 2.33.2
- Firmware update page (team lead and admin): FOTA, MOTA or both for many devices at once, by device type or from an uploaded IMEI list, for devices that are online and on an older version. Check shows what will happen and why a device is skipped; nothing is sent until you type the confirmation. Each device has a progress bar, the replies it sent, Retry, and the run has an Excel report. Up to 500 devices a run, 10 at a time.
- A device counts as Updated only when a version at or above the target is read back, from APM or from the device (GETVDETAILS, GETMCU).
- Before the first run: set the firmware file names in Settings (each name must hold its version, such as QT_1.6.2.bin: that is the target, and a device below it is older; a Neoway GPS file such as MCU_AMV4_0.bin is 4.0), switch on SET FOTA / SET MOTA in Settings > Commands, and try one device. Sending through the APM API has not been confirmed against the real APM.
- The SMS phone needs phone app 1.4: it keeps reporting every reply for 30 minutes. Older versions report only the first.

NEW IN VERSION 2.33.3
- APM status checks no longer wait for packet-log downloads, which made "Last checked" hours old on large fleets. Satellite count, battery-low time and OTA alerts, which come from the logs, may now appear a little later.
- Under the APM row, the monitor shows whether the APM API is working, failing, not reachable or refusing the login, how many devices are checked a minute, and how long one round of all devices takes.

NEW IN VERSION 2.34.0
- Data API for other teams: an admin makes one key per team in Settings > Data API; their program can read the device list, TN and APM status, categories, health values and online/offline changes through the relay. Read-only, no owner names, mobile numbers or addresses, 60 calls a minute per key. It needs the new relay program, and Remote viewer with "Allow sign-in through the relay" ticked. Guide: docs\APM-IA-API-Integration-Guide.docx.

NEW IN VERSION 2.34.1
- After an update the screens now load new at once. 2.34.0 kept showing the previous screens, so Settings > Data API did not appear.

NEW IN VERSION 2.35.1
- Firmware update: Check and Start now ask APM for the current state of the IMEIs you list or upload, so a device that is sending data is no longer skipped as Offline because of an older reading. A long list takes a little longer to check.
- The screens use the APM One look: navy menu, blue buttons, white cards and the Inter font. Pages and rules are the same. Over the web the font needs the new relay program; with the old one the screens show Segoe UI.

NEW IN VERSION 2.35.2
- Firmware update: Upload IMEI list also takes an Excel (.xlsx) file. It reads the IMEI column of the first sheet.

NEW IN VERSION 2.35.3
- Reports show the GSM and MCU version APM gave for each device: on Device timeline in the summary report and on Devices in the follow-up report.
- Live monitor: devices TN shows untagged are left out of today's went offline / came online counts and out of Live events today.

NEW IN VERSION 2.35.4
- Faster to open: the tiles show as soon as the app answers, without waiting for the lists. The needs-attention list is read again every 2 minutes instead of every 30 seconds.

NEW IN VERSION 2.35.5
- Firmware update by SMS no longer skips an offline device: the SMS can still reach a device whose data link is down. The row says when it last sent data. The download itself still needs the device to get a data connection.
- By APM API an offline device is still skipped, and the row now says why: its last data time, or that APM did not answer.

NEW IN VERSION 2.35.6
- Firmware update reads the version from a "FirVer = TN1_1.6.4" reply, so the device is marked updated at once instead of staying on running until APM shows the new version.
- A device already on the target version shows as "Already updated" (even when offline), with its own count and no Retry button. No command is sent to it.

NEW IN VERSION 2.35.7
- Quicktel devices on an older GSM version can be updated in two steps. Set the older file (for example 1.6.2) in Settings > Commands > Firmware files, and tick the option on Firmware update: a device below it gets that file first, and the normal file only after it is back online on the older one.
- A failed or skipped firmware row has a Command button: pick a saved command or type one, or send the older version first.

NEW IN VERSION 2.35.8
- Help requests: a badge on every page, three beeps and a pop-up when one arrives (repeated every minute until opened), Reply and Fixed, and a Help page with the history. Closing a follow-up without a next date ends its request.
- The restart command SETVRESET can be sent, by a team lead or admin, to one device at a time. The other reset commands stay blocked. By SMS it needs phone app 1.5.
- My work: approved dropdown options are folded away.
- Phone app 1.5: Activity shows who sent each command.

NEW IN VERSION 2.35.9
- A version in a command answer (FirVer for GSM, MCU Version for the MCU), by SMS or APM, is saved and shown on the device page.
