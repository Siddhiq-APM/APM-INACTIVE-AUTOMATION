# Follow-up completion: roles and speed, per-person reports, device data, customer categories, send command, voice notes

Date: 20 Dec 2026. Status: draft for approval. Builds on `2026-12-19-followup-workflow-design.md` (version 2.9.1 is live).

## Intent
Support staff do the daily follow-up in Chrome through the relay. They need a fast page that shows only their work, the device's live data
and raw packets, the customer and dealer details, a way to send a command to a device that is online, and a way to speak a note in Tamil,
Hindi or English and keep it as English text. Leads and Admin see everything. This closes the gaps found against the developer handover
(18 Dec 2026), the SOP (APM-SOP-DIMS-001) and the prototype.

## Device type (decided 20 Dec, applies to every phase)
There are exactly two types, decided by IMEI: an IMEI starting **8618500** is **Neoway**; every other IMEI is **Quicktel**. No other type exists, and the
type is never stored, only worked out (`DeviceType.Of(imei)`). It is shown on the follow-up page, My work and the tracker's Device Model column.
Every SMS/web command is the **same for both types**; the only difference is the **firmware file name** in the FOTA command. The firmware standard
(handover): Neoway 1.6.3, Quicktel 1.6.2, editable in Settings; a lower version shows "Older, FOTA required". Source for the commands:
`SMS_COMMANDS_REFERENCE.pdf` (InnoVTSM66; the active build uses the NIC protocol).

## Goals
1. Support opens straight on **My work**, sees only follow-up pages, and the page loads quickly through the relay.
2. Each person has their own **Reports** (their follow-ups). Lead and Admin see overall and per person.
3. Follow-up pages show **device data** (main power, battery, CSQ, GPS, firmware, last data) and **Show raw data**.
4. The **customer categories** of the handover (Issue Main Category C and Z, customer-said to category mapping) and the worklist views
   (action buckets, never called, callbacks due, dealer and call-outcome filters).
5. **Send command** through APM Connect, only to a device that is online on APM Connect right now.
6. **Voice notes**: Tamil to English, Hindi to English, English; the English text (and original text) is saved with the follow-up.

## Non-goals
- No change to how TN is read (read-only, CAPTCHA by the operator). No SMS from this app, no FOTA button, no SIM, recharge or activation calls.
- No cloud speech or translation service. No audio leaves the monitoring PC.
- No new roles. Admin, Lead (Team lead) and Support stay.
- Priority scoring is not built (the handover gives no rule): a Lead may flag a device High later.

## Anti-goals (a failure even if it works)
- A command that reaches a device that is not online, or one the sender does not hold.
- APM login, command passwords or customer numbers appearing in the browser page, logs, exports, the audit text or test output.
- Support seeing other people's follow-ups, or device lists, settings or overall reports.

## Constraints
- Monitoring PC runs the server, Python workers, 10 Chromes; voice must not starve checks (run one transcription at a time, low priority).
- The relay allows request bodies of **8 KB** and frames of 32 KB (`RelayRules.MaxBody`). Anything bigger (voice) is uploaded in chunks.
- Customer data rules from 2.8.0 stand: contact and raw data only for the devices a person holds (Lead/Admin any), each view audited without values,
  never in exports, lists, logs or the diagnostics ZIP.
- Version per phase: 2.10.0 to 2.14.0. Contract, smoke and installer tests stay green; new behaviour gets tests first.

## What was found (why)
- **Slowness:** Support lands on Live monitor, whose `poll()` asks `/api/status`, `/api/events`, `/api/attention`, `/api/categories` every 5 s through the relay.
  Not measured; Phase 1 starts by timing it. Support does not need those lists.
- **Pages Support should not see:** Live monitor, Devices, Reports, Settings (screenshot, 20 Dec).
- **Gaps against the handover/SOP:** Issue Main Category C and Z; customer-said to sub-category mapping; action-bucket chips; Never called, Callbacks due;
  dealer and call-outcome filters; Today/Tomorrow confirmed category; Letter-to-Person tracking (B6); firmware standard flag (Neoway 1.6.3, Quicktel 1.6.2);
  APM evidence calls (alerts, SIM status and plan expiry, command history, battery trend for B2); optional SupportCalls API; voice notes.
- **Other platforms:** a search found no published telematics follow-up workflow. Call-centre practice is: a short disposition list, a disposition that
  triggers the next step (callback date), and a shared record. The handover already does this, so it is the reference.

