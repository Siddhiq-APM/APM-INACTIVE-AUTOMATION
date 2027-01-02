'use strict';
// APM Inactive Automation dashboard. No inline scripts/styles (CSP script-src 'self').
const $ = id => document.getElementById(id);
const esc = x => String(x ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

// ---------- Time (all IST; the header says so once) ----------
const IST = 'Asia/Kolkata';
const fmt = (d, o) => new Intl.DateTimeFormat('en-IN', { timeZone: IST, ...o }).format(d);
const istDay = x => new Intl.DateTimeFormat('en-CA', { timeZone: IST }).format(new Date(x));
function valid(x) { if (!x || String(x).startsWith('0001-01-01')) return null; const d = new Date(x); return Number.isNaN(d.getTime()) ? null : d; }
const time = x => { const d = valid(x); return d ? fmt(d, { hour: 'numeric', minute: '2-digit', hour12: true }).toLowerCase() : '—'; };
// Today: "10:26 pm"; other days: "11 Dec, 10:26 pm"; other years add the year.
function date(x) {
  const d = valid(x); if (!d) return 'Not available';
  if (istDay(d) === istDay(Date.now())) return time(d);
  const sameYear = fmt(d, { year: 'numeric' }) === fmt(new Date(), { year: 'numeric' });
  return fmt(d, { day: 'numeric', month: 'short', ...(sameYear ? {} : { year: 'numeric' }) }) + ', ' + time(d);
}
const fullDate = x => { const d = valid(x); return d ? fmt(d, { dateStyle: 'medium', timeStyle: 'short' }) + ' IST' : 'Not available'; };
const dayLabel = x => fmt(new Date(x), { weekday: 'short', day: 'numeric', month: 'short', year: 'numeric' });
function ago(x) {
  const d = valid(x); if (!d) return '';
  const m = Math.max(0, Math.round((Date.now() - d) / 60000)), h = Math.floor(m / 60), dd = Math.floor(h / 24);
  return dd ? dd + 'd ' + (h % 24) + 'h' : h ? h + 'h ' + (m % 60) + 'm' : m + 'm';
}
// .NET TimeSpan "d.hh:mm:ss" -> "1d 3h 12m"
function dur(t) {
  const m = /^(?:(\d+)\.)?(\d+):(\d+):(\d+)/.exec(t || ''); if (!m) return '';
  const d = +(m[1] || 0), h = +m[2], mi = +m[3];
  return (d ? d + 'd ' : '') + (d || h ? h + 'h ' : '') + mi + 'm';
}

const badge = (x, t = 'neutral') => '<span class="pill ' + t + '">' + esc(x) + '</span>';
const stBadge = s => badge(s || 'Unknown', s === 'Active' ? 'low' : s === 'Inactive' ? 'high' : 'neutral');
const SRV = { Tn: 'TN', Apm: 'APM' };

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
  if ((r.status === 401 || r.status === 428) && window.ME) { location.reload(); throw Error(data.error || 'Please sign in again.'); } // session ended or a password change is due
  if (!r.ok) throw Error(data.error || (data.title ? 'The request was not accepted: ' + data.title : (r.status === 404 || r.status === 405 ? 'This is not available through the remote link (or the relay on the server is an older version). Do it on the monitoring PC.' : 'The local request failed.')));
  return data;
}
function arrayBufferToBase64(buffer) { let b = ''; const u = new Uint8Array(buffer); for (let i = 0; i < u.length; i++) b += String.fromCharCode(u[i]); return btoa(b); }

let view = 'monitor', status = null, events = [], newest = '', attention = null, attentionAt = 0, settingsCache = null, credsCache = {};
let evFilter = 'all', evDir = 'all', devFilter = '', devQ = '', devPage = 1, devTotal = 0, audio, sTab = 'logins';
const openEv = new Set();

// ---------- Shared pieces ----------
const chip = (label, bad, title) => '<span class="chip' + (bad ? ' bad' : '') + '"' + (title ? ' title="' + esc(title) + '"' : '') + '>' + (bad ? '⚠ ' : '') + esc(label) + '</span>';
// Health chips from the latest APM packet: power, CSQ, GPS, battery; problems in red.
// The values come with every APM check. lastData: when they are 15+ min older than the last data, say how old they are.
function healthChips(i, withSub = true, lastData) {
  if (!i) return '<span class="sub">No APM packet yet</span>';
  const s = status?.settings || {}, weak = s.gsmWeakBelow ?? 10, low = s.batteryLowVolts ?? 3.6;
  const chips = [
    i.mainVolts == null ? chip('Power —') : chip(i.mainVolts < 7 ? 'Power cut ' + i.mainVolts + ' V' : 'Power ' + i.mainVolts + ' V', i.mainVolts < 7),
    i.csq == null ? chip('CSQ —') : chip(i.csq < weak ? 'Weak CSQ ' + i.csq : 'CSQ ' + i.csq, i.csq < weak),
    i.gpsFix == null ? '' : chip(i.gpsFix ? 'GPS fixed' : 'GPS not fixed', !i.gpsFix),
    i.batteryVolts == null ? '' : chip(i.batteryVolts < low ? 'Battery low ' + i.batteryVolts + ' V' : 'Battery ' + i.batteryVolts + ' V', i.batteryVolts < low),
  ].join('');
  const old = lastData && new Date(lastData) - new Date(i.at) > 15 * 60000;
  const asOf = !withSub && old ? '<small class="sub" title="The newest power, CSQ and GPS values APM has for this device.">as of ' + esc(date(i.at)) + '</small>' : '';
  const sub = [i.sim, i.firmware && 'FW ' + i.firmware, i.mcu && 'MCU ' + i.mcu, 'packet ' + date(i.at)].filter(Boolean).join(' · ');
  return '<span class="chips">' + chips + '</span>' + asOf + (withSub ? '<small class="sub">' + esc(sub) + '</small>' : '');
}
function srvPill(name, s) {
  if (!s) return '';
  const cls = s.confirmed === 'Active' ? 'ok' : s.confirmed === 'Inactive' ? 'bad' : 'unk';
  return '<span class="spill ' + cls + '"><b>' + name + '</b> ' + esc(s.confirmed) + ' · ' + esc(date(s.lastDataAt)) + '</span>';
}

// ---------- Header health bar (every page) ----------
const hp = (cls, text, title) => '<span class="hpill ' + cls + '"' + (title ? ' title="' + esc(title) + '"' : '') + '>' + esc(text) + '</span>';
function renderHealth(error) {
  const box = $('healthbar'); if (!box) return;
  if (error || !status) { box.innerHTML = hp('bad', error ? 'Disconnected from the app' : 'Connecting…'); return; }
  const s = status, run = s.running, w = s.workers, sound = s.settings?.sound;
  const chrome = !run ? 'idle' : w.alive === w.configured ? 'ok' : w.alive ? 'warn' : 'bad';
  // Opened through the remote viewer relay: view only, no controls (the relay refuses changes anyway).
  document.body.classList.toggle('remote', !!s.remote);
  const navSettings = document.querySelector('[data-view="settings"]');
  if (navSettings && s.remote && window.ME?.role !== 'Lead') navSettings.innerHTML = '<span>⚕</span> Health log';
  box.innerHTML =
    hp(run ? 'ok' : 'bad', run ? '● Monitoring' : '■ Stopped', run ? 'Running since ' + fullDate(s.runningSince) : 'Devices are not being checked') +
    (s.remote ? hp('warn', '👁 View only', 'View only: monitoring is controlled by an admin') :
    '<button class="hbtn ' + (run ? 'stop' : 'start') + '" data-action="toggle">' + (run ? 'Stop' : '▶ Start monitoring') + '</button>') +
    hp(chrome, 'Chrome ' + w.alive + '/' + w.configured) +
    hp(s.tnSession.ok ? 'ok' : 'bad', 'TN login ' + (s.tnSession.ok ? '✓' : '✗'), s.tnSession.error || '') +
    hp(s.apmSession.ok ? 'ok' : 'bad', 'APM login ' + (s.apmSession.ok ? '✓' : '✗'), s.apmSession.error || '') +
    (s.remote ? '' : '<button class="hpill ' + (sound ? 'ok' : 'warn') + '" data-action="sound" title="Alert sound for TN inactive">' + (sound ? '🔔 Sound on' : '🔕 Sound off') + '</button>') +
    '<span class="hnote">Times in IST</span>';
}

// ---------- Monitor ----------
// One screen: a strip of counts, then two tabs (Needs attention / Live events), each a one-line-per-row
// table with paging. Event rows expand in place for the full explanation.
const CAUSE = {
  'tn-server': ['⇄', 'TN not receiving', 'Device is sending to APM but TN is not getting it. Check TN forwarding / TN server, not the device.'],
  'power': ['⚡', 'Power cut', 'Last packet showed main power cut. Check vehicle wiring or battery.'],
  'signal': ['📶', 'Weak signal', 'Last packet had weak GSM signal. Likely a no-network area.'],
  'gps': ['⌖', 'No GPS', 'Last packet had no GPS fix.'],
  'battery': ['🔋', 'Battery low', 'Internal battery low. The device may have shut down after a power cut.'],
  'no-data': ['⏻', 'No data anywhere', 'Both servers are silent and the last packet looked healthy: device off, removed, or no network.'],
  'apm-server': ['⇄', 'APM not receiving', 'TN is receiving but APM is not. Check the APM side.'],
};
const CAUSE_ORDER = Object.keys(CAUSE);
const PAGE = 15;
let monTab = 'attention', attCause = 'all', attPage = 1, evPage = 1, catChanges = [];
const CATS = [['A1', 'APM live, TN not live'], ['A2', 'Intermittent flapping'], ['A3', 'Live on TN, APM not live'], ['B1', 'Main power disconnected'], ['B2', 'Internal battery not charging'],
  ['B3', 'Weak signal / low GPS'], ['B4', 'No data / logs on APM'], ['B5', 'Sudden unexplained stoppage'], ['B6', 'Long-term offline'], ['C1', 'Untagged (removed from SurakshaMitra)']];
const catTitle = c => (CATS.find(x => x[0] === c) || [c, c])[1];
// One chip per current category; hover shows title, since and evidence.
const catChips = cats => (cats || []).map(p => '<span class="cat cat-' + esc(p.code[0]) + (p.pending ? ' cat-pending' : '') + '" title="' + esc(p.code + ' ' + catTitle(p.code) + (p.pending ? ' — confirming (next check within a minute)' : ' — since ' + fullDate(p.since)) + '\n' + p.evidence) + '">' + esc(p.code) + (p.pending ? '…' : '') + '</span>').join('');

function pager(kind, page, total) {
  const pages = Math.max(1, Math.ceil(total / PAGE));
  if (total <= PAGE) return '<div class="mpager"><span class="sub">' + total + ' shown</span></div>';
  return '<div class="mpager"><span class="sub">' + ((page - 1) * PAGE + 1) + '–' + Math.min(page * PAGE, total) + ' of ' + total + '</span>' +
    '<button class="button secondary small" data-action="mpage" data-kind="' + kind + '" data-v="' + (page - 1) + '"' + (page <= 1 ? ' disabled' : '') + '>‹ Prev</button>' +
    '<span class="sub">Page ' + page + ' / ' + pages + '</span>' +
    '<button class="button secondary small" data-action="mpage" data-kind="' + kind + '" data-v="' + (page + 1) + '"' + (page >= pages ? ' disabled' : '') + '>Next ›</button></div>';
}
const clampPage = (p, total) => Math.min(Math.max(1, p), Math.max(1, Math.ceil(total / PAGE)));
const miniSrv = s => !s ? '—' : '<span class="spill ' + (s.confirmed === 'Active' ? 'ok' : s.confirmed === 'Inactive' ? 'bad' : 'unk') + '">' + esc(s.confirmed) + '</span> <span class="sub il">' + esc(date(s.lastDataAt)) + '</span>';

function renderAttention() {
  if (!attention) return '<p class="sub pad">Loading…</p>';
  if (!attention.length) return '<div class="empty"><p>✓ Every device is active on both servers.</p></div>';
  const counts = CAUSE_ORDER.map(k => [k, attention.filter(a => a.cause === k).length]).filter(x => x[1]);
  if (attCause !== 'all' && !counts.some(x => x[0] === attCause)) attCause = 'all';
  const fchip = (k, label, n) => '<button class="fchip' + (attCause === k ? ' on' : '') + (k !== 'all' ? ' c-' + k : '') + '" data-action="cause" data-v="' + k + '">' + esc(label) + ' <b>' + n + '</b></button>';
  const list = attCause === 'all' ? attention : attention.filter(a => a.cause === attCause);
  attPage = clampPage(attPage, list.length);
  const rows = list.slice((attPage - 1) * PAGE, attPage * PAGE).map(a => {
    const [icon, short] = CAUSE[a.cause] || ['', a.label];
    return '<tr class="row-click" tabindex="0" data-action="details" data-imei="' + esc(a.imei) + '"><td class="nowrap"><span class="imei">' + esc(a.imei) + '</span>' + (a.vehicle ? ' <span class="sub il">' + esc(a.vehicle) + '</span>' : '') + '</td>' +
      '<td><span class="cause c-' + esc(a.cause) + '">' + icon + ' ' + esc(short) + '</span> ' + catChips(a.cats) + '</td>' +
      '<td class="nowrap"><b class="bad-text">' + esc(ago(a.since)) + '</b> <span class="sub il">since ' + esc(date(a.since)) + '</span></td>' +
      '<td>' + miniSrv(a.tn) + '</td><td>' + miniSrv(a.apm) + '</td><td>' + healthChips(a.info, false, a.apm?.lastDataAt) + '</td></tr>';
  }).join('');
  return '<div class="fchips">' + fchip('all', 'All', attention.length) + counts.map(([k, n]) => fchip(k, CAUSE[k][0] + ' ' + CAUSE[k][1], n)).join('') + '</div>' +
    (attCause !== 'all' ? '<p class="cause-hint">' + esc(CAUSE[attCause][2]) + '</p>' : '') +
    '<div class="table-wrap"><table class="mtable"><thead><tr><th>Device</th><th>Cause</th><th>Down for</th><th>TN</th><th>APM</th><th>Latest APM packet</th></tr></thead><tbody>' + rows + '</tbody></table></div>' +
    pager('att', attPage, list.length);
}

