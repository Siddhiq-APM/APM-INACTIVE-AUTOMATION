'use strict';
// APM Inactive Automation dashboard. No inline scripts/styles (CSP script-src 'self').
const $ = id => document.getElementById(id);
const esc = x => String(x ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const date = x => { if (!x || String(x).startsWith('0001-01-01')) return 'Not available'; const d = new Date(x); return Number.isNaN(d.getTime()) ? 'Not available' : new Intl.DateTimeFormat('en-IN', { timeZone: 'Asia/Kolkata', dateStyle: 'medium', timeStyle: 'short' }).format(d) + ' IST'; };
const istDay = x => new Intl.DateTimeFormat('en-CA', { timeZone: 'Asia/Kolkata' }).format(new Date(x));
const badge = (x, t = 'neutral') => '<span class="pill ' + t + '">' + esc(x) + '</span>';
const stBadge = s => badge(s || 'Unknown', s === 'Active' ? 'low' : s === 'Inactive' ? 'high' : 'neutral');
let toastTimer;
function toast(x, error = false) {
  const e = $('detail').open ? $('dialog-toast') : $('toast');
  $('toast').hidden = $('dialog-toast').hidden = true;
  e.textContent = x; e.className = error ? 'error' : ''; e.hidden = false;
  clearTimeout(toastTimer); toastTimer = setTimeout(() => e.hidden = true, error ? 8000 : 4200);
}
async function api(path, body, method) {
  method = method || (body === undefined ? 'GET' : 'POST');
  const headers = { 'Content-Type': 'application/json' };
  if (method !== 'GET') headers['X-APM-Request'] = 'local';
  const r = await fetch(path, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) });
  const data = await r.json().catch(() => ({}));
  if (!r.ok) throw Error(data.error || 'The local request failed.');
  return data;
}
function arrayBufferToBase64(buffer) { let b = ''; const u = new Uint8Array(buffer); for (let i = 0; i < u.length; i++) b += String.fromCharCode(u[i]); return btoa(b); }
// .NET TimeSpan "d.hh:mm:ss" -> "1d 3h 12m"
function dur(t) {
  const m = /^(?:(\d+)\.)?(\d+):(\d+):(\d+)/.exec(t || ''); if (!m) return '';
  const d = +(m[1] || 0), h = +m[2], mi = +m[3];
  return (d ? d + 'd ' : '') + (d || h ? h + 'h ' : '') + mi + 'm';
}
const SRV = { Tn: 'TN', Apm: 'APM' };

let view = 'monitor', status = null, events = [], newest = '', evFilter = 'all', settingsCache = null;
let devFilter = '', devQ = '', devPage = 1, devTotal = 0, audio;

