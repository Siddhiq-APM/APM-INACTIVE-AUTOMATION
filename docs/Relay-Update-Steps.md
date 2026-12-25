# Updating the relay server to the faster version (2.25.4)

Do this on the relay server (78.46.190.117). It takes about 5 minutes. The relay is offline for about 20 seconds in the middle.
Your certificate, fingerprint and key stay the same, so no PC and no phone needs to be paired again.

## What changes
- The relay waits up to 8 seconds for the monitoring PC to come back before showing "offline".
- A page request that loses the link to the PC is asked once more, instead of showing 504.
- It passes through the PC's compressed (gzip) files and the browser's cache rules, so pages load much faster.

## Steps
1. On the monitoring PC (the one that has the installer), find the new relay program:
   `D:\APM-INACTIVE-AUTOMATION\dist\relay\win-x64\apm-ia-relay.exe` (about 103 MB) and
   `D:\APM-INACTIVE-AUTOMATION\dist\relay\win-x64\Install-RelayTask.ps1`.
2. Copy both files to the server, into one new folder (for example `C:\relay-new`).
3. On the server, open PowerShell **as Administrator** in that folder and run exactly:

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\Install-RelayTask.ps1 -HostIp 78.46.190.117
   ```

   - Keep `-HostIp 78.46.190.117`. Without it the relay would start without https and the phones and PCs could not connect.
   - When it asks **"A relay key is already saved. Keep it? (Y/n)"** press Enter (Yes).
4. Wait for it to finish. The task "APM IA relay" starts again by itself.
5. Check it, from any computer:

   ```powershell
   curl.exe -sk -D - -o NUL "https://78.46.190.117:50201/app.js?v=1"
   ```

   You should see `HTTP/1.1 200`, then `Content-Encoding: gzip` and `Cache-Control: public, max-age=86400`.
   The monitoring PC must also be on version 2.25.4 for these two lines to appear. If you see 503, the PC is not connected yet: wait 10 seconds and run it again.
6. Install `APM-Inactive-Automation-Setup.exe` (version 2.25.4) on the monitoring PC. Close the app first.

## Important: only one PC at a time
The relay lets only one monitoring PC be connected. If a second PC (for example your other PC with the app open and Remote viewer switched on) connects, it replaces the first, and then they keep replacing each other. That makes pages and the phone show 504.
- Keep Remote viewer **switched on at only one PC**.
- On the other PC, open Settings > Remote viewer and clear or switch it off.

## If something goes wrong
- The old program is replaced. To go back, run the same steps with the previous `apm-ia-relay.exe`.
- The relay log is `C:\ProgramData\APM IA Relay\relay.log`. A line with "retry after" means a page request was asked again after the PC link dropped.

## Version 2.25.6: the relay also keeps a second PC out

The new relay refuses a second monitoring PC while the first is connected. The second PC then shows **Another PC is already connected to the relay** on Settings > Remote viewer, with a **Take over here** button. The same PC reconnecting is never refused. Install this relay build on the server the same way as above (it replaces the 2.25.4 one), and keep Remote viewer switched on at only one PC.