## Approaches considered
- **Voice.** (a) Whisper on the monitoring PC, (b) Chrome dictation (audio to Google) plus a translation service, (c) a cloud speech API. Chosen: **(a)**
  (user decision, 20 Dec): private, translates Tamil and Hindi to English in the model itself. Cost: model download and CPU time; quality for
  Tamil is unproven, so a spike on real recordings comes first.
- **Support speed.** (a) hide pages only, (b) hide pages and refuse the APIs for Support, plus a light "pulse" route for the top bar and alerts.
  Chosen **(b)**: a hidden page is not a control.
- **Commands.** (a) free text for everyone, (b) a maintained list for Support, free text for Admin only. Chosen **(b)**.
- **Device type.** (a) store a type per device, (b) work it out from the IMEI prefix. Chosen **(b)**: the user's rule is a pure function of the IMEI, nothing to keep in step.
- **Order.** Phase 1 first (it unblocks Support testing), then 2, 3, 4, 5.

## Phase 1: Support-only pages, speed, per-person reports (2.10.0)
- Nav and landing: Support sees My work, Tracker (own rows), Team (own row), SOP guide, **Reports** (new). Lead: plus Overview, Dealers, Team, all reports.
  Admin: everything. Support lands on My work. Server refuses Devices, Live monitor data, Settings and old Reports routes for Support (permission table).
- Light pulse: `GET /api/followup/pulse` (alerts count, my open count, monitoring running yes/no). The 5-second poll for Support uses only this.
  Lead and Admin keep the full poll but stop fetching lists on pages that do not show them.
- Reports page (follow-up): window (today, 7 days, custom), cards (followed up, made live, closed, pending, calls by outcome), by day, by category,
  Excel download. Support: own only. Lead/Admin: all, with a person picker. Reuses `TeamService.Performance` and `FollowupReport`; new
  `GET /api/followup/my-report.xlsx` (own) and `report.xlsx?person=` (Lead/Admin). No owner, address, mobile or raw data in any export.
- Test: Support gets 403 on `/api/devices`, `/api/settings`, `/api/reports/*`; pulse is under 2 KB; a person's report holds only their entries.

## Phase 2: device data and raw data on My work and the follow-up page (2.11.0)
- `GET /api/followup/device/{imei}`: main power, battery, CSQ, GPS fix and satellites, firmware (and "Older, FOTA required" against the standard
  in Settings), last data (APM and TN), ignition, speed. From state (`Live`, status) and the saved APM details; no new APM call per view.
- My work rows gain Main V, Battery V, CSQ, GPS, Firmware, Last data (sortable).
- `GET /api/followup/device/{imei}/raw?minutes=120`: on demand, up to 50 recent packets from APM logs (read-only), shown as time, type, decoded fields and the raw
  string; a **Show raw data** button opens it. Held device only (Lead/Admin any); audited; never cached to disk.
- Test: only held devices; Support cannot read another person's device; raw is limited to 50 rows; the audit row carries no packet text.

## Phase 3: customer categories and the worklist (2.12.0)
- Issue Main Category list gets **C – Customer / Vehicle status** and **Z – Unidentified / Diagnosis pending** next to A1 to B6, each with sub-categories
  and solutions. The handover's mapping (C.1 to V6, C.2 to V10, C.3 to V5, C.4 to V11, C.5 to V7, C.6 to C7, C.7 to C4, C.8 to C2, C.9 to V3, C.10 to V1, C.11 to V12,
  A1.f to V12, B6.a to V11, B6.b to V10, B6.c to V13, B6.d to C5, B6.e to V6) fills "customer said" or "call outcome" when a sub-category is picked, and suggests the
  sub-category when "customer said" is picked. The names come from the tracker workbook v5 (sheet "Issue Category & Subcat Master", read 20 Dec): C.1 Vehicle under service, C.2 Vehicle sold,
  C.3 Vehicle in trip, C.4 Vehicle not in use, C.5 Customer angry / refusing calls, C.6 Wrong number, C.7 Call back requested, C.8 Call not answering,
  C.9 Already live, C.10 Device will check and update later, C.11 Customer login ID not issued; Z.1 Not yet diagnosed, Z.2 Waiting for raw data / logs,
  Z.3 Waiting for customer response. Solutions for C and Z (Customer called, Call back scheduled, SMS sent to customer, Raw data requested, Logs requested
  from software team, Assigned for diagnosis, Alternate number collected, Customer call pending, Vehicle status updated, Closed - vehicle sold, Closed - already
  live, TN portal login ID requested, No action yet) come from the sheet "Solution & Action Master". The workbook is v5 and the handover says v5.1:
  the builder diffs the lists and the user confirms any difference. The workbook also has customer columns (Customer Name, Customer Mobile, APM Customer
  Mobile, Owner Address, Franchisee, APM Dealer): the Customer and dealer card already shows these.