// ---------- Monitor ----------
function evClass(e) { return e.direction === 'Active' ? 'ev-on' : e.server === 'Tn' ? 'ev-tn-off' : 'ev-apm-off'; }
function evRow(e, pinned) {
  const likely = [e.primaryReason, ...(e.supportingReasons || [])].filter(Boolean).join('; ');
  const est = e.lastDataSource === 'detected' ? ' (est.)' : '';
  // TN's own gap: from its last data before, to now. Flag gaps that began before monitoring started.
  const early = e.previousStatusSince && status?.runningSince && e.previousStatusSince < status.runningSince ? ', already offline when monitoring started' : '';
  const off = e.direction === 'Active' && e.durationOfPreviousState ? ' · ' + esc(SRV[e.server] || e.server) + ' had no data for ' + esc(dur(e.durationOfPreviousState)) + (e.previousStatusSince ? ' (since ' + esc(date(e.previousStatusSince)) + early + ')' : '') : '';
  return '<div class="ev ' + evClass(e) + '"><div class="ev-main"><b>' + esc(date(e.confirmedAt)) + '</b> · <span class="mono">' + esc(e.imei) + '</span> ' + esc(e.vehicle) +
    ' · <b>' + esc(SRV[e.server] || e.server) + ' → ' + esc(String(e.direction).toUpperCase()) + '</b>' + (pinned ? '<span class="pin">PINNED</span>' : '') +
    ' · last data ' + esc(date(e.lastDataAt)) + est + off +
    (e.now ? '<span class="ev-likely">Now: TN ' + esc(e.now.tn.confirmed) + ' (last data ' + esc(date(e.now.tn.lastDataAt)) + ') · APM ' + esc(e.now.apm.confirmed) + ' (last data ' + esc(date(e.now.apm.lastDataAt)) + ')</span>' : '') +
    (e.info ? '<span class="ev-likely">Latest from APM (' + esc(date(e.info.at)) + '): ' + infoText(e.info) + '</span>' : '') +
    (e.findings && e.findings.length ? '<span class="ev-findings">' + e.findings.map(f => '<span class="finding' + (f.problem ? ' problem' : '') + '">' + (f.problem ? '⚠ ' : '') + '<b>' + esc(f.item) + ':</b> ' + esc(f.value) + '</span>').join('') + '</span>' : '') +
    '<span class="ev-likely">Likely: ' + esc(likely || 'Unknown') + '</span></div>' +
    '<button class="button secondary" data-action="logs" data-imei="' + esc(e.imei) + '" data-id="' + esc(e.id) + '">View logs</button></div>';
}
function renderMonitor() {
  if (!status) { $('content').innerHTML = '<p>Loading…</p>'; return; }
  const s = status, c = s.counts, running = s.running, ap = s.settings;
  const alerts = (s.alerts || []).filter(a => ['critical', 'high', 'info'].includes(a.severity)).map(a => {
    const login = a.category === 'tn-session' || a.category === 'apm-session';
    return '<section class="card alert-card sev-' + esc(a.severity) + '" role="alert"><div class="card-head"><h2>' + esc(a.message) + '</h2>' +
      (login ? '<button class="button" data-action="login">Open Chrome login</button>' : '') + '</div></section>';
  }).join('');
  const tile = (label, n, f, cls = '') => f
    ? '<button class="tile ' + cls + '" data-action="tile" data-filter="' + f + '"><span>' + esc(label) + '</span><strong>' + n + '</strong></button>'
    : '<div class="tile ' + cls + '"><span>' + esc(label) + '</span><strong>' + n + '</strong></div>';
  const hourAgo = Date.now() - 3600000;
  const list = events.filter(e => evFilter === 'all' || e.server === evFilter);
  const pinned = list.filter(e => e.server === 'Tn' && e.direction === 'Inactive' && new Date(e.confirmedAt).getTime() > hourAgo);
  const rest = list.filter(e => !pinned.includes(e));
  const rows = [...pinned.map(e => evRow(e, true)), ...rest.map(e => evRow(e, false))].slice(0, 100).join('') || '<div class="empty"><p>No status changes yet today. An event appears here when a device changes between active and inactive after its first check' + (running ? '' : ' (monitoring is stopped)') + '. To see devices that are inactive now, click the TN inactive or APM inactive tile.</p></div>';
  $('content').innerHTML =
    '<div class="page-head"><div><div class="eyebrow">LIVE MONITOR</div><h1>APM Inactive Automation</h1></div>' +
    '<button id="monitor-toggle" class="button monitor-btn ' + (running ? 'danger' : '') + '" data-action="toggle">' + (running ? '■ STOP MONITORING' : '▶ START MONITORING') + '</button></div>' +
    '<p class="statusline"><span class="dot ' + (running ? 'on' : '') + '"></span>' + (running ? 'Running since ' + esc(date(s.runningSince)) : 'Stopped') +
    ' · TN rotation ' + s.tnRotationMinutes + ' min · APM every ' + Math.round(ap.apmIntervalSeconds / 60 * 10) / 10 + ' min<br>Chrome ' + s.workers.alive + '/' + s.workers.configured +
    ' · TN session ' + (s.tnSession.ok ? '✓' : '✗') + ' · APM session ' + (s.apmSession.ok ? '✓' : '✗') + '</p>' + alerts +
    '<div class="tiles">' + tile('Devices', c.devices, '') + tile('TN active', c.tnActive, 'tn-active') + tile('TN inactive', c.tnInactive, 'tn-inactive', 't-red') +
    tile('APM active', c.apmActive, '') + tile('APM inactive', c.apmInactive, 'apm-inactive', 't-amber') + tile('Unknown (either server)', c.unknown, '', 't-blue') +
    tile('Went offline today', c.offlineToday, '', 't-red') + tile('Came online today', c.onlineToday, '') + '</div>' +
    '<div class="card"><div class="card-head"><h2>Live events</h2><select id="ev-filter" aria-label="Filter events"><option value="all">All</option><option value="Tn">TN</option><option value="Apm">APM</option></select></div><div class="feed">' + rows + '</div></div>';
  $('ev-filter').value = evFilter;
}

