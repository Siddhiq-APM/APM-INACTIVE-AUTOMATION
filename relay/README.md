# APM Inactive Automation – remote viewer relay

Shows the monitoring PC's pages at `http://78.46.190.117:50201`: live monitor, devices, events,
report downloads and the health log. Nothing is stored on the server.

## Sign-in needs https
Since version 2.0.0 every page asks the viewer to sign in with an account made on the monitoring PC. A password must
never cross the internet in clear text, so **sign-in works only when the relay is reached over https and the PC
connects with a `wss://` address**. Put a certificate in front of the relay (Caddy or nginx terminating TLS, with
`APM_IA_RELAY_TRUST_PROXY=1` so the relay trusts the proxy's `X-Forwarded-Proto: https`), then on the monitoring PC
open Settings, Remote viewer, enter the `wss://` address and tick *Allow sign-in through the relay*. Until then the relay
only shows the sign-in page and refuses sign-in ("remote login not enabled"); nothing else is visible.

## HTTPS with no domain (internal use)
No domain or outside certificate is needed. The relay makes its own certificate for the server's IP address, and the monitoring PC trusts
exactly that certificate through its fingerprint.

1. **Start the relay in this mode.** Windows server: run `Install-RelayTask.ps1 -HostIp 78.46.190.117` (as Administrator). Anywhere else, set
   `APM_IA_RELAY_TLS=selfsigned`, `APM_IA_RELAY_HOST=<server IP>` and, if you like, `APM_IA_RELAY_CERT_DIR` (default
   `C:\ProgramData\APM IA Relay` or `/var/lib/apm-ia-relay`). The relay then serves **https** on the same port (50201) and prints
   `Certificate for <ip>: SHA-256 fingerprint AB:CD:...` at start (also in `relay.log`). No Caddy and no port 80 are needed.
2. **Monitoring PC:** Settings, Remote viewer: address `wss://<server IP>:50201/relay/connect`, the same key, paste the **fingerprint**,
   tick *Allow sign-in through the relay*, Save and connect. The PC refuses any relay whose certificate differs.
3. **Staff browsers:** open `https://<server IP>:50201/relay-certificate.cer` (or take `relay-cert.cer` from the server), double-click the
   file, *Install Certificate*, *Local Machine* (or *Current User*), *Place all certificates in the following store*, *Trusted Root
   Certification Authorities*. Restart the browser. Without this the browser shows a warning; they can compare the fingerprint
   (certificate details, SHA-256) with the one above before clicking through.
4. Changing the server IP (`APM_IA_RELAY_HOST`) makes a new certificate and a new fingerprint: update the PC and re-install the file.
   The certificate lasts 10 years. Delete `relay-cert.pfx` in the certificate folder to make a new one.

## 1. Choose a key
Any secret of **at least 16 characters**. The same key goes on the server and on the monitoring PC.
It never travels over the network (the PC proves it knows it).

## 2. Run on the server

### Linux (`dist/relay/portable`, needs the .NET 10 ASP.NET Core runtime: `aspnetcore-runtime-10.0`)
```sh
APM_IA_RELAY_KEY='your-secret-key-here' dotnet apm-ia-relay.dll
```
(A self-contained Linux build, needing no .NET install, can be made with
`dotnet publish relay/ApmIa.Relay.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o dist/relay/linux-x64`.)
To keep it running after reboots, `/etc/systemd/system/apm-ia-relay.service`:
```ini
[Unit]
Description=APM IA remote viewer relay
After=network-online.target

[Service]
ExecStart=/usr/bin/dotnet /opt/apm-ia-relay/apm-ia-relay.dll
EnvironmentFile=/etc/apm-ia-relay.env
Restart=always
User=nobody

[Install]
WantedBy=multi-user.target
```
`/etc/apm-ia-relay.env` (readable by root only, `chmod 600`): `APM_IA_RELAY_KEY=your-secret-key-here`
Then `systemctl daemon-reload && systemctl enable --now apm-ia-relay`.

### Windows (`dist/relay/win-x64/apm-ia-relay.exe`)
**Start with Windows (recommended):** copy `apm-ia-relay.exe` and `Install-RelayTask.ps1` into one folder on the server,
open PowerShell **as Administrator** in that folder and run:
```powershell
powershell -ExecutionPolicy Bypass -File .\Install-RelayTask.ps1
```
It asks for the key (hidden, twice), opens port 50201 in Windows Firewall and registers the task "APM IA relay",
which starts at boot as LOCAL SERVICE and restarts if it stops. The key is kept in
`C:\ProgramData\APM IA Relay\relay.key` (Administrators and the relay only); requests are logged to `relay.log` there.
Change the key: run it again. Remove everything: add `-Uninstall`.

**Or run it by hand** (stops when the window closes):
```powershell
$env:APM_IA_RELAY_KEY = 'your-secret-key-here'
.\apm-ia-relay.exe
```
Allow TCP port 50201 inbound in the firewall.

It listens on `0.0.0.0:50201` (change with `APM_IA_RELAY_URLS`, e.g. `http://0.0.0.0:50201`) and prints one line per request.

## 3. Connect the monitoring PC
In the app: **Settings → Remote viewer**. Address `ws://78.46.190.117:50201/relay/connect`, the same key, **Save and connect**.
The card shows Connected / Offline / Wrong key. Moving to another PC: enter the same two values there.

## Notes
- No login for viewers: anyone with the address can view and download.
- Plain HTTP: pages and downloads are not encrypted on the way (the key is never sent).
- Only one monitoring PC at a time; a newly connected PC replaces the previous one.