// Short headline for a finding, e.g. "TN not receiving, APM is live".
function shortIssue(f) {
  const v = f.value || '';
  switch (f.item) {
    case 'Server': return v.startsWith('TN not receiving') ? 'TN not receiving, APM is live' : v.split('.')[0];
    case 'APM during outage': return v.startsWith('Device sent in bursts') ? 'Device was sleeping, sent in bursts' : v.startsWith('APM kept receiving') ? 'TN missed data that APM received' : 'Device off or no network (APM silent too)';
    case 'Main power': return 'Main power disconnected';
    case 'Signal': return v.replace('WEAK, ', 'Weak signal, ');
    case 'GPS': return 'GPS not fixed';
    case 'Internal battery': return 'Internal battery low';
    case 'Tamper': return 'Tamper / box opened';
    case 'APM logs': return 'No APM logs for this period';
    case 'No data': return 'APM was silent too';
    case 'Telemetry': return 'No location packet';
    default: return f.item + ': ' + v.split(' (')[0];
  }
}
const nowOf = e => e.now ? (e.server === 'Tn' ? e.now.tn : e.now.apm) : null;
const isResolved = e => e.direction === 'Inactive' && nowOf(e)?.confirmed === 'Active';
const HEALTH_ITEMS = ['Main power', 'Signal', 'GPS', 'Internal battery', 'Ignition'];
const evIssue = e => { const p = (e.findings || []).find(f => f.problem); return p ? shortIssue(p) : (e.primaryReason || 'Cause unknown'); };

function evDetail(e) {
  const srv = SRV[e.server] || e.server, off = e.direction === 'Inactive';
  const probs = (e.findings || []).filter(f => f.problem), fine = (e.findings || []).filter(f => !f.problem);
  const early = e.previousStatusSince && status?.runningSince && e.previousStatusSince < status.runningSince ? ', already offline when monitoring started' : '';
  const health = fine.filter(f => HEALTH_ITEMS.includes(f.item)).map(f => chip((f.item === 'Internal battery' ? 'Battery' : f.item) + ': ' + f.value)).join('');
  return '<div class="evd">' +
    (!off && e.durationOfPreviousState ? '<p>' + srv + ' had no data for <b>' + esc(dur(e.durationOfPreviousState)) + '</b>' + (e.previousStatusSince ? ' (since ' + esc(date(e.previousStatusSince)) + esc(early) + ')' : '') + '</p>' : '') +
    (probs.length || health ? '<div class="chips">' + probs.map(f => chip(shortIssue(f), true)).join('') + health + '</div>' : '') +
    probs.map(f => '<p class="bad-text">⚠ <b>' + esc(f.item) + ':</b> ' + esc(f.value) + '</p>').join('') +
    fine.filter(f => !HEALTH_ITEMS.includes(f.item)).map(f => '<p><b>' + esc(f.item) + ':</b> ' + esc(f.value) + '</p>').join('') +
    (e.info ? '<p><b>Latest from APM</b> (' + esc(date(e.info.at)) + '): ' + healthChips(e.info) + '</p>' : '') +
    '<p><b>Likely:</b> ' + esc([e.primaryReason, ...(e.supportingReasons || [])].filter(Boolean).join('; ')) + '</p>' +
    '<p class="sub">Detected ' + esc(fullDate(e.confirmedAt)) + ' · last data ' + esc(fullDate(e.lastDataAt)) + (e.lastDataSource === 'detected' ? ' (estimated)' : '') + '</p>' +
    '<button class="button secondary small" data-action="logs" data-imei="' + esc(e.imei) + '" data-id="' + esc(e.id) + '">View logs &amp; packets</button></div>';
}
function evRow(e) {
  const srv = SRV[e.server] || e.server, off = e.direction === 'Inactive', resolved = isResolved(e), open = openEv.has(e.id);
  const cls = resolved ? 'resolved' : off ? 'off' : 'on';
  const tag = resolved ? '<span class="tag ok">✓ Recovered ' + esc(date(nowOf(e).since)) + '</span>' : off ? '<span class="tag bad">Still offline</span>' : '';
  return '<tr class="evr ' + cls + (open ? ' open' : '') + '" tabindex="0" data-action="evrow" data-id="' + esc(e.id) + '">' +
    '<td class="nowrap">' + esc(date(e.confirmedAt)) + '</td>' +
    '<td class="nowrap evr-dir">' + (off ? '▼ ' + srv + ' offline' : '▲ ' + srv + ' online') + '</td>' +
    '<td><button class="link mono" data-action="details" data-imei="' + esc(e.imei) + '">' + esc(e.imei) + '</button></td>' +
    '<td class="evr-issue">' + (off ? '' : '<span class="sub">was: </span>') + esc(evIssue(e)) + ' ' + tag + '</td>' +
    '<td class="evr-now">' + srvPill('TN', e.now?.tn) + srvPill('APM', e.now?.apm) + '</td>' +
    '<td class="chev">' + (open ? '▾' : '▸') + '</td></tr>' +
    (open ? '<tr class="evr-more"><td colspan="6">' + evDetail(e) + '</td></tr>' : '');
}
function catRow(c) {
  const start = c.change === 'Started';
  return '<tr class="evr cat-row ' + (start ? 'cstart' : 'cclear') + '" tabindex="0" data-action="details" data-imei="' + esc(c.imei) + '">' +
    '<td class="nowrap">' + esc(date(c.at)) + '</td><td class="nowrap evr-dir">◆ <span class="cat cat-' + esc(c.code[0]) + '">' + esc(c.code) + '</span> ' + (start ? 'started' : 'cleared') + '</td>' +
    '<td><span class="mono">' + esc(c.imei) + '</span></td><td class="evr-issue"><b>' + esc(c.title) + '</b>' + (start ? '' : ' <span class="sub">lasted ' + esc(dur(durBetween(c.since, c.at))) + '</span>') +
    '<br><span class="sub il">' + esc(c.evidence) + '</span></td><td class="evr-now">' + catChips(c.cats) + '</td><td class="chev"></td></tr>';
}
const durBetween = (a, b) => { const s = Math.max(0, (new Date(b) - new Date(a)) / 1000); return [Math.floor(s / 3600), Math.floor(s % 3600 / 60)].map(n => String(n).padStart(2, '0')).join(':') + ':00'; };
function renderEvents() {
  const list = evDir === 'cat' ? [] : events.filter(e => (evFilter === 'all' || e.server === evFilter) &&
    (evDir === 'all' || (evDir === 'open' ? e.direction === 'Inactive' && !isResolved(e) : e.direction === evDir)));
  // Category changes join the list (by time) under All and under their own button.
  const merged = evDir === 'all' || evDir === 'cat' ? [...list.map(e => ({ t: e.confirmedAt, e })), ...catChanges.map(c => ({ t: c.at, c }))].sort((a, b) => b.t.localeCompare(a.t)) : list.map(e => ({ t: e.confirmedAt, e }));
  evPage = clampPage(evPage, merged.length);
  const seg = (v, label) => '<button class="seg-btn' + (evDir === v ? ' on' : '') + '" data-action="evdir" data-v="' + v + '">' + label + '</button>';
  const rows = merged.slice((evPage - 1) * PAGE, evPage * PAGE).map(x => x.e ? evRow(x.e) : catRow(x.c)).join('');
  return '<div class="feed-controls">' + '<div class="seg">' + seg('all', 'All') + seg('Inactive', '▼ Went offline') + seg('Active', '▲ Came online') + seg('open', '⚠ Still offline') + seg('cat', '◆ Category changes') + '</div>' +
    '<select id="ev-filter" aria-label="Filter events by server"><option value="all">Both servers</option><option value="Tn">TN only</option><option value="Apm">APM only</option></select>' +
    '<span class="sub">Today (IST) · click a row for the full explanation</span></div>' +
    (rows ? '<div class="table-wrap"><table class="mtable evtable"><thead><tr><th>Time</th><th>Change</th><th>Device</th><th>Issue</th><th>Now</th><th></th></tr></thead><tbody>' + rows + '</tbody></table></div>' + pager('ev', evPage, merged.length)
      : '<div class="empty"><p>No status changes match. An event appears when a device changes between active and inactive after its first check' + (status.running ? '' : ' (monitoring is stopped)') + '.</p></div>');
}