// ---------- Polling ----------
function beep() {
  try {
    audio = audio || new AudioContext(); audio.resume();
    if (audio.state === 'suspended' && !hinted) { hinted = true; toast('Click anywhere to enable alert sound.'); }
    const o = audio.createOscillator(); o.frequency.value = 880; o.connect(audio.destination); o.start(); o.stop(audio.currentTime + .25);
  } catch (_) { /* no audio available */ }
}
let hinted = false, initialLoaded = false;
// Browsers only allow audio after a user gesture: unlock once on the first click/key.
function unlockAudio() { try { audio = audio || new AudioContext(); audio.resume(); } catch (_) { /* no audio */ } }
document.addEventListener('click', unlockAudio, { once: true });
document.addEventListener('keydown', unlockAudio, { once: true });
function addEvents(list, announce) {
  const seen = new Set(events.map(e => e.id)), fresh = list.filter(e => !seen.has(e.id));
  // The full list is re-read every poll so each event's "Now" state stays current.
  events = list.slice().sort((a, b) => b.confirmedAt.localeCompare(a.confirmedAt)).slice(0, 100);
  if (!fresh.length) return;
  newest = events[0].confirmedAt;
  if (announce) {
    const tnOff = fresh.filter(e => e.server === 'Tn' && e.direction === 'Inactive');
    if (tnOff.length) { toast('TN inactive: ' + tnOff.map(e => e.imei).join(', '), true); if (status?.settings?.sound) beep(); }
  }
}
async function poll(first) {
  try {
    status = await api('/api/status');
    const evs = await api('/api/events');
    addEvents(evs, initialLoaded); initialLoaded = true;
    $('connection').textContent = 'Chrome ' + status.workers.alive + '/' + status.workers.configured + (status.running ? ' · monitoring' : ' · stopped');
    $('connection').className = 'connection' + (status.workers.alive < status.workers.configured ? ' offline' : '');
    if (view === 'monitor' && !document.activeElement?.matches('#ev-filter')) renderMonitor();
  } catch (x) { $('connection').textContent = 'Disconnected'; $('connection').className = 'connection offline'; }
}
setInterval(poll, 5000);
window.addEventListener('focus', () => poll());

