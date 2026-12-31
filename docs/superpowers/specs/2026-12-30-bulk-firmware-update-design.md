# Bulk firmware update (FOTA / MOTA): design

Date: 30 Dec 2026. Status: approved and built (2.33.0). Mockup chosen: `docs/superpowers/mockups/bulk-update/A-dashboard.png`.

FOTA = GSM firmware (`SET FOTA`). MOTA = MCU, also called GPS, firmware (`SET MOTA`).

## Intent

A team lead updates many devices at once, sees each one progress, sees why one failed from the device's own words,
retries it, and gets a report. Today each command is sent by hand and nobody confirms the new version.

## Goals

- A **Firmware update** page (Lead and Admin only) for devices that are online and on an older version.
- Choose device type (all / Quicktel / Neoway), FOTA / MOTA / Both, and send by SMS (lead's phone) or APM API.
- Upload an IMEI list, export the IMEI list.
- Per device: progress bar, status, reply history, retry. Retry all failed.
- A report per run (Excel).

## Non-goals and anti-goals

- No scheduling, no automatic retry, no new device types, no change to the Send command page.
- Anti-goals: showing "Updated" without a version reading that proves it; sending to a device that is offline or already
  current; the FTP password in any database row, log, audit line, report or browser answer.

## Approaches considered

1. **Run engine on the PC, reusing `SmsQueue` and `CommandService`** (chosen). One background loop moves each device
   through its steps, state in SQLite. Survives a closed page; existing rules and secret handling are kept.
2. The page drives the sends from the browser. Less server code, but the run dies with the tab and replies that arrive
   later are lost.
3. Extend `command_batches`. It sends one command once per device and has no notion of steps, confirmation or retry.

## Choosing devices ("Check")

- Without an upload: every device in the app, of the chosen type, online, and older than target for a chosen update
  (or version unknown). Uses data already on the PC, so it is instant.
- With an upload (.txt or .csv, pasted or picked): those IMEIs, each with its result.
- Online = APM received data in the last 15 minutes (`CommandService.OnlineMinutes`), checked again before every send,
  for SMS too.
- Skipped, with reason: not in the app, offline, already current, already in the active run, over the limit.
- Limit 500 devices per run. One run active at a time (builder's call).
- Export = CSV of the Check table (IMEI, type, versions, result), so it can be uploaded again.
- Start needs `UPDATE n` typed, n = devices that will be updated.

## Which version counts

- There are up to three readings per device: the latest log packet (GSM only), APM's device details, and a reply to
  `GETVDETAILS` / `GETMCU`. **The newest by time wins.**
- A version read from a reply counts as proof, even while APM still shows the old one. It is stored (table
  `device_versions`: IMEI, part, version, time, source), so Check and Retry never update that device again.
- APM may never learn an MCU version that was asked by SMS (the answer goes to the phone, not to APM). That is expected.
- Check uses data on the PC; the run reads APM live, so a device counted in `UPDATE n` can turn out already current.

## Targets and commands

- Target (changed 30 Dec 2026): the version in the name of the firmware file the device would get (`SimFiles.VersionOf`);
  there are no target version settings. A name with no version, or two, refuses the run. Versions compare with
  `FollowupDeviceService.IsOlder`; "V0.1.5" = "0.1.5". Updated means reported version >= target. The "FOTA required"
  flag uses the highest version among the set files.
- Device type from the IMEI (`DeviceType.Of`). File, SIM-make rule and FTP login as `CommandService.BuildAsync` does now.
- The run uses the existing commands `SET FOTA {fota},{file}` and `SET MOTA {fota},{file}`. Both ship switched off; the
  page says to switch them on in Settings > Commands. A migration adds `GETVDETAILS` and `GETMCU` if missing.
  The app also has `GETVDETAIL` (no S); the lead chose `GETVDETAILS` for this page.

## One device, step by step

For FOTA, then (only if FOTA is confirmed or was already current) MOTA:

1. **Read version** from APM (`GetManyAsync` with details, saved with `ApmDetails.Save`; `device.firmwareVersion`,
   `device.mcuVersion`). If APM has none, send `GETVDETAILS` (GSM) or `GETMCU` (MCU) by the chosen channel. No answer in
   10 minutes: "Not confirmed: version unknown".
2. Already current: that part is done.
3. **Send** `SET FOTA` / `SET MOTA`.
4. **Confirm**: read APM every 2 minutes. If APM does not show the new version 10 minutes after the send, send
   `GETVDETAILS` / `GETMCU` by SMS (by APM API only if no phone is connected), once more at 20 minutes.
5. At 30 minutes: **Needs review** if the device replied but nothing confirms, **Not confirmed** if it stayed silent.

At most 10 devices are in steps 1–5 at once; the rest wait.

### Which SIM (SMS)

As today, the SIM on the network the device is using. When that cannot be told apart,
the Check row gets a SIM picker (not picked = skipped); no number on record = skipped with that reason.

### Reading replies

- Line breaks are kept. Every reply is stored against the device with time and source (SMS or APM), FTP password
  scrubbed, up to 500 characters each.
- **Failed** when a reply has, as a whole word: FAIL…, ERR…, INVALID, DENIED, UNABLE, TIMEOUT, or "NOT FOUND". The word
  list is one constant, to be tightened once real replies are seen. Success is never read from words, only from a version.
- A version is taken from a reply to `GETVDETAILS` / `GETMCU` only when it holds exactly one distinct `x.y.z` value
  (IP addresses do not count). Otherwise the reply is shown and the device goes to Needs review.
- APM API: "did not reply in 60 seconds" counts as sent (it may still arrive); a refusal is Failed with APM's message.

## Changes outside the new page

- `SmsQueue.ResultAsync`: keep line breaks; accept several replies for 30 minutes after sending (today: one, 10 minutes).
  Jobs belonging to a run raise no per-device alert; one alert when the run finishes.
- `ApmCommandApi`: keep line breaks in the device's response.
- Phone app: forward every SMS from that number for 30 minutes, not only the first. **The lead's phone needs the new APK.**
  The old APK still works but reports only the first reply.

## Screen (mockup A)

- Top card: type, update, send by, Upload IMEI list, Export IMEI, Check.
- Check: the table of what will and will not be updated, then the typed confirmation.
- Run: five counts (in run, updated, running, failed, not confirmed incl. needs review), filter chips, table (IMEI and
  type, versions, progress bar with stage text, latest error reply, status, Retry), checkboxes with "Retry selected",
  "Retry all failed", Stop, Download report. Clicking a row opens the reply history.
- Past runs: list with date, who, counts, report download.
- Progress is by stage, not a percentage from the device: waiting 0, reading 15, queued 30, sent 45, replied 60,
  confirming 75, updated 100. With Both, each update is half.
- Also: empty, loading and error states; phone not connected and commands switched off shown before Check; table
  scrolls sideways on narrow screens; progress bars carry text and `aria-valuenow`, status is never colour alone.

## Retry, stop, restart

- Retry (one, selected, all failed): for Failed, Not confirmed, Needs review and Skipped. Same run, attempt count up,
  starts again at step 1, so a part already updated is not sent again.
- Stop: no new commands; waiting SMS jobs cancelled; devices already sent are still watched until confirmed or timed out.
- Server restart: a running run is marked stopped (as command batches are now); Retry continues it (builder's call).

## Report

Excel per run through `Xlsx.Build`: Summary (who, when, choices, counts) and Devices (IMEI, type, versions before and
after, files, status, reason, attempts, start and end time, replies). Every send also goes to the command log, audit
(label only) and, for an open follow-up, a note, as manual sends do.

## Storage and routes

Tables `update_runs`, `update_devices`, `update_events`, `device_versions` (one migration). Routes under `/api/followup/firmware`, each in
`Permissions.cs` as Lead. Reachable over the relay exactly as Send command is (builder's call).

## Testing

Contract tests with a fake clock, fake APM and fake phone: each path above, skip reasons, reply classification, secret
never stored, permissions. Phone app unit test for several replies. Browser check of the page. Real devices and the
real APM command API cannot be tried from here: **try one real device before any bulk run.**

## Still missing from the lead

- MOTA file names that hold the MCU version.
- Real replies to the four commands, to tighten failure words and version reading.

## Rules added after review (30 Dec 2026)

- Stop: no further send, even mid-step. A device whose SMS the phone already has is still watched, not offered for Retry. A restart cancels SMS not yet fetched.
- An APM timeout is not a device reply. The FTP password is removed from every reply, whichever job it lands on.
- A version equal to the other part's version or target is never taken from a reply. A device APM does not answer for ends as not confirmed after 30 minutes.