- Note form gets Action bucket (Customer calls, Office fix, SMS and logs, FOTA, Field, Escalation, Letter), Followed by (the signed-in user), and Letter to Person status
  (B6: none, prepared, sent with date).
- My work filters: chips Never called, Callbacks due (next date today or earlier), All pending; filters Dealer, Action bucket, Call outcome, Customer said.
- Confirmed Today/Tomorrow category: a Lead can confirm a category that overrides the automatic one on the follow-up page; the original stays visible.
- Extra APM evidence on the page (on demand, read-only, one device per call): alert history (power cut, low battery, tamper), SIM status and plan expiry,
  command history, and the 4-hour battery trend for B2.
- Test: the mapping both ways; filters return only own rows for Support; Callbacks due uses IST days; the override never changes history.

## Phase 4: send command (2.13.0)
- Contract (user, 20 Dec): `POST https://apmconnect.app/api/AdminAPI/SendDeviceCommand` with `{ username, password, imei, command }`.
  The server on the monitoring PC adds `username` and `password` from the saved APM login (CredentialVault); the browser sends only `{ imei, command }`.
- **Commands are the same for Neoway and Quicktel.** The only per-type value is the FOTA file name: two settings, "Neoway firmware file" and "Quicktel firmware
  file" (a `.bin` name; the PDF rejects anything else). The server picks it from `DeviceType.Of(imei)`; the sender never types it.
- Seed list (from the PDF; the builder checks each against its section before seeding): reads `GET VSTATUS`, `GET VDETAIL`, `GET VINFO`, `GET SERVERDETAIL`
  (shows IP1/Port1 and the firmware line), `GET LOCATION`, `GET OPERATOR`; fixes `SET SERVER1 <ip>,<port>` (point the device to the APM or TN server; used for A1
  and the new A3 check), **Lead/Admin only**: `SET APN`, `SET FOTA <ip>,<port>,<user>,<pass>,<file.bin>`.
  Not seeded: `SETMRESET` / `MRESET` (owner decision, 20 Dec: never used), `SET DEFAULT`, `VRESET` (they wipe the settings). Changed 2 Jan 2027: the owner confirmed `SETVRESET` keeps the settings and only restarts, so exactly that name may be sent by a lead or admin, to one device at a time, `SET MOTA`, `SET DFTP`, geofence and SOS commands.
- FOTA: the FTP host, port, user and password live in the encrypted vault, never in the browser, the list, the log or the audit; the command is built on the PC.
  It is offered only for a device that is online on APM Connect and older than the standard for its type.
- The PDF says an unrecognised command is silently ignored and there is no sender check, so the page says "Sent. No answer yet" and shows APM's answer only
  when APM gives one; it never claims the device obeyed.
- Rules, all checked on the server: the sender holds the device (Lead/Admin any); the command is on the **allowed list** (Lead/Admin edit it in Settings:
  label, text, applies to category and model); free text for Admin only; the device is **online on APM Connect now**, proved by a fresh APM check made
  for this send (last data within the APM live threshold), else refused with "Device is not online on APM Connect. Try again when it is." One command per device
  per 60 seconds; at most 20 per user per hour; the page shows a confirmation with device, command and the word SEND.
- Result: APM's answer (status and message, trimmed to 500 characters, never the password) is saved on the follow-up as an entry "Command sent: <label> → <answer>";
  command history is shown after sending when APM Connect exposes it. Audit: who, device, label, outcome. No retries on a failed send.
- **Commands are managed in the app** (Settings > Commands, Lead and Admin): add, edit, switch off, delete. Each has a label, the command text, who may send it
  (Support, Lead only, Admin only), and whether it takes a FOTA file (the `{file}` mark). **A command text never contains a space** (user rule, 20 Dec): saving
  a text with a space, tab or line break is refused with "Command cannot contain spaces." The server re-checks the same rule at send time. Edits and deletes are
  audited (label, who, when; the text is not in the audit). Note: the PDF writes `SET SERVER1 <ip>,<port>` with a space; whether the device accepts a text
  without it is unknown, so the **first live test on one named device decides what the seed texts are** (the PDF says `GET VSTATUS` is accepted with spaces
  ignored; `SET` forms are not stated). Seed rows ship switched off until that test is done.
