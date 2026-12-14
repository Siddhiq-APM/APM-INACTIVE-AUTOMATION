# Remote Viewer Relay Implementation Plan

> Executed inline (Native), as for the previous plans.

**Goal:** read-only view of the dashboard at http://78.46.190.117:50201 through a relay the monitoring PC connects out to.
**Architecture:** one shared file `Relay.cs` (rules, frames, hub, agent loop) compiled into the app and linked into a tiny
relay server project; the app runs the agent as a hosted service; the page hides controls when `status.remote`.
**Tech Stack:** .NET 10, System.Net.WebSockets, no new packages.
**Spec:** docs/superpowers/specs/2026-12-15-remote-viewer-relay-design.md

## Global Constraints
- Server listens on 0.0.0.0:50201; key only from env `APM_IA_RELAY_KEY`; refuses to start without it.
- Viewers: GET/HEAD only, allowlist only (spec section 1), 503 when no PC, 20 in flight, 180 s timeout, nothing on disk.
- Key never on the wire: HMAC-SHA256(key, nonce).
- Agent calls the local app on loopback with `X-ApmIa-Remote: 1`, GET/HEAD only, re-checks the allowlist.

## Review Focus
1. A viewer sends POST /api/monitor/stop or GET /api/settings → refused at the server (405 / 404), never reaches the PC.
2. Path tricks: `/api/../api/settings`, `%2e%2e`, `//api/settings`, `/API/SETTINGS` → refused.
3. The PC drops mid-download → viewer gets an error, not a hang; agent reconnects.
4. Wrong or missing key → agent rejected, viewers keep the "offline" page.
5. A 5 MB report streams intact.
Each has a test in Task 2.

### Task 1: Shared rules and frames (`Relay.cs`)
- `RelayRules.Allowed(string method, string path) -> bool` (exact spec allowlist; static files = single segment or
  `/assets/...` with extension .js .css .png .svg .ico .woff2 .webp; reject `..`, `//`, `%`, `\`, uppercase API paths).
- `RelayRules.Proof(string key, string nonceBase64) -> string` (HMAC-SHA256, base64).
- Tests (RelayTests): allowed list, refused list incl. Review Focus 2, proof matches a fixed vector.

### Task 2: Hub + server app
- `RelayHub`: `AcceptAgentAsync(WebSocket, string key, ct)`, `ForwardAsync(HttpContext ctx)`; `Connected` bool.
- `relay/ApmIa.Relay.csproj` (links `..\Relay.cs`), `relay/Program.cs` (Kestrel 0.0.0.0:50201, `/relay/connect`, fallback
  → hub). ApmIa.csproj excludes `relay\**`.
- `RelayAgent.RunAsync(Uri server, string key, Uri local, ct)`.
- Tests: end-to-end on loopback (fake local app + hub + agent): allowed GET body/headers/disposition pass; header
  `X-ApmIa-Remote: 1` reaches local; Review Focus 1, 3, 4, 5; no agent → 503.

### Task 3: Agent service + Settings card
- `RelayConfig` (DPAPI file `data/relay.dpapi`: address, key); `RelayAgentService : BackgroundService` with
  `State` ("Off", "Connected", "Offline", "Wrong key"); reconnect 5→60 s; issue-log lines.
- `GET /api/relay` {address, keySet, state}; `POST /api/relay` {address, key?} (local only, not in allowlist).
- Settings page card "Remote viewer". Test: ApiTests round trip, key never returned.

### Task 4: Read-only page
- `/api/status` gains `remote` (true when `X-ApmIa-Remote: 1`). app.js hides controls, shows "View only".
- Test: ApiTests status remote flag. Manual: open through a local relay.

### Task 5: Ship
- Self-contained single-file builds `dist/relay/linux-x64` and `dist/relay/win-x64`, `relay/README.md` (env key, run,
  systemd example). All suites, version 1.3.0, installer.