function renderMonitor() {
  if (!status) { $('content').innerHTML = '<div class="loading"><span class="spin"></span>Loading…</div>'; return; }
  const s = status, c = s.counts, ap = s.settings;
  const alerts = (s.alerts || []).filter(a => ['critical', 'high', 'info'].includes(a.severity)).map(a => {
    const login = a.category === 'tn-session' || a.category === 'apm-session';
    return '<div class="mbanner sev-' + esc(a.severity) + '" role="alert"><span>' + (a.severity === 'info' ? 'ℹ ' : '⚠ ') + esc(a.message) + '</span>' +
      (login ? '<button class="button small" data-action="login">Open Chrome login</button>' : '') + '</div>';
  }).join('');
  // The category check runs about once a minute while monitoring runs; say so when it is behind or hit a problem (old categories would otherwise look right).
  const cc = s.categoryCheck, ccAge = cc && cc.lastPassAt ? (Date.now() - new Date(cc.lastPassAt).getTime()) / 60000 : null;
  const ccBanner = s.running && ccAge !== null && ccAge > 5 ? '<div class="mbanner sev-high" role="alert"><span>⚠ Categories were last updated ' + Math.round(ccAge) + ' minutes ago. They may be out of date.</span></div>'
    : cc && cc.error ? '<div class="mbanner sev-info" role="alert"><span>ℹ Category check: ' + esc(cc.error) + '. Categories are still being updated.</span></div>' : '';
  // One server's row (15 Dec): inactive, active, unknown, went offline / came online today, counting that server only.
  const serverRow = (name, r, total, unknownNote) => {
    const id = name.toLowerCase(), srv = name === 'TN' ? 'Tn' : 'Apm';
    const share = n => { const pc = total ? Math.round(n * 100 / total) : 0; return '<em>of ' + total + ' · ' + pc + '%</em><i class="kbar"><i data-w="' + pc + '"></i></i>'; };
    const t = (label, n, sub, attrs, cls) => '<button class="kpi ' + cls + '" ' + attrs + '><strong>' + n + '</strong>' + sub + '<span>' + esc(label) + '</span></button>';
    return '<div class="srow"><div class="slab">' + name + '<small>server</small></div>' +
      t(name + ' inactive', r.inactive, share(r.inactive), 'data-action="tile" data-filter="' + id + '-inactive"', 'k-red') +
      t(name + ' active', r.active, share(r.active), 'data-action="tile" data-filter="' + id + '-active"', 'k-green') +
      t(name + ' unknown', r.unknown, '<em>' + esc(unknownNote) + '</em>', 'data-action="tile" data-filter="' + id + '-unknown"', 'k-gray') +
      t('Went offline on ' + name, r.offlineToday, '<em>devices, today</em>', 'data-action="evtile" data-server="' + srv + '" data-filter="Inactive"', 'k-amber') +
      t('Came online on ' + name, r.onlineToday, '<em>devices, today</em>', 'data-action="evtile" data-server="' + srv + '" data-filter="Active"', 'k-blue') + '</div>';
  };
  // Does the APM API answer, and how long one round of all devices takes. "Last checked" is only as fresh as a round.
  const apmApiLine = a => {
    if (!a) return '';
    const word = { waiting: 'Waiting for the first check', ok: 'Working', some: 'Some checks failing', failing: 'Failing', unreachable: 'Not reachable', login: 'Login refused or not saved' }[a.state] || a.state;
    const cls = a.state === 'ok' ? 'completed' : a.state === 'some' || a.state === 'waiting' ? 'pending' : 'failed';
    const round = a.roundMinutes >= 60 ? Math.floor(a.roundMinutes / 60) + ' h ' + a.roundMinutes % 60 + ' min' : a.roundMinutes + ' min';
    return '<p class="sub both-sum" role="status"><span class="pill ' + cls + '">APM API: ' + esc(word) + '</span>' +
      (a.total ? ' ' + a.perMinute + ' devices checked a minute · one round of all devices takes about ' + round + (a.errors ? ' · ' + a.errors + ' of ' + a.total + ' checks failed in the last 5 minutes: ' + esc(a.error || '') : '') : '') + '</p>';
  };
  // Why "All devices" is not TN's own total: TN's list, plus devices the app still watches that the list does not have.
  const listLine = (l, total) => {
    if (!l || !l.on || !l.at) return '';
    const part = (n, label, f) => n ? ' + <button class="linkbtn" data-action="tile" data-filter="' + f + '">' + n + ' ' + label + '</button>' : '';
    return '<p class="sub both-sum">' + total + ' = ' + l.inList + ' in TN\'s list (read ' + esc(date(l.at)) + ')' + part(l.offTn, 'no longer on TN', 'off-tn') + part(l.notInList, 'not in TN\'s list', 'not-in-list') + '. The TN row counts only devices TN still lists.</p>';
  };
  // Both servers: each device in exactly one box, so the five add up to all devices.
  const bothRow = (x, total) => {
    if (!x) return '';
    const t = (label, n, sub, filter, cls) => '<button class="kpi ' + cls + '" data-action="tile" data-filter="' + filter + '"><strong>' + n + '</strong><em>' + esc(sub) + '</em><span>' + esc(label) + '</span></button>';
    return '<div class="srow srow-both"><div class="slab">Both<small>TN + APM</small></div>' +
      t('Live on both', x.both, 'all good', 'both-live', 'k-green') + t('Live on APM only', x.apmOnly, 'same as category A1', 'apm-only', 'k-amber') + t('Live on TN only', x.tnOnly, 'same as category A3', 'tn-only', 'k-amber') +
      t('Not live on either', x.neither, 'really inactive', 'neither', 'k-red') + t('One side unknown', x.unclear, 'not checked yet', 'unclear', 'k-gray') + '</div>' +
      '<p class="sub both-sum">Every device is in one box: ' + [x.both, x.apmOnly, x.tnOnly, x.neither, x.unclear].join(' + ') + ' = ' + total + '.</p>';
  };
  // TN's own inactive report: how old it is, how many it names, how many are live again by the app's later readings.
  const tnReportRow = (r, remote) => {
    if (!r) return '';
    const tile = (n, sub, label, cls) => '<div class="kpi ' + cls + '"><strong>' + n + '</strong><em>' + esc(sub) + '</em><span>' + esc(label) + '</span></div>';
    const btn = remote ? '' : ' <button class="button secondary" data-action="tn-report-check"' + (r.reading ? ' disabled' : '') + '>' + (r.reading ? 'Checking…' : 'Check TN report now') + '</button>';
    const lab = '<div class="slab">TN report<small>TN\'s own list</small></div>';
    const rbtn = remote ? '' : ' <button class="button secondary" data-action="tn-report-recheck">Re-check these devices</button>';
    if (!r.has) return '<div class="srow srow-rep">' + lab + tile('–', 'twice a day, 9:00 and 21:00', 'Not read yet', 'k-gray') + '</div><p class="sub both-sum">' + esc(r.message || 'TN\'s inactive report has not been read yet.') + btn + '</p>';
    const bx = r.boxes || {};
    const rb = (label, n, f, cls) => '<button class="kpi ' + cls + '" data-action="tile" data-filter="rep-' + f + '"><strong>' + (n || 0).toLocaleString() + '</strong><span>' + esc(label) + '</span></button>';
    const today = '<div class="srow srow-rep"><div class="slab">Of those, today<small>both servers now</small></div>' + rb('Live on both', bx.both, 'both-live', 'k-green') + rb('Live on APM only', bx.apmOnly, 'apm-only', 'k-amber') + rb('Live on TN only', bx.tnOnly, 'tn-only', 'k-amber') +
      rb('Not live on either', bx.neither, 'neither', 'k-red') + rb('Not checked yet', bx.unclear, 'unclear', 'k-gray') + '</div>';
    const amber = r.stale ? 'k-amber' : 'k-gray';
    return '<div class="srow srow-rep">' + lab +
      tile(r.inactive.toLocaleString(), 'silent for ' + (r.durationHours ?? '?') + ' hours', 'Inactive in TN\'s report', r.stale ? 'k-amber' : 'k-red') +
      tile(date(r.refreshedAt), r.stale ? 'TN has not refreshed it for over 24 hours' : 'TN refreshed it', 'TN refreshed', amber) +
      tile(date(r.checkedAt), 'we last looked', 'We checked', 'k-gray') +
      tile(r.backLive.toLocaleString(), 'live on TN since that refresh', 'Back live since', 'k-green') +
      tile(r.stillInactive.toLocaleString(), 'no newer reading says live', 'Still inactive', 'k-red') + '</div>' + today +
      '<p class="sub both-sum">The five boxes use each device\'s latest reading. TN read ' + (r.tnReadFrom ? date(r.tnReadFrom) + ' to ' + date(r.tnReadTo) : 'not yet') + ' · APM read ' + (r.apmReadFrom ? date(r.apmReadFrom) + ' to ' + date(r.apmReadTo) : 'not yet') + '. They move by themselves as the app reads each device again; the button only asks for the report\'s devices to be read sooner.</p>' + '<p class="sub both-sum">' + (r.stale ? 'TN\'s report is old: it is shown for comparison only. ' : '') + '<button class="linkbtn" data-action="tile" data-filter="rep-quiet">' + r.notInReport.toLocaleString() + ' devices</button> are inactive in the app but not in TN\'s report (went quiet after TN refreshed it).' + (r.message ? ' ' + esc(r.message) : '') + rbtn + btn + '</p>';
  };
  const k = (label, n, action, filter, cls) => '<button class="kpi ' + cls + '" data-action="' + action + '" data-filter="' + filter + '"><strong>' + n + '</strong><span>' + esc(label) + '</span></button>';
  const tab = (v, label, n) => '<button class="mtab' + (monTab === v ? ' on' : '') + '" data-action="mtab" data-v="' + v + '">' + label + ' <span class="acount">' + n + '</span></button>';
  $('content').innerHTML =
    '<div class="mhead"><h1>Live monitor</h1><span class="sub">' + (s.running ? 'Running since ' + esc(fullDate(s.runningSince)) : (s.remote ? 'Monitoring is stopped on the monitoring PC.' : 'Monitoring is stopped — press Start monitoring at the top.')) +
    (s.tnPass ? ' · TN pass ' + s.tnPass.current + ': ' + s.tnPass.checked + ' / ' + s.tnPass.total + ' checked' +
      (s.tnPass.minutesLeft ? ' (~' + (s.tnPass.minutesLeft >= 60 ? Math.floor(s.tnPass.minutesLeft / 60) + ' h ' : '') + s.tnPass.minutesLeft % 60 + ' min left)' : '') +
      ' · full passes done: <b>' + s.tnPass.done + '</b>' : '') + ' · APM every ' + (ap.apmIntervalSeconds < 60 ? ap.apmIntervalSeconds + ' s' : Math.round(ap.apmIntervalSeconds / 6) / 10 + ' min') + '</span></div>' + alerts +
    ccBanner +
    '<div class="kall"><button class="kall-btn" data-action="tile" data-filter="">All devices <b>' + c.devices + '</b></button>' + (c.untagged ? ' <button class="kall-btn" data-action="tile" data-filter="cat-C1" title="Removed from SurakshaMitra: not checked">Untagged <b>' + c.untagged + '</b></button>' : '') + '<span class="sub">Each row counts one server only</span></div>' + listLine(s.tnList, c.devices) +
    serverRow('TN', s.tn, c.tnDevices, [c.notOnTn ? c.notOnTn + ' not on TN' : '', c.tnNotChecked ? c.tnNotChecked + ' not checked' : ''].filter(Boolean).join(' · ') || 'no TN status yet') +
    serverRow('APM', s.apm, c.devices, 'no APM data yet') + apmApiLine(s.apmApi) +
    tnReportRow(s.tnReport, s.remote) + bothRow(s.cross, c.devices) +
    '<div class="catstrip"><span class="sub il">Categories now (a device can be in more than one):</span>' + CATS.map(([code, title]) => '<button class="catbtn cat-' + code[0] + '" data-action="tile" data-filter="cat-' + code + '" title="' + esc(title) + '"><b>' + code + '</b> ' + esc(title) + ' <strong>' + ((c.categories || {})[code] ?? 0) + '</strong></button>').join('') + '</div>' +
    '<section class="card mcard"><div class="mtabs">' + tab('attention', 'Needs attention now (inactive on TN or APM)', attention ? attention.length : '…') + tab('events', 'Live events today', events.length + catChanges.length + (events.length >= 500 || catChanges.length >= 500 ? '+' : '')) + '</div>' +
    '<div class="mbody">' + (monTab === 'attention' ? renderAttention() : renderEvents()) + '</div></section>';
  if ($('ev-filter')) $('ev-filter').value = evFilter;
  $('content').querySelectorAll('[data-w]').forEach(i => { i.style.width = i.dataset.w + '%'; }); // the page's security policy blocks style="" in the markup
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
  events = list.slice().sort((a, b) => b.confirmedAt.localeCompare(a.confirmedAt));
  if (!fresh.length) return;
  newest = events[0].confirmedAt;
  if (announce) {
    const tnOff = fresh.filter(e => e.server === 'Tn' && e.direction === 'Inactive');
    if (tnOff.length && (window.ME || {}).role !== 'Support') { toast('TN inactive: ' + tnOff.map(e => e.imei).join(', '), true); if (status?.settings?.sound) beep(); }
  }
}
// TN logged out while monitoring: beep now and every 60 s (if sound is on) and flag the tab title until fixed.
let lastLoginBeep = 0;
function loginAlert() {
  const down = status.running && !status.tnSession.ok;
  document.title = (down ? '⚠ TN LOGIN NEEDED · ' : '') + (window.helpTitle || '') + 'APM Inactive Automation';
  if (!down) { lastLoginBeep = 0; return; }
  if (status.settings?.sound && Date.now() - lastLoginBeep > 60000) { lastLoginBeep = Date.now(); beep(); setTimeout(beep, 350); setTimeout(beep, 700); }
}
// Re-rendering must not fight the user: skip while a control on the page has focus or text is selected.
const busy = () => document.activeElement?.matches?.('#content select, #content input, #content textarea') || String(getSelection?.() || '').length > 0;
// Support gets three numbers and nothing else: no device lists, no status, no events (they are refused for Support anyway).
function renderPulse(p) {
  const box = $('healthbar'); if (!box) return;
  document.body.classList.add('remote');
  box.innerHTML = hp(p.monitoring ? 'ok' : 'bad', p.monitoring ? '● Monitoring' : '■ Stopped') + hp('ok', 'My open: ' + p.myOpen) +
    (p.alerts ? hp('warn', '🔔 ' + p.alerts + ' new') : '') + '<span class="hnote">Times in IST</span>';
}
let polling = false, pollTick = 0, lastSig = '';
async function poll(first) {
  // One poll at a time and none while the tab is hidden: a slow link (the relay) used to pile requests up and make every click wait.
  if (polling || (document.hidden && !first)) return;
  polling = true;
  try { await pollOnce(first); } finally { polling = false; }
}
async function pollOnce(first) {
  const heavy = first || pollTick++ % 6 === 0; // events, attention and categories change slowly: every 30 s, the small status every 5 s
  const support = window.ME && window.ME.role === 'Support';
  try {
    status = await api('/api/status');
    if (window.ME && window.ME.role !== 'Admin') status.remote = true; // view only for everyone but the admin; the server refuses the rest anyway
    if (!support) loginAlert();
    // Draw the tiles as soon as the small status is here: the lists below are far bigger and fill in when they arrive.
    if (first) { renderHealth(); if (view === 'monitor' && !busy()) renderMonitor(); }
    if (heavy) {
      // The attention list is every device that is down (megabytes on a large fleet): read it every 2 minutes, not every 30 s.
      const wanted = first || (view === 'monitor' && (!attention || Date.now() - attentionAt >= 120000));
      const [evs, att, cats] = await Promise.all([api('/api/events'), wanted ? api('/api/attention') : Promise.resolve(attention), api('/api/categories')]);
      if (wanted) attentionAt = Date.now();
      attention = att; catChanges = cats;
      addEvents(evs, initialLoaded); initialLoaded = true;
    }
    renderHealth();
    if (support) { try { const p = await api('/api/followup/pulse'); $('healthbar').insertAdjacentHTML('beforeend', hp('ok', 'My open: ' + p.myOpen) + (p.alerts ? hp('warn', '🔔 ' + p.alerts + ' new') : '')); } catch { /* the monitor header is enough */ } }
    const sig = JSON.stringify([view, status, events.length, newest, attention && attention.length, catChanges && catChanges.length]);
    if (view === 'monitor' && !busy()) { if (sig !== lastSig) { lastSig = sig; renderMonitor(); } }
    else if (view === 'devices') { if (heavy || sig !== lastSig) { lastSig = sig; loadDevices(true); } } // rows, chips and filter results follow the data; only the table body is replaced
  } catch (x) { if (support) { try { renderPulse(await api('/api/followup/pulse')); return; } catch { /* fall through */ } } renderHealth(true); }
}
setInterval(poll, 5000);
window.addEventListener('focus', () => poll());