// ---------- Devices ----------
function renderDevices() {
  $('content').innerHTML =
    '<div class="page-head"><div><div class="eyebrow">DEVICES</div><h1>Devices</h1></div><button class="button" data-action="import">Upload IMEIs</button></div>' +
    '<div class="card"><div class="toolbar"><select id="dev-filter" aria-label="Filter devices"><option value="">All devices</option><option value="tn-active">TN active</option><option value="tn-inactive">TN inactive</option><option value="apm-inactive">APM inactive</option><option value="mismatch">TN ≠ APM</option><option value="suspected">Suspected</option></select>' +
    '<input id="dev-q" type="search" placeholder="Search IMEI or vehicle" aria-label="Search devices"></div>' +
    '<div class="table-wrap"><table><thead><tr><th>IMEI / vehicle</th><th>TN status</th><th>TN last data</th><th>APM status</th><th>APM last data</th><th>CSQ</th><th>Main batt</th><th>Int batt</th><th>SIM</th><th>Firmware</th><th>Last TN check</th><th>Events today</th><th></th></tr></thead><tbody id="dev-body"></tbody></table></div>' +
    '<div class="page-footer"><span id="dev-count"></span><span class="actions"><button class="button secondary" data-action="prev">Previous</button><button class="button secondary" data-action="next">Next</button></span></div></div>';
  $('dev-filter').value = devFilter; $('dev-q').value = devQ;
  loadDevices();
}
// Latest APM packet details as one line; weak CSQ / no main power / low battery in bold red.
function infoText(i) {
  const s = status?.settings || {}, warn = t => '<b class="warn">' + t + '</b>';
  const csq = i.csq == null ? 'CSQ —' : (i.csq < (s.gsmWeakBelow ?? 10) ? warn('CSQ ' + i.csq + ' weak') : 'CSQ ' + i.csq);
  const main = i.mainVolts == null ? 'Main —' : (i.mainVolts < 7 ? warn('Main power ' + i.mainVolts + ' V (disconnected)') : 'Main power ' + i.mainVolts + ' V');
  const bat = i.batteryVolts == null ? 'Battery —' : (i.batteryVolts < (s.batteryLowVolts ?? 3.6) ? warn('Battery ' + i.batteryVolts + ' V low') : 'Battery ' + i.batteryVolts + ' V');
  return [csq, main, bat, 'SIM ' + esc(i.sim || '—'), 'FW ' + esc(i.firmware || '—')].join(' · ');
}
// APM packet details; the title shows when they were reported.
function infoCells(i) {
  if (!i) return '<td colspan="5"><small>Waiting for APM packet</small></td>';
  const n = (v, u = '') => v === null || v === undefined ? '—' : esc(String(v)) + u;
  const t = ' title="Reported ' + esc(date(i.at)) + '"';
  return '<td' + t + '>' + n(i.csq) + '</td><td' + t + '>' + n(i.mainVolts, ' V') + '</td><td' + t + '>' + n(i.batteryVolts, ' V') + '</td><td' + t + '>' + n(i.sim) + '</td><td' + t + '>' + n(i.firmware) + '</td>';
}
async function loadDevices() {
  try {
    const d = await api('/api/devices?filter=' + encodeURIComponent(devFilter) + '&q=' + encodeURIComponent(devQ) + '&page=' + devPage);
    const since = s => s.since ? '<small>since ' + esc(date(s.since)) + '</small>' : '';
    $('dev-body').innerHTML = d.rows.map(r => '<tr><td><span class="imei">' + esc(r.imei) + '</span><small>' + esc(r.vehicle) + '</small></td>' +
      '<td>' + stBadge(r.tn.confirmed) + (r.tn.suspected ? ' ' + badge('suspected', 'review') : '') + since(r.tn) + '</td><td>' + esc(date(r.tn.lastDataAt)) + '</td>' +
      '<td>' + stBadge(r.apm.confirmed) + (r.apm.suspected ? ' ' + badge('suspected', 'review') : '') + since(r.apm) + '</td><td>' + esc(date(r.apm.lastDataAt)) + '</td>' +
      infoCells(r.info) + '<td>' + esc(date(r.tn.lastCheckedAt)) + '</td><td>' + r.eventsToday + '</td>' +
      '<td><button class="button secondary" data-action="details" data-imei="' + esc(r.imei) + '">Details</button><button class="button danger" data-action="remove" data-imei="' + esc(r.imei) + '">Remove</button></td></tr>').join('') ||
      '<tr><td colspan="13"><div class="empty"><p>No devices match.</p></div></td></tr>';
    devTotal = d.total; const pages = Math.max(1, Math.ceil(d.total / 25));
    $('dev-count').textContent = d.total + ' device(s) · page ' + d.page + ' of ' + pages;
  } catch (x) { toast(x.message, true); }
}

