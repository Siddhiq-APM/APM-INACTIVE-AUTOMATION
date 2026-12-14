# Remote viewer (relay) design

## Intent
Let people open the APM Inactive Automation pages from anywhere at **http://78.46.190.117:50201**: the live monitor,
devices, events, the reports and the health log, **read-only**. The monitoring PC keeps doing the work (Chrome workers,
TN CAPTCHA login, data). This PC is the test monitoring PC; later another PC takes over. The server address never changes.

## Goals
- Same pages as the local dashboard, live, with any report date range.
- Downloads: summary report, category report, logs ZIP, health log (diagnostics ZIP).
- Nothing stored on the server.
- Moving to the new monitoring PC = install the app there and enter the same server address and key.

## Non-goals (user's decisions)
- No login for viewers (user's choice, 15 Dec). Anyone with the address can view and download.
- No uploads, settings changes, start/stop, clear data, device delete, credentials or portal login from the remote page.

## Anti-goals
- A remote visitor must never be able to change anything on the monitoring PC, even with a hand-made request.
- No secret (relay key, TN/APM credentials) on the wire, in a URL, in logs or in argv.

## Approaches (user picked A)
- **A. Relay (chosen).** The monitoring PC keeps an outgoing WebSocket to the server; the server forwards allowed GET
  requests through it and streams the answer back. Live, any date range, nothing stored, no router changes.
- B. Push copies every minute: reports only for pre-built ranges, data up to a minute old, server must store the copies.
- C. Router port forwarding to the PC: breaks when the PC moves and exposes the full app with its controls.

## Design
### 1. Relay server (`relay/ApmIa.Relay`, new small ASP.NET app)
- Listens on `0.0.0.0:50201` (plain HTTP; there is no domain or certificate). One port for viewers and the PC.
- Key from the environment variable `APM_IA_RELAY_KEY` (never argv or a file). Refuses to start without one.
- `GET /relay/connect`: WebSocket for the monitoring PC. The key is never sent: the server sends a random nonce, the PC
  answers HMAC-SHA256(key, nonce); wrong answer = closed. One PC at a time; a newly verified PC replaces the old one.
- Every other request:
  - Method must be GET or HEAD, else 405.
  - Path must be on the allowlist, else 404: `/`, `/index.html`, static files under `/` (css, js, images, fonts),
    `/api/status`, `/api/attention`, `/api/categories`, `/api/devices`, `/api/devices/{imei}`, `/api/events`,
    `/api/events/{id}`, `/api/health`, `/api/issues`, `/api/reports/summary.xlsx`, `/api/reports/categories.xlsx`,
    `/api/reports/logs.zip`, `/api/diagnostics.zip`.
    Not allowed: `/api/settings`, `/api/credentials`, `/api/storage` and every POST/DELETE endpoint.
  - No PC connected: 503 page "The monitoring PC is offline".
  - Forwarded as path + query only. Viewer headers and cookies are not forwarded.
  - At most 20 requests in flight (else 503); 180 s timeout per request (reports can take ~60 s).
- Holds nothing on disk; responses stream straight through. Logs only one line per request (time, path, status).
- Shipped as self-contained single-file builds for **linux-x64 and win-x64**, with a short README: how to set the key
  and run it (and a systemd unit example for Linux).

### 2. Relay agent in the monitoring app (`RelayAgent`, BackgroundService)
- Off until a server address and key are saved. Settings page, new "Remote viewer" card: address (default
  `ws://78.46.190.117:50201/relay/connect`), key (masked), status line (Connected / Offline / Wrong key). Saved locally,
  key DPAPI-encrypted like the existing credentials. Set on the local dashboard only.
- Connects out, answers the nonce, then serves forwarded requests by calling `http://127.0.0.1:5188` with header
  `X-ApmIa-Remote: 1`, and streams status, content type, content disposition and body back (64 KB frames).
- Reconnects with backoff (5 s up to 60 s). Issue log line on connect, disconnect and wrong key.
- Re-checks the allowlist itself and only ever issues GET/HEAD (second guard if the server were ever replaced).

### 3. Read-only page
- `/api/status` adds `remote: true` when the request carries `X-ApmIa-Remote: 1`.
- app.js hides every control in remote mode: Start/Stop, Upload IMEIs, Settings page, Clear data, device delete,
  TN/APM login buttons, sound toggle. A small "View only" badge in the header.
- The existing host check (`localhost`/`127.0.0.1` only) stays; the agent calls loopback, so it passes.

### 4. Frame protocol (one WebSocket, many requests)
- Text frame `{"id", "method", "path"}` from server; text frame `{"id", "status", "contentType", "disposition"}` then
  binary frames `[id (4 bytes)][chunk]`, ending with an empty chunk, from the agent. Builder's choice beyond that.

## Constraints
- .NET 10 like the app; no new NuGet packages.
- Plain HTTP: page data and downloads travel unencrypted (no certificate). The key does not (HMAC challenge).

## Left to the builder
- Frame details, backoff numbers, README wording.

## Calls I made
- Settings, credentials and storage pages are not reachable remotely (they are "settings").
- The health log is the existing diagnostics ZIP (issue log, watchdog log, server logs; no credentials).