// ---------- Devices ----------
// Says so when the saved categories may be out of date (monitoring stopped, or the check is behind), with Admin's button to judge every device now.
function catStale() {
  const cc = status && status.categoryCheck; if (!cc) return '';
  const age = cc.lastPassAt ? (Date.now() - new Date(cc.lastPassAt).getTime()) / 60000 : null;
  const why = !status.running ? 'Monitoring is stopped, so categories show the last check' + (age !== null ? ' (' + Math.round(age) + ' min ago)' : '') + '.'
    : age === null ? 'Categories have not been checked yet.' : age > 3 ? 'Categories were last updated ' + Math.round(age) + ' minutes ago and may be out of date.' : '';
  if (!why) return '';
  return '<div class="mbanner sev-high" role="alert"><span>⚠ ' + esc(why) + '</span>' + (window.ME && window.ME.role === 'Admin' && !(status && status.remote) ? '<button class="button small" data-action="cat-recalc">Recalculate now</button>' : '') + '</div>';
}
function renderDevices() {
  $('content').innerHTML = catStale() +
    '<div class="page-head"><div><div class="eyebrow">DEVICES</div><h1>Devices</h1><p class="sub">Most recently updated first. Click a row for details.</p></div>' + (status?.tnList?.on ? '' : '<button class="button" data-action="import">Upload IMEIs</button>') + '</div>' +
    '<div class="card"><div class="toolbar"><select id="dev-filter" aria-label="Filter devices"><option value="">All devices</option><option value="tn-inactive">TN inactive</option><option value="apm-inactive">APM inactive</option><option value="tn-unknown">TN unknown</option><option value="apm-unknown">APM unknown</option>' +
    '<option value="tn-active">TN active</option><option value="apm-active">APM active</option><option value="both-live">Live on both</option><option value="rep-both-live">TN report: live on both</option><option value="rep-apm-only">TN report: live on APM only</option><option value="rep-tn-only">TN report: live on TN only</option><option value="rep-neither">TN report: not live on either</option><option value="rep-unclear">TN report: not checked yet</option><option value="rep-quiet">Went quiet after TN refreshed</option><option value="apm-only">Live on APM only (A1)</option><option value="tn-only">Live on TN only (A3)</option><option value="neither">Not live on either</option><option value="unclear">One side unknown</option><option value="mismatch">TN and APM disagree</option><option value="unknown">Unknown status</option><option value="not-on-tn">Not on TN</option><option value="off-tn">No longer on TN</option><option value="not-in-list">Not in TN\'s list</option><option value="suspected">Being confirmed</option>' + CATS.map(([c, t]) => '<option value="cat-' + c + '">' + c + ' ' + esc(t) + '</option>').join('') + '</select>' +
    '<input id="dev-q" type="search" placeholder="Search IMEI or vehicle" aria-label="Search devices"><span id="dev-count" class="sub"></span></div>' +
    '<div class="table-wrap"><table class="devtable mtable"><thead><tr><th>Device</th><th>TN</th><th>APM</th><th>Categories</th><th>Health (latest APM packet)</th><th>Events today</th></tr></thead><tbody id="dev-body"></tbody></table></div>' +
    '<div class="page-footer"><span id="dev-pages" class="sub"></span><span class="actions"><button class="button secondary" data-action="prev">← Previous</button><button class="button secondary" data-action="next">Next →</button></span></div></div>';
  $('dev-filter').value = devFilter; $('dev-q').value = devQ;
  loadDevices();
}
const srvCell = (s, notOnTn) => notOnTn
  ? badge('Not on TN', 'review') + ' <span class="sub il">not in TN vehicle list · checked ' + esc(date(notOnTn)) + '</span>'
  : stBadge(s.confirmed) + (s.suspected ? ' ' + badge('confirming', 'review') : '') + ' <span class="sub il">' + esc(date(s.lastDataAt)) + '</span>';