function importDialog() {
  $('detail-content').innerHTML = '<h2>Upload IMEIs</h2><p>Paste one 15-digit IMEI per line, or choose Excel (.xlsx) or CSV with <code>imei,vehicle</code>.</p>' +
    '<label>Paste IMEIs<textarea id="imei-import" rows="8" placeholder="861329084271502"></textarea></label>' +
    '<label>or choose Excel or CSV<input id="imei-file" type="file" accept=".xlsx,.csv"></label><div class="actions"><button class="button" data-action="submit-import">Import now</button></div>';
  $('dialog-toast').hidden = true; $('detail').showModal();
}
async function submitImport() {
  try {
    const f = $('imei-file').files[0];
    const r = f && f.name.toLowerCase().endsWith('.xlsx')
      ? await api('/api/devices/import-xlsx', { contentBase64: arrayBufferToBase64(await f.arrayBuffer()) })
      : await api('/api/devices/import', { text: f ? await f.text() : $('imei-import').value });
    $('detail').close(); toast(r.imported + ' IMEI(s) imported.'); setView('devices');
  } catch (x) { toast(x.message, true); }
}

// ---------- Device detail ----------
async function openDetail(imei, focusId) {
  try {
    const d = await api('/api/devices/' + encodeURIComponent(imei));
    const evs = d.events.map(e => {
      const likely = [e.primaryReason, ...(e.supportingReasons || [])].filter(Boolean);
      return '<details class="ev-detail" data-id="' + esc(e.id) + '" data-day="' + istDay(e.confirmedAt) + '"' + (e.id === focusId ? ' open' : '') + '><summary>' + esc(date(e.confirmedAt)) + ' · <b>' + esc(SRV[e.server] || e.server) + ' → ' + esc(String(e.direction).toUpperCase()) +
        '</b> · ' + esc(e.primaryReason) + '</summary><div class="ev-body"><p>Last data ' + esc(date(e.lastDataAt)) + (e.lastDataSource === 'detected' ? ' (est.)' : '') +
        (likely.length > 1 ? '<br>Supporting: ' + esc(likely.slice(1).join('; ')) : '') + '</p><div class="evidence">Loading evidence…</div></div></details>';
    }).join('') || '<p>No events in the last 90 days.</p>';
    const reads = [...d.readings].sort((a, b) => b.checkedAt.localeCompare(a.checkedAt)).map(r => '<tr><td>' + esc(date(r.checkedAt)) + '</td><td>' + esc(SRV[r.server] || r.server) + '</td><td>' + stBadge(r.status) + '</td><td>' + esc(date(r.lastDataAt)) + '</td><td>' + (r.popup ? 'popup' : '') + esc(r.error || '') + '</td></tr>').join('');
    $('detail-content').innerHTML = '<h2>' + esc(d.device.imei) + '</h2><p>' + esc(d.device.vehicle) + '</p><div class="actions">TN ' + stBadge(d.state.tn.confirmed) + ' APM ' + stBadge(d.state.apm.confirmed) + '</div>' +
      '<h3 class="details-title">Events (newest first)</h3>' + evs + '<h3 class="details-title">Last 20 readings</h3><div class="table-wrap"><table><thead><tr><th>Checked</th><th>Server</th><th>Status</th><th>Last data</th><th>Note</th></tr></thead><tbody>' + (reads || '<tr><td colspan="5">No readings.</td></tr>') + '</tbody></table></div>';
    $('dialog-toast').hidden = true; if (!$('detail').open) $('detail').showModal();
    const open = $('detail-content').querySelector('details[open]'); if (open) loadEvidence(open);
  } catch (x) { toast(x.message, true); }
}
const yn = v => v == null ? '—' : v ? 'Yes' : 'No';
async function loadEvidence(el) {
  const box = el.querySelector('.evidence'); if (!box || box.dataset.done) return; box.dataset.done = '1';
  try {
    const ev = await api('/api/events/' + encodeURIComponent(el.dataset.id) + '?day=' + encodeURIComponent(el.dataset.day));
    const lines = (ev.reason?.evidenceLines || []).map(l => '<li>' + esc(l) + '</li>').join('');
    const pk = (ev.packets || []).map(p => { const v = p.pvt || {}; return '<tr><td>' + esc(date(p.logAt)) + '</td><td>' + yn(v.mainPowerConnected) + (v.mainVoltage != null ? ' (' + esc(v.mainVoltage) + ' V)' : '') + '</td><td>' + esc(v.batteryVoltage ?? '—') + '</td><td>' + esc(v.gsm ?? '—') + '</td><td>' + yn(v.ignition) + '</td><td>' + esc((p.alertIds || []).join(', ') || '—') + '</td><td class="mono">' + esc(p.raw) + '</td></tr>'; }).join('');
    box.innerHTML = (lines ? '<ul>' + lines + '</ul>' : '') + (pk ? '<div class="table-wrap"><table class="packets"><thead><tr><th>Time</th><th>Power</th><th>Battery</th><th>GSM</th><th>Ignition</th><th>Alerts</th><th>Raw</th></tr></thead><tbody>' + pk + '</tbody></table></div>' : '<p>No packets recorded.</p>');
  } catch (x) { box.textContent = x.message; }
}
document.addEventListener('toggle', e => { if (e.target.matches?.('details.ev-detail') && e.target.open) loadEvidence(e.target); }, true);

