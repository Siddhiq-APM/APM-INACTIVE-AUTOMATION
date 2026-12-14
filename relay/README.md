# APM Inactive Automation – remote viewer relay

Shows the monitoring PC's pages **read-only** at `http://78.46.190.117:50201`: live monitor, devices, events,
report downloads and the health log. Nothing can be changed from there, and nothing is stored on the server.

## 1. Choose a key
Any secret of **at least 16 characters**. The same key goes on the server and on the monitoring PC.
It never travels over the network (the PC proves it knows it).

## 2. Run on the server

### Linux (`dist/relay/linux-x64/apm-ia-relay`)
```sh
chmod +x apm-ia-relay
APM_IA_RELAY_KEY='your-secret-key-here' ./apm-ia-relay
```
To keep it running after reboots, `/etc/systemd/system/apm-ia-relay.service`:
```ini
[Unit]
Description=APM IA remote viewer relay
After=network-online.target

[Service]
ExecStart=/opt/apm-ia-relay/apm-ia-relay
EnvironmentFile=/etc/apm-ia-relay.env
Restart=always
User=nobody

[Install]
WantedBy=multi-user.target
```
`/etc/apm-ia-relay.env` (readable by root only, `chmod 600`): `APM_IA_RELAY_KEY=your-secret-key-here`
Then `systemctl daemon-reload && systemctl enable --now apm-ia-relay`.

### Windows (`dist/relay/win-x64/apm-ia-relay.exe`)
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
