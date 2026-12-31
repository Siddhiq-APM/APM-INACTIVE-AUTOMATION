# Updating the relay server for the data API (2.34.0)

Do this on the relay server (78.46.190.117). The relay is offline for about 20 seconds. The certificate, fingerprint and key stay the same.

1. Copy `dist\APM-IA-Relay-win-x64-2.34.0.zip` to the server and unzip it into a new folder, for example `C:\relay-new`.
2. Open PowerShell as Administrator in that folder and run:

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\Install-RelayTask.ps1 -HostIp 78.46.190.117
   ```

   When it asks "A relay key is already saved. Keep it? (Y/n)" press Enter.
3. Install version 2.34.0 on the monitoring PC.
4. On the monitoring PC: Settings > Remote viewer must show Connected, with "Allow sign-in through the relay" ticked.
5. Settings > Data API: create a key for the other team.
6. Check from any computer (replace YOUR_KEY):

   ```powershell
   curl.exe -sk -H "X-API-Key: YOUR_KEY" "https://78.46.190.117:50201/api/v1/devices?pageSize=1"
   ```

   A JSON answer with "total" means it works. "monitor_offline" means the PC is not connected yet.
   (`-k` skips the certificate check: use it only for this test. The other team uses the certificate file.)

To go back, run the same steps with the previous relay package.