// ---------- Reports ----------
let rFrom = '', rTo = '';
function renderReports() {
  rFrom = rFrom || istDay(Date.now()); rTo = rTo || rFrom;
  $('content').innerHTML = '<div class="page-head"><div><div class="eyebrow">REPORTS</div><h1>Reports</h1></div></div><div class="card"><div class="card-body stack">' +
    '<div class="actions"><button class="button secondary" data-action="range" data-r="today">Today</button><button class="button secondary" data-action="range" data-r="yesterday">Yesterday</button></div>' +
    '<div class="form-grid"><div class="field"><label for="r-from">From</label><input id="r-from" type="date"></div><div class="field"><label for="r-to">To</label><input id="r-to" type="date"></div></div>' +
    '<div id="r-preview">Loading…</div><div class="actions"><button class="button" data-action="dl-xlsx">Download summary (Excel)</button><button class="button secondary" data-action="dl-zip">Download logs (ZIP)</button></div></div></div>';
  $('r-from').value = rFrom; $('r-to').value = rTo; loadPreview();
}
async function loadPreview() {
  try {
    const e = await api('/api/events?from=' + rFrom + '&to=' + rTo), n = (s, d) => e.filter(x => x.server === s && x.direction === d).length;
    $('r-preview').innerHTML = '<div class="kv"><div><span>TN went offline</span><strong>' + n('Tn', 'Inactive') + '</strong></div><div><span>TN came online</span><strong>' + n('Tn', 'Active') + '</strong></div><div><span>APM went offline</span><strong>' + n('Apm', 'Inactive') + '</strong></div><div><span>APM came online</span><strong>' + n('Apm', 'Active') + '</strong></div></div>' + (e.length >= 500 ? '<p>Preview shows the newest 500 events; the downloads contain all of them.</p>' : '');
  } catch (x) { $('r-preview').textContent = x.message; }
}
function setRange(from, to) { if (!from || !to || to < from) return; rFrom = from; rTo = to; $('r-from').value = from; $('r-to').value = to; loadPreview(); }