- **Bulk send** (user, 20 Dec): from My work the person ticks devices, or on the Send command page pastes or uploads a file of IMEIs (one per line, or comma or
  space separated; at most 500). The page shows the list checked before anything is sent: per IMEI "will send", or the reason it will not (not held, not found,
  not online on APM Connect, sent less than 60 s ago). Support may only include devices they hold (others are listed as "not yours" and skipped, never sent);
  Lead and Admin may include any device. One command per batch. A batch is capped at 50 devices for Support and 500 for Lead and Admin; the per-user hourly cap
  is counted per device sent. The batch runs on the PC one device at a time with a 2 second gap; the page shows progress and a result per IMEI (sent with APM's
  answer, or skipped with the reason), and can be stopped, which stops the rest. Each device's result is saved on that device's follow-up and in the audit.
  A bulk send needs the person to type the number of devices to confirm (for example "SEND 37").
- First live call: only on a device the user names, with a harmless command, after the user says go (the response format is not documented).
- Test: refused when not online, not held, not listed, too soon, too many; the outgoing body and every log line contain no password; a fake APM server proves the
  request shape.

## Phase 5: voice notes (2.14.0)
- Browser: Record button on the note form (needs the secure https page; works on the monitoring PC and through the relay with the installed certificate). Languages:
  Tamil, Hindi, English (picker, default last used). Opus at about 16 kbit/s; a note is at most 3 minutes.
- Upload in chunks of about 5 KB (`POST /api/followup/voice/{id}/chunk`, then `/finish`) because the relay allows 8 KB bodies; bad or missing chunks are refused;
  a note not finished in 10 minutes is dropped.
- PC: one queue, one job at a time, lower priority. Engine: **whisper.cpp** (single program) with `ffmpeg` to convert, both downloaded on first use from Settings
  ("Install voice model", about 0.5 to 1.5 GB, progress shown) so the installer stays small; Tamil and Hindi run `transcribe` in the language and `translate` to English; English runs
  `transcribe`. The page shows "Transcribing…" and fills the note when done; the person can edit the English text before saving.
- Saved with the note: English text, original-language text, language, length, who, when. Audio is deleted after transcription unless a Lead turns on "Keep recordings
  for 30 days". Voice text is subject to the same rules as notes (follow-up page only, not in exports unless the note is).
- First task is a spike: the user supplies 5 Tamil and 5 Hindi recordings; we compare small and medium models on speed and wording. If Tamil quality is poor, the
  fallback is Tamil transcription only (original text saved, English left for the person to type) and the user decides.
- Test: chunk assembly, size limits, one job at a time, audio removed after transcription, saved text round trip; a fake engine proves the flow without the model.

## Data
- `followup_entries` gains `action_bucket`, `letter_status`, `letter_date`, `voice_en`, `voice_orig`, `voice_lang` (migration 10).
- New tables: `commands(id, imei, user_id, label, text_hash, at, outcome)` (migration 11), `allowed_commands(id, label, text, who, takes_file, active)` (no category or model column: commands are the same for both device types), `command_batches(id, user_id, command_id, at, total, sent, skipped, state)`,
  `category_confirm(imei, category, by, at)`, `voice_jobs(id, user_id, state, at)`. Command text lives in `allowed_commands` only; the log keeps a hash and the label.

## Risks and open items
- The PDF's tables come out garbled in text extraction (columns run together): the builder reads the PDF itself to confirm each seeded command and its reply.
- Who may send which command is a call (above); the user confirms after seeing the Settings list.
- The workbook is v5, the handover v5.1: any difference in the lists is shown to the user before release.
- The SendDeviceCommand and GetCommandHistory response shapes are undocumented: confirm with one named test device.
- Whisper Tamil translation quality and CPU time are unknown: Phase 5 spike decides model size.
- The relay's 8 KB body limit makes voice upload slow on poor links; chunk size and retries are tuned in the spike.

## Calls I made (the user can overrule)
Neoway = IMEI starts 8618500, everything else Quicktel (user rule); the seed command list and the Lead/Admin-only split; Support-only server refusals (not just hidden pages); the allowed-command list with free text for Admin only; audio deleted after transcription by default;
whisper.cpp with downloaded model, not bundled; per-phase versions 2.10.0 to 2.14.0; priority scoring left out.