async function loadDevices(quiet) {
  try {
    const d = await api('/api/devices?filter=' + encodeURIComponent(devFilter) + '&q=' + encodeURIComponent(devQ) + '&page=' + devPage);
    const html = d.rows.map(r => '<tr class="row-click" tabindex="0" data-action="details" data-imei="' + esc(r.imei) + '"><td class="nowrap"><span class="imei">' + esc(r.imei) + '</span>' + (r.vehicle ? ' <span class="sub il">' + esc(r.vehicle) + '</span>' : '') + '</td>' +
      '<td>' + srvCell(r.tn, r.notOnTn) + '</td><td>' + srvCell(r.apm) + '</td><td>' + (catChips(r.cats) || '<span class="sub">—</span>') + '</td><td>' + healthChips(r.info && r.mcu ? { ...r.info, mcu: r.mcu } : r.info) + '</td><td>' + (r.eventsToday ? '<b>' + r.eventsToday + '</b>' : '<span class="sub">0</span>') + '</td></tr>').join('') ||
      '<tr><td colspan="6"><div class="empty"><p>' + (!devFilter && !devQ && status?.tnList?.on
        ? 'Waiting for TN\'s device list. ' + esc(tnListNote(status.tnList) || 'Not read yet.') + ' The first read takes about 45 minutes; devices appear when it finishes. Press Start, log in to a worker Chrome, then use Settings → Monitoring → Read TN list now.'
        : 'No devices match.') + '</p></div></td></tr>';
    const body = $('dev-body'); if (body.dataset.h !== html) { body.innerHTML = html; body.dataset.h = html; } // an unchanged page is not redrawn
    devTotal = d.total; const pages = Math.max(1, Math.ceil(d.total / 25));
    $('dev-count').textContent = d.total + ' device(s)'; $('dev-pages').textContent = 'Page ' + d.page + ' of ' + pages;
  } catch (x) { if (!quiet) toast(x.message, true); }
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
function srvBlock(name, s) {
  return '<div class="sblock"><div class="sblock-head"><b>' + name + '</b>' + stBadge(s.confirmed) + '</div><dl>' +
    '<dt>Last data</dt><dd>' + esc(date(s.lastDataAt)) + (s.lastDataAt ? ' <span class="sub">(' + esc(ago(s.lastDataAt)) + ' ago)</span>' : '') + '</dd>' +
    '<dt>' + esc(s.confirmed) + ' since</dt><dd>' + esc(date(s.since)) + '</dd><dt>Last checked</dt><dd>' + esc(date(s.lastCheckedAt)) + '</dd></dl></div>';
}
async function openDetail(imei, focusId) {
  if (window.ME && window.ME.role === 'Support' && !(window.ME.grants || []).includes('devices')) { toast('Device details are for leads. Take the device from My work to see its data.'); return; }
  try {
    const d = await api('/api/devices/' + encodeURIComponent(imei));
    const evs = d.events.map(e => {
      const likely = [e.primaryReason, ...(e.supportingReasons || [])].filter(Boolean);
      return '<details class="ev-detail" data-id="' + esc(e.id) + '" data-day="' + istDay(e.confirmedAt) + '"' + (e.id === focusId ? ' open' : '') + '><summary>' + esc(date(e.confirmedAt)) + ' · <b>' + (e.direction === 'Inactive' ? '▼ ' : '▲ ') + esc(SRV[e.server] || e.server) + ' ' + (e.direction === 'Inactive' ? 'went offline' : 'back online') +
        '</b> · ' + esc(e.primaryReason) + '</summary><div class="ev-body"><p>Last data ' + esc(fullDate(e.lastDataAt)) + (e.lastDataSource === 'detected' ? ' (est.)' : '') +
        (likely.length > 1 ? '<br>Supporting: ' + esc(likely.slice(1).join('; ')) : '') + '</p><div class="evidence">Loading evidence…</div></div></details>';
    }).join('') || '<p class="sub">No events in the last 90 days.</p>';
    let lastDay = '';
    const reads = [...d.readings].sort((a, b) => b.checkedAt.localeCompare(a.checkedAt)).map(r => {
      const day = istDay(r.checkedAt), head = day !== lastDay ? '<tr class="date-row"><td colspan="5">' + esc(dayLabel(r.checkedAt)) + '</td></tr>' : '';
      lastDay = day;
      return head + '<tr><td>' + esc(time(r.checkedAt)) + '</td><td>' + esc(SRV[r.server] || r.server) + '</td><td>' + stBadge(r.status) + '</td><td>' + esc(date(r.lastDataAt)) + '</td><td>' + (r.popup ? 'TN popup ' : '') + esc(r.error || '') + '</td></tr>';
    }).join('');
    $('detail-content').innerHTML = '<div class="dlg-head"><div><h2 class="mono">' + esc(d.device.imei) + '</h2>' + (d.device.vehicle ? '<p class="sub">' + esc(d.device.vehicle) + '</p>' : '') + '</div></div>' +
      (d.notOnTn ? '<p class="notice-amber">⚠ <b>Not on TN:</b> TN\'s vehicle list has no such IMEI (checked ' + esc(date(d.notOnTn)) + '). Check the IMEI or get it registered on TN.</p>' : '') +
      '<div class="sblocks">' + srvBlock('TN', d.state.tn) + srvBlock('APM', d.state.apm) + '</div>' +
      '<h3 class="details-title">Latest APM packet</h3><div class="dlg-health">' + healthChips(d.info) + '</div>' +
      (status?.remote ? '' : '<h3 class="details-title">Full details from APM</h3><div id="apm-full" data-imei="' + esc(d.device.imei) + '"><p class="sub">Loading…</p></div>') +
      '<h3 class="details-title">Categories</h3>' + ((d.cats || []).length ? '<div class="catnow">' + d.cats.map(p => '<p>' + catChips([p]) + ' <b>' + esc(catTitle(p.code)) + '</b> ' + (p.pending ? 'confirming, within a minute' : 'since ' + esc(fullDate(p.since))) + '<br><span class="sub il">' + esc(p.evidence) + '</span></p>').join('') + '</div>' : '<p class="sub">No category matches right now.</p>') +
      ((d.catHistory || []).length ? '<div class="table-wrap"><table class="compact"><thead><tr><th>Time</th><th>Category</th><th>Change</th><th>Evidence</th></tr></thead><tbody>' +
        d.catHistory.map(c => '<tr><td class="nowrap">' + esc(fullDate(c.at)) + '</td><td>' + catChips([c]) + ' ' + esc(catTitle(c.code)) + '</td><td>' + (c.change === 'Started' ? 'Started' : 'Cleared (lasted ' + esc(dur(durBetween(c.since, c.at))) + ')') + '</td><td>' + esc(c.evidence) + '</td></tr>').join('') + '</tbody></table></div>' : '') +
      '<h3 class="details-title">Events (newest first)</h3>' + evs +
      '<h3 class="details-title">Last 20 readings</h3><div class="table-wrap"><table class="compact"><thead><tr><th>Checked</th><th>Server</th><th>Status</th><th>Last data</th><th>Note</th></tr></thead><tbody>' + (reads || '<tr><td colspan="5">No readings.</td></tr>') + '</tbody></table></div>' +
      '<div class="dlg-danger"><span class="sub">Stop watching this device. Its saved events stay in reports.</span><button class="button danger" data-action="remove" data-imei="' + esc(d.device.imei) + '">Remove device</button></div>';
    $('dialog-toast').hidden = true; if (!$('detail').open) $('detail').showModal();
    $('detail').scrollTop = 0;
    loadApmFull(d.device.imei).catch(x => { if ($('apm-full')) $('apm-full').innerHTML = '<p class="sub">' + esc(x.message) + '</p>'; });
    const open = $('detail-content').querySelector('details[open]'); if (open) { loadEvidence(open); open.scrollIntoView({ block: 'start' }); }
  } catch (x) { toast(x.message, true); }
}
// ---------- Full APM details (this PC only: the remote view has no such route) ----------
const apmTime = x => typeof x === 'string' && /^\d{4}-\d\d-\d\dT[\d:.]+$/.test(x) ? x + 'Z' : x; // APM's times without an offset are UTC
const isApmTime = x => typeof x === 'string' && /^\d{4}-\d\d-\d\dT\d\d:\d\d/.test(x);
const isEmpty = v => v == null || v === '' || (Array.isArray(v) && !v.length) || (typeof v === 'string' && v.startsWith('0001-01-01'));
function apmValue(v) {
  if (isEmpty(v)) return '—';
  if (typeof v === 'boolean') return v ? 'Yes' : 'No';
  return isApmTime(v) ? fullDate(apmTime(v)) : String(v);
}
// Every value of the answer as ["item2.runningHours", value], so a field APM adds later shows up by itself.
function flatten(o, path = '', out = []) {
  if (o !== null && typeof o === 'object' && Object.keys(o).length) for (const [k, v] of Object.entries(o)) flatten(v, path ? path + '.' + k : k, out);
  else out.push([path, o]);
  return out;
}
const facts = (title, rows, sub) => '<div class="sblock"><div class="sblock-head"><b>' + esc(title) + '</b>' + (sub ? '<span class="sub">' + esc(sub) + '</span>' : '') + '</div><dl>' +
  rows.map(([k, v]) => '<dt>' + esc(k) + '</dt><dd>' + esc(apmValue(v)) + '</dd>').join('') + '</dl></div>';
const smallTable = (head, rows) => '<div class="table-wrap"><table class="compact"><thead><tr>' + head.map(h => '<th>' + esc(h) + '</th>').join('') + '</tr></thead><tbody>' +
  rows.map(r => '<tr>' + r.map(v => '<td>' + esc(apmValue(v)) + '</td>').join('') + '</tr>').join('') + '</tbody></table></div>';
function apmFullHtml(f, imei) {
  const button = '<button class="button secondary" data-action="apm-refresh" data-imei="' + esc(imei) + '">Refresh from APM</button>';
  if (!f.device) return '<div class="apm-bar"><span class="sub">Not read yet. They are read on the first APM check after monitoring starts.</span>' + button + '</div>';
  const a = f.device, d = a.device || {}, i1 = a.item1 || {}, i2 = a.item2 || {}, info = a.deviceInfo || {}, l = f.live || {};
  const volts = v => v == null ? null : v + ' V';
  const history = [...(d.firmwareHistory || []).map(h => ['Firmware', h.firmwareVersion, h.previousVersion, h.firstSeenAt, h.lastSeenAt, h.source]),
    ...(d.mcuHistory || []).map(h => ['MCU', h.mcuVersion, h.previousVersion, h.firstSeenAt, h.lastSeenAt, h.source])];
  const all = flatten(a), blank = all.filter(x => isEmpty(x[1])).length;
  return '<div class="apm-bar"><span class="sub">Read ' + esc(fullDate(f.at)) + '. Live values update on every check; the rest once a day.</span>' + button + '</div>' +
    '<div class="sblocks">' +
    facts('Live now', [['Vehicle status', l.vehicleStatus], ['Speed', l.speed == null ? null : l.speed + ' km/h'], ['Ignition', l.ignition == null ? null : l.ignition ? 'On' : 'Off'], ['Main power', volts(l.mainVolts)],
      ['Internal battery', volts(l.batteryVolts)], ['Signal (CSQ)', l.csq], ['GPS fixed', l.gpsFix]], l.at ? 'APM status · ' + date(l.at) : '') +
    facts('Vehicle', [['Plate', d.plateNo], ['Chassis', d.chassis], ['Device serial', d.serial], ['Make and model', [i2.deviceMake, i2.deviceModel].filter(Boolean).join(' ')], ['RTO', d.rtoName], ['Purchased', d.dateofUserPurchase], ['Added to APM', d.entryDate]]) +
    facts('Dealer and owner', [['Distributor', d.distributorName], ['Sub-distributor', d.subDistributorName], ['Dealer', d.dealerName], ['Owner', d.endUserName], ['Owner mobile', info.endUserMobile || d.phoneNumber]], 'This PC only') +
    facts('Day totals', [['Running', i2.runningHours], ['Idle', i2.idleHours], ['Stopped', i2.stopHours], ['No data', i2.noDataHours], ['Started', i2.workStartAt], ['Last stop', i2.lastStopAt], ['Last stop at', i2.lastStopLocation],
      ['Position', i1.latitude == null ? null : i1.latitude + ', ' + i1.longitude], ['Odometer', i1.odometer], ['Overspeed', i2.overSpeedCount]], 'when read') +
    '</div>' +
    ((info.sims || []).length ? '<h4 class="apm-h">SIMs</h4>' + '<div class="table-wrap"><table class="compact"><thead><tr><th>Slot</th><th>Operator</th><th>Number</th><th>ICCID</th><th>SIM make</th></tr></thead><tbody>' + info.sims.map(s => '<tr><td>' + [s.slot, s.vendor, s.number, s.iccid].map(v => esc(apmValue(v))).join('</td><td>') + '</td><td data-make="' + esc(s.slot) + '">…</td></tr>').join('') + '</tbody></table></div>' : '') +
    '<h4 class="apm-h">Firmware ' + esc(apmValue(d.firmwareVersion)) + ' · MCU ' + esc(apmValue(d.mcuVersion)) + '</h4>' +
    (history.length ? smallTable(['Part', 'Version', 'Before', 'First seen', 'Last seen', 'Source'], history) : '<p class="sub">No version history.</p>') +
    '<details class="apm-all"><summary>All fields (' + all.length + ')</summary><label class="check"><input type="checkbox" id="apm-empty"> Show ' + blank + ' empty fields</label>' +
    '<div class="table-wrap"><table class="compact"><tbody>' + all.map(([k, v]) => '<tr' + (isEmpty(v) ? ' class="apm-blank"' : '') + '><td class="mono">' + esc(k) + '</td><td>' + esc(apmValue(v)) + '</td></tr>').join('') + '</tbody></table></div></details>';
}
async function loadApmFull(imei, refresh) {
  const box = $('apm-full'); if (!box) return;
  const f = await api('/api/devices/' + encodeURIComponent(imei) + '/apm' + (refresh ? '/refresh' : ''), refresh ? {} : undefined);
  if (box.isConnected && box.dataset.imei === imei) { box.innerHTML = apmFullHtml(f, imei); window.apmSimMakes?.(imei); } // another device may have been opened meanwhile
}
const yn = v => v == null ? '—' : v ? 'Yes' : 'No';
async function loadEvidence(el) {
  const box = el.querySelector('.evidence'); if (!box || box.dataset.done) return; box.dataset.done = '1';
  try {
    const ev = await api('/api/events/' + encodeURIComponent(el.dataset.id) + '?day=' + encodeURIComponent(el.dataset.day));
    const lines = (ev.reason?.evidenceLines || []).map(l => '<li>' + esc(l) + '</li>').join('');
    const pk = (ev.packets || []).map(p => { const v = p.pvt || {}; return '<tr><td>' + esc(date(p.logAt)) + '</td><td>' + yn(v.mainPowerConnected) + (v.mainVoltage != null ? ' (' + esc(v.mainVoltage) + ' V)' : '') + '</td><td>' + esc(v.batteryVoltage ?? '—') + '</td><td>' + esc(v.gsm ?? '—') + '</td><td>' + yn(v.gpsFix) + '</td><td>' + yn(v.ignition) + '</td><td>' + esc((p.alertIds || []).join(', ') || '—') + '</td><td class="mono">' + esc(p.raw) + '</td></tr>'; }).join('');
    box.innerHTML = (lines ? '<ul>' + lines + '</ul>' : '') + (pk ? '<div class="table-wrap"><table class="packets"><thead><tr><th>Time</th><th>Main power</th><th>Battery (V)</th><th>CSQ</th><th>GPS fix</th><th>Ignition</th><th>Alerts</th><th>Raw</th></tr></thead><tbody>' + pk + '</tbody></table></div>' : '<p>No packets recorded.</p>');
  } catch (x) { box.textContent = x.message; }
}
document.addEventListener('toggle', e => {
  const t = e.target;
  if (t.matches?.('details.ev-detail') && t.open) loadEvidence(t);
}, true);

// ---------- Reports ----------
let rFrom = '', rTo = '';
const prettyDay = d => fmt(new Date(d + 'T12:00:00+05:30'), { day: 'numeric', month: 'short', year: 'numeric' });
function renderReports() {
  rFrom = rFrom || istDay(Date.now()); rTo = rTo || rFrom;
  $('content').innerHTML = '<div class="page-head"><div><div class="eyebrow">REPORTS</div><h1>Reports</h1><p class="sub">Excel summary (who went offline / came online and why), a category report (every A1–B6 change, why, and each device\'s final category) and a ZIP of every event\'s logs.</p></div></div>' +
    '<div class="card"><div class="card-body stack">' +
    '<div class="actions"><button class="button secondary" data-action="range" data-r="today">Today</button><button class="button secondary" data-action="range" data-r="yesterday">Yesterday</button><button class="button secondary" data-action="range" data-r="week">Last 7 days</button></div>' +
    '<div class="form-grid"><div class="field"><label for="r-from">From</label><input id="r-from" type="date"></div><div class="field"><label for="r-to">To</label><input id="r-to" type="date"></div></div>' +
    '<p class="range-label" id="r-label"></p><div id="r-preview">Loading…</div>' +
    '<div class="actions"><button class="button" data-action="dl-xlsx">⬇ Download summary (Excel)</button><button class="button" data-action="dl-cats">⬇ Download category report (Excel)</button><button class="button" data-action="dl-status">⬇ Download status now (Excel)</button><button class="button secondary" data-action="dl-zip">⬇ Download logs (ZIP)</button></div></div></div>';
  $('r-from').value = rFrom; $('r-to').value = rTo; loadPreview();
}
async function loadPreview() {
  $('r-label').textContent = 'Period: ' + (rFrom === rTo ? prettyDay(rFrom) : prettyDay(rFrom) + ' to ' + prettyDay(rTo));
  try {
    const [e, cc] = await Promise.all([api('/api/events?from=' + rFrom + '&to=' + rTo), api('/api/categories?from=' + rFrom + '&to=' + rTo)]);
    const n = (s, d) => e.filter(x => x.server === s && x.direction === d).length;
    const catRows = cc.slice(0, 15).map(c => '<tr><td>' + esc(date(c.at)) + '</td><td class="mono">' + esc(c.imei) + '</td><td>' + '<span class="cat cat-' + esc(c.code[0]) + '">' + esc(c.code) + '</span>' + ' ' + esc(c.title) + '</td><td>' + (c.change === 'Started' ? badge('Started', 'high') : badge('Cleared', 'low')) + '</td><td>' + esc(c.evidence) + '</td><td>' + catChips(c.cats || []) + '</td></tr>').join('');
    const offAll = e.filter(x => x.direction === 'Inactive');
    const off = offAll.slice(0, 15).map(x => {
      const p = (x.findings || []).find(f => f.problem);
      return '<tr><td>' + esc(date(x.confirmedAt)) + '</td><td class="mono">' + esc(x.imei) + '</td><td>' + esc(SRV[x.server]) + '</td><td>' + esc(date(x.lastDataAt)) + '</td><td>' + esc(p ? shortIssue(p) : x.primaryReason) + '</td><td>' + (isResolved(x) ? badge('Recovered', 'low') : badge('Offline', 'high')) + '</td></tr>';
    }).join('');
    $('r-preview').innerHTML = '<div class="kv"><div><span>▼ TN went offline</span><strong>' + n('Tn', 'Inactive') + '</strong></div><div><span>▲ TN came online</span><strong>' + n('Tn', 'Active') + '</strong></div><div><span>▼ APM went offline</span><strong>' + n('Apm', 'Inactive') + '</strong></div><div><span>▲ APM came online</span><strong>' + n('Apm', 'Active') + '</strong></div></div>' +
      (off ? '<h3 class="details-title">Went offline (newest ' + Math.min(15, offAll.length) + ' of ' + offAll.length + ')</h3><div class="table-wrap"><table class="compact"><thead><tr><th>Detected</th><th>IMEI</th><th>Server</th><th>Last data</th><th>Issue</th><th>Now</th></tr></thead><tbody>' + off + '</tbody></table></div>' : '<p class="sub">No devices went offline in this period.</p>') +
      (catRows ? '<h3 class="details-title">Category changes (newest ' + Math.min(15, cc.length) + ' of ' + cc.length + ')</h3><div class="table-wrap"><table class="compact"><thead><tr><th>Time</th><th>IMEI</th><th>Category</th><th>Change</th><th>Why</th><th>Now</th></tr></thead><tbody>' + catRows + '</tbody></table></div>' : '<p class="sub">No category changes in this period.</p>') +
      (e.length >= 500 ? '<p class="sub">Preview shows the newest 500 events; the downloads contain all of them.</p>' : '');
  } catch (x) { $('r-preview').textContent = x.message; }
}
function setRange(from, to) { if (!from || !to || to < from) return; rFrom = from; rTo = to; $('r-from').value = from; $('r-to').value = to; loadPreview(); }

// ---------- Settings ----------
const mask = u => u ? '•'.repeat(Math.max(3, u.length - 3)) + u.slice(-3) : '';
async function renderSettings() {
  $('content').innerHTML = '<div class="loading"><span class="spin"></span>Loading…</div>';
  // Remote viewers only get the health log; a team lead also gets the command list, which the server lets them manage.
  const lead = window.ME?.role === 'Lead';
  if (status?.remote && !(lead && sTab === 'commands')) sTab = 'health';
  try {
    const remote = !!status?.remote;
    const [s, cr, st, iss, rv, cmds, phones] = await Promise.all([remote ? {} : api('/api/settings'), remote ? {} : api('/api/credentials'), remote ? { bytes: 0 } : api('/api/storage'),
      sTab === 'health' ? api('/api/issues?limit=40') : [], sTab === 'remote' ? api('/api/relay') : {}, sTab === 'commands' ? api('/api/followup/commands/all') : [], sTab === 'commands' && !remote ? api('/api/followup/phone').catch(() => []) : []]);
    const apiKeys = sTab === 'apikeys' && !remote ? await api('/api/apikeys') : [];
    settingsCache = s; credsCache = cr;
    const num = (id, label, v, min, max, help) => '<div class="field"><label for="' + id + '">' + label + '</label><input id="' + id + '" type="number" step="any" min="' + min + '" max="' + max + '" value="' + v + '">' + (help ? '<small class="sub">' + help + '</small>' : '') + '</div>';
    const cred = (id, name) => '<div class="cred-row"><strong>' + name + '</strong><input id="u-' + id + '" autocomplete="off" placeholder="' + esc(cr[id] ? 'Saved: ' + mask(cr[id]) + ' (type to change)' : 'Username') + '" aria-label="' + name + ' username">' +
      '<input id="p-' + id + '" type="password" placeholder="Password" autocomplete="new-password" aria-label="' + name + ' password"><div class="actions"><button class="button" data-action="save-cred" data-p="' + id + '">Save</button><button class="button secondary" data-action="test-cred" data-p="' + id + '">Test login</button></div></div>';
    const tab = (v, label) => '<button class="seg-btn' + (sTab === v ? ' on' : '') + '" data-action="stab" data-v="' + v + '">' + label + '</button>';
    const smsCard = '<div class="card"><div class="card-head"><h2>SMS phone</h2></div><div class="card-body"><p class="sub">Commands can also be sent by SMS from a company Android phone with the APM IA Phone app. Every user pairs their own phone (Send command > My phone) and presses <strong>Send by SMS</strong> on a device; their phone sends it from its SIM and brings the answer back. This list shows every paired phone. Firmware commands can be sent this way too; the FTP login then travels in the SMS text.</p>' +
      (phones.length ? '<ul class="plain">' + phones.map(p => '<li><strong>' + esc(p.name) + '</strong> <span class="sub">of ' + esc(p.owner) + ', paired ' + esc(new Date(p.pairedAt).toLocaleString()) + (p.lastSeen ? ', last seen ' + esc(new Date(p.lastSeen).toLocaleString()) : ', not seen yet') + '</span> <button class="button small secondary" data-action="sms-remove" data-id="' + p.id + '">Remove</button></li>').join('') + '</ul>' : '<p class="sub">No phone is paired yet. Every user pairs their own from Send command > My phone.</p>') +
      '</div></div>';
    const body = {
      logins: '<div class="card"><div class="card-head"><h2>Portal logins</h2><button class="button secondary" data-action="login">Open Chrome login</button></div><div class="card-body"><p class="sub">Saved logins are hidden. Type a new username only to change it.</p>' + cred('tn-suraksha', 'TN server') + cred('apmconnect', 'APM Connect') + '</div></div>',
      monitoring: '<div class="card"><div class="card-head"><h2>Monitoring</h2></div><div class="card-body"><div class="set-grid">' +
        num('s-tnc', 'TN cut-off (hours)', s.tnCutoffHours, 0.5, 24, 'No TN data for this long = inactive') + num('s-apmc', 'APM cut-off (hours)', s.apmCutoffHours, 0.5, 24, 'No APM data for this long = inactive') +
        num('s-apmi', 'APM check every (minutes)', s.apmIntervalSeconds / 60, 1, 60) + num('s-tnr', 'TN re-check at least every (minutes)', s.tnMinRecheckSeconds / 60, 1, 60) +
        num('s-conf', 'Confirm delay (minutes)', s.confirmDelaySeconds / 60, 0.5, 10, 'Second TN check before an inactive alert') + num('s-gsm', 'Weak signal below (CSQ)', s.gsmWeakBelow, 1, 31) + num('s-bat', 'Battery low below (V)', s.batteryLowVolts, 2, 5) +
        num('s-cat-days', 'B6 long-term offline after (days)', s.catOfflineDays ?? 10, 1, 90) + num('s-cat-bat', 'B2 battery not charging after (hours)', s.catBatteryHours ?? 6, 1, 72) +
        num('s-cat-flap', 'A2 flapping: offline events in 48 h', s.catFlapCount ?? 3, 2, 20) + num('s-cat-csq', 'B3 weak signal: CSQ below', s.catCsqBelow ?? 12, 1, 31) +
        num('s-cat-sats', 'B3 low GPS: satellites below', s.catSatsBelow ?? 7, 1, 40) + num('s-cat-main', 'B1 main power below (V)', s.catMainVoltsBelow ?? 10, 1, 40) +
        num('s-workers', 'Chrome workers (1–15)', s.workerCount ?? 10, 1, 15, 'Each worker needs its own TN login (CAPTCHA). 10–12 is a safe range. Applies right away.') +
        '</div><div class="actions"><label class="check"><input id="s-tnlist" type="checkbox"' + (s.useTnList ? ' checked' : '') + '> Use TN\'s device list (no Excel upload)</label><button class="button secondary" data-action="tn-list-read">Read TN list now</button><span id="tn-list-note" class="sub">' + esc(tnListNote(status?.tnList)) + '</span></div>' +
        '<div class="actions"><label class="check"><input id="s-auto" type="checkbox"' + (s.autoStart ? ' checked' : '') + '> Start automatically when Windows signs in</label><label class="check"><input id="s-sound" type="checkbox"' + (s.sound ? ' checked' : '') + '> Sound on TN inactive</label><button class="button" data-action="save-settings">Save settings</button></div></div></div>',
      storage: '<div class="card"><div class="card-head"><h2>Storage</h2></div><div class="card-body"><p>Used: <b>' + (st.bytes / 1048576).toFixed(1) + ' MB</b> · oldest day kept: ' + esc(st.oldestDay ? prettyDay(st.oldestDay) : 'none') + '</p>' +
        '<p class="sub">Deleting removes saved readings, event logs and evidence files older than the number of days below. Those events will no longer appear in reports or ZIP exports. The device list and logins are kept. This cannot be undone.</p>' +
        '<div class="actions"><label for="s-days">Delete data older than</label><input id="s-days" type="number" min="7" value="90"> days <button class="button danger" data-action="cleanup">Delete old data</button></div></div></div>' +
        '<div class="card"><div class="card-head"><h2>Start a new device set</h2></div><div class="card-body">' +
        '<p class="sub">Clears every device with its status, events, readings and category history, so the next Excel you upload gets its own reports. Download the current reports first. Monitoring stops. Nothing is deleted: the old data is moved to a backup folder (data\\backups). Logins, Chrome sessions and settings are kept.</p>' +
        '<div class="actions"><button class="button danger" data-action="clear-all">Clear all data…</button></div></div></div>',
      health: '<div class="card"><div class="card-head"><h2>Health log</h2><button class="button" data-action="dl-diag">⬇ Download diagnostics (ZIP)</button></div><div class="card-body">' +
        '<p class="sub">The watchdog records every problem automatically: server errors and restarts, Chrome worker failures, login monitor stops and alerts as they start and clear. Kept 30 days in data\\logs\\issues. The diagnostics ZIP holds these logs only, never logins or Chrome profiles.</p>' +
        (iss.length ? '<table class="issues"><thead><tr><th class="c-time">Time</th><th class="c-lvl">Level</th><th class="c-src">Where</th><th>What happened</th></tr></thead><tbody>' + iss.map(i =>
          '<tr><td>' + esc(fmt(new Date(i.at), { day: '2-digit', month: 'short', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }).replace(',', '')) + '</td><td>' +
          badge(i.severity, i.severity === 'critical' || i.severity === 'high' ? 'high' : i.severity === 'warning' ? 'review' : 'neutral') + '</td><td>' + esc(i.source) + '</td><td>' + esc(i.message) +
          (i.repeats ? ' <span class="sub">(+' + i.repeats + ' more)</span>' : '') + (i.detail ? '<details><summary class="sub">details</summary><pre class="detail">' + esc(i.detail) + '</pre></details>' : '') + '</td></tr>').join('') + '</tbody></table>'
          : '<p>No problems recorded today or yesterday.</p>') + '</div></div>',
      remote: '<div class="card"><div class="card-head"><h2>Remote viewer</h2><span class="hpill ' + (rv.state === 'Connected' ? 'ok' : rv.state === 'Off' ? 'idle' : 'bad') + '">' + esc(rv.state || '') + '</span></div><div class="card-body">' +
        (rv.problem && rv.state !== 'Connected' ? '<p class="hpill bad wide">' + esc(rv.problem) + '</p>' : '') +
        '<p class="sub">Shows these pages at the relay server. Viewers sign in with their own account (Support, Team lead or Admin) and see only what that role allows. The key must match APM_IA_RELAY_KEY on the server.</p>' +
        '<div class="set-grid"><div class="field"><label for="rv-addr">Relay address</label><input id="rv-addr" value="' + esc(rv.address || '') + '"></div>' +
        '<div class="field"><label for="rv-key">Relay key</label><input id="rv-key" type="password" autocomplete="new-password" placeholder="' + (rv.keySet ? 'Saved (type to change)' : 'At least 16 characters') + '"></div>' +
        '<div class="field wide"><label for="rv-pin">Relay certificate fingerprint (SHA-256)</label><input id="rv-pin" class="mono" value="' + esc((rv.certSha256 || '').replace(/(..)(?!$)/g, '$1:')) + '" placeholder="Only for a relay with its own certificate: copy it from the relay\'s start-up line"></div></div>' +
        '<p class="sub">With a fingerprint saved, this PC trusts the relay only if its certificate matches it exactly. Leave it empty for a relay with a normal certificate.</p>' +
        '<label class="check"><input id="rv-login" type="checkbox"' + (rv.remoteLogin ? ' checked' : '') + '> Allow sign-in through the relay <span class="sub">(only with a wss:// address; passwords never travel over plain ws://)</span></label>' +
        '<div class="actions"><button class="button" data-action="save-relay">Save and connect</button>' + (rv.state === 'Busy' ? '<button class="button" data-action="relay-take">Take over here</button>' : '') + (rv.keySet ? '<button class="button secondary" data-action="relay-off">Turn off</button>' : '') + '</div></div></div>',
      apikeys: '<div class="card"><div class="card-head"><h2>Data API keys</h2></div><div class="card-body"><p class="sub">A key lets another team\'s program read device status through the relay. It cannot change anything, and it never gets owner names, mobile numbers or addresses. Give each team its own key, so one can be cancelled alone. It works through the relay only while Remote viewer has Allow sign-in through the relay ticked.</p>' +
        (apiKeys.length ? '<div class="table-wrap"><table class="compact"><thead><tr><th>Team</th><th>Made</th><th>Last used</th><th></th></tr></thead><tbody>' + apiKeys.map(x => '<tr><td>' + esc(x.name) + '</td><td>' + esc(new Date(x.createdAt).toLocaleString()) + '</td><td>' + (x.lastUsed ? esc(new Date(x.lastUsed).toLocaleString()) : 'never') + '</td><td><button class="button danger" data-action="key-remove" data-id="' + x.id + '" data-label="' + esc(x.name) + '">Cancel key</button></td></tr>').join('') + '</tbody></table></div>' : '<p class="sub">No key yet.</p>') +
        '<div class="actions"><label for="key-name">Team name</label><input id="key-name" maxlength="60" autocomplete="off"><button class="button" data-action="key-create">Create key</button></div><div id="key-new" role="status"></div></div></div>',
      commands: '<div class="card"><div class="card-head"><h2>Commands people may send</h2></div><div class="card-body"><p class="sub">Sent through APM Connect to a device that is online there. A command is one word: spaces are fine (tabs and line breaks are not). Support sees only the label. Commands start switched off.</p>' +
        '<div class="table-wrap"><table class="compact"><thead><tr><th>Label</th><th>Command</th><th>Who</th><th>Firmware</th><th>On</th><th></th></tr></thead><tbody>' +
        cmds.map(c => '<tr><td>' + esc(c.label) + '</td><td><code>' + esc(c.text) + '</code></td><td>' + ['Support', 'Lead', 'Admin'][c.who] + '</td><td>' + (c.takesFile ? 'yes' : '') + '</td><td><input type="checkbox" data-cmd-on="' + c.id + '"' + (c.active ? ' checked' : '') + ' aria-label="Switch ' + esc(c.label) + '"></td>' +
          '<td><button class="button secondary" data-cmd-edit="' + c.id + '" data-label="' + esc(c.label) + '" data-text="' + esc(c.text) + '" data-who="' + c.who + '" data-file="' + (c.takesFile ? 1 : 0) + '" data-active="' + (c.active ? 1 : 0) + '">Edit</button> <button class="button danger" data-cmd-del="' + c.id + '" data-label="' + esc(c.label) + '">Delete</button></td></tr>').join('') + '</tbody></table></div>' +
        '<form id="cmd-form" class="grid-form"><input type="hidden" name="id" value="0"><label>Label <input name="label" maxlength="60" required></label><label>Command <input name="text" maxlength="160" required autocomplete="off" spellcheck="false"></label>' +
        '<label>Who may send <select name="who"><option value="0">Support, Lead, Admin</option><option value="1">Lead, Admin</option><option value="2">Admin only</option></select></label>' +
        '<label class="check"><input name="takesFile" type="checkbox"> Firmware command (put {file} where the file name goes)</label><label class="check"><input name="active" type="checkbox"> Switched on</label>' +
        '<button class="button" type="submit">Save command</button> <button class="button secondary" type="reset" id="cmd-reset">New</button></form></div></div>' +
        (remote ? '' : '<div class="card"><div class="card-head"><h2>Firmware files (FOTA)</h2></div><div class="card-body"><p class="sub">The file name used in a firmware command depends on the device type: Neoway IMEIs start 8618500, all others are Quicktel. The version in the file name (QT_1.6.2.bin is 1.6.2) is the target: a device below it counts as older. The FTP login is saved here, encrypted, and never shown.</p>' +
        '<div class="set-grid"><div class="field"><label for="f-neo">Neoway firmware file</label><input id="f-neo" value="' + esc(s.fotaFileNeoway || '') + '" placeholder="e.g. NEO_1.6.3.bin"></div><div class="field"><label for="f-qt">Quicktel firmware file</label><input id="f-qt" value="' + esc(s.fotaFileQuicktel || '') + '" placeholder="e.g. QT_1.6.2.bin"></div><div class="field"><label for="m-neo">Neoway GPS firmware file (SET MOTA)</label><input id="m-neo" value="' + esc(s.motaFileNeoway || '') + '" placeholder="e.g. GPS_0.1.5.bin"></div><div class="field"><label for="m-qt">Quicktel GPS firmware file (SET MOTA)</label><input id="m-qt" value="' + esc(s.motaFileQuicktel || '') + '" placeholder="e.g. GPS_0.1.5.bin"></div>' +
        '<div class="field wide"><label for="f-sim">Neoway GSM firmware file by SIM make (one line each, MAKE=file.bin)</label><textarea id="f-sim" rows="3" spellcheck="false">' + esc(s.fotaFilesBySimMake || '') + '</textarea><div class="sub">When this list is not empty, a Neoway SET FOTA command looks up the SIM make from the device ICCID and uses the file for that make. A make not listed here is refused. Empty = use the Neoway file above.</div></div><div class="field"><label for="f-simurl">SIM make service address</label><input id="f-simurl" value="' + esc(s.simMakeUrl || '') + '"></div>' +
        '<div class="field"><label for="f-first">Quicktel older-version file (sent first)</label><input id="f-first" value="' + esc(s.fotaFirstFileQuicktel || '') + '" placeholder="e.g. QT_1.6.2.bin"><div class="sub">A Quicktel device below this version gets this file first, and the normal file once it is back online. Empty = one step.</div></div><div class="field"><label for="f-firstcmd">Command for the older-version step</label><input id="f-firstcmd" value="' + esc(s.fotaFirstCommand || '') + '" spellcheck="false"><div class="sub">Must start with SET FOTA and hold one {file}. {fota} is the FTP address and login.</div></div><div class="field"><label for="f-host">FTP server address</label><input id="f-host" value="' + esc(s.fotaHost || '') + '"></div><div class="field"><label for="f-port">FTP port</label><input id="f-port" type="number" min="1" max="65535" value="' + (s.fotaPort || 21) + '"></div></div>' +
        '<div class="actions"><button class="button" data-action="save-fota">Save firmware settings</button></div>' + cred('fota-ftp', 'FOTA FTP login') + '</div></div>' + smsCard),
      app: '<div class="card"><div class="card-head"><h2>Application</h2></div><div class="card-body"><p class="sub">Exit closes this app and stops monitoring. Chrome windows stay open; run Start.cmd to open the app again.</p><button class="button danger" data-action="exit">Exit application</button></div></div>',
    };
    $('content').innerHTML = '<div class="page-head"><div><div class="eyebrow">' + (remote && !lead ? 'HEALTH' : 'SETTINGS') + '</div><h1>' + (remote ? (lead ? 'Settings' : 'Health log') : 'Settings &amp; connection') + '</h1></div><div class="seg">' +
      (remote ? (lead ? tab('commands', 'Commands') + tab('health', 'Health') : '') : tab('logins', 'Logins') + tab('monitoring', 'Monitoring') + tab('commands', 'Commands') + tab('storage', 'Storage') + tab('health', 'Health') + tab('remote', 'Remote viewer') + tab('apikeys', 'Data API') + tab('app', 'Application')) + '</div></div>' + body[sTab];
  } catch (x) { $('content').innerHTML = '<p>' + esc(x.message) + '</p>'; }
}
function tnListNote(t) {
  if (!t) return '';
  if (t.reading) return 'Reading TN\'s list now.';
  if (t.last && !t.last.ok) return t.last.error || '';
  return t.at ? t.total.toLocaleString() + ' of ' + t.total.toLocaleString() + ' read, ' + new Date(t.at).toLocaleString() + (t.offTn ? ' · ' + t.offTn + ' no longer on TN' : '') : 'Not read yet.';
}
async function saveSettings() {
  const v = id => parseFloat($(id).value);
  // POST replaces the whole record: start from the last GET.
  const next = { ...settingsCache, tnCutoffHours: v('s-tnc'), apmCutoffHours: v('s-apmc'), apmIntervalSeconds: Math.round(v('s-apmi') * 60), tnMinRecheckSeconds: Math.round(v('s-tnr') * 60),
    confirmDelaySeconds: Math.round(v('s-conf') * 60), gsmWeakBelow: Math.round(v('s-gsm')), batteryLowVolts: v('s-bat'), workerCount: Math.round(v('s-workers')), autoStart: $('s-auto').checked, sound: $('s-sound').checked, useTnList: $('s-tnlist').checked,
    catOfflineDays: Math.round(v('s-cat-days')), catBatteryHours: v('s-cat-bat'), catFlapCount: Math.round(v('s-cat-flap')), catCsqBelow: Math.round(v('s-cat-csq')),
    catSatsBelow: Math.round(v('s-cat-sats')), catMainVoltsBelow: v('s-cat-main') };
  settingsCache = await api('/api/settings', next); toast('Settings saved.'); poll();
}

// ---------- Navigation and actions ----------
const titles = { help: 'Help', firmware: 'Firmware update', sendcmd: 'Send command', fureport: 'Follow-up report', monitor: 'Live monitor', devices: 'Devices', reports: 'Reports', settings: 'Settings', mywork: 'My work', overview: 'Follow-up overview', dealers: 'Dealers', guide: 'SOP guide', tracker: 'Tracker', followup: 'Follow-up', team: 'Team', users: 'Users', access: 'Access', smart: 'Smart summary', sop: 'Checklist' };
// A "Loading…" cover appears only when a page takes more than about a second, so quick pages do not flicker.
let loadingTimer;
function loadingWhile(fn) {
  clearTimeout(loadingTimer);
  const done = () => { clearTimeout(loadingTimer); $('content').classList.remove('slow-load'); };
  loadingTimer = setTimeout(() => $('content').classList.add('slow-load'), 1000);
  try { Promise.resolve(fn()).then(done, done); } catch (x) { done(); throw x; }
}
function setView(v) {
  view = v; $('breadcrumb').textContent = titles[v]; $('content').classList.remove('fu-page', 'smart-page');
  document.querySelectorAll('[data-view]').forEach(b => b.classList.toggle('active', b.dataset.view === (v === 'followup' ? 'mywork' : v)));
  loadingWhile(({ help: () => window.renderHelp(), sendcmd: () => window.renderSendCommand(), firmware: () => window.renderFirmware(), fureport: () => window.renderFuReport(), monitor: renderMonitor, devices: renderDevices, reports: renderReports, settings: renderSettings, mywork: () => window.renderMyWork(), overview: () => window.renderOverview(), dealers: () => window.renderDealers(), guide: () => window.renderGuide(), tracker: () => window.renderTracker(), followup: () => window.renderFollowup(), team: () => window.renderTeam(), users: () => window.renderUsers(), smart: () => window.renderSmart(), access: () => window.renderAccess(), sop: () => window.renderSop() })[v]);
  if (v === 'monitor') poll();
}
document.addEventListener('click', async e => {
  const nav = e.target.closest('[data-view]'); if (nav) { setView(nav.dataset.view); return; }
  if (e.target.id === 'close-detail') { $('detail').close(); return; }
  if (e.target.id === 'toast') { e.target.hidden = true; return; }
  if (e.target.closest('summary')) return; // expanding a section, not an action
  const t = e.target.closest('[data-action]'); if (!t) return;
  const a = t.dataset.action, p = t.dataset;
  try {
    if (a === 'tile') { devFilter = p.filter; devPage = 1; devQ = ''; setView('devices'); }
    else if (a === 'evtile') { monTab = 'events'; evDir = p.filter; evFilter = p.server || 'all'; evPage = 1; renderMonitor(); }
    else if (a === 'evdir') { evDir = p.v; evPage = 1; renderMonitor(); }
    else if (a === 'mtab') { monTab = p.v; renderMonitor(); }
    else if (a === 'cause') { attCause = p.v; attPage = 1; renderMonitor(); }
    else if (a === 'mpage') { if (p.kind === 'att') attPage = +p.v; else evPage = +p.v; renderMonitor(); }
    else if (a === 'evrow') { openEv.has(p.id) ? openEv.delete(p.id) : openEv.add(p.id); renderMonitor(); }
    else if (a === 'toggle') {
      if (status?.running && !confirm('Stop monitoring? Devices will no longer be checked. The Chrome workers stay open and signed in.')) return;
      t.disabled = true; await api(status?.running ? '/api/monitor/stop' : '/api/monitor/start', {}); await poll();
    }
    else if (a === 'sound') { const s = await api('/api/settings'); await api('/api/settings', { ...s, sound: !s.sound }); toast(s.sound ? 'Alert sound off.' : 'Alert sound on.'); await poll(); }
    else if (a === 'login') { const r = await api('/api/portals/login', {}); toast(r.message || 'Chrome login opened. Sign in to both tabs and leave Chrome open.'); }
    else if (a === 'logs' || a === 'details') openDetail(p.imei, p.id);
    else if (a === 'apm-refresh') { t.disabled = true; try { await loadApmFull(p.imei, true); toast('Details read from APM.'); } finally { t.disabled = false; } }
    else if (a === 'import') importDialog();
    else if (a === 'tn-report-recheck') { t.disabled = true; try { const r = await api('/api/tn-report/recheck', {}); toast(r.message); } catch (x) { toast(x.message, true); } finally { t.disabled = false; } }
    else if (a === 'tn-report-check') { t.disabled = true; try { const r = await api('/api/tn-report/check', {}); toast(r.message); } catch (x) { toast(x.message, true); } finally { t.disabled = false; poll(); } }
    else if (a === 'tn-list-read') {
      t.disabled = true; $('tn-list-note').textContent = 'Reading TN\'s list: about 45 minutes on one Chrome. Checking goes on.';
      try { const r = await api('/api/tn-list/read', {}); $('tn-list-note').textContent = r.ok ? 'Read ' + r.read.toLocaleString() + ' of ' + r.total.toLocaleString() + ': ' + r.added + ' new, ' + r.gone + ' gone, ' + r.back + ' back.' : r.error; }
      catch (x) { $('tn-list-note').textContent = x.message; } finally { t.disabled = false; poll(); }
    }
    else if (a === 'submit-import') await submitImport();
    else if (a === 'prev') { if (devPage > 1) { devPage--; loadDevices(); } }
    else if (a === 'next') { if (devPage * 25 < devTotal) { devPage++; loadDevices(); } }
    else if (a === 'remove') {
      if (confirm('Stop watching ' + p.imei + '? It will no longer be checked. Its saved events stay in reports.')) {
        await api('/api/devices/' + encodeURIComponent(p.imei), undefined, 'DELETE'); if ($('detail').open) $('detail').close(); toast('Device removed.'); if (view === 'devices') loadDevices(); else poll();
      }
    }
    else if (a === 'range') { const day = k => istDay(Date.now() - k * 86400000); if (p.r === 'today') setRange(day(0), day(0)); else if (p.r === 'yesterday') setRange(day(1), day(1)); else setRange(day(6), day(0)); }
    else if (a === 'dl-xlsx') window.apmDownload('/api/reports/summary.xlsx?from=' + rFrom + '&to=' + rTo);
    else if (a === 'dl-status') window.apmDownload('/api/reports/status-now.xlsx');
    else if (a === 'dl-cats') window.apmDownload('/api/reports/categories.xlsx?from=' + rFrom + '&to=' + rTo);
    else if (a === 'dl-zip') window.apmDownload('/api/reports/logs.zip?from=' + rFrom + '&to=' + rTo);
    else if (a === 'sms-remove') { if (confirm('Remove this phone? It stops working at once.')) { await api('/api/followup/phone/' + p.id + '/remove', {}); toast('Phone removed.'); renderSettings(); } }
    else if (a === 'dl-diag') window.apmDownload('/api/diagnostics.zip');
    else if (a === 'stab') { sTab = p.v; renderSettings(); }
    else if (a === 'save-fota') { settingsCache = await api('/api/settings', { ...settingsCache, fotaFileNeoway: $('f-neo').value.trim(), fotaFileQuicktel: $('f-qt').value.trim(), motaFileNeoway: $('m-neo').value.trim(), motaFileQuicktel: $('m-qt').value.trim(), fotaHost: $('f-host').value.trim(), fotaFirstFileQuicktel: $('f-first').value.trim(), fotaFirstCommand: $('f-firstcmd').value.trim(), fotaFilesBySimMake: $('f-sim').value.replace(/\r/g, '').trim(), simMakeUrl: $('f-simurl').value.trim(), fotaPort: Math.round(parseFloat($('f-port').value) || 21) }); toast('Firmware settings saved.'); }
    else if (a === 'cat-recalc') { t.disabled = true; const r = await api('/api/categories/recalculate', {}); toast('Categories recalculated for ' + r.devices + ' devices.'); await poll(true); renderDevices(); }
    else if (a === 'save-relay') { await api('/api/relay', { address: $('rv-addr').value.trim(), key: $('rv-key').value, remoteLogin: $('rv-login').checked, certSha256: $('rv-pin').value.trim() }); toast('Remote viewer saved. Connecting…'); setTimeout(renderSettings, 3000); renderSettings(); }
    else if (a === 'relay-take') { if (!confirm('Take the relay from the other PC? That PC loses the remote viewer until you switch this one off.')) return; await api('/api/relay/takeover', {}); toast('Taking over the relay…'); setTimeout(renderSettings, 3000); }
    else if (a === 'key-create') { const k = await api('/api/apikeys', { name: $('key-name').value }); await renderSettings(); $('key-new').innerHTML = '<p><strong>Key for ' + esc(k.name) + '. Copy it now: it is not shown again.</strong></p><input class="mono" readonly value="' + esc(k.key) + '" aria-label="New API key" size="60">'; $('key-new').querySelector('input').select(); }
    else if (a === 'key-remove') { if (!confirm('Cancel the key for ' + p.label + '? Their program stops getting data.')) return; await api('/api/apikeys/' + p.id + '/remove', {}); toast('Key cancelled.'); renderSettings(); }
    else if (a === 'relay-off') { if (!confirm('Turn off the remote viewer? The remote page will show "offline".')) return; await api('/api/relay', { off: true }); toast('Remote viewer turned off.'); renderSettings(); }
    else if (a === 'save-cred') {
      const id = p.p, username = $('u-' + id).value.trim() || credsCache[id] || '';
      await api('/api/credentials', { portalId: id, username, password: $('p-' + id).value }); toast('Login saved.'); renderSettings();
    }
    else if (a === 'test-cred') { t.disabled = true; const r = await api('/api/credentials/test', { portalId: p.p }); toast(r.message || (r.ok ? 'OK' : 'Failed'), !r.ok); }
    else if (a === 'save-settings') await saveSettings();
    else if (a === 'cleanup') {
      const n = parseInt($('s-days').value, 10);
      if (confirm('Permanently delete readings, event logs and evidence older than ' + n + ' days? This cannot be undone.')) { const r = await api('/api/storage/cleanup', { olderThanDays: n }); toast('Deleted ' + r.deleted + ' item(s).'); renderSettings(); }
    }
    else if (a === 'clear-all') {
      if (prompt('This removes ALL devices and their history from the app (a backup copy is kept in data\\backups).\nDownload your reports first.\n\nType CLEAR to continue:') === 'CLEAR') {
        const r = await api('/api/data/clear', { confirm: 'CLEAR' });
        toast('All data cleared. Backup: ' + r.backup);
        setTimeout(() => location.reload(), 2500);
      } else toast('Nothing was cleared.');
    }
    else if (a === 'exit') { if (confirm('Exit the application? Monitoring will stop.')) { await api('/api/app/exit', {}); toast('Application is exiting.'); } }
  } catch (x) { toast(x.message, true); }
  finally { if (a === 'toggle' || a === 'test-cred') t.disabled = false; }
});
document.addEventListener('keydown', e => {
  if (e.key !== 'Enter') return;
  if (e.target.matches?.('tr.row-click')) openDetail(e.target.dataset.imei);
  else if (e.target.matches?.('tr.evr')) e.target.click();
});
document.addEventListener('change', e => {
  if (e.target.id === 'ev-filter') { evFilter = e.target.value; evPage = 1; e.target.blur(); renderMonitor(); }
  else if (e.target.id === 'apm-empty') e.target.closest('.apm-all').classList.toggle('show-empty', e.target.checked);
  else if (e.target.id === 'dev-filter') { devFilter = e.target.value; devPage = 1; loadDevices(); }
  else if (e.target.id === 'r-from' || e.target.id === 'r-to') setRange($('r-from').value, $('r-to').value);
});
let qTimer;
document.addEventListener('input', e => { if (e.target.id === 'dev-q') { clearTimeout(qTimer); qTimer = setTimeout(() => { devQ = e.target.value.trim(); devPage = 1; loadDevices(); }, 250); } });

poll(true).then(() => setView(window.ME && window.ME.role === 'Support' ? 'mywork' : 'monitor'));

// ---------- Downloads with feedback (2.21): a visible "preparing" box with a timer, a "downloaded" note, and a clear reason when it fails ----------
(function () {
  let box, timer, hideTimer;
  const show = (cls, title, sub, withClose) => {
    if (!box) { box = document.createElement('div'); box.className = 'dlbox'; box.setAttribute('role', 'status'); document.body.append(box); }
    clearTimeout(hideTimer); box.hidden = false; box.className = 'dlbox ' + cls;
    box.innerHTML = (cls === 'run' ? '<span class="spin"></span>' : cls === 'ok' ? '<b class="dlmark">✔</b>' : '<b class="dlmark">!</b>') + '<div><b></b><div class="sub"></div></div>' + (withClose ? '<button class="button secondary" type="button">Close</button>' : '');
    box.querySelector('div b').textContent = title; box.querySelector('.sub').textContent = sub || '';
    if (withClose) box.querySelector('button').addEventListener('click', () => { box.hidden = true; });
  };
  window.apmDownload = async function (url) {
    if (timer) return; // one at a time
    const t0 = Date.now(), name = (url.split('?')[0].split('/').pop() || 'download');
    const tick = () => show('run', 'Preparing ' + name + '…', Math.round((Date.now() - t0) / 1000) + ' s. Large reports can take a minute. Please keep this page open.');
    tick(); timer = setInterval(tick, 1000);
    try {
      const r = await fetch(url, { credentials: 'same-origin' });
      if (!r.ok) {
        let why = ''; try { const j = await r.clone().json(); why = j.error || j.title || ''; } catch { /* not JSON */ }
        throw Error(why || (r.status === 404 ? 'The server does not have this download (HTTP 404). On the remote link this means the relay server needs the newest version.' : r.status === 403 ? 'Your role may not download this.' : r.status === 401 ? 'You are signed out. Sign in again.' : 'The server answered HTTP ' + r.status + '.'));
      }
      const blob = await r.blob(), cd = r.headers.get('Content-Disposition') || '', m = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(cd);
      const a = document.createElement('a'); a.href = URL.createObjectURL(blob); a.download = m ? decodeURIComponent(m[1]) : name; document.body.append(a); a.click(); a.remove();
      setTimeout(() => URL.revokeObjectURL(a.href), 30000);
      show('ok', 'Downloaded ' + a.download, 'Took ' + Math.round((Date.now() - t0) / 1000) + ' s. It is in your Downloads folder.');
      hideTimer = setTimeout(() => { box.hidden = true; }, 6000);
    } catch (x) {
      show('err', 'The download did not finish', x.message || 'Unknown error.', true);
    } finally { clearInterval(timer); timer = null; }
  };
  // Any link to a generated report goes through the box above.
  document.addEventListener('click', e => {
    const a = e.target.closest && e.target.closest('a[href]'); if (!a) return;
    const h = a.getAttribute('href') || '';
    if (/^\/api\/.+\.(xlsx|zip)(\?|$)/.test(h)) { e.preventDefault(); window.apmDownload(h); }
  });
})();

// ---------- Overall search (2.22): IMEI (full or last 6+ digits) or vehicle number, from any page ----------
(function () {
  const form = document.getElementById('lookup-form'), input = document.getElementById('lookup-q'); if (!form || !input) return;
  let pop;
  const stamp = v => v ? new Date(v + '+05:30').toLocaleString('en-IN', { timeZone: 'Asia/Kolkata', day: '2-digit', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false }) : 'no data time';
  const tone = s => s === 'Active' ? 'ok' : s === 'Inactive' ? 'bad' : 'idle';
  const BOX = { 'both-live': 'Live on both', 'apm-only': 'Live on APM only', 'tn-only': 'Live on TN only', neither: 'Not live on either', unclear: 'Not checked yet' };
  const close = () => { if (pop) { pop.remove(); pop = null; } };
  const show = html => { close(); pop = document.createElement('div'); pop.className = 'lookup-pop'; pop.innerHTML = '<div class="lookup-card" role="dialog" aria-modal="true" aria-label="Device details">' + html + '</div>'; document.body.append(pop); pop.addEventListener('click', e => { if (e.target === pop || e.target.closest('[data-lk=close]')) close(); }); };
  const row = (k, v) => '<tr><td>' + esc(k) + '</td><td>' + v + '</td></tr>';
  function detail(d) {
    const me = window.ME || {}, mine = d.holder && d.holder === me.displayName, lead = me.role !== 'Support', h = d.health;
    const srv = (n, x) => '<div class="lk-srv ' + tone(x.status) + '"><small>' + n + '</small><b>' + esc(x.status) + '</b><span>Last data ' + esc(stamp(x.lastData)) + '</span></div>';
    show('<div class="lk-head"><div><b>' + esc(d.imei) + '</b><div class="sub">' + esc(d.vehicle || 'no vehicle number') + (d.dealer ? ' · Dealer: ' + esc(d.dealer) : '') + '</div></div><button class="button secondary" data-lk="close" type="button" aria-label="Close">Close</button></div>' +
      '<div class="lk-srvs">' + srv('TN', d.tn) + srv('APM', d.apm) + '</div><table class="lk-table">' +
      row('Box today', esc(BOX[d.box] || d.box)) + row('Category', d.category ? esc(d.category) + ' <span class="sub">since ' + esc(stamp(d.categorySince)) + '</span>' : 'None') +
      (h ? row('Power / battery', (h.power ?? '–') + ' V · ' + (h.battery ?? '–') + ' V') + row('Signal / GPS', 'CSQ ' + (h.csq ?? '–') + ' · ' + (h.gps === true ? 'GPS fixed' : h.gps === false ? 'No GPS fix' : 'GPS unknown')) + row('Firmware', esc(h.firmware || '–')) + row('Latest packet', esc(stamp(h.at))) : '') +
      row('Follow-up', d.holder ? 'Held by ' + esc(d.holder) + (d.lastNote ? ' <span class="sub">· last note ' + esc(stamp(d.lastNote)) + '</span>' : '') : 'Not held by anyone') + '</table>' +
      (!h && !lead ? '<p class="sub">Power, signal, GPS and firmware show for the person holding the device.</p>' : '') +
      '<div class="lk-actions">' + (lead || mine ? '<button class="button" type="button" data-fu="show" data-imei="' + esc(d.imei) + '" data-lk="close">Open follow-up (checks it now)</button>' : '') +
      (lead && (me.role === 'Admin' || (me.grants || []).includes('devices') || me.role === 'Lead') ? '<button class="button secondary" type="button" data-lk-dev="' + esc(d.imei) + '">Full device page</button>' : '') + '</div>');
    pop.querySelector('[data-lk-dev]')?.addEventListener('click', e => { const i = e.target.dataset.lkDev; close(); openDetail(i); });
  }
  function pick(r) {
    show('<div class="lk-head"><b>' + r.count + ' devices match</b><button class="button secondary" data-lk="close" type="button">Close</button></div>' + (r.count > r.matches.length ? '<p class="sub">Showing the first ' + r.matches.length + '. Type more digits or letters to narrow it.</p>' : '') +
      '<ul class="plain lk-list">' + r.matches.map(m => '<li><button class="linkbtn" data-lk-pick="' + esc(m.imei) + '" type="button">' + esc(m.imei) + '</button> <span class="sub">' + esc(m.vehicle) + (m.dealer ? ' · ' + esc(m.dealer) : '') + '</span></li>').join('') + '</ul>');
    pop.querySelectorAll('[data-lk-pick]').forEach(b => b.addEventListener('click', () => go(b.dataset.lkPick)));
  }
  async function go(q) {
    q = (q || '').replace(/[^A-Za-z0-9]/g, ''); if (q.length < 3) { show('<div class="lk-head"><b>Type at least 6 digits of an IMEI or 3 characters of a vehicle number.</b><button class="button secondary" data-lk="close" type="button">Close</button></div>'); return; }
    try {
      const r = await api('/api/followup/lookup/' + encodeURIComponent(q));
      if (r.count === 0) show('<div class="lk-head"><b>No device with that IMEI or vehicle number in this app\'s list.</b><button class="button secondary" data-lk="close" type="button">Close</button></div>');
      else if (r.device) detail(r.device); else pick(r);
    } catch (x) { show('<div class="lk-head"><b>' + esc(x.message) + '</b><button class="button secondary" data-lk="close" type="button">Close</button></div>'); }
  }
  form.addEventListener('submit', e => { e.preventDefault(); go(input.value); });
  document.addEventListener('keydown', e => {
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'k') { e.preventDefault(); input.focus(); input.select(); }
    else if (e.key === '/' && !/^(INPUT|TEXTAREA|SELECT)$/.test(document.activeElement.tagName) && !document.activeElement.isContentEditable) { e.preventDefault(); input.focus(); }
    else if (e.key === 'Escape') close();
  });
})();