// ---------- Settings ----------
async function renderSettings() {
  $('content').innerHTML = '<p>Loading…</p>';
  try {
    const [s, cr, st] = await Promise.all([api('/api/settings'), api('/api/credentials'), api('/api/storage')]);
    settingsCache = s;
    const num = (id, label, v, min, max) => '<div class="field"><label for="' + id + '">' + label + '</label><input id="' + id + '" type="number" step="any" min="' + min + '" max="' + max + '" value="' + v + '"></div>';
    const cred = (id, name) => '<div class="cred-row"><strong>' + name + '</strong><input id="u-' + id + '" placeholder="Username" autocomplete="off" value="' + esc(cr[id] || '') + '" aria-label="' + name + ' username"><input id="p-' + id + '" type="password" placeholder="Password" autocomplete="new-password" aria-label="' + name + ' password"><div class="actions"><button class="button" data-action="save-cred" data-p="' + id + '">Save</button><button class="button secondary" data-action="test-cred" data-p="' + id + '">Test login</button></div></div>';
    $('content').innerHTML = '<div class="page-head"><div><div class="eyebrow">SETTINGS</div><h1>Settings &amp; connection</h1></div></div>' +
      '<div class="card"><div class="card-head"><h2>Portal logins</h2><button class="button secondary" data-action="login">Open Chrome login</button></div><div class="card-body">' + cred('tn-suraksha', 'TN server') + cred('apmconnect', 'APM Connect') + '</div></div>' +
      '<div class="card"><div class="card-head"><h2>Monitoring</h2></div><div class="card-body"><div class="set-grid">' +
      num('s-tnc', 'TN cut-off (hours)', s.tnCutoffHours, 0.5, 24) + num('s-apmc', 'APM cut-off (hours)', s.apmCutoffHours, 0.5, 24) +
      num('s-apmi', 'APM poll interval (minutes)', s.apmIntervalSeconds / 60, 1, 60) + num('s-tnr', 'TN minimum re-check (minutes)', s.tnMinRecheckSeconds / 60, 1, 60) +
      num('s-conf', 'Confirm delay (minutes)', s.confirmDelaySeconds / 60, 0.5, 10) + num('s-gsm', 'GSM weak below', s.gsmWeakBelow, 1, 31) + num('s-bat', 'Battery low below (V)', s.batteryLowVolts, 2, 5) +
      '</div><div class="actions"><label class="check"><input id="s-auto" type="checkbox"' + (s.autoStart ? ' checked' : '') + '> Auto-start at sign-in</label><label class="check"><input id="s-sound" type="checkbox"' + (s.sound ? ' checked' : '') + '> Sound on TN inactive</label><button class="button" data-action="save-settings">Save settings</button></div></div></div>' +
      '<div class="card"><div class="card-head"><h2>Storage</h2></div><div class="card-body"><p>Used: ' + (st.bytes / 1048576).toFixed(1) + ' MB · oldest day: ' + esc(st.oldestDay || 'none') + '</p><div class="actions"><label for="s-days">Delete data older than</label><input id="s-days" type="number" min="7" value="90"> days <button class="button danger" data-action="cleanup">Delete</button></div></div></div>' +
      '<div class="card"><div class="card-body"><button class="button danger" data-action="exit">Exit application</button></div></div>';
  } catch (x) { $('content').innerHTML = '<p>' + esc(x.message) + '</p>'; }
}
async function saveSettings() {
  const v = id => parseFloat($(id).value);
  // POST replaces the whole record: start from the last GET.
  const next = { ...settingsCache, tnCutoffHours: v('s-tnc'), apmCutoffHours: v('s-apmc'), apmIntervalSeconds: Math.round(v('s-apmi') * 60), tnMinRecheckSeconds: Math.round(v('s-tnr') * 60),
    confirmDelaySeconds: Math.round(v('s-conf') * 60), gsmWeakBelow: Math.round(v('s-gsm')), batteryLowVolts: v('s-bat'), autoStart: $('s-auto').checked, sound: $('s-sound').checked };
  settingsCache = await api('/api/settings', next); toast('Settings saved.');
}

// ---------- Navigation and actions ----------
const titles = { monitor: 'Live monitor', devices: 'Devices', reports: 'Reports', settings: 'Settings' };
function setView(v) {
  view = v; $('breadcrumb').textContent = titles[v];
  document.querySelectorAll('[data-view]').forEach(b => b.classList.toggle('active', b.dataset.view === v));
  ({ monitor: renderMonitor, devices: renderDevices, reports: renderReports, settings: renderSettings })[v]();
}
document.addEventListener('click', async e => {
  const nav = e.target.closest('[data-view]'); if (nav) { setView(nav.dataset.view); return; }
  if (e.target.id === 'close-detail') { $('detail').close(); return; }
  if (e.target.id === 'toast') { e.target.hidden = true; return; }
  const t = e.target.closest('[data-action]'); if (!t) return;
  const a = t.dataset.action, p = t.dataset;
  try {
    if (a === 'tile') { devFilter = p.filter; devPage = 1; devQ = ''; setView('devices'); }
    else if (a === 'toggle') {
      if (status?.running && !confirm('Stop monitoring? Devices will no longer be checked.')) return;
      t.disabled = true; await api(status?.running ? '/api/monitor/stop' : '/api/monitor/start', {}); await poll();
    }
    else if (a === 'login') { const r = await api('/api/portals/login', {}); toast(r.message || 'Chrome login opened. Sign in to both tabs and leave Chrome open.'); }
    else if (a === 'logs' || a === 'details') openDetail(p.imei, p.id);
    else if (a === 'import') importDialog();
    else if (a === 'submit-import') await submitImport();
    else if (a === 'prev') { if (devPage > 1) { devPage--; loadDevices(); } }
    else if (a === 'next') { if (devPage * 25 < devTotal) { devPage++; loadDevices(); } }
    else if (a === 'remove') { if (confirm('Stop watching ' + p.imei + '?')) { await api('/api/devices/' + encodeURIComponent(p.imei), undefined, 'DELETE'); toast('Device removed.'); loadDevices(); } }
    else if (a === 'range') { const d = istDay(p.r === 'today' ? Date.now() : Date.now() - 86400000); setRange(d, d); }
    else if (a === 'dl-xlsx') window.location.assign('/api/reports/summary.xlsx?from=' + rFrom + '&to=' + rTo);
    else if (a === 'dl-zip') window.location.assign('/api/reports/logs.zip?from=' + rFrom + '&to=' + rTo);
    else if (a === 'save-cred') {
      const id = p.p; await api('/api/credentials', { portalId: id, username: $('u-' + id).value, password: $('p-' + id).value }); $('p-' + id).value = ''; toast('Credentials saved.');
    }
    else if (a === 'test-cred') { t.disabled = true; const r = await api('/api/credentials/test', { portalId: p.p }); toast(r.message || (r.ok ? 'OK' : 'Failed'), !r.ok); }
    else if (a === 'save-settings') await saveSettings();
    else if (a === 'cleanup') {
      const n = parseInt($('s-days').value, 10);
      if (confirm('Permanently delete event, reading and log data older than ' + n + ' days?')) { const r = await api('/api/storage/cleanup', { olderThanDays: n }); toast('Deleted ' + r.deleted + ' item(s).'); renderSettings(); }
    }
    else if (a === 'exit') { if (confirm('Exit the application? Monitoring will stop.')) { await api('/api/app/exit', {}); toast('Application is exiting.'); } }
  } catch (x) { toast(x.message, true); }
  finally { if (a === 'toggle' || a === 'test-cred') t.disabled = false; }
});
document.addEventListener('change', e => {
  if (e.target.id === 'ev-filter') { evFilter = e.target.value; renderMonitor(); }
  else if (e.target.id === 'dev-filter') { devFilter = e.target.value; devPage = 1; loadDevices(); }
  else if (e.target.id === 'r-from' || e.target.id === 'r-to') setRange($('r-from').value, $('r-to').value);
});
let qTimer;
document.addEventListener('input', e => { if (e.target.id === 'dev-q') { clearTimeout(qTimer); qTimer = setTimeout(() => { devQ = e.target.value.trim(); devPage = 1; loadDevices(); }, 250); } });

poll(true).then(() => setView('monitor'));
