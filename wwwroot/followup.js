// My work and Follow-up pages. Uses the dashboard's helpers (api, esc, toast, $, setView) and talks only to /api/followup/*.
// The server decides who may do what; this page only hides what a person cannot use.
(() => {
  const TNPOLL = 1500;
  let codes = null, current = null, checkRun = 0;
  const role = () => (window.ME && window.ME.role) || 'Support';
  const privileged = () => role() === 'Admin' || role() === 'Lead';
  const when = x => x ? new Intl.DateTimeFormat('en-IN', { timeZone: 'Asia/Kolkata', dateStyle: 'medium', timeStyle: 'short' }).format(new Date(x)) : '';
  const opts = (items, value, blank) => (blank ? '<option value="">' + esc(blank) + '</option>' : '') +
    items.map(i => { const v = typeof i === 'string' ? i : i.code, t = typeof i === 'string' ? i : i.code + ' · ' + i.title; return '<option value="' + esc(v) + '"' + (v === value ? ' selected' : '') + '>' + esc(t) + '</option>'; }).join('');
  const load = async () => { codes = await api('/api/followup/codes'); return codes; }; // read each time: options others added must show
  const chip = c => '<span class="cat cat-' + esc(String(c)[0]) + '">' + esc(c) + '</span>';
  const imeiCell = i => '<span class="imei">' + esc(i) + '</span>';
  // Re-drawing the page you are already on (ticking a step, saving a note) keeps what you see until the new page is ready, and keeps your scroll place. Only a different page shows "Loading".
  function startBox() {
    const b = $('content');
    if (b.classList.contains('fu-page') && b.children.length > 1) {
      b.classList.add('busy');
      const y = window.scrollY, mo = new MutationObserver(() => { mo.disconnect(); b.classList.remove('busy'); requestAnimationFrame(() => window.scrollTo(0, y)); }); mo.observe(b, { childList: true }); setTimeout(() => { mo.disconnect(); b.classList.remove('busy'); }, 15000);
      return b;
    }
    b.classList.add('fu-page'); b.innerHTML = '<div class="loading"><span class="spin"></span>Loading…</div>'; return b;
  }
  // Puts the follow-up cards in two columns: the work on the left, the checking and the rarer actions (folded away) on the right.
  function layoutFollowup(box) {
    const cards = [...box.querySelectorAll(':scope > .card')], head = t => c => (c.querySelector('h2') || {}).textContent?.trim().startsWith(t);
    const take = t => cards.find(head(t));
    const main = document.createElement('div'), side = document.createElement('div'); main.className = 'fu-main'; side.className = 'fu-side';
    ['Checklist', 'Add a note', 'Notes so far', 'Everything done', 'Earlier follow-ups'].forEach(t => { const c = take(t); if (c) main.append(c); });
    const check = take('Check now'); if (check) side.append(check);
    [['Close this', true], ['Ask someone', false], ['Hand over', false], ['Leave for now', false]].forEach(([t, open]) => {
      const c = take(t); if (!c) return;
      const d = document.createElement('details'); d.className = 'card fold'; d.open = open;
      const sum = document.createElement('summary'); sum.textContent = c.querySelector('h2').textContent; d.append(sum, c.querySelector('.card-body')); side.append(d); c.remove();
    });
    const grid = document.createElement('div'); grid.className = 'fu-grid'; grid.append(main, side);
    box.append(grid);
  }
  const mark = s => s === 'Active' ? '<span class="hpill ok">Live</span>' : s === 'Inactive' ? '<span class="hpill bad">Not live</span>' : '<span class="hpill warn">Unknown</span>';

  // ---------- My work ----------
  function todoCard(mine, c) {
    const mineCats = [...new Set(mine.map(m => m.category))].sort();
    if (!mineCats.length) return '';
    return '<div class="card"><div class="card-head"><h2>What to do in my categories</h2></div><div class="card-body"><ul class="plain fu-todo">' +
      mineCats.map(k => { const a = c.actions[k] || {}; const n = mine.filter(m => m.category === k).length; return '<li>' + chip(k) + ' <b>' + esc(a.action || '') + '</b> <span class="sub">' + n + ' with you · ' + esc(a.rule || '') + '</span></li>'; }).join('') + '</ul></div></div>';
  }
  const alertItems = alerts => alerts.map(a => '<li' + (a.imei ? ' class="click" data-fu="show" data-imei="' + esc(a.imei) + '"' : '') + '><b>' + esc(a.subject) + '</b> <span class="sub">' + esc(when(a.at)) + '</span> ' +
    (a.imei ? '<button class="button secondary" data-fu="show" data-imei="' + esc(a.imei) + '">View</button> ' : '') + '<button class="button secondary" data-fu="read" data-id="' + a.id + '">Dismiss</button></li>').join('');
  // The order of My devices (with its filters), for "Next device" after a note or a close.
  let myOrder = [], savedImei = null, pendingNext = null;
  const closedQ = { from: '', to: '', status: '' };
  const isWaiting = m => m.holdUntil && new Date(m.holdUntil).getTime() > Date.now();
  async function renderMyWork() {
    pendingNext = null; savedImei = null;
    const box = startBox();
    const c = await load();
    const stoppedView = await api('/api/followup/stopped'); // first: it raises today's "you left work" alert
    const [phoneCard, mine, pool, alerts, people, esc2, added] = await Promise.all([myPhoneCard(true), api('/api/followup/mine'), api('/api/followup/pool'), api('/api/followup/alerts?unread=1'), privileged() ? api('/api/followup/people') : [], api('/api/followup/help'), privileged() ? api('/api/followup/options') : []]);
    const closed = await api('/api/followup/closed?from=' + encodeURIComponent(closedQ.from) + '&to=' + encodeURIComponent(closedQ.to));
    const freeOf = k => (pool.find(p => p.code === k) || {}).free || 0;
    const best = c.categories.map(k => k.code).sort((x, y) => freeOf(y) - freeOf(x))[0];
    const todayIst = new Intl.DateTimeFormat('en-CA', { timeZone: 'Asia/Kolkata' }).format(new Date());
    // Pending first: devices due today, then those waiting for a later next follow-up date, then the rest.
    const isHeld = isWaiting, isDue = m => m.next && m.next <= todayIst && !isWaiting(m);
    const rank = m => isDue(m) ? 0 : isHeld(m) ? 1 : 2;
    const sorted = [...mine].sort((a, b) => rank(a) - rank(b) || (a.next || '').localeCompare(b.next || ''));
    savedChecks.clear(); mine.forEach(m => { if (m.check) savedChecks.set(m.imei, m.check); });
    const rows = sorted.map(m => {
      const held = isHeld(m);
      const flags = [!m.notes ? 'never' : '', isDue(m) ? 'callback' : '', m.data.firmwareOlder ? 'fota' : '', m.data.mainOk === false ? 'power' : '', rank(m) < 2 ? 'pending' : ''].filter(Boolean).join(' ');
      const state = isDue(m) ? '<span class="hpill bad">Due today</span>' : held ? '<span class="hpill warn">Pending</span> <span class="sub">next ' + esc(when(m.holdUntil)) + '</span>' : '';
      return '<tr data-imei="' + esc(m.imei) + '"' + (held ? ' data-held="1"' : '') + ' data-flags="' + flags + '" data-cat="' + esc(m.category) + '"><td><input type="checkbox" class="mw-pick" value="' + esc(m.imei) + '" aria-label="Select ' + esc(m.imei) + '"' + (picked.has(m.imei) ? ' checked' : '') + '></td><td>' + imeiCell(m.imei) + '<div class="sub">' + esc(m.data.deviceType) + '</div></td><td>' + (m.current && !m.current.category ? '<span class="hpill ok" title="The category has cleared since you took it">live now</span> <span class="sub">(started in ' + esc(m.claimed) + ')</span>' : chip(m.category)) + (m.claimed && m.claimed !== m.category && !(m.current && !m.current.category) ? ' <span class="sub" title="The category changed since you took it">(was ' + esc(m.claimed) + ')</span>' : '') + (m.mode === 'relapsed' ? ' <span class="hpill bad">Relapsed</span>' : '') + '</td><td>' + esc(when(m.since)) + '</td><td>' + (m.notes ? esc([m.outcome, m.said, m.bucket].filter(Boolean).map(x => (c.callOutcomes.concat(c.customerSaid).find(k => k.code === x) || { title: x }).title).join(' / ') || m.notes + ' note(s)') : '<span class="hpill warn">Never called</span>') + (m.next ? ' <span class="sub">next ' + esc(m.next) + '</span>' : '') + '</td><td>' + num(m.data.mainVolts, 1) + ' / ' + num(m.data.batteryVolts, 1) + '</td><td>' + num(m.data.csq) + '</td><td>' + esc(gpsText(m.data)) + '</td><td>' + fwCell(m.data) + '</td><td>' + esc(when(m.data.apmLastData)) + '</td><td>' + esc(when(m.data.tnLastData)) + '</td>' +
        '<td class="mw-check" data-check="' + esc(m.imei) + '">' + checkCell(m.imei, m.check) + '</td>' +
        '<td class="mw-act">' + state + '<button class="button secondary" data-fu="check-row" data-imei="' + esc(m.imei) + '"' + (busyCheck(m.imei) ? ' disabled' : '') + '>Check now</button><button class="button" data-fu="open" data-imei="' + esc(m.imei) + '">' + (held ? 'Open early' : 'Open') + '</button></td></tr>';
    }).join('');
    const pend = sorted.filter(m => rank(m) < 2);
    const pendCard = pend.length ? '<div class="card"><div class="card-head"><h2>Pending devices <span class="hpill warn">' + pend.length + '</span></h2><span class="sub">Due today first, then waiting for their next follow-up date.</span></div><div class="table-wrap"><table class="compact"><thead><tr><th>IMEI</th><th>Category</th><th>Next follow-up</th><th></th></tr></thead><tbody>' +
      pend.slice(0, 50).map(m => '<tr><td>' + imeiCell(m.imei) + '</td><td>' + chip(m.category) + '</td><td>' + (isDue(m) ? '<span class="hpill bad">Due today</span> ' : '') + esc(isHeld(m) ? when(m.holdUntil) : m.next || '') + '</td><td class="mw-act"><button class="button" data-fu="open" data-imei="' + esc(m.imei) + '">' + (isHeld(m) ? 'Open early' : 'Open') + '</button></td></tr>').join('') + '</tbody></table></div></div>' : '';
    // Opened (or noted) and not closed, last touched first: the way back into unfinished work. Those waiting for a later date are in Pending below.
    const going = mine.filter(m => m.touched && !isHeld(m)).sort((a, b) => b.touched.localeCompare(a.touched));
    const goCard = going.length ? '<div class="card"><div class="card-head"><h2>Continue where you left <span class="hpill warn">' + going.length + '</span></h2><span class="sub">Opened and not closed, last touched first.</span></div><div class="table-wrap"><table class="compact"><thead><tr><th>IMEI</th><th>Category</th><th>Last touched</th><th>Notes</th><th></th></tr></thead><tbody>' +
      going.slice(0, 50).map(m => '<tr><td>' + imeiCell(m.imei) + '</td><td>' + chip(m.category) + '</td><td>' + esc(when(m.touched)) + '</td><td>' + m.notes + '</td><td class="mw-act"><button class="button" data-fu="open" data-imei="' + esc(m.imei) + '">Open</button></td></tr>').join('') + '</tbody></table></div></div>' : '';
    const al = alertItems(alerts);
    box.innerHTML = '<div class="page-head"><div><div class="eyebrow">FOLLOW-UP</div><h1>My work</h1><p class="sub">' + mine.length + ' device' + (mine.length === 1 ? '' : 's') + ' with you' + (mine.length ? ': ' + Object.entries(mine.reduce((m, x) => (m[x.category] = (m[x.category] || 0) + 1, m), {})).sort().map(([k, n]) => k + ' × ' + n).join(' · ') : '') + '.</p></div></div>' + optionsCard(added) + phoneCard +
      (esc2.some(h => !h.ended) ? '<div class="card"><div class="card-head"><h2>Open requests for help</h2></div><div class="card-body"><ul class="plain">' + esc2.filter(h => !h.ended).map(helpItem).join('') + '</ul></div></div>' : '') +
      '<div class="card"><div class="card-body"><form id="find-form" class="inline-form"><label class="wide">Find a device <input name="q" placeholder="IMEI, last digits, vehicle or dealer" maxlength="40" autocomplete="off"></label> <button class="button secondary" type="submit">Find</button></form><div id="find-out"></div></div></div>' +
      goCard + pendCard +
      todoCard(mine, c) +
      '<div class="card"><div class="card-head"><h2>Take devices</h2></div><div class="card-body"><form id="claim-form" class="inline-form">' +
      '<label>Category <select name="category">' + c.categories.map(k => '<option value="' + esc(k.code) + '"' + (k.code === best ? ' selected' : '') + '>' + esc(k.code + ' · ' + k.title + ' (' + freeOf(k.code) + ' free)') + '</option>').join('') + '</select></label> ' +
      '<label>How many <input name="count" type="number" min="1" max="500" value="50" required></label> ' +
      '<button class="button" type="submit">Take</button> <span class="sub">Only devices nobody holds can be taken.</span></form>' +
      '<form id="imei-form" class="inline-form"><label class="wide">Or take these IMEIs <textarea name="imeis" rows="2" maxlength="10000" placeholder="One or more IMEIs, separated by spaces, commas or new lines" required></textarea></label> <button class="button secondary" type="submit">Take these</button></form><div id="imei-out"></div>' +
      (privileged() ? '<form id="assign-form" class="inline-form"><label>Give to <select name="assignee">' + people.map(p => '<option value="' + p.id + '">' + esc(p.name + ' (' + p.role + ')') + '</option>').join('') + '</select></label> ' +
        '<label>Category <select name="category">' + c.categories.map(k => '<option value="' + esc(k.code) + '">' + esc(k.code) + '</option>').join('') + '</select></label> ' +
        '<label>How many <input name="count" type="number" min="1" max="500" value="50"></label> <span class="sub">or rows</span> ' +
        '<label>From <input name="fromRow" type="number" min="1" class="narrow"></label> <label>To <input name="toRow" type="number" min="1" class="narrow"></label> <button class="button secondary" type="submit">Assign</button>' +
        '<span class="sub">Rows follow the category list, oldest first (row 1 = oldest). If you fill in rows, "how many" is ignored.</span></form>' : '') + '</div></div>' +
      '<div class="card"><div class="card-head"><h2>My devices</h2><span class="mw-tools"><button class="button secondary" type="button" id="mw-check-selected" data-fu="check-selected" disabled>Check selected (0)</button> <span id="mw-check-note" class="sub"></span> <button class="button secondary" type="button" id="mw-check-stop" data-fu="check-stop" hidden>Stop</button> <select id="mw-cat"><option value="">All categories</option>' + [...new Set(mine.map(m => m.category))].sort().map(k => '<option value="' + esc(k) + '"' + (mw.cat === k ? ' selected' : '') + '>' + esc(k) + ' (' + mine.filter(m => m.category === k).length + ')</option>').join('') + '</select> <select id="mw-filter"><option value="">All</option><option value="never">Never called</option><option value="callback">Call-back due</option><option value="fota">Older firmware</option><option value="power">Low main power</option><option value="pending">Pending</option></select> <span id="mw-pager" class="sub"></span></span></div><div class="table-wrap"><table class="compact mw-table"><thead><tr><th><input type="checkbox" id="mw-pick-all" aria-label="Select all on this page"></th><th>IMEI</th><th>Category</th><th>Since</th><th>Last note</th><th>Main / battery V</th><th>CSQ</th><th>GPS</th><th>Firmware</th><th>APM last data</th><th>TN last data</th><th>Last check</th><th></th></tr></thead><tbody>' +
      (rows || '<tr><td colspan="13" class="sub">Nothing yet. Take devices above.</td></tr>') + '</tbody></table></div></div>' + closedCard(closed, c);
    applyMw();
    paintCheckBar();
  }

  function closedCard(all, c) {
    const list = all.filter(x => !closedQ.status || x.finalStatus === closedQ.status);
    const statuses = [...new Set([...c.finalStatus, ...all.map(x => x.finalStatus)])];
    return '<div class="card"><div class="card-head"><h2>Closed by me</h2><span class="mw-tools"><label class="sub">From <input type="date" data-closed="from" value="' + esc(closedQ.from) + '"></label> <label class="sub">To <input type="date" data-closed="to" value="' + esc(closedQ.to) + '"></label> ' +
      '<select data-closed="status"><option value="">All final statuses</option>' + statuses.map(s => '<option value="' + esc(s) + '"' + (closedQ.status === s ? ' selected' : '') + '>' + esc(s) + ' (' + all.filter(x => x.finalStatus === s).length + ')</option>').join('') + '</select> <span class="sub">' + list.length + ' · default: the last 7 days</span></span></div>' +
      '<div class="table-wrap"><table class="compact"><thead><tr><th>IMEI</th><th>Category</th><th>Final status</th><th>Closed</th><th>Next follow-up</th><th></th></tr></thead><tbody>' +
      (list.map(x => '<tr><td>' + imeiCell(x.imei) + '</td><td>' + chip(x.category) + '</td><td>' + esc(x.finalStatus || '') + '</td><td>' + esc(when(x.closedAt)) + '</td><td>' + esc(x.nextFollowup || '') + '</td><td class="mw-act"><button class="button secondary" data-fu="show" data-imei="' + esc(x.imei) + '">View</button></td></tr>').join('') || '<tr><td colspan="6" class="sub">Nothing in this window.</td></tr>') + '</tbody></table></div></div>';
  }
  document.addEventListener('change', e => { const t = e.target; if (t.dataset && t.dataset.closed !== undefined) { closedQ[t.dataset.closed] = t.value; renderMyWork(); } });

  // ---------- Follow-up ----------
  const ADD_OPT = '<option value="__add">+ Add new option…</option>';
  const LIST_NAMES = { callOutcome: 'Call outcome', customerSaid: 'Customer said', deviceStatus: 'Device status', pendingStatus: 'Pending status', finalStatus: 'Final status', subCategory: 'Sub-category', solution: 'Solution', actionBucket: 'Action', letterStatus: 'Letter' };
  // Only what waits for approval takes space; approved options stay folded away (a lead can still remove one).
  const optionsTable = rows => '<div class="table-wrap"><table class="compact"><thead><tr><th>List</th><th>Option</th><th>Added by</th><th></th></tr></thead><tbody>' +
    rows.map(o => '<tr><td>' + esc((LIST_NAMES[o.list] || o.list) + (o.scope ? ' · ' + o.scope : '')) + '</td><td>' + esc(o.value) + '</td><td>' + esc(o.addedBy) + '</td><td class="mw-act">' +
      (o.approved ? '' : '<button class="button" data-fu="opt-ok" data-id="' + o.id + '">Approve</button> ') + '<button class="button secondary" data-fu="opt-no" data-id="' + o.id + '">' + (o.approved ? 'Remove' : 'Reject') + '</button></td></tr>').join('') + '</tbody></table></div>';
  const optionsCard = list => {
    if (!list.length) return '';
    const waiting = list.filter(o => !o.approved), done = list.filter(o => o.approved);
    return '<details class="card"' + (waiting.length ? ' open' : '') + '><summary class="card-head"><h2>Dropdown options added by the team ' + (waiting.length ? '<span class="hpill warn">' + waiting.length + ' waiting</span>' : '<span class="sub">(' + done.length + ' approved)</span>') + '</h2></summary>' +
      (waiting.length ? optionsTable(waiting) + (done.length ? '<div class="card-body"><details class="fold"><summary>' + done.length + ' approved</summary>' + optionsTable(done) + '</details></div>' : '') : optionsTable(done)) + '</details>';
  };
  async function renderFollowup(imei) {
    imei = imei || (current && current.imei); if (!imei) return setView('mywork');
    checkRun++; voiceDraft = null; if (rec) { rec.abort(); rec = null; }
    const box = startBox();
    seenHelp(a => a.imei === imei);
    const e = encodeURIComponent(imei);
    const [c, v, people, esc0, hist, cc, dc, cb, sc] = await Promise.all([load(), api('/api/followup/' + e), api('/api/followup/people'), api('/api/followup/escalations'), api('/api/followup/history/' + e), contactCard(imei), deviceCard(imei), commandBlock(imei), snapshotCard(imei)]);
    const causes = esc0.causes, act = activityCard(hist), who = cc + dc + sc + (v.mine ? cb : '');
    current = { imei, v };
    const o = v.open;
    const head = (typeof catStale === 'function' ? catStale() : '') + '<div class="page-head"><div><div class="eyebrow">FOLLOW-UP</div><h1>' + esc(imei) + '</h1><p class="sub">' + (o ? 'Category now ' + (v.current && !v.current.category ? '<span class="hpill ok">none (cleared)</span>' : chip((v.current && v.current.category) || o.category)) + ' · started in ' + chip(o.category) + ' ' + esc(when(o.openedAt)) + ' · checklist version ' + o.sopVersion : 'No follow-up open.') + (v.firstInactiveAt ? ' · first seen inactive ' + esc(when(v.firstInactiveAt)) : '') + '</p></div>' +
      '<div>' + (privileged() ? '<select id="confirm-cat" title="Confirm the category">' + ['', ...c.categories.map(k => k.code)].map(k => '<option value="' + esc(k) + '"' + (k === (v.confirmedCategory || '') ? ' selected' : '') + '>' + (k ? 'Confirm ' + esc(k) : 'Confirm category…') + '</option>').join('') + '</select> ' : '') + '<button class="button secondary" data-fu="back">← My work</button></div></div>';
    let after = '';
    if (savedImei === imei) {
      if (!myOrder.length) myOrder = (await api('/api/followup/mine')).filter(m => !isWaiting(m)).map(m => m.imei);
      const next = myOrder.slice(myOrder.indexOf(imei) + 1).find(i => i !== imei);
      after = '<div class="card"><div class="card-body">' + (next ? '<b>Saved.</b> <button class="button" data-fu="open" data-imei="' + esc(next) + '">Next device → ' + esc(next) + '</button>' : '<b>Saved. That was the last device in your list.</b> <button class="button" data-fu="back">Go back to My work</button>') + '</div></div>';
    }
    const checkCard = '<div class="card"><div class="card-head"><h2>Check now</h2></div><div class="card-body"><button class="button" data-fu="check" data-imei="' + esc(imei) + '">Check now</button> <span id="check-note" class="sub">Reads APM and TN right now and shows the category the device is in today.</span><div id="check-result"></div></div></div>';
    // Anyone may look and check; notes, closing and commands stay with whoever holds the device.
    const lookOnly = v.holder && !v.mine;
    if (!o || lookOnly) {
      const start = lookOnly ? '<b>With ' + esc(v.holder) + '.</b> <span class="sub">You can look and check. Ask a team lead to move it to you to work on it.</span>'
        : '<button class="button" data-fu="start" data-imei="' + esc(imei) + '">Start follow-up</button> <span class="sub">' + (v.holder ? 'With ' + esc(v.holder) + '.' : 'Nobody holds it: starting takes it for you.') + '</span>';
      box.innerHTML = head + after + '<div class="card"><div class="card-body">' + start + '</div></div>' + checkCard + who + historyCard(v.history) + act;
      apmSimMakes(imei);
      return;
    }
    const groups = {}; v.steps.forEach(s => (groups[s.category] = groups[s.category] || []).push(s));
    const steps = Object.entries(groups).map(([cat, list]) => '<h3>' + esc(cat) + '</h3><ul class="plain steps">' + list.map(s => {
      const who = s.done ? '<span class="sub"> · ' + esc(s.byName || '') + ' ' + esc(when(s.at)) + '</span>' : '';
      if (s.kind === 'choice') return '<li><label>' + esc(s.text) + ' <select data-fu-choice="' + esc(s.code) + '">' + opts((s.choices || '').split('|'), s.choice, 'Choose…') + '</select></label>' + who + '</li>';
      return '<li><label><input type="checkbox" data-fu-step="' + esc(s.code) + '"' + (s.done ? ' checked' : '') + '> ' + esc(s.text) + (s.optional ? ' <span class="sub">(optional)</span>' : '') + '</label>' + who + '</li>';
    }).join('') + '</ul>').join('');
    const entries = v.entries.map(e => '<tr><td>' + esc(when(e.at)) + '</td><td>' + esc(e.by) + '</td><td>' + esc([e.callOutcome, e.customerSaid].filter(Boolean).join(' / ')) + '</td><td>' + esc([e.deviceStatus, e.pendingStatus, e.finalStatus].filter(Boolean).join(' · ')) + '</td><td>' + ([e.subCategory, e.solution].filter(Boolean).length ? '<div class="sub">' + esc([e.subCategory, e.solution].filter(Boolean).join(' → ')) + '</div>' : '') + esc(e.remarks || '') + '</td><td>' + esc(e.nextFollowup || '') + '</td></tr>').join('');
    const today = new Intl.DateTimeFormat('en-CA', { timeZone: 'Asia/Kolkata' }).format(new Date());
    queueMicrotask(() => { const l = $('v-lang'); if (l) l.value = localStorage.getItem('voiceLang') || 'ta'; });
    box.innerHTML = head + after + who + checkCard +
      '<div class="card"><div class="card-head"><h2>Checklist <span class="hpill ok" id="fu-percent">' + v.percent + '%</span></h2></div><div class="card-body">' + (v.current && !v.current.category ? '<p class="sub">Category has cleared since this started. These steps are for the original problem.</p>' : '') +
      '<div class="meter"><div class="meter-fill" id="fu-meter" data-w="' + v.percent + '"></div></div>' + steps + '</div></div>' +
      '<div class="card"><div class="card-head"><h2>Add a note</h2></div><div class="card-body"><form id="entry-form" class="grid-form">' +
      '<label>Call outcome <select name="callOutcome">' + opts(c.callOutcomes, '', '—') + '' + ADD_OPT + '</select></label>' +
      '<label>Customer said <select name="customerSaid">' + opts(c.customerSaid, '', '—') + '' + ADD_OPT + '</select></label>' +
      '<label>Device status <select name="deviceStatus">' + opts(c.deviceStatus, '', '—') + '' + ADD_OPT + '</select></label>' +
      '<label>Pending status <select name="pendingStatus">' + opts(c.pendingStatus, '', '—') + '' + ADD_OPT + '</select></label>' +
      '<label>Sub-category <select name="subCategory">' + opts((c.subCategories[v.open.category] || []).map(x => ({ code: x, title: x })), '', '—') + '' + ADD_OPT + '</select></label>' +
      '<label>Solution <select name="solution">' + opts((c.solutions[v.open.category] || []).map(x => ({ code: x, title: x })), '', '—') + '' + ADD_OPT + '</select></label>' +
      '<label>Tomorrow category <select name="tomorrowCategory">' + opts(c.categories.map(k => ({ code: k.code, title: k.title })), '', '—') + '</select></label>' +
      '<label>Action <select name="actionBucket">' + opts(c.actionBuckets.map(x => ({ code: x, title: x })), '', '—') + '' + ADD_OPT + '</select></label>' +
      (v.open.category === 'B6' ? '<label>Letter <select name="letterStatus">' + opts(c.letterStatuses.map(x => ({ code: x, title: x })), '', '—') + '' + ADD_OPT + '</select></label><label>Letter date <input name="letterDate" type="date" max="' + today + '"></label>' : '') +
      '<label>Final status <span class="sub">(choosing one closes this follow-up)</span> <select name="finalStatus">' + opts(c.finalStatus, '', '—') + ADD_OPT + '</select></label>' +
      '<label>Next follow-up date <span class="sub">(saving a note with a date closes this follow-up for now; it comes back as pending that day)</span> <input name="nextFollowup" type="date" min="' + today + '"></label>' +
      '<label>Time <span class="sub">(optional)</span> <input name="nextTime" type="time"></label>' +
      '<label class="wide">Remarks <textarea name="remarks" maxlength="1000" rows="3"></textarea></label>' +
      '<div class="wide">' + voiceControls() + '</div>' +
      '<button class="button" type="submit">Save note</button></form></div></div>' +
      '<div class="card"><div class="card-head"><h2>Ask someone for help</h2></div><div class="card-body"><form id="escalate-form" class="inline-form">' +
      '<label>Who <select name="to">' + people.map(p => '<option value="' + p.id + '">' + esc(p.name + ' (' + p.role + ')') + '</option>').join('') + '</select></label> ' +
      '<label>About <select name="cause">' + causes.map(x => '<option>' + esc(x) + '</option>').join('') + '</select></label> ' +
      '<label class="wide">What you need <input name="message" maxlength="1000" required></label> <button class="button secondary" type="submit">Send</button></form>' +
      '<form id="outside-form" class="inline-form"><label>Someone outside the app <input name="who" maxlength="100" placeholder="e.g. SIM vendor" required></label> <label class="wide">What they said <input name="answer" maxlength="800" required></label> <button class="button secondary" type="submit">Record</button></form></div></div>' +
      '<div class="card"><div class="card-head"><h2>Hand over to someone</h2></div><div class="card-body"><form id="handover-form" class="inline-form"><label>To <select name="to">' + people.map(p => '<option value="' + p.id + '">' + esc(p.name + ' (' + p.role + ')') + '</option>').join('') + '</select></label> <label class="wide">Why <input name="reason" maxlength="500" required></label> <button class="button secondary" type="submit">Hand over</button></form></div></div>' +
      '<div class="card"><div class="card-head"><h2>Leave for now</h2></div><div class="card-body"><form id="leave-form" class="inline-form">' +
      '<label class="wide">Why are you leaving it? <input name="reason" maxlength="500" required></label> ' +
      '<label>Remind me <select name="mins"><option value="15">in 15 minutes</option><option value="30">in 30 minutes</option><option value="60">in 1 hour</option><option value="custom">at a time I choose</option></select></label> ' +
      '<label>Time <input name="at" type="datetime-local"></label> <button class="button secondary" type="submit">Leave</button></form><p class="sub">You must do this before starting another device while steps here are not done. A late reminder (over 2 hours) tells your team lead.</p></div></div>' +
      '<div class="card"><div class="card-head"><h2>Close this follow-up</h2></div><div class="card-body"><form id="close-form" class="inline-form">' +
      '<label>Final status <select name="finalStatus" required>' + opts(c.finalStatus, '', 'Choose…') + ADD_OPT + '</select></label> ' +
      '<label>Next follow-up date <input name="nextFollowup" type="date" min="' + today + '"></label> ' +
      '<label>Time <span class="sub">(optional)</span> <input name="nextTime" type="time"></label> ' +
      '<button class="button" type="submit">Close</button></form><p class="sub">With a next date the device stays with you and you are alerted that day, at the time if you set one. “Solved – Device Live” needs a check from the last 10 minutes showing TN and APM both live; “Solved – Device Live on TN” needs TN live.</p></div></div>' +
      '<div class="card"><div class="card-head"><h2>Notes so far</h2></div><div class="table-wrap"><table class="compact"><thead><tr><th>When</th><th>Who</th><th>Call</th><th>Status</th><th>Remarks</th><th>Next</th></tr></thead><tbody>' +
      (entries || '<tr><td colspan="6" class="sub">No notes yet.</td></tr>') + '</tbody></table></div></div>' + historyCard(v.history) + act;
    apmSimMakes(imei);
    layoutFollowup(box);
    const fill = $('fu-meter'); if (fill) fill.style.width = fill.dataset.w + '%';
    if (autoChecked !== imei) { autoChecked = imei; runCheck(imei).catch(() => {}); } // opening a device starts its fresh APM + TN check (rule 6)
  }
  let autoChecked = null;
  // "Add new option": a lead's or admin's is usable at once, anyone else's waits for their approval.
  document.addEventListener('change', async e => {
    const s = e.target; if (s.tagName !== 'SELECT' || s.value !== '__add') return;
    s.value = '';
    const value = (prompt('New option:') || '').trim(); if (!value) return;
    try {
      const r = await api('/api/followup/options', { list: s.name, value, scope: current && current.v && current.v.open ? current.v.open.category : '' });
      if (r.live) { s.add(new Option(value, value), s.options[s.options.length - 1]); s.value = value; toast('Added for everyone.'); }
      else toast('Sent to your team lead. It appears in the list once approved.');
    } catch (x) { toast(x.message, true); }
  });
  // Who to call: everything APM and TN say about the owner and the dealer. Shown for the devices you hold (a lead or admin: any).
  const tel = v => { const n = String(v || '').replace(/[^\d+]/g, ''); return n.length >= 6 ? '<a href="tel:' + esc(n) + '">' + esc(v) + '</a>' : esc(v || ''); };
  const dl = rows => '<table class="kv"><tbody>' + rows.filter(r => r[1]).map(r => '<tr><th scope="row">' + esc(r[0]) + '</th><td>' + (r[2] ? r[1] : esc(r[1])) + '</td></tr>').join('') + '</tbody></table>';
  // ---------- Voice notes ----------
  let voiceDraft = null, rec = null;
  const voiceControls = () => '<div class="voice-row"><label>Speak <select id="v-lang"><option value="ta">Tamil</option><option value="hi">Hindi</option><option value="en">English</option></select></label> ' +
    '<button type="button" class="button secondary" id="v-rec">● Dictate</button> <span id="v-status" class="sub">Google Chrome dictation: the words appear in the note as you speak.</span></div>';
  const vstatus = (x, bad) => { const s = $('v-status'); if (s) { s.textContent = x; s.classList.toggle('bad', !!bad); } };
  // Dictation uses Chrome's own speech recognition (Google's service: the audio goes to Google, and it needs internet).
  document.addEventListener('click', e => {
    const b = e.target.closest('#v-rec'); if (!b || !current) return;
    if (rec) { rec.stop(); b.textContent = '● Dictate'; vstatus('Stopped.'); return; }
    const SR = window.SpeechRecognition || window.webkitSpeechRecognition;
    if (!SR) { vstatus('Dictation needs Google Chrome.', true); return; }
    const lang = $('v-lang').value, recImei = current.imei; localStorage.setItem('voiceLang', lang);
    const box = document.querySelector('#entry-form textarea[name=remarks]'), base = box ? box.value : '';
    const r = new SR(); r.lang = { ta: 'ta-IN', hi: 'hi-IN', en: 'en-IN' }[lang] || 'en-IN'; r.continuous = true; r.interimResults = true; rec = r;
    let said = '';
    r.onresult = ev => {
      let interim = '';
      for (let i = ev.resultIndex; i < ev.results.length; i++) { const t = ev.results[i][0].transcript; if (ev.results[i].isFinal) said += t + ' '; else interim += t; }
      if (box) box.value = ((base ? base + '\n' : '') + said + interim).trim().slice(0, 1000);
    };
    r.onerror = ev => vstatus(ev.error === 'not-allowed' || ev.error === 'service-not-allowed' ? 'Allow the microphone, and open the page with https.' : ev.error === 'network' ? 'Dictation needs internet.' : ev.error === 'no-speech' ? 'Nothing heard. Try again.' : 'Dictation stopped: ' + ev.error, true);
    r.onend = () => {
      rec = null; b.textContent = '● Dictate'; if (!said.trim()) vstatus('Stopped. Nothing was heard.');
      if (said.trim() && current && current.imei === recImei) { voiceDraft = { imei: recImei, en: said.trim(), orig: said.trim(), lang }; vstatus('Done. Check the text, fix it if needed, then save the note.'); }
    };
    vstatus('Listening… speak now'); b.textContent = '■ Stop'; r.start();
  });
  document.addEventListener('change', e => { if (e.target.id === 'v-lang') localStorage.setItem('voiceLang', e.target.value); });

  // ---------- Commands list (Settings > Commands) ----------
  document.addEventListener('submit', async e => {
    if (e.target.getAttribute('id') !== 'cmd-form') return;
    e.preventDefault(); const f = e.target;
    try {
      await api('/api/followup/commands', { id: +f.id.value, label: f.label.value, text: f.text.value, who: +f.who.value, takesFile: f.takesFile.checked, active: f.active.checked });
      toast('Command saved.'); window.renderSettings && window.renderSettings();
    } catch (x) { toast(x.message, true); }
  });
  document.addEventListener('click', async e => {
    const ed = e.target.closest('[data-cmd-edit]'), del = e.target.closest('[data-cmd-del]');
    if (ed) { const f = $('cmd-form'); f.id.value = ed.dataset.cmdEdit; f.label.value = ed.dataset.label; f.text.value = ed.dataset.text; f.who.value = ed.dataset.who; f.takesFile.checked = ed.dataset.file === '1'; f.active.checked = ed.dataset.active === '1'; f.label.focus(); }
    if (del && confirm('Delete the command "' + del.dataset.label + '"?')) {
      try { await api('/api/followup/commands/' + del.dataset.cmdDel + '/delete', {}); toast('Command deleted.'); window.renderSettings && window.renderSettings(); } catch (x) { toast(x.message, true); }
    }
  });
  document.addEventListener('click', e => { if (e.target.id === 'cmd-reset') { const f = $('cmd-form'); f.querySelector('input[type=hidden]').value = '0'; } });
  document.addEventListener('change', async e => {
    const on = e.target.closest('[data-cmd-on]'); if (!on) return;
    try { await api('/api/followup/commands/' + on.dataset.cmdOn + '/active', { on: on.checked }); } catch (x) { on.checked = !on.checked; toast(x.message, true); }
  });

  // ---------- Device data and raw packets ----------
  const num = (x, d) => (x === null || x === undefined) ? '–' : (typeof x === 'number' ? x.toFixed(d === undefined ? 0 : d) : x);
  const fwCell = d => d.firmware ? esc(d.firmware) + (d.firmwareOlder ? ' <span class="hpill bad" title="Standard for ' + esc(d.deviceType) + ' is ' + esc(d.firmwareStandard) + '">Older, FOTA required</span>' : '') : '–';
  const gpsText = d => d.gpsFixed === null || d.gpsFixed === undefined ? '–' : (d.gpsFixed ? 'Fixed' : 'No fix') + (d.sats !== null && d.sats !== undefined ? ', ' + d.sats + ' sats' : '');
  const kv = rows => '<table class="kv"><tbody>' + rows.map(r => '<tr><th scope="row">' + esc(r[0]) + '</th><td>' + (r[1] === '' || r[1] === null || r[1] === undefined ? '–' : esc(r[1])) + '</td></tr>').join('') + '</tbody></table>';
  const refreshDevice = imei => deviceCard(imei).then(h => { const el = $('devcard'); if (el && current && current.imei === imei) el.outerHTML = h; }).catch(() => {});
  async function deviceCard(imei) {
    const wrap = body => '<div class="card" id="devcard"><div class="card-head"><h2>Device data</h2></div><div class="card-body">' + body + '</div></div>';
    let d; try { d = await api('/api/followup/device/' + encodeURIComponent(imei)); } catch (x) { return wrap('<p class="sub">' + esc(x.message) + '</p>'); }
    return wrap(kv([['Type', d.deviceType], ['Main power', d.mainVolts === null ? '' : num(d.mainVolts, 1) + ' V' + (d.mainOk === false ? ' (low)' : '')], ['Battery', d.batteryVolts === null ? '' : num(d.batteryVolts, 1) + ' V'], ['Signal (CSQ)', d.csq === null ? '' : String(d.csq)], ...(d.apmOnline ? [['Network operator', d.sim || '']] : []),
      ['GPS', gpsText(d) === '–' ? '' : gpsText(d)], ['Ignition', d.ignition === null ? '' : d.ignition ? 'On' : 'Off'], ['Last packet', when(d.packetAt)], ['APM last data', when(d.apmLastData)], ['TN last data', when(d.tnLastData)]]) +
      '<p class="fw">Firmware: ' + fwCell(d) + ' · MCU: ' + (d.mcu ? esc(d.mcu) : '<span class="sub">not read yet</span>') + '</p><p><button class="button secondary" data-fu-raw="' + esc(imei) + '">Show raw data</button></p><div id="raw-box"></div>');
  }
  // Before and after: the packets saved when the device was closed as live, went offline again, or came online by itself, side by side.
  const SNAP = { live: 'When it was closed as live', offline: 'Just before it went offline', online: 'First data after it came back' };
  async function snapshotCard(imei) {
    let list; try { list = await api('/api/followup/snapshots/' + encodeURIComponent(imei)); } catch (x) { return ''; }
    if (!list.length) return '';
    const one = s => {
      const m = s.summary || {};
      const line = [m.mainVolts != null ? 'Main ' + num(m.mainVolts, 1) + ' V' : '', m.batteryVolts != null ? 'Battery ' + num(m.batteryVolts, 1) + ' V' : '', m.csq != null ? 'CSQ ' + m.csq : '', gpsText(m) !== '–' ? gpsText(m) : '', m.firmware ? 'Firmware ' + m.firmware : ''].filter(Boolean).join(' · ');
      return '<div class="snap"><h3>' + esc(SNAP[s.kind] || s.kind) + '</h3><p class="sub">Saved ' + esc(when(s.at)) + (line ? ' · ' + esc(line) : '') + '</p>' +
        (s.packets.length ? '<div class="table-wrap"><table class="compact packets"><thead><tr><th>Time</th><th>Type</th><th>Main V</th><th>Batt V</th><th>CSQ</th><th>GPS</th><th>Raw</th></tr></thead><tbody>' +
          s.packets.map(p => '<tr><td>' + esc(when(p.at)) + '</td><td>' + esc(p.type) + '</td><td>' + num(p.mainVolts, 1) + '</td><td>' + num(p.batteryVolts, 1) + '</td><td>' + num(p.csq) + '</td><td>' + (p.gpsFixed == null ? '–' : p.gpsFixed ? 'Fixed' : 'No fix') + '</td><td class="rawtxt">' + esc(p.raw) + '</td></tr>').join('') + '</tbody></table></div>' : '<p class="sub">No packets were available.</p>') + '</div>';
    };
    const first = list.slice(0, 2), rest = list.slice(2);
    return '<div class="card"><div class="card-head"><h2>Before and after</h2><span class="sub">Newest two side by side. Raw packets: shown here only, not copied outside the call.</span></div><div class="card-body"><div class="snap-grid">' + first.map(one).join('') + '</div>' +
      (rest.length ? '<details class="fold"><summary>Earlier (' + rest.length + ')</summary><div class="snap-grid">' + rest.map(one).join('') + '</div></details>' : '') + '</div></div>';
  }
  // Check now from My devices: two at a time (TN checks no more than that for follow-ups), kept here so it survives a redraw of the page.
  const checkJobs = new Map(), freshChecks = new Map(), picked = new Set(), batch = { waiting: [], running: 0, done: 0, total: 0 };
  const fullTime = x => x ? new Date(x).toLocaleString('en-IN', { timeZone: 'Asia/Kolkata', day: '2-digit', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false }) + ' IST' : 'no data time';
  const busyCheck = imei => ['waiting', 'running'].includes((checkJobs.get(imei) || {}).state);
  const newestCheck = (imei, saved) => { const mine = freshChecks.get(imei); return mine && (!saved || mine.at > saved.at) ? mine : saved; };
  function checkCell(imei, saved) {
    const job = checkJobs.get(imei), x = newestCheck(imei, saved);
    if (busyCheck(imei)) return '<span class="sub">' + (job.state === 'waiting' ? 'Waiting…' : 'Checking ' + esc(job.text) + '…') + '</span>';
    const failed = job && job.seen === (x && x.at) ? '<div class="hpill warn">' + esc(job.text) + '</div>' : ''; // a newer result replaces the message
    if (!x) return failed || '<span class="sub">Not checked yet</span>';
    return failed + '<div>TN ' + (x.tnAnswered ? mark(x.tn) + ' <span class="sub">' + esc(fullTime(x.tnLastDataAt)) + '</span>' : '<span class="hpill warn">TN did not answer</span>') + '</div>' +
      '<div>APM ' + mark(x.apm) + ' <span class="sub">' + esc(fullTime(x.apmLastDataAt)) + '</span></div>' +
      '<div>Now ' + (x.categories.length ? x.categories.map(chip).join(' ') : '<span class="hpill ok">none (cleared)</span>') + '</div>' +
      '<div class="sub">Checked ' + esc(fullTime(x.at)) + '</div>';
  }
  const savedChecks = new Map(); // what the server sent with the list
  function paintCheck(imei) {
    const cell = document.querySelector('[data-check="' + imei + '"]'); if (cell) cell.innerHTML = checkCell(imei, savedChecks.get(imei));
    const btn = document.querySelector('[data-fu=check-row][data-imei="' + imei + '"]'); if (btn) btn.disabled = busyCheck(imei);
  }
  function paintCheckBar() {
    const n = document.querySelectorAll('.mw-pick:checked').length, go = $('mw-check-selected'), note = $('mw-check-note'), stop = $('mw-check-stop');
    if (go) { go.textContent = 'Check selected (' + n + ')'; go.disabled = !n; }
    if (note) note.textContent = batch.total ? 'Checked ' + batch.done + ' of ' + batch.total + '…' : '';
    if (stop) stop.hidden = !batch.waiting.length;
  }
  function queueChecks(imeis) {
    imeis.filter(i => !busyCheck(i)).forEach(i => { checkJobs.set(i, { state: 'waiting', text: '' }); batch.waiting.push(i); batch.total++; paintCheck(i); });
    pumpChecks();
  }
  function pumpChecks() {
    while (batch.running < 2 && batch.waiting.length) { batch.running++; runRowCheck(batch.waiting.shift()); }
    if (!batch.running) batch.done = batch.total = 0;
    paintCheckBar();
  }
  // A short loss of connection is not the device's fault: try again for about 12 seconds.
  async function retrying(call, again) {
    for (let n = 1; ; n++) {
      try { return await call(); } catch (x) { if (n >= 5 || !again(x)) throw x; await new Promise(res => setTimeout(res, 3000)); }
    }
  }
  // The connection is gone: what has not started goes back to being ticked, ready to run again.
  function keepTicked(imeis) {
    imeis.forEach(i => { checkJobs.delete(i); picked.add(i); const c = document.querySelector('.mw-pick[value="' + i + '"]'); if (c) c.checked = true; paintCheck(i); });
    if (imeis.length) toast('Connection lost. The devices not checked are still ticked.', true);
  }
  async function runRowCheck(imei) {
    let started = false;
    const job = { state: 'running', text: 'APM' }; checkJobs.set(imei, job); paintCheck(imei);
    try {
      // fetch itself fails with a TypeError; a refusal from the server is a plain Error and is not retried
      const r = await retrying(() => api('/api/followup/' + encodeURIComponent(imei) + '/check', {}), x => x instanceof TypeError);
      started = true;
      for (;;) {
        await new Promise(res => setTimeout(res, TNPOLL));
        const p = await retrying(() => api('/api/followup/check/' + r.checkId), () => true);
        if (p.error) throw Error('The check failed (' + p.error + '). Try again.');
        if (p.result) {
          const x = p.result;
          freshChecks.set(imei, { at: x.at, tn: x.tn, apm: x.apm, tnLastDataAt: x.tnLastDataAt, apmLastDataAt: x.apmLastDataAt, tnAnswered: x.tnState === 'done', categories: x.categoriesNow });
          checkJobs.delete(imei); break;
        }
        job.text = p.stage; paintCheck(imei);
      }
    } catch (x) {
      const gone = x instanceof TypeError, last = newestCheck(imei, savedChecks.get(imei));
      checkJobs.set(imei, { state: 'failed', text: gone ? 'Connection lost. Reload the page to see the result.' : x.message, seen: last && last.at });
      if (gone) { const rest = batch.waiting.splice(0); batch.total -= rest.length; keepTicked(started ? rest : [imei, ...rest]); }
    }
    batch.running--; batch.done++; paintCheck(imei); pumpChecks();
  }
  function stopChecks() {
    batch.waiting.splice(0).forEach(i => { checkJobs.delete(i); batch.total--; paintCheck(i); });
    paintCheckBar();
  }
  document.addEventListener('change', e => {
    const t = e.target;
    if (t.id === 'mw-pick-all') document.querySelectorAll('tr[data-flags]:not([hidden]) .mw-pick').forEach(c => { c.checked = t.checked; t.checked ? picked.add(c.value) : picked.delete(c.value); });
    else if (t.classList && t.classList.contains('mw-pick')) t.checked ? picked.add(t.value) : picked.delete(t.value);
    else return;
    paintCheckBar();
  });
  // My devices: filter by category and by flag, 25 a page.
  const mw = { cat: '', flag: '', page: 1 }, MW_SIZE = 25;
  function applyMw() {
    const rows = [...document.querySelectorAll('tr[data-flags]')], hit = rows.filter(r => (!mw.cat || r.dataset.cat === mw.cat) && (!mw.flag || r.dataset.flags.split(' ').includes(mw.flag)));
    const pages = Math.max(1, Math.ceil(hit.length / MW_SIZE)); mw.page = Math.min(Math.max(1, mw.page), pages);
    const show = new Set(hit.slice((mw.page - 1) * MW_SIZE, mw.page * MW_SIZE));
    rows.forEach(r => { r.hidden = !show.has(r); });
    myOrder = hit.filter(r => !r.dataset.held).map(r => r.dataset.imei);
    const p = $('mw-pager'); if (p) p.innerHTML = hit.length + ' device' + (hit.length === 1 ? '' : 's') + (pages > 1 ? ' · <button class="button secondary" data-fu="mw-page" data-v="-1"' + (mw.page <= 1 ? ' disabled' : '') + '>‹ Prev</button> page ' + mw.page + ' of ' + pages + ' <button class="button secondary" data-fu="mw-page" data-v="1"' + (mw.page >= pages ? ' disabled' : '') + '>Next ›</button>' : '');
    const f = $('mw-filter'); if (f) f.value = mw.flag;
    const all = $('mw-pick-all'); if (all) all.checked = false; // it speaks for the page shown
  }
  document.addEventListener('change', e => {
    if (e.target.id === 'mw-filter') mw.flag = e.target.value; else if (e.target.id === 'mw-cat') mw.cat = e.target.value; else return;
    mw.page = 1; applyMw();
  });
  document.addEventListener('click', e => { const b = e.target.closest('[data-fu=mw-page]'); if (b) { mw.page += +b.dataset.v; applyMw(); } });
  document.addEventListener('change', async e => {
    if (e.target.id !== 'confirm-cat' || !e.target.value || !current) return;
    try { await api('/api/followup/' + encodeURIComponent(current.imei) + '/confirm-category', { category: e.target.value }); toast('Category confirmed: ' + e.target.value); } catch (x) { toast(x.message); }
  });
  document.addEventListener('click', async e => {
    const b = e.target.closest('[data-fu-raw]'); if (!b) return;
    const box = $('raw-box'); if (!box) return;
    if (box.dataset.open) { box.innerHTML = ''; box.dataset.open = ''; b.textContent = 'Show raw data'; return; }
    b.disabled = true; box.textContent = 'Reading from APM…';
    try {
      const r = await api('/api/followup/device/' + encodeURIComponent(b.dataset.fuRaw) + '/raw?minutes=1440');
      box.dataset.open = '1'; b.textContent = 'Hide raw data';
      box.innerHTML = '<p class="sub">' + (r.packets.length ? (r.olderThanWindow ? 'Nothing in the last 24 hours. These are the newest ' + r.packets.length + ' packets APM holds, from before the device stopped (last heard ' + when(r.lastHeard) + ').' : 'Newest ' + r.packets.length + ' of ' + r.total + ' packets in the last 24 hours.') : 'APM holds no packets for this device in the last 24 hours, nor in the 14 days before it was last heard' + (r.lastHeard ? ' (' + when(r.lastHeard) + ')' : '') + '.') + '</p>' + (r.packets.length ? '<div class="table-wrap"><table class="compact packets"><thead><tr><th>Time</th><th>Type</th><th>Main V</th><th>Battery V</th><th>CSQ</th><th>GPS</th><th>Raw</th></tr></thead><tbody>' +
        r.packets.map(p => '<tr><td>' + esc(when(p.at)) + '</td><td>' + esc(p.type) + '</td><td>' + num(p.mainVolts, 1) + '</td><td>' + num(p.batteryVolts, 1) + '</td><td>' + num(p.csq) + '</td><td>' + (p.gpsFixed === null ? '–' : p.gpsFixed ? 'Fixed' : 'No fix') + '</td><td><code class="raw">' + esc(p.raw) + '</code></td></tr>').join('') + '</tbody></table></div>' : '<p class="sub">APM holds no packets for this device in that time.</p>');
    } catch (x) { box.textContent = x.message; } finally { b.disabled = false; }
  });

  async function contactCard(imei) {
    const wrap = body => '<div class="card"><div class="card-head"><h2>Customer and dealer</h2></div><div class="card-body">' + body + '</div></div>';
    let d; try { d = await api('/api/followup/contact/' + encodeURIComponent(imei)); } catch (x) { return wrap('<p class="sub">' + esc(x.message) + '</p>'); }
    const a = d.apm, t = d.tn, diff = d.differs || [];
    const block = (title, sub, rows) => '<div class="sblock"><div class="sblock-head"><b>' + esc(title) + '</b><span class="sub">' + esc(sub) + '</span></div>' + (rows.some(r => r[1]) ? dl(rows) : '<p class="sub">' + (sub.startsWith('read ') ? 'Nothing on record for this device.' : 'Not read yet.') + '</p>') + '</div>';
    const apmBlock = block('From APM', a ? 'read ' + when(a.readAt) : 'read on the next APM check', a ? [['Owner', a.owner], ['Owner mobile', tel(a.ownerMobile), 1], ['Dealer', a.dealer], ['Sub-distributor', a.subDistributor], ['Distributor', a.distributor],
      ['Plate', a.plate], ['Chassis', a.chassis], ['Device', a.make], ['RTO', a.rto], ['Purchased', a.purchased], ['Added to APM', a.addedToApm], ['Serial', a.serial]] : []);
    const tnBlock = block('From TN', t.readAt ? 'read ' + when(t.readAt) : 'read with the TN list', [['Owner', t.owner], ['Owner mobile', tel(t.mobile), 1], ['Address', t.address], ['Dealer (franchisee)', t.dealer], ['Vehicle', t.vehicle],
      ['Chassis', t.chassis], ['RTO', t.rto], ['Class', t.vehicleClass], ['TN status', t.status]]);
    const sims = a && a.sims.length ? '<h4 class="apm-h">SIMs in the device</h4><div class="table-wrap"><table class="compact"><thead><tr><th>Slot</th><th>Operator</th><th>Number</th><th>ICCID</th><th>SIM make</th></tr></thead><tbody>' +
      a.sims.map(r => '<tr><td>' + esc(r[0]) + '</td><td>' + esc(r[1]) + '</td><td>' + esc(r[2]) + '</td><td>' + esc(r[3]) + '</td><td data-make="' + esc(r[0]) + '">…</td></tr>').join('') + '</tbody></table></div>' : '';
    const nice = s => s.replace(/\[(\d+)\]/g, ' $1').replace(/([a-z])([A-Z])/g, '$1 $2').replace(/[._]/g, ' ').replace(/^./, c => c.toUpperCase());
    const keep = r => r[1] !== '' && r[1] !== null && !/(^|\.)id$|Id$|\.imei$/.test(r[0]) && !/\[([1-9]\d*)\]/.test(r[0]) && r[0] !== 'imei' && r[0] !== 'found';
    const groups = {}; (a ? a.all : []).filter(keep).forEach(r => { const p = r[0].split('.'); const g = p.length > 1 ? p[0] : 'general'; (groups[g] = groups[g] || []).push([nice(p.slice(p.length > 1 ? 1 : 0).join('.')), r[1]]); });
    const all = Object.keys(groups).length ? '<details class="apm-all"><summary>More APM details</summary>' + Object.entries(groups).map(([g, rows]) => '<h4 class="apm-h">' + esc(nice(g)) + '</h4>' + kv(rows)).join('') + '</details>' : '';
    return wrap((diff.length ? '<p class="hpill warn">APM and TN give different ' + esc(diff.join(', ')) + '. Check which is right when you call.</p>' : '') + '<div class="sblocks">' + apmBlock + tnBlock + '</div>' + sims + all +
      '<p class="sub">Shown to you for this device only. Opening this is recorded. Do not copy it outside the call.</p>');
  }
  // Filled in after the card is drawn: the make service can be slow or down, and the page must not wait for it.
  window.apmSimMakes = async imei => {
    let makes = {}; try { makes = (await api('/api/followup/simmake/' + encodeURIComponent(imei))).makes; } catch { /* shown as not read */ }
    document.querySelectorAll('[data-make]').forEach(c => { c.textContent = makes[c.dataset.make] || 'not read'; });
  };
  const activityCard = rows => '<div class="card"><div class="card-head"><h2>Everything done on this device</h2></div><div class="table-wrap"><table class="compact"><thead><tr><th>When</th><th>Who</th><th>What</th><th>Details</th></tr></thead><tbody>' +
    (rows.map(r => '<tr><td>' + esc(when(r.at)) + '</td><td>' + esc(r.by || 'system') + '</td><td>' + esc(r.action.replace(/^[a-z]+\./, '')) + '</td><td>' + esc(r.detail || '') + '</td></tr>').join('') || '<tr><td colspan="4" class="sub">Nothing yet.</td></tr>') + '</tbody></table></div></div>';
  const historyCard = h => '<div class="card"><div class="card-head"><h2>Earlier follow-ups</h2><span class="sub">Click one to see every note</span></div><div class="card-body">' + (h.length ?
    h.map(x => '<details class="fold" data-fu-hist="' + x.id + '"><summary>' + esc(when(x.openedAt)) + ' → ' + esc(when(x.closedAt)) + ' · ' + chip(x.category) + ' · ' + esc(x.finalStatus || '') + (x.nextFollowup ? ' · next ' + esc(x.nextFollowup) : '') + '</summary><div class="hist-body sub">Loading…</div></details>').join('') : '<p class="sub">None.</p>') + '</div></div>';
  const entryRows = list => list.length ? '<table class="compact"><thead><tr><th>When</th><th>Who</th><th>Call</th><th>Status</th><th>Details</th><th>Next</th></tr></thead><tbody>' + list.map(e => '<tr><td>' + esc(when(e.at)) + '</td><td>' + esc(e.by) + '</td><td>' + esc([e.callOutcome, e.customerSaid].filter(Boolean).join(' / ')) + '</td><td>' + esc([e.deviceStatus, e.pendingStatus, e.finalStatus].filter(Boolean).join(' · ')) + '</td><td>' + ([e.subCategory, e.solution, e.tomorrowCategory && 'Tomorrow ' + e.tomorrowCategory, e.actionBucket].filter(Boolean).length ? '<div class="sub">' + esc([e.subCategory, e.solution, e.tomorrowCategory && 'Tomorrow ' + e.tomorrowCategory, e.actionBucket].filter(Boolean).join(' → ')) + '</div>' : '') + esc(e.remarks || '') + '</td><td>' + esc(e.nextFollowup || '') + '</td></tr>').join('') + '</tbody></table>' : 'No notes in this follow-up.';
  document.addEventListener('toggle', async e => {
    const d = e.target; if (!d.dataset || !d.dataset.fuHist || !d.open || d.dataset.loaded) return;
    d.dataset.loaded = '1'; const b = d.querySelector('.hist-body');
    try { b.innerHTML = entryRows(await api('/api/followup/' + d.dataset.fuHist + '/entries')); b.classList.remove('sub'); } catch (x) { b.textContent = x.message; d.dataset.loaded = ''; }
  }, true);

  async function runCheck(imei) {
    const run = ++checkRun, note = $('check-note'), out = $('check-result');
    const stamp = v => v ? new Date(v).toLocaleString('en-IN', { timeZone: 'Asia/Kolkata', day: '2-digit', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false }) + ' IST' : 'no data time',
      began = new Date(), clock = d => d.toLocaleTimeString('en-IN', { timeZone: 'Asia/Kolkata', hour: 'numeric', minute: '2-digit', second: '2-digit' }), took = s => s >= 60 ? Math.floor(s / 60) + ' min ' + (s % 60) + ' s' : s + ' s';
    const r = await api('/api/followup/' + encodeURIComponent(imei) + '/check', {});
    for (;;) {
      await new Promise(res => setTimeout(res, TNPOLL));
      if (run !== checkRun) return;
      const p = await api('/api/followup/check/' + r.checkId);
      if (p.result) {
        const x = p.result, op = current && current.v && current.v.open;
        const total = Math.round((new Date(x.at) - new Date(x.startedAt || began)) / 1000);
        note.textContent = 'Started ' + clock(new Date(x.startedAt || began)) + ' · finished ' + clock(new Date(x.at)) + ' · took ' + took(total) + ' (APM ' + took(x.apmSeconds || 0) + ', TN ' + took(x.tnSeconds || 0) + (x.tnQueuedSeconds > 5 ? ', of which waiting for a free Chrome ' + took(x.tnQueuedSeconds) : '') + ').';
        out.innerHTML = '<p>TN ' + mark(x.tn) + ' &nbsp; APM ' + mark(x.apm) + (x.tnState === 'failed' ? ' <span class="sub">(TN did not answer; not treated as not live)</span>' : '') + '</p>' +
          '<p class="sub">Last data received: TN ' + esc(stamp(x.tnLastDataAt)) + ' · APM ' + esc(stamp(x.apmLastDataAt)) + '</p>' +
          '<p>Category: ' + (op ? 'was ' + chip(op.category) + ' when you started, ' : 'before this check ' + (x.categoriesBefore.map(chip).join(' ') || 'none') + ', ') + 'now ' + (x.categoriesNow.length ? x.categoriesNow.map(chip).join(' ') : '<span class="hpill ok">none (cleared)</span>') + '</p>' +
          (x.tn === 'Active' && x.apm === 'Active' && op && $('close-form') ? '<p>' + (x.categoriesNow.length ? '<span class="hpill warn">Live on both servers, but still ' + esc(x.categoriesNow.join(', ')) + '</span> Check Device data before closing it as solved.' : '<span class="hpill ok">Device is live on both servers and its category is cleared.</span> Record what fixed it, then close it.') + '</p><p><button class="button" type="button" id="fu-solve">Fill in “Solved – Device Live”</button></p>' : '') +
          (x.changed ? '<p class="hpill warn">The main category changed (' + esc(x.mainBefore || 'none') + ' → ' + esc(x.mainNow || 'none') + ').</p>' : '');
        $('fu-solve')?.addEventListener('click', () => { const sel = document.querySelector('#close-form [name=finalStatus]'); if (!sel) return; sel.value = 'Solved – Device Live'; sel.scrollIntoView({ block: 'center' }); sel.focus(); });
        deviceCard(imei).then(h => { const el = $('devcard'); if (el && current && current.imei === imei) el.outerHTML = h; }).catch(() => {}); // Device data now shows what the check just read
        return;
      }
      if (p.error) { note.textContent = 'The check failed (' + p.error + '). Try again.'; return; }
      note.textContent = 'Started ' + clock(began) + ' · ' + took(Math.round((Date.now() - began) / 1000)) + ' so far · ' + (p.stage === 'starting' ? 'starting' : 'checking ' + p.stage) + (p.stage.startsWith('TN') ? ' (TN gives up after 3 min and then says so)' : '') + '…';
    }
  }

  document.addEventListener('click', async e => {
    if (e.target.closest('select')) return;
    const t = e.target.closest('[data-fu]'); if (!t) return;
    const a = t.dataset.fu, imei = t.dataset.imei;
    if (a === 'show' || a === 'alerts-close') document.getElementById('alert-panel')?.remove();
    try {
      if (a === 'alerts-close') return;
      if (a === 'open' || a === 'show') { if (a === 'open') await api('/api/followup/' + encodeURIComponent(imei) + '/open', {}); current = { imei }; setView('followup'); }
      else if (a === 'back') setView('mywork');
      else if (a === 'check-row') queueChecks([imei]);
      else if (a === 'check-selected') {
        const chosen = [...document.querySelectorAll('.mw-pick:checked')];
        chosen.forEach(c => { c.checked = false; picked.delete(c.value); });
        const all = $('mw-pick-all'); if (all) all.checked = false;
        queueChecks(chosen.map(c => c.value));
      }
      else if (a === 'check-stop') stopChecks();
      else if (a === 'tr-bucket') { tr.bucket = t.dataset.v; tr.page = 1; renderTracker(); }
      else if (a === 'tracker-cat') { tr.category = t.dataset.cat; tr.owner = ''; tr.status = ''; tr.q = ''; tr.page = 1; setView('tracker'); }
      else if (a === 'tr-page') { tr.page = Math.max(1, tr.page + +t.dataset.d); renderTracker(); }
      else if (a === 'dealer') showDealer(t.dataset.name);
      else if (a === 'meeting') { const r = await api('/api/followup/meeting'); const pre = document.getElementById('meeting-text'); pre.textContent = r.text; pre.hidden = false; try { await navigator.clipboard.writeText(r.text); toast('Copied.'); } catch { /* the text stays on screen */ } }
      else if (a === 'noop') { /* nobody holds it: nothing to open */ }
      else if (a === 'start') { await api('/api/followup/' + encodeURIComponent(imei) + '/open', {}); renderFollowup(imei); }
      else if (a === 'check') { t.disabled = true; try { await runCheck(imei); } finally { t.disabled = false; } }
      else if (a === 'reset') { const r = await api('/api/users/' + t.dataset.id + '/reset', {}); shown = { name: t.closest('tr').children[1].textContent, pw: r.oneTimePassword }; renderUsers(); }
      else if (a === 'approve') { await api('/api/users/' + t.dataset.id + '/approve', { role: t.closest('tr').querySelector('select').value }); toast('Approved. They can sign in now.'); renderUsers(); }
      else if (a === 'opt-ok' || a === 'opt-no') { if (a === 'opt-no' && !confirm('Remove this option? Notes already saved with it keep their text.')) return; await api('/api/followup/options/' + t.dataset.id + '/decide', { approve: a === 'opt-ok' }); renderMyWork(); }
      else if (a === 'reject') { if (!confirm('Reject and remove this request?')) return; await api('/api/users/' + t.dataset.id + '/reject', {}); renderUsers(); }
      else if (a === 'deactivate') { const card = $('deact-card'); card.hidden = false; card.querySelector('[name=id]').value = t.dataset.id; card.scrollIntoView(); }
      else if (a === 'sop-del') t.closest('.sop-row').remove();
      else if (a === 'sop-add') { const row = document.createElement('div'); row.className = 'sop-row'; row.dataset.code = ''; row.dataset.kind = 'tick'; row.dataset.choices = ''; row.innerHTML = '<input class="sop-text" maxlength="300"> <label><input type="checkbox" class="sop-opt"> optional</label> <button class="button secondary" type="button" data-fu="sop-del">Remove</button>'; document.querySelector('[data-cat="' + t.dataset.cat + '"]').appendChild(row); row.querySelector('input').focus(); }
      else if (a === 'read') { await api('/api/followup/alerts/' + t.dataset.id + '/read', {}); if (document.getElementById('alert-panel')) await openAlerts(); badge(); if ($('find-form')) renderMyWork(); }
    } catch (x) {
      // "still has steps" names the device that blocks this one: say it on the page with a button that goes straight there.
      const m = /IMEI (\d{15})/.exec(x.message || '');
      if (!m) { toast(x.message, true); return; }
      // "Next device" while this one still has steps: say why and when to remind, then go on.
      if (current && m[1] === current.imei && imei !== m[1] && $('leave-form')) { pendingNext = { from: current.imei, goal: imei }; const r = document.querySelector('#leave-form [name=reason]'); r.closest('details')?.setAttribute('open', ''); r.scrollIntoView({ block: 'center' }); r.focus(); toast('Steps are not done: say why you are leaving it and when to remind you, then press Leave to go to the next device.'); return; }
      document.getElementById('fu-block')?.remove();
      const goal = imei && imei !== m[1] && /^\d{15}$/.test(imei) ? imei : '';
      const bypass = goal ? '<form id="bypass-form" class="inline-form" data-blocker="' + m[1] + '" data-target="' + goal + '"><label>Or close ' + m[1] + ' as <select name="finalStatus" required>' + opts((await load()).finalStatus, '', 'Choose…') + '</select></label> <button class="button secondary" type="submit">Close it and go to ' + goal + '</button></form>' : '';
      const bar = document.createElement('div'); bar.id = 'fu-block'; bar.className = 'card'; bar.innerHTML = '<div class="card-body"><p><b>' + esc(x.message.replace(/ \(IMEI \d+\)/, '')) + '</b></p><button class="button" data-fu="show" data-imei="' + m[1] + '">Go to ' + m[1] + '</button>' + bypass + '</div>';
      (document.querySelector('.fu-page') || document.getElementById('content')).prepend(bar); window.scrollTo(0, 0);
    }
  });
  document.addEventListener('change', async e => {
    const step = e.target.dataset && (e.target.dataset.fuStep || e.target.dataset.fuChoice); if (!step || !current || !current.v.open) return;
    const choice = e.target.dataset.fuChoice, body = choice ? { step, done: !!e.target.value, choice: e.target.value || null } : { step, done: e.target.checked };
    try { await api('/api/followup/' + current.v.open.id + '/tick', body); renderFollowup(current.imei); } catch (x) { toast(x.message, true); e.target.checked = !e.target.checked; }
  });
  document.addEventListener('submit', async e => {
    const f = e.target; if (!['find-form', 'imei-form', 'claim-form', 'assign-form', 'entry-form', 'close-form', 'leave-form', 'escalate-form', 'outside-form', 'user-form', 'deact-form', 'handover-form', 'settings-form', 'sop-form'].includes(f.id) && !f.dataset.answer) return;
    e.preventDefault(); const d = Object.fromEntries(new FormData(f).entries());
    const blank = v => (v === '' || v === undefined) ? null : v;
    try {
      if (f.id === 'find-form') {
        const q = (d.q || '').trim(), out = document.getElementById('find-out'); if (!q) return;
        const r = await api('/api/followup/tracker?q=' + encodeURIComponent(q) + '&page=1&size=8');
        if (!r.rows.length) { out.innerHTML = '<span class="sub">No device matches “' + esc(q) + '”.</span>'; return; }
        if (r.rows.length === 1) { current = { imei: r.rows[0].imei }; setView('followup'); return; }
        out.innerHTML = '<ul class="plain">' + r.rows.map(x => '<li data-fu="show" data-imei="' + esc(x.imei) + '"><b>' + esc(x.imei) + '</b> <span class="sub">' + esc(x.vehicle || '') + '</span></li>').join('') + '</ul>' + (r.total > r.rows.length ? '<span class="sub">' + r.total + ' match. Type more of the IMEI to narrow it.</span>' : '');
        return;
      }
      if (f.id === 'imei-form') {
        const r = await api('/api/followup/claim-imeis', { imeis: (d.imeis || '').split(/[\s,;]+/).filter(Boolean) });
        toast('Took ' + r.taken.length + ' device' + (r.taken.length === 1 ? '' : 's') + (r.refused.length ? ', ' + r.refused.length + ' not taken.' : '.'), !r.taken.length);
        await renderMyWork();
        if (r.refused.length && $('imei-out')) $('imei-out').innerHTML = '<ul class="plain">' + r.refused.map(x => '<li><b>' + esc(x.imei) + '</b> · ' + esc(x.why) + '</li>').join('') + '</ul>';
      }
      else if (f.id === 'claim-form') { const r = await api('/api/followup/claim', { category: d.category, count: +d.count }); toast('Took ' + r.count + ' device' + (r.count === 1 ? '' : 's') + '.'); renderMyWork(); }
      else if (f.id === 'assign-form') { if (!d.fromRow && !d.toRow && !+d.count) { toast('Fill in how many, or a From row.', true); return; } if (d.toRow && !d.fromRow) { toast('Fill in the From row too.', true); return; } const r = await api('/api/followup/assign', d.fromRow || d.toRow ? { assigneeId: +d.assignee, category: d.category, count: 0, fromRow: +d.fromRow, toRow: +(d.toRow || d.fromRow) } : { assigneeId: +d.assignee, category: d.category, count: +d.count }); toast('Assigned ' + r.count + ' device' + (r.count === 1 ? '' : 's') + '.'); renderMyWork(); }
      else if (f.id === 'entry-form') { const ok = !!(voiceDraft && voiceDraft.imei === current.imei); await api('/api/followup/' + current.v.open.id + '/entry', { callOutcome: blank(d.callOutcome), customerSaid: blank(d.customerSaid), deviceStatus: blank(d.deviceStatus), pendingStatus: blank(d.pendingStatus), subCategory: blank(d.subCategory), solution: blank(d.solution), actionBucket: blank(d.actionBucket), tomorrowCategory: blank(d.tomorrowCategory), letterStatus: blank(d.letterStatus), letterDate: blank(d.letterDate), finalStatus: blank(d.finalStatus), remarks: blank(d.remarks), nextFollowup: blank(d.nextFollowup), nextTime: blank(d.nextTime), voiceEn: ok ? voiceDraft.en : null, voiceOrig: ok ? voiceDraft.orig : null, voiceLang: ok ? voiceDraft.lang : null }); voiceDraft = null; toast(d.finalStatus && !d.nextFollowup ? 'Note saved. Follow-up closed: ' + d.finalStatus + '.' : d.nextFollowup ? 'Note saved. This follow-up is closed for now and comes back as pending on ' + d.nextFollowup + (d.nextTime ? ' at ' + d.nextTime : '') + '.' : 'Note saved.'); savedImei = current.imei; await renderFollowup(current.imei); window.scrollTo(0, 0); }
      else if (f.id === 'escalate-form') { await api('/api/followup/escalate', { imei: current.imei, toUserId: +d.to, cause: d.cause, message: d.message }); toast('Sent.'); f.reset(); }
      else if (f.id === 'outside-form') { await api('/api/followup/' + current.v.open.id + '/outside', { who: d.who, answer: d.answer }); toast('Recorded.'); renderFollowup(current.imei); }
      else if (f.id === 'user-form') { const r = await api('/api/users', { username: d.username, displayName: d.displayName, role: d.role }); shown = { name: d.displayName, pw: r.oneTimePassword }; renderUsers(); }
      else if (f.id === 'deact-form') { if (!confirm('Deactivate this person now? They are signed out at once.')) return; await api('/api/users/' + d.id + '/deactivate', { moveTo: d.moveTo ? +d.moveTo : null }); toast('Deactivated.'); renderUsers(); }
      else if (f.id === 'handover-form') { await api('/api/followup/handover', { imei: current.imei, toUserId: +d.to, reason: d.reason }); toast('Handed over.'); setView('mywork'); }
      else if (f.id === 'settings-form') { await api('/api/followup/settings', { claimLimit: +d.claimLimit, watchDays: +d.watchDays }); toast('Saved.'); }
      else if (f.id === 'sop-form') {
        const steps = []; document.querySelectorAll('#sop-form [data-cat]').forEach(g => {
          const cat = g.dataset.cat; let n = 0; g.querySelectorAll('.sop-row').forEach(r => { const text = r.querySelector('.sop-text').value.trim(); if (!text) return; n++;
            let code = r.dataset.code; if (!code) { let k = 1; const used = new Set([...g.querySelectorAll('.sop-row')].map(x => x.dataset.code)); while (used.has(cat + '.' + k) || steps.some(z => z.code === cat + '.' + k)) k++; code = cat + '.' + k; }
            steps.push({ category: cat, code, text, sort: n, kind: r.dataset.kind, optional: r.querySelector('.sop-opt').checked, choices: r.dataset.choices || null }); }); });
        await api('/api/followup/sop', { steps, note: d.note || '' }); toast('Published.'); renderSop();
      }
      else if (f.id === 'leave-form') {
        const at = d.mins === 'custom' ? new Date(d.at) : new Date(Date.now() + (+d.mins) * 60000);
        if (isNaN(at)) throw Error('Choose the time to be reminded.');
        await api('/api/followup/' + current.v.open.id + '/leave', { reason: d.reason, remindAt: at.toISOString() }); toast('Left. You will be reminded at ' + when(at) + '.');
        if (!pendingNext || pendingNext.from !== current.imei) setView('mywork');
        else { const goal = pendingNext.goal; pendingNext = null; await api('/api/followup/' + encodeURIComponent(goal) + '/open', {}); current = { imei: goal }; setView('followup'); }
      }
      else { await api('/api/followup/' + current.v.open.id + '/close', { finalStatus: d.finalStatus, nextFollowup: blank(d.nextFollowup), nextTime: blank(d.nextTime) }); toast('Follow-up closed.'); savedImei = current.imei; await renderFollowup(current.imei); window.scrollTo(0, 0); }
    } catch (x) { toast(x.message, true); }
  });

  // Alert badge in the header: unread count, refreshed every 10 s; a click opens My work.
  // A new SMS reply or TN logout also pops up; clicking a reply's pop-up opens that IMEI. Alerts already there at sign-in do not.
  let seenAlert = null;
  function popups(list) {
    const fresh = seenAlert === null ? [] : list.filter(a => a.id > seenAlert && (a.kind === 'sms' || a.kind === 'tnlogin' || a.kind === 'reminder' || isHelp(a)));
    if (fresh.some(a => a.kind === 'reminder') && typeof beep === 'function') beep();
    seenAlert = list.reduce((max, a) => Math.max(max, a.id), seenAlert || 0);
    for (const a of fresh.reverse()) { // every one: a bulk send answers with one per device
      let box = document.getElementById('popups');
      if (!box) { box = document.createElement('div'); box.id = 'popups'; box.setAttribute('role', 'status'); document.body.appendChild(box); }
      if (isHelp(a)) { box.appendChild(helpPopup(a)); box.scrollTop = box.scrollHeight; continue; }
      const p = document.createElement('button'); p.className = 'popup'; p.textContent = a.subject;
      if (a.imei) { p.dataset.fu = 'show'; p.dataset.imei = a.imei; }
      p.addEventListener('click', () => setTimeout(() => p.remove())); // after the page's own click handler has read it
      box.appendChild(p); box.scrollTop = box.scrollHeight; setTimeout(() => p.remove(), 30000);
    }
  }
  async function badge() {
    try {
      const list = await api('/api/followup/alerts?unread=1'); popups(list); const n = list.length;
      helpNotify(list, (await api('/api/followup/escalations')).open);
      let b = document.getElementById('alert-badge');
      if (!b) { b = document.createElement('button'); b.id = 'alert-badge'; b.className = 'hpill'; b.title = 'Show my alerts'; document.querySelector('.topbar')?.prepend(b); }
      if (!b) return;
      b.className = 'hpill ' + (n ? 'warn' : 'idle'); b.textContent = n ? '🔔 ' + n + ' alert' + (n === 1 ? '' : 's') : '🔔 No alerts';
    } catch (x) { /* signed out or offline: the next tick tries again */ }
  }
  setTimeout(badge, 1500); setInterval(badge, 10000);

  // ---------- Help requests: a badge on every page, sound, pop-up and the Help page ----------
  const isHelp = a => (a.kind === 'escalation' || a.kind === 'answer') && !!a.imei;
  const threeBeeps = () => { if (typeof beep !== 'function' || (typeof status !== 'undefined' && status?.settings?.sound === false)) return; beep(); setTimeout(beep, 350); setTimeout(beep, 700); };
  let helpRang = 0, helpRungFor = 0, helpTab = 'waiting';
  function helpNotify(alerts, open) {
    const waiting = open.filter(x => x.mine), answers = alerts.filter(a => a.kind === 'answer');
    // A new request or answer rings at once; a request to me that I have not opened rings again every minute.
    const unopened = alerts.filter(a => a.kind === 'escalation' && waiting.some(w => w.imei === a.imei));
    const newest = alerts.filter(isHelp).reduce((max, a) => Math.max(max, a.id), 0);
    if ((newest > helpRungFor && (unopened.length || answers.length)) || (unopened.length && Date.now() - helpRang >= 60000)) { helpRang = Date.now(); threeBeeps(); }
    helpRungFor = Math.max(helpRungFor, newest);
    let box = document.getElementById('help-float');
    if (!box) { box = document.createElement('div'); box.id = 'help-float'; box.setAttribute('role', 'status'); document.body.appendChild(box); }
    const html = (answers.length ? '<button type="button" class="help-chip done" data-view="help" data-help-tab="' + (/ replied /.test(answers[0].subject) ? 'asked' : 'done') + '">✓ ' + answers.length + ' answer' + (answers.length === 1 ? '' : 's') + ' for you</button>' : '') +
      (waiting.length ? '<button type="button" class="help-chip wait" data-view="help" data-help-tab="waiting">🔔 ' + waiting.length + ' help request' + (waiting.length === 1 ? '' : 's') + ' waiting</button>' : '');
    if (box.dataset.html !== html) { box.dataset.html = html; box.innerHTML = html; }
    window.helpTitle = waiting.length ? '(' + waiting.length + ') Help needed · ' : '';
    if (!document.title.startsWith('⚠')) document.title = window.helpTitle + 'APM Inactive Automation';
  }
  function helpPopup(a) {
    const p = document.createElement('div'); p.className = 'popup help';
    p.innerHTML = '<div>' + esc(a.subject) + '</div><div class="help-actions"><button type="button" class="button" data-fu="show" data-imei="' + esc(a.imei) + '">View</button> <button type="button" class="button secondary" data-view="help" data-help-tab="' + (a.kind === 'answer' ? 'asked' : 'waiting') + '">Reply</button> <button type="button" class="button secondary">Later</button></div>';
    p.addEventListener('click', e => { if (e.target.closest('button')) setTimeout(() => p.remove()); });
    return p;
  }
  // Opening the Help page, or the device, counts as having seen its messages.
  async function seenHelp(which) {
    document.querySelectorAll('.popup.help').forEach(p => p.remove());
    try {
      const mine = (await api('/api/followup/alerts?unread=1')).filter(a => isHelp(a) && which(a));
      for (const a of mine) await api('/api/followup/alerts/' + a.id + '/read', {});
      if (mine.length) badge();
    } catch (x) { /* the badge stays; it is tried again on the next open */ }
  }
  const helpItem = h => {
    const open = !h.ended, state = open ? '' : ' <span class="hpill ' + (h.ended === 'fixed' ? 'ok">Fixed' : h.ended === 'closed' ? 'idle">Closed' : 'ok">Answered') + '</span>';
    const story = [{ at: h.at, by: h.raisedBy, text: h.message }, ...h.replies, ...(open ? [] : [{ at: h.endedAt, by: h.endedBy || 'System', text: h.result || '' }])];
    return '<li class="help-item"><div><b>' + esc(h.imei) + '</b> · ' + esc(h.cause) + ' · ' + esc(h.raisedBy) + ' → ' + esc(h.to) + state + '</div>' +
      story.map(m => '<div><span class="sub">' + esc(when(m.at)) + ' · ' + esc(m.by) + ':</span> ' + esc(m.text) + '</div>').join('') +
      (open ? '<form class="inline-form" data-help="' + h.id + '"><label class="wide">Your message <input name="result" maxlength="1000" required></label> <button class="button secondary" type="submit" value="reply">Reply</button> ' +
        (h.mine || privileged() ? '<button class="button" type="submit" value="answer">Fixed</button> ' : '') + '<button type="button" class="button secondary" data-fu="show" data-imei="' + esc(h.imei) + '">View device</button></form>'
        : '<button type="button" class="button secondary" data-fu="show" data-imei="' + esc(h.imei) + '">View device</button>') + '</li>';
  };
  window.renderHelp = async function () {
    const box = startBox();
    const all = await api('/api/followup/help');
    const tabs = [['waiting', 'Waiting for me', h => !h.ended && h.mine], ['asked', 'I asked', h => !h.ended && h.asked], ['done', 'Done', h => h.ended],
      ...(privileged() ? [['others', 'Others open', h => !h.ended && !h.mine && !h.asked]] : [])];
    const now = tabs.find(t => t[0] === helpTab) || tabs[0], list = all.filter(now[2]);
    box.innerHTML = '<div class="page-head"><div><div class="eyebrow">FOLLOW-UP</div><h1>Help</h1></div></div><div class="card"><div class="card-body"><div class="help-tabs">' +
      tabs.map(t => '<button type="button" class="button' + (t === now ? '' : ' secondary') + '" data-help-pick="' + t[0] + '">' + t[1] + ' ' + all.filter(t[2]).length + '</button>').join(' ') + '</div>' +
      (list.length ? '<ul class="plain">' + list.map(helpItem).join('') + '</ul>' : '<p class="sub">Nothing here.</p>') + '</div></div>';
    seenHelp(() => true);
  };
  document.addEventListener('click', e => {
    const t = e.target.closest('[data-help-tab]'); if (t) helpTab = t.dataset.helpTab;
    const p = e.target.closest('[data-help-pick]'); if (p) { helpTab = p.dataset.helpPick; window.renderHelp(); }
  });
  document.addEventListener('submit', async e => {
    const f = e.target; if (!f.dataset.help) return; e.preventDefault();
    const what = e.submitter?.value === 'answer' ? 'answer' : 'reply';
    try {
      await api('/api/followup/escalations/' + f.dataset.help + '/' + what, { result: f.result.value });
      toast(what === 'answer' ? 'Marked fixed.' : 'Reply sent.'); badge();
      if (f.closest('#content') && document.querySelector('[data-help-pick]')) window.renderHelp(); else renderMyWork();
    } catch (x) { toast(x.message, true); }
  });
  // The alerts open on any page, in a panel over it (the 🔔 chips in the header), so nothing has to be found on My work.
  async function openAlerts() {
    let p = document.getElementById('alert-panel'); const list = await api('/api/followup/alerts?unread=1');
    if (!p) { p = document.createElement('div'); p.id = 'alert-panel'; p.className = 'card alert-card alert-panel'; document.body.appendChild(p); }
    p.innerHTML = '<div class="card-head"><h2>Alerts</h2><button class="button secondary" data-fu="alerts-close">Close</button></div><div class="card-body">' + (list.length ? '<ul class="plain">' + alertItems(list) + '</ul>' : '<p class="sub">No alerts.</p>') + '</div>';
  }
  document.addEventListener('click', async e => {
    const chip = e.target.closest('#alert-badge, #healthbar .hpill'); if (!chip || chip.dataset.action || !chip.textContent.includes('🔔') || /Sound/.test(chip.textContent)) return;
    if (document.getElementById('alert-panel')) { document.getElementById('alert-panel').remove(); return; }
    try { await openAlerts(); } catch (x) { toast(x.message, true); }
  });
  document.addEventListener('submit', async e => {
    const f = e.target; if (f.id !== 'bypass-form') return; e.preventDefault();
    try {
      const v = await api('/api/followup/' + encodeURIComponent(f.dataset.blocker));
      if (!v.open) throw Error('That follow-up is already closed.');
      await api('/api/followup/' + v.open.id + '/close', { finalStatus: f.finalStatus.value, nextFollowup: null });
      await api('/api/followup/' + encodeURIComponent(f.dataset.target) + '/open', {});
      document.getElementById('fu-block')?.remove(); current = { imei: f.dataset.target }; setView('followup');
    } catch (x) { toast(x.message, true); }
  });

  // ---------- Team ----------
  const perfQ = { from: '', to: '', category: '' };
  async function renderTeam() {
    const box = startBox();
    const qs = Object.entries(perfQ).filter(([, v]) => v).map(([k, v]) => k + '=' + encodeURIComponent(v)).join('&');
    const [t, p, c] = await Promise.all([api('/api/followup/team'), api('/api/followup/performance?' + qs), load()]);
    const rows = t.rows.map(r => '<tr><td>' + esc(r.name) + '</td><td>' + esc(r.role) + '</td><td>' + r.open + '</td><td>' + r.inProgress + '</td><td>' + r.done + '</td><td>' + r.percent + '%</td><td>' + (r.overdue ? '<span class="hpill bad">' + r.overdue + '</span>' : '0') + '</td><td>' + esc(when(r.lastActivity)) + '</td></tr>').join('');
    const pool = Object.entries(t.unassigned).map(([k, n]) => '<span class="hpill idle">' + esc(k) + ': ' + n + '</span> ').join('');
    box.innerHTML = '<div class="page-head"><div><div class="eyebrow">FOLLOW-UP</div><h1>Team</h1><p class="sub">' + (privileged() ? 'Everyone, and what nobody holds yet.' : 'Your own numbers.') + '</p></div>' +
      (privileged() ? '<div><a class="button secondary" href="/api/followup/report.xlsx">Download report</a></div>' : '') + '</div>' +
      '<div class="card"><div class="table-wrap"><table class="compact"><thead><tr><th>Name</th><th>Role</th><th>Held</th><th>In progress</th><th>Closed today</th><th>Avg done</th><th>Overdue</th><th>Last activity</th></tr></thead><tbody>' + rows + '</tbody></table></div></div>' +
      '<div class="card"><div class="card-head"><h2>Follow-ups in progress <span class="hpill warn">' + t.progress.length + '</span></h2><span class="sub">Open, or closed for now until a next follow-up.</span></div><div class="table-wrap"><table class="compact"><thead><tr><th>IMEI</th><th>Category</th><th>Person</th><th>State</th><th>Last note</th><th></th></tr></thead><tbody>' +
      (t.progress.map(x => '<tr><td>' + imeiCell(x.imei) + '</td><td>' + chip(x.category) + '</td><td>' + esc(x.name) + '</td><td>' + (x.waitingUntil ? 'Waiting until ' + esc(when(x.waitingUntil)) : 'Open') + '</td><td>' + esc(x.lastNote || '') + '</td><td class="mw-act"><button class="button secondary" data-fu="show" data-imei="' + esc(x.imei) + '">View</button></td></tr>').join('') || '<tr><td colspan="6" class="sub">None.</td></tr>') + '</tbody></table></div></div>' +
      perfCards(p, c) +
      (privileged() ? '<div class="card"><div class="card-head"><h2>Nobody holds yet</h2></div><div class="card-body">' + pool + '<p class="sub">' + t.openEscalations + ' open request' + (t.openEscalations === 1 ? '' : 's') + ' for help.</p></div></div>' : '');
  }

  function perfCards(p, c) {
    const days = p.daily.map(d => '<tr><td>' + esc(d.day) + '</td><td>' + d.closed + '</td><td>' + d.madeLive + '</td></tr>').join('');
    const people = p.byPerson.map(x => '<tr><td>' + esc(x.name) + '</td><td>' + x.closed + '</td><td>' + x.madeLive + '</td></tr>').join('');
    const cats = p.byCategory.map(x => '<tr><td>' + chip(x.category) + '</td><td>' + esc(x.name) + '</td><td>' + x.closed + '</td><td>' + x.madeLive + '</td></tr>').join('');
    const tbl = (h, r) => '<div class="table-wrap"><table class="compact"><thead><tr>' + h.map(x => '<th>' + x + '</th>').join('') + '</tr></thead><tbody>' + (r || '<tr><td colspan="' + h.length + '" class="sub">Nothing in this window.</td></tr>') + '</tbody></table></div>';
    return '<div class="card"><div class="card-head"><h2>Closed and made live</h2></div><div class="card-body fu-filters">' +
      '<label class="sub">From <input type="date" data-perf="from" value="' + esc(perfQ.from) + '"></label><label class="sub">To <input type="date" data-perf="to" value="' + esc(perfQ.to) + '"></label>' +
      '<select data-perf="category"><option value="">All categories</option>' + c.categories.map(k => '<option value="' + esc(k.code) + '"' + (perfQ.category === k.code ? ' selected' : '') + '>' + esc(k.code + ' · ' + k.title) + '</option>').join('') + '</select>' +
      '<span class="sub">Default: the last 7 days. ' + p.closed + ' closed, ' + p.madeLive + ' made live.</span></div></div>' +
      '<div class="fu-grid"><div class="card"><div class="card-head"><h2>By day</h2></div>' + tbl(['Day', 'Closed', 'Made live'], days) + '</div>' +
      '<div class="card"><div class="card-head"><h2>By person</h2></div>' + tbl(['Person', 'Closed', 'Made live'], people) + '</div></div>' +
      '<div class="card"><div class="card-head"><h2>Closed by final status</h2><span class="sub">Same dates and category as above. Click a count to see the IMEIs.</span></div>' + tbl(['Final status', 'Person', 'Devices'], p.byStatus.map(x => '<tr><td>' + esc(x.status) + '</td><td>' + esc(x.name) + '</td><td><details><summary>' + x.imeis.length + '</summary>' + x.imeis.map(i => '<button class="button secondary" data-fu="show" data-imei="' + esc(i) + '">' + esc(i) + '</button>').join(' ') + '</details></td></tr>').join('')) + '</div>' +
      '<div class="card"><div class="card-head"><h2>Made live by category</h2></div>' + tbl(['Category', 'Person', 'Closed', 'Made live'], cats) + '</div>' +
      (privileged() ? '<div class="card"><div class="card-head"><h2>Meeting report</h2></div><div class="card-body"><button class="button secondary" data-fu="meeting">Prepare text for today</button><pre class="fu-pre" id="meeting-text" hidden></pre></div></div>' : '');
  }
  document.addEventListener('change', e => { const t = e.target; if (t.dataset && t.dataset.perf !== undefined) { perfQ[t.dataset.perf] = t.value; renderTeam(); } });

  // ---------- Dealers ----------
  async function renderDealers() {
    const box = startBox(); const list = await api('/api/followup/dealers');
    const cards = list.map(d => '<button type="button" class="fu-cat" data-fu="dealer" data-name="' + esc(d.name) + '"><span class="fu-cat-head"><b class="fu-dname">' + esc(d.name) + '</b><b>' + d.devices + '</b></span>' +
      '<span class="fu-bar"><i data-w="' + (d.devices ? Math.round(100 * d.held / d.devices) : 0) + '"></i></span><span class="fu-cat-nums"><span><b>' + d.held + '</b> held</span><span><b>' + d.inProgress + '</b> in progress</span><span><b>' + d.madeLive + '</b> made live</span></span></button>').join('');
    box.innerHTML = '<div class="page-head"><div><div class="eyebrow">FOLLOW-UP</div><h1>Dealers</h1><p class="sub">Devices needing follow-up by dealer, as read from the portal. Click one to see its devices.</p></div></div>' +
      '<div class="fu-cats">' + (cards || '<p class="sub">No devices need follow-up.</p>') + '</div><div id="dealer-detail"></div>';
    box.querySelectorAll('[data-w]').forEach(i => { i.style.width = i.dataset.w + '%'; });
  }
  async function showDealer(name) {
    const rows = await api('/api/followup/dealers/detail?name=' + encodeURIComponent(name)); const out = document.getElementById('dealer-detail'); if (!out) return;
    out.innerHTML = '<div class="card"><div class="card-head"><h2>' + esc(name) + '</h2></div><div class="table-wrap"><table class="compact"><thead><tr><th>IMEI</th><th>Vehicle</th><th>Category</th><th>Held by</th><th>Status</th></tr></thead><tbody>' +
      rows.map(r => '<tr><td>' + imeiCell(r.imei) + '</td><td>' + esc(r.vehicle) + '</td><td>' + chip(r.category) + '</td><td>' + esc(r.owner || '—') + '</td><td>' + esc(r.status) + '</td></tr>').join('') + '</tbody></table></div></div>';
    out.scrollIntoView({ behavior: 'smooth' });
  }

  // ---------- SOP guide (read-only) ----------
  async function renderGuide() {
    const box = startBox(); const [c, s, o] = await Promise.all([load(), api('/api/followup/sop'), api('/api/followup/overview')]);
    const count = Object.fromEntries(o.categories.map(k => [k.code, k.devices]));
    const cards = c.categories.map(k => {
      const steps = s.steps.filter(x => x.category === k.code).map(x => '<li>' + esc(x.text) + '</li>').join('');
      const list = a => (a || []).map(x => '<li>' + esc(x) + '</li>').join('');
      return '<details class="card fold"><summary><span class="cat cat-' + esc(k.code[0]) + '">' + esc(k.code) + '</span> <b>' + esc(k.title) + '</b> <span class="sub">' + (count[k.code] || 0) + ' devices now (counted once, under their main category)</span></summary><div class="card-body fu-guide">' +
        '<div><h3>Steps</h3><ol>' + steps + '</ol></div><div><h3>Sub-categories</h3><ul>' + list(c.subCategories[k.code]) + '</ul></div><div><h3>Solutions</h3><ul>' + list(c.solutions[k.code]) + '</ul></div></div></details>';
    }).join('');
    box.innerHTML = '<div class="page-head"><div><div class="eyebrow">FOLLOW-UP</div><h1>SOP guide</h1><p class="sub">What to do for each category, and the sub-categories and solutions you can pick on a note. Checklist version ' + esc(s.version) + '.</p></div></div>' + cards;
  }

  // ---------- Users (lead and admin; also through the https relay from 2.21) ----------

  let shown = null; // a one-time password is shown once, then gone
  async function renderUsers() {
    const box = startBox();
    const admin = window.ME && window.ME.role === 'Admin'; // a lead adds and helps Support people only; the server refuses the rest
    const eyebrow = admin ? 'ADMIN' : 'TEAM LEAD', roles = admin ? '<option>Support</option><option>Lead</option><option>Admin</option>' : '<option>Support</option>';
    let list;
    try { list = await api('/api/users'); }
    catch (x) { box.innerHTML = '<div class="page-head"><div><div class="eyebrow">' + eyebrow + '</div><h1>Users</h1></div></div><div class="card"><div class="card-body"><p>The user list could not be opened.</p><p class="sub">' + esc(x.message || '') + '</p></div></div>'; return; }
    const waiting = list.filter(u => u.pending);
    const waitCard = waiting.length ? '<div class="card alert-card"><div class="card-head"><h2>Waiting for approval <span class="hpill warn">' + waiting.length + '</span></h2></div><div class="table-wrap"><table class="compact"><thead><tr><th>User name</th><th>Name</th><th>Role to give</th><th></th></tr></thead><tbody>' +
      waiting.map(u => '<tr><td>' + esc(u.username) + '</td><td>' + esc(u.displayName) + '</td><td><select>' + roles + '</select></td><td><button class="button" data-fu="approve" data-id="' + u.id + '">Approve</button> <button class="button danger" data-fu="reject" data-id="' + u.id + '">Reject</button></td></tr>').join('') + '</tbody></table></div></div>' : '';
    const rows = list.filter(u => !u.pending).map(u => '<tr><td>' + esc(u.username) + '</td><td>' + esc(u.displayName) + '</td><td>' + esc(u.role) + '</td><td>' + (u.active ? 'active' : 'deactivated') + (u.mustChange ? ' · must choose a password' : '') + '</td><td>' +
      (u.active && (admin || u.role === 'Support') ? '<button class="button secondary" data-fu="reset" data-id="' + u.id + '">New one-time password</button>' : '') +
      (u.active && admin ? ' <button class="button danger" data-fu="deactivate" data-id="' + u.id + '">Deactivate…</button>' : '') + '</td></tr>').join('');
    const people = list.filter(u => u.active);
    box.innerHTML = '<div class="page-head"><div><div class="eyebrow">' + eyebrow + '</div><h1>Users</h1><p class="sub">Each person signs in with their own account. A forgotten password cannot be looked up: give a new one-time password.</p></div></div>' +
      (shown ? '<div class="card alert-card"><div class="card-head"><h2>One-time password for ' + esc(shown.name) + '</h2></div><div class="card-body"><p><code>' + esc(shown.pw) + '</code></p><p class="sub">Shown once. Give it to them privately; they choose their own at first sign-in.</p></div></div>' : '') +
      waitCard + '<div class="card"><div class="card-head"><h2>Add a person</h2></div><div class="card-body"><form id="user-form" class="inline-form"><label>User name <input name="username" required></label> <label>Name shown <input name="displayName" required></label> ' +
      '<label>Role <select name="role">' + roles + '</select></label> <button class="button" type="submit">Create</button></form></div></div>' +
      '<div class="card"><div class="card-head"><h2>People</h2></div><div class="table-wrap"><table class="compact"><thead><tr><th>User name</th><th>Name</th><th>Role</th><th>State</th><th></th></tr></thead><tbody>' + rows + '</tbody></table></div></div>' +
      (!admin ? '' : '<div class="card" id="deact-card" hidden><div class="card-head"><h2>Deactivate</h2></div><div class="card-body"><form id="deact-form" class="inline-form"><input type="hidden" name="id"><label>Move their open devices to <select name="moveTo"><option value="">Back to the pool</option>' +
      people.map(p => '<option value="' + p.id + '">' + esc(p.displayName) + '</option>').join('') + '</select></label> <button class="button danger" type="submit">Deactivate</button></form></div></div>');
    shown = null;
  }

  // ---------- Checklist editor and settings (admin) ----------
  async function renderSop() {
    const box = startBox();
    const d = await api('/api/followup/sop'), s = await api('/api/followup/settings');
    const cats = {}; d.steps.forEach(x => (cats[x.category] = cats[x.category] || []).push(x));
    const rows = Object.entries(cats).map(([cat, list]) => '<h3>' + esc(cat) + '</h3><div data-cat="' + esc(cat) + '">' + list.map(x =>
      '<div class="sop-row" data-code="' + esc(x.code) + '" data-kind="' + esc(x.kind || 'tick') + '" data-choices="' + esc(x.choices || '') + '"><input class="sop-text" value="' + esc(x.text) + '" maxlength="300"> <label><input type="checkbox" class="sop-opt"' + (x.optional ? ' checked' : '') + '> optional</label> <button class="button secondary" type="button" data-fu="sop-del">Remove</button></div>').join('') +
      '</div><button class="button secondary" type="button" data-fu="sop-add" data-cat="' + esc(cat) + '">Add a step</button>').join('');
    box.innerHTML = '<div class="page-head"><div><div class="eyebrow">ADMIN</div><h1>Checklist and settings</h1><p class="sub">Version ' + esc(d.version) + '. Publishing makes a new version for new follow-ups; ones already started keep theirs.</p></div></div>' +
      '<div class="card"><div class="card-head"><h2>Settings</h2></div><div class="card-body"><form id="settings-form" class="inline-form"><label>Most open devices one person may hold <input name="claimLimit" type="number" min="1" max="1000" value="' + s.claimLimit + '"></label> ' +
      '<label>Days a recovered device is watched <input name="watchDays" type="number" min="1" max="60" value="' + s.watchDays + '"></label> <button class="button" type="submit">Save</button></form></div></div>' +
      '<div class="card"><div class="card-head"><h2>Checklist steps</h2></div><div class="card-body"><form id="sop-form">' + rows + '<p><label class="wide">What changed <input name="note" maxlength="300" placeholder="shown in the version history"></label> <button class="button" type="submit">Publish new version</button></p></form></div></div>';
  }

  window.renderSop = renderSop;
  // ---------- Access (admin): which extra pages a Support person may open ----------
  const GRANTS = [['devices', 'Devices', 'Every device and its readings'], ['reports', 'Reports', 'Excel reports, Status now and the tracker sheet'], ['dealers', 'Dealers', 'Devices needing follow-up by dealer'], ['overview', 'Overview', 'The follow-up overview page']];
  async function renderAccess() {
    const box = startBox();
    const list = (await api('/api/users')).filter(u => u.active);
    const rows = list.map(u => u.role !== 'Support'
      ? '<tr><td>' + esc(u.displayName) + '</td><td>' + esc(u.role) + '</td><td colspan="' + GRANTS.length + '" class="sub">Opens every page already.</td></tr>'
      : '<tr data-acc="' + u.id + '"><td>' + esc(u.displayName) + '</td><td>Support</td>' + GRANTS.map(g => '<td><label><input type="checkbox" data-grant="' + g[0] + '"' + ((u.grants || []).includes(g[0]) ? ' checked' : '') + '> allow</label></td>').join('') + '</tr>').join('');
    box.innerHTML = '<div class="page-head"><div><div class="eyebrow">ADMIN</div><h1>Access</h1><p class="sub">A Support person always has My work, Tracker, Team, Follow-up report, Send command and the SOP guide. Tick a page here to open it for them too. A tick saves at once; they see it the next time they open the app.</p></div></div>' +
      '<div class="card"><div class="table-wrap"><table class="compact"><thead><tr><th>Person</th><th>Role</th>' + GRANTS.map(g => '<th title="' + esc(g[2]) + '">' + esc(g[1]) + '</th>').join('') + '</tr></thead><tbody>' + rows + '</tbody></table></div>' +
      '<div class="card-body"><p class="sub">Settings, Users, Checklist, device removal and assigning work stay with team leads and admins. Change a person\'s role on the Users page.</p></div></div>';
  }
  document.addEventListener('change', async e => {
    const tr = e.target.closest && e.target.closest('tr[data-acc]'); if (!tr || !e.target.dataset.grant) return;
    const grants = [...tr.querySelectorAll('[data-grant]:checked')].map(x => x.dataset.grant);
    try { await api('/api/users/' + tr.dataset.acc + '/access', { grants }); toast('Saved.'); } catch (x) { e.target.checked = !e.target.checked; toast(x.message, true); }
  });
  window.renderAccess = renderAccess;
  // ---------- Smart summary (2.23): today's situation in plain sentences, with buttons ----------
  async function renderSmart() {
    const box = startBox(); box.classList.add('smart-page');
    const me = window.ME || {}, lead = me.role !== 'Support', canDev = lead || (me.grants || []).includes('devices');
    const todayIst = new Intl.DateTimeFormat('en-CA', { timeZone: 'Asia/Kolkata' }).format(new Date());
    const [s, ov, pulse, pool, mine, team] = await Promise.all([api('/api/status'), api('/api/followup/overview'), api('/api/followup/pulse'), api('/api/followup/pool'), api('/api/followup/mine'),
      lead ? api('/api/followup/team').catch(() => null) : Promise.resolve(null)]);
    const n = v => (v || 0).toLocaleString('en-IN'), b = v => '<b>' + n(v) + '</b>', bad = t => '<span class="sm-bad">' + t + '</span>', good = t => '<span class="sm-good">' + t + '</span>', warn = t => '<span class="sm-warn">' + t + '</span>';
    const clock = v => v ? new Date(v).toLocaleTimeString('en-IN', { timeZone: 'Asia/Kolkata', hour: '2-digit', minute: '2-digit', hour12: false }) : '';
    const day = v => v ? new Date(v).toLocaleString('en-IN', { timeZone: 'Asia/Kolkata', day: '2-digit', month: 'short', hour: '2-digit', minute: '2-digit', hour12: false }) : '';
    const btn = (label, attrs) => '<button class="button secondary" type="button" ' + attrs + '>' + esc(label) + '</button>';
    const tile = (label, f) => canDev ? btn(label, 'data-action="tile" data-filter="' + f + '"') : '';
    const x = s.cross || {}, r = s.tnReport || {}, total = (s.counts || {}).devices || 0, bx = r.boxes || {};
    // 1. devices now
    const b1 = '<p>The app watches ' + b(total) + ' devices. ' + b(x.both) + ' are live on both servers. ' + b(x.apmOnly) + ' are live on APM only and ' + b(x.tnOnly) + ' on TN only. ' + bad(n(x.neither) + ' are not live on either.') + ' ' + n(x.unclear) + ' are not checked yet.' +
      (s.tnRotationMinutes ? ' TN reads each device about every ' + s.tnRotationMinutes + (s.tnRotationMinutes === 1 ? ' minute.' : ' minutes.') : '') + '</p><div class="sm-btns">' + tile('Show the ' + n(x.neither), 'neither') + tile('Show APM only', 'apm-only') + tile('Show TN only', 'tn-only') + '</div>';
    // 2. TN's inactive report
    const b2 = !r.has ? '<p>TN\'s inactive report has not been read yet. It is read at 9:00 and 21:00.</p>' :
      '<p>TN named ' + b(r.inactive) + ' devices as inactive when it refreshed at ' + esc(day(r.refreshedAt)) + (r.stale ? ' (that is over a day old)' : '') + '. ' + good(n(bx.both) + ' are live on both servers again today') + ', ' + n(bx.apmOnly) + ' are live on APM only, ' + n(bx.tnOnly) + ' on TN only, ' + bad(n(bx.neither) + ' are still not live anywhere') + ' and ' + n(bx.unclear) + ' are not checked yet. ' + b(r.notInReport) + ' more went quiet after the refresh.</p>' +
      '<p class="sub">Readings behind this: TN ' + (r.tnReadFrom ? esc(clock(r.tnReadFrom)) + ' to ' + esc(clock(r.tnReadTo)) : 'not yet') + ' · APM ' + (r.apmReadFrom ? esc(clock(r.apmReadFrom)) + ' to ' + esc(clock(r.apmReadTo)) : 'not yet') + ' IST.</p>' +
      '<div class="sm-btns">' + (lead && !s.remote ? btn('Re-check these devices', 'data-action="tn-report-recheck"') : '') + tile('Show the ' + n(r.notInReport) + ' that went quiet', 'rep-quiet') + '</div>';
    // 3. follow-up
    const overdue = team ? team.rows.reduce((a, t) => a + (t.overdue || 0), 0) : 0;
    const due = mine.filter(m => m.next && m.next <= todayIst).length;
    const b3 = lead ? '<p>The team holds ' + b(ov.totalHeld) + ' devices, ' + b(ov.totalInProgress) + ' with a follow-up open. ' + b(ov.closedToday) + ' were closed today and ' + good(n(ov.madeLive) + ' were made live') + '. ' + (overdue ? warn(n(overdue) + ' reminders are overdue') : 'No reminders are overdue') + ' and ' + b(ov.totalFree) + ' devices are free to take.</p><div class="sm-btns">' + btn('Open the Team page', 'data-view="team"') + btn('Open the Tracker', 'data-view="tracker"') + '</div>'
      : '<p>You hold ' + b(pulse.myOpen) + ' devices' + (due ? ', ' + warn(n(due) + ' of them have a follow-up date today or earlier') : '') + '. The team closed ' + b(ov.closedToday) + ' today and ' + good(n(ov.madeLive) + ' were made live') + '. ' + b(ov.totalFree) + ' devices are free to take.</p><div class="sm-btns">' + btn('Open My work', 'data-view="mywork"') + '</div>';
    // 4. today's work
    const best = pool.slice().sort((p, q) => q.free - p.free)[0];
    const acts = lead ? [ov.totalFree ? btn('Assign ' + n(ov.totalFree) + ' free devices', 'data-view="tracker"') : '', overdue ? btn('Review ' + n(overdue) + ' overdue reminders', 'data-view="team"') : '', r.has && r.notInReport ? tile('Check the ' + n(r.notInReport) + ' that went quiet', 'rep-quiet') : '']
      : [pulse.myOpen ? btn('Continue my ' + n(pulse.myOpen) + ' open devices', 'data-view="mywork"') : '', best && best.free ? btn('Take ' + Math.min(20, best.free) + ' from ' + best.code, 'data-view="mywork"') : ''];
    const b4 = acts.filter(Boolean).length ? '<div class="sm-btns">' + acts.join('') + '</div>' : '<p class="sub">Nothing needs doing right now.</p>';
    box.innerHTML = '<div class="page-head"><div><div class="eyebrow">TODAY</div><h1>Smart summary</h1><p class="sub">Updated ' + esc(clock(new Date())) + ' IST · refreshes every 30 seconds</p></div><div><button class="button secondary" type="button" id="sm-copy">Copy as text</button></div></div>' +
      '<div class="card"><div class="card-head"><h2>Devices right now</h2></div><div class="card-body" data-sm>' + b1 + '</div></div>' +
      '<div class="card"><div class="card-head"><h2>TN\'s inactive report</h2></div><div class="card-body" data-sm>' + b2 + '</div></div>' +
      '<div class="card"><div class="card-head"><h2>Follow-up</h2></div><div class="card-body" data-sm>' + b3 + '</div></div>' +
      '<div class="card sm-work"><div class="card-head"><h2>Today\'s work</h2></div><div class="card-body">' + b4 + '</div></div>';
    box.querySelector('#sm-copy').addEventListener('click', async e => {
      const text = 'Smart summary, ' + new Date().toLocaleString('en-IN', { timeZone: 'Asia/Kolkata', day: '2-digit', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit', hour12: false }) + ' IST\n\n' +
        [...box.querySelectorAll('.card')].filter(c => c.querySelector('[data-sm]')).map(c => c.querySelector('h2').textContent + '\n' + [...c.querySelectorAll('[data-sm] p')].map(p => p.textContent).join('\n')).join('\n\n');
      try { await navigator.clipboard.writeText(text); toast('Copied. Paste it into the meeting notes or WhatsApp.'); } catch { toast('Copy is blocked in this browser. Select the text and copy it.', true); }
    });
  }
  setInterval(() => { if (document.querySelector('.smart-page') && !document.hidden) renderSmart().catch(() => {}); }, 30000);
  window.renderSmart = renderSmart;
  window.renderUsers = renderUsers;
  // ---------- Overview ----------
  async function renderOverview() {
    const box = startBox(); const o = await api('/api/followup/overview');
    const tile = (n, label) => '<div class="fu-tile"><b>' + n + '</b><span>' + label + '</span></div>';
    const cards = o.categories.map(k => {
      const pct = k.devices ? Math.round(100 * k.held / k.devices) : 0;
      return '<button type="button" class="fu-cat cat-' + esc(k.code[0]) + '" data-fu="tracker-cat" data-cat="' + esc(k.code) + '"><span class="fu-cat-head"><span class="cat cat-' + esc(k.code[0]) + '">' + esc(k.code) + '</span><b>' + k.devices + '</b></span>' +
        '<span class="fu-cat-title">' + esc(k.title) + '</span><span class="fu-bar"><i data-w="' + pct + '"></i></span>' +
        '<span class="fu-cat-nums"><span><b>' + k.free + '</b> free</span><span><b>' + k.held + '</b> held</span><span><b>' + k.inProgress + '</b> in progress</span><span><b>' + k.madeLive + '</b> live today</span></span></button>';
    }).join('');
    const cust = g => { const l = (o.customer || []).filter(x => x.group === g); return l.length ? l.map(x => '<div class="fu-age"><span>' + esc(x.label) + '</span><b>' + x.devices + '</b></div>').join('') : '<p class="sub">No devices yet.</p>'; };
    const custCard = '<div class="card"><div class="card-head"><h2>Customer category: what the customer told us</h2></div><div class="card-body"><h3>C: Customer reasons</h3>' + cust('C') + '<h3>Z: Waiting / not yet diagnosed</h3>' + cust('Z') + '</div></div>';
    const max = Math.max(1, ...o.ages.map(a => a.count));
    const ages = o.ages.map(a => '<div class="fu-age"><span>' + esc(a.label) + '</span><span class="fu-bar"><i data-w="' + Math.round(100 * a.count / max) + '"></i></span><b>' + a.count + '</b></div>').join('');
    box.innerHTML = '<div class="page-head"><div><div class="eyebrow">FOLLOW-UP</div><h1>Follow-up overview</h1><p class="sub">Devices with an open category, and how far the team has got. Each device is counted once, under its main category, so a category here can be lower than on the Live monitor, where a device counts in every category it matches. Click a category to see its devices.</p></div></div>' +
      '<div class="fu-tiles">' + tile(o.totalDevices, 'Devices to follow up') + tile(o.totalFree, 'Free to take') + tile(o.totalHeld, 'Held by someone') + tile(o.totalInProgress, 'In progress') + tile(o.closedToday, 'Closed today') + tile(o.madeLive, 'Made live today') + '</div>' +
      '<div class="fu-cats">' + cards + '</div>' + custCard +
      '<div class="card"><div class="card-head"><h2>How long the category has been open</h2></div><div class="card-body">' + ages + '</div></div>';
    box.querySelectorAll('[data-w]').forEach(i => { i.style.width = i.dataset.w + '%'; });
  }

  // ---------- Tracker ----------
  const short = x => new Intl.DateTimeFormat('en-IN', { timeZone: 'Asia/Kolkata', day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' }).format(new Date(x));
  const tr = { category: '', owner: '', status: '', q: '', dealer: '', outcome: '', said: '', bucket: '', page: 1 };
  const trQuery = () => Object.entries(tr).filter(([k, v]) => v !== '' && k !== 'page').map(([k, v]) => k + '=' + encodeURIComponent(v)).join('&');
  const STATUS = { 'not taken': 'idle', taken: 'warn', 'in progress': 'ok', 'on hold': 'warn', watching: 'ok' };
  async function renderTracker() {
    const box = startBox();
    const [d, people, c] = await Promise.all([api('/api/followup/tracker?' + trQuery() + '&page=' + tr.page + '&size=50'), privileged() ? api('/api/followup/people') : [], load()]);
    const pages = Math.max(1, Math.ceil(d.total / d.pageSize));
    const rows = d.rows.map(r => '<tr class="click" data-fu="' + (r.ownerId ? 'show' : 'noop') + '" data-imei="' + esc(r.imei) + '"><td class="num">' + r.row + '</td><td>' + imeiCell(r.imei) + '</td><td>' + esc(r.vehicle) + '</td><td>' + esc(r.franchisee) + '</td><td>' + chip(r.category) + '</td><td>' +
      (privileged() ? '<select data-tr-assign="' + esc(r.imei) + '"><option value="">' + esc(r.owner || 'Nobody') + '</option>' + people.filter(p => p.id !== r.ownerId).map(p => '<option value="' + p.id + '">→ ' + esc(p.name) + '</option>').join('') + '</select>' : esc(r.owner || '—')) +
      '</td><td><span class="hpill ' + (STATUS[r.status] || 'idle') + '">' + esc(r.status) + '</span></td><td>' + esc(short(r.since)) + '</td><td>' + esc(r.customer || '') + '</td></tr>').join('');
    box.innerHTML = '<div class="page-head"><div><div class="eyebrow">FOLLOW-UP</div><h1>Tracker</h1><p class="sub">' + d.total + ' device' + (d.total === 1 ? '' : 's') + (privileged() ? '' : ' with you') + '. Click a row to open its follow-up.</p></div>' +
      (privileged() ? '<div><a class="button secondary" href="/api/followup/tracker.xlsx?' + trQuery() + '">Download sheet</a></div>' : '') + '</div>' +
      '<div class="card"><div class="card-body fu-filters"><input data-tr="q" placeholder="Search IMEI, vehicle or dealer" value="' + esc(tr.q) + '">' +
      '<select data-tr="category"><option value="">All categories</option>' + c.categories.map(k => '<option value="' + esc(k.code) + '"' + (tr.category === k.code ? ' selected' : '') + '>' + esc(k.code + ' · ' + k.title) + '</option>').join('') + '</select>' +
      (privileged() ? '<select data-tr="owner"><option value="">Anyone</option>' + people.map(p => '<option value="' + p.id + '"' + (String(tr.owner) === String(p.id) ? ' selected' : '') + '>' + esc(p.name) + '</option>').join('') + '</select>' : '') +
      '<select data-tr="status"><option value="">Any status</option>' + Object.keys(STATUS).map(s => '<option' + (tr.status === s ? ' selected' : '') + '>' + esc(s) + '</option>').join('') + '</select>' +
      '<input data-tr="dealer" placeholder="Dealer" value="' + esc(tr.dealer) + '">' +
      '<select data-tr="outcome"><option value="">Any call outcome</option>' + c.callOutcomes.map(k => '<option value="' + esc(k.code) + '"' + (tr.outcome === k.code ? ' selected' : '') + '>' + esc(k.code + ' · ' + k.title) + '</option>').join('') + '</select>' +
      '<select data-tr="said"><option value="">Any customer said</option>' + c.customerSaid.map(k => '<option value="' + esc(k.code) + '"' + (tr.said === k.code ? ' selected' : '') + '>' + esc(k.code + ' · ' + k.title) + '</option>').join('') + '</select></div>' +
      '<div class="card-body fu-chips">' + [['', 'All'], ['Call Follow-Up (Customer / Dealer)', 'Customer calls'], ['SMS Commands', 'SMS & logs'], ['Firmware Command (FOTA)', 'FOTA'], ['Field Service / RMA', 'Field'], ['Escalate to Technical Solutions Head', 'Escalation'], ['Letter to Person', 'Letter']].map(([v, l]) => '<button class="button ' + (tr.bucket === v ? '' : 'secondary ') + 'small" data-fu="tr-bucket" data-v="' + esc(v) + '">' + l + '</button>').join(' ') + '</div>' +
      '<div class="table-wrap"><table class="compact"><thead><tr><th title="Place in the category list, oldest first. Use it for Assign by rows.">Row</th><th>IMEI</th><th>Vehicle</th><th>Dealer</th><th>Category</th><th>Held by</th><th>Status</th><th>Category since</th><th>Customer said</th></tr></thead><tbody>' +
      (rows || '<tr><td colspan="8" class="sub">No devices match.</td></tr>') + '</tbody></table></div>' +
      '<div class="fu-pager"><button class="button secondary" data-fu="tr-page" data-d="-1"' + (tr.page <= 1 ? ' disabled' : '') + '>Previous</button><span class="sub">Page ' + d.page + ' of ' + pages + '</span><button class="button secondary" data-fu="tr-page" data-d="1"' + (tr.page >= pages ? ' disabled' : '') + '>Next</button></div></div>';
  }
  document.addEventListener('change', async e => {
    const t = e.target; if (!t.dataset) return;
    if (t.dataset.tr !== undefined) { tr[t.dataset.tr] = t.value; tr.page = 1; renderTracker(); }
    else if (t.dataset.trAssign) {
      if (!t.value) return;
      try { await api('/api/followup/assign-device', { imei: t.dataset.trAssign, assigneeId: +t.value }); toast('Handed to the new holder.'); } catch (x) { toast(x.message, true); }
      renderTracker();
    }
  });

  window.renderDealers = renderDealers;
  window.renderGuide = renderGuide;
  window.renderOverview = renderOverview;
  window.renderTracker = renderTracker;
  // ---------- Follow-up report (own for Support; everyone, or one person, for Lead and Admin) ----------
  const rq = { from: '', to: '', person: '' };
  async function renderFuReport() {
    const box = startBox();
    const qs = Object.entries(rq).filter(([, v]) => v).map(([k, v]) => k + '=' + encodeURIComponent(v)).join('&');
    const [r, people] = await Promise.all([api('/api/followup/my-report?' + qs), privileged() ? api('/api/followup/people') : Promise.resolve([])]);
    const tbl = (h, rows) => '<div class="table-wrap"><table class="compact"><thead><tr>' + h.map(x => '<th>' + x + '</th>').join('') + '</tr></thead><tbody>' + (rows || '<tr><td colspan="' + h.length + '" class="sub">Nothing in this window.</td></tr>') + '</tbody></table></div>';
    const kpi = (n, l) => '<div class="kpi"><strong>' + n + '</strong><span>' + l + '</span></div>';
    box.innerHTML = '<div class="page-head"><div><div class="eyebrow">FOLLOW-UP</div><h1>Follow-up report</h1><p class="sub">' + (privileged() ? 'Everyone, or pick one person.' : 'Your own follow-up work.') + ' Default: today.</p></div></div>' +
      '<div class="card"><div class="card-body fu-filters"><a class="button secondary" href="/api/followup/my-report.xlsx?' + qs + '" download>Download Excel</a> <label class="sub">From <input type="date" data-rq="from" value="' + esc(rq.from || r.from) + '"></label><label class="sub">To <input type="date" data-rq="to" value="' + esc(rq.to || r.to) + '"></label>' +
      (privileged() ? '<select data-rq="person"><option value="">Everyone</option>' + people.map(p => '<option value="' + p.id + '"' + (String(rq.person) === String(p.id) ? ' selected' : '') + '>' + esc(p.name) + '</option>').join('') + '</select>' : '') + '</div></div>' +
      '<div class="kpis kpis3">' + kpi(r.notes, 'notes written') + kpi(r.devices, 'devices followed up') + kpi(r.closed, 'closed') + '</div>' +
      '<div class="fu-grid"><div class="card"><div class="card-head"><h2>By day</h2></div>' + tbl(['Day', 'Notes', 'Devices'], r.byDay.map(x => '<tr><td>' + esc(x.day) + '</td><td>' + x.notes + '</td><td>' + x.devices + '</td></tr>').join('')) + '</div>' +
      '<div class="card"><div class="card-head"><h2>By category</h2></div>' + tbl(['Category', 'Notes', 'Devices'], r.byCategory.map(x => '<tr><td>' + chip(x.category) + '</td><td>' + x.notes + '</td><td>' + x.devices + '</td></tr>').join('')) + '</div></div>' +
      '<div class="card"><div class="card-head"><h2>Call outcomes</h2></div>' + tbl(['Outcome', 'Notes'], r.byOutcome.map(x => '<tr><td>' + esc(x.code === 'none' ? 'No call recorded' : x.code) + '</td><td>' + x.count + '</td></tr>').join('')) + '</div>' +
      (privileged() ? '<div class="card"><div class="card-head"><h2>By person</h2></div>' + tbl(['Person', 'Notes', 'Devices'], r.people.map(x => '<tr><td>' + esc(x.name) + '</td><td>' + x.notes + '</td><td>' + x.devices + '</td></tr>').join('')) + '</div>' : '');
  }
  document.addEventListener('change', e => { const t = e.target; if (t.dataset && t.dataset.rq !== undefined) { rq[t.dataset.rq] = t.value; renderFuReport(); } });
  window.renderFuReport = renderFuReport;

  // ---------- Send command (single device block and the bulk page) ----------
  const SENDNOTE = 'The device must be online on APM Connect, or the command is not sent.';
  // Everyone: type any command (spaces are fine). Each text is saved as its own command, so the usual checks, log and bulk send apply.
  const isAdmin = () => window.ME && window.ME.role === 'Admin';
  const isLead = () => window.ME && (window.ME.role === 'Admin' || window.ME.role === 'Lead');
  const CUSTOM_OPT = '<option value="custom">Custom command…</option>';
  const customBox = list => '<label class="wide"' + (list.length ? ' hidden' : '') + ' data-custom-box>Command text <input name="custom" maxlength="160" placeholder="e.g. GETVSTATUS or SET SLEEP 30,90" autocomplete="off"></label> ';
  async function commandId(f) {
    if (f.cmd.value !== 'custom') return +f.cmd.value;
    const text = f.custom.value.trim(); if (!text) throw Error('Type the command first.');
    return (await api('/api/followup/commands/custom', { text })).id;
  }
  // Firmware: show the file (and the SIM make when that picks it) this device would get, before anything is sent. '' for other commands.
  const planLine = r => !r.applies ? '' : r.error ? 'Firmware file: ' + r.error : 'Firmware file ' + r.file + (r.make ? ' (SIM make ' + r.make + ')' : '');
  const fileFor = async (imei, id) => id === 'custom' ? '' : planLine(await api('/api/followup/command/plan/' + imei + '/' + id));
  async function showPlan(f) {
    const out = $('cmd-one-plan'); f.dataset.plan = ''; if (!out) return; out.textContent = '';
    if (f.cmd.value === 'custom') return;
    try {
      const r = await api('/api/followup/command/plan/' + f.dataset.imei + '/' + f.cmd.value);
      if (!r.applies) return;
      out.textContent = f.dataset.plan = planLine(r);
    } catch (x) { /* the send itself repeats every check */ }
  }
  document.addEventListener('change', e => { const s = e.target; if (s.name !== 'cmd' || !s.form) return; const b = s.form.querySelector('[data-custom-box]'); if (b) b.hidden = s.value !== 'custom'; if (s.form.id === 'cmd-one') showPlan(s.form); });
  const restartWarning = (f, label) => /^setvreset$/i.test((f.cmd.value === 'custom' ? label : f.cmd.options[f.cmd.selectedIndex].dataset.restart ? 'SETVRESET' : '') || '') ? 'This RESTARTS the device.\n\n' : '';
  async function commandBlock(imei) {
    let list; try { list = await api('/api/followup/commands'); } catch (x) { return ''; }
    return '<div class="card"><div class="card-head"><h2>Send command</h2></div><div class="card-body">' + (
      '<form id="cmd-one" class="inline-form" data-imei="' + esc(imei) + '"><label>Command <select name="cmd">' + list.map(c => '<option value="' + c.id + '"' + (c.restart ? ' data-restart="1"' : '') + '>' + esc(c.label) + '</option>').join('') + CUSTOM_OPT + '</select></label> ' + customBox(list) + '<button class="button" type="submit">Send</button> ' + '<button class="button secondary" type="button" data-sms>Send by SMS (phone)</button> <label>SIM <select name="sim"><option value="">The one the device is on</option></select></label> ' + '<span class="sub">' + SENDNOTE + '</span></form><p id="cmd-one-plan" class="sub"></p><p id="cmd-one-out" class="sub"></p>') + '</div></div>';
  }
  document.addEventListener('submit', async e => {
    if (e.target.id !== 'cmd-one') return;
    e.preventDefault(); const f = e.target, out = $('cmd-one-out'), label = f.cmd.value === 'custom' ? f.custom.value.trim() : f.cmd.options[f.cmd.selectedIndex].text;
    if (f.cmd.value === 'custom' && !label) { out.textContent = 'Type the command first.'; return; }
    const plan = await fileFor(f.dataset.imei, f.cmd.value).catch(() => f.dataset.plan || '');
    if (!confirm('Send "' + label + '" to ' + f.dataset.imei + '?\n\n' + restartWarning(f, label) + (plan ? plan + '\n\n' : '') + 'The device must be online on APM Connect.')) return;
    f.querySelector('button').disabled = true; out.textContent = 'Sending…';
    try { const r = await api('/api/followup/command/send', { imei: f.dataset.imei, commandId: await commandId(f) }); out.textContent = (r.sent ? 'Sent. ' : '') + (r.message || (r.sent ? '' : 'Not sent.')); if (r.sent) refreshDevice(f.dataset.imei); }
    catch (x) { out.textContent = x.message; } finally { f.querySelector('button').disabled = false; }
  });

  // Send by SMS: the phone app picks the job up within a minute, sends it from its SIM and brings the answer back. This shows the state until it is final.
  // Every SMS command for the device with its state and the reason when it failed, so nothing is hidden.
  const smsHistory = async (imei, out, head) => {
    out.style.whiteSpace = 'pre-line';
    try {
      const rows = (await api('/api/followup/command/sms/' + imei)).slice(0, 5);
      out.textContent = head + (rows.length ? '\n\nRecent SMS commands:\n' + rows.map(r => when(r.at) + '  ' + r.label + '  ' + r.state.toUpperCase() + (r.reply ? ': ' + r.reply : '')).join('\n') : '');
    } catch (x) { out.textContent = head; }
  };
  let smsRun = 0;
  document.addEventListener('click', async e => {
    const b = e.target.closest('[data-sms]'); if (!b) return;
    const f = b.form, out = $('cmd-one-out'), label = f.cmd.value === 'custom' ? f.custom.value.trim() : f.cmd.options[f.cmd.selectedIndex].text;
    if (f.cmd.value === 'custom' && !label) { out.textContent = 'Type the command first.'; return; }
    const run = ++smsRun; b.disabled = true; out.textContent = 'Reading the device SIMs…';
    try {
      // The device only answers on the SIM it is latched on: fill the list (numbers never come here) and say which one will be used.
      const sims = await api('/api/followup/command/sms/' + f.dataset.imei + '/sims'), keep = f.sim.value;
      f.sim.innerHTML = '<option value="">The one the device is on</option>' + sims.map(x => '<option value="' + x.slot + '">SIM ' + x.slot + ' ' + esc(x.operator) + (x.current ? ' (on now)' : '') + '</option>').join('');
      f.sim.value = keep && sims.some(x => String(x.slot) === keep) ? keep : '';
      const on = sims.find(x => x.current), to = f.sim.value ? 'SIM ' + f.sim.value : on ? 'the ' + on.operator + ' SIM (the device is on it now)' : 'the SIM the device is on';
      const plan = await fileFor(f.dataset.imei, f.cmd.value);
      if (!confirm('Send "' + label + '" to ' + f.dataset.imei + ' by SMS on ' + to + ', from ' + await fromWhich() + '?\n\n' + restartWarning(f, label) + (plan ? plan + '\n\n' : '') + 'The phone must be on and online. If it has not sent it within 10 minutes it is dropped.')) { out.textContent = ''; return; }
      out.textContent = 'Queued…';
      const { id } = await api('/api/followup/command/sms', { imei: f.dataset.imei, commandId: await commandId(f), slot: f.sim.value ? Number(f.sim.value) : null });
      // The device's answer arrives after "sent", sometimes minutes later: keep checking for 10 minutes, or until another command is sent.
      for (let i = 0; i < 130 && f.isConnected && run === smsRun; i++) {
        await new Promise(r => setTimeout(r, 5000));
        const row = (await api('/api/followup/command/sms/' + f.dataset.imei)).find(x => x.id === id); if (!row || run !== smsRun) return;
        if (row.state === 'queued') out.textContent = 'Waiting for the phone… (the phone checks every 15 s)';
        else if (row.state === 'handed') out.textContent = 'The phone is sending it…';
        else if (row.state === 'expired') return await smsHistory(f.dataset.imei, out, 'Not sent: the phone did not pick it up in 10 minutes. Check the phone app status.');
        else if (row.state === 'failed') return await smsHistory(f.dataset.imei, out, 'SMS failed. ' + (row.reply || ''));
        else {
          b.disabled = false; // sent: another command may go while this one waits for its answer
          await smsHistory(f.dataset.imei, out, 'Sent by SMS. ' + (row.reply ? 'The device answered: ' + row.reply : 'Waiting for the device’s answer…'));
          if (row.reply) return refreshDevice(f.dataset.imei); // the answer may carry a version
        }
      }
      if (run === smsRun && f.isConnected) await smsHistory(f.dataset.imei, out, 'Sent by SMS. No answer from the device in 10 minutes.');
    } catch (x) {
      out.textContent = 'Error: ' + x.message;
      if (/already waiting/.test(x.message)) out.insertAdjacentHTML('beforeend', ' <button type="button" class="ghost" data-sms-cancel="' + esc(f.dataset.imei) + '">Cancel the waiting SMS</button>');
    } finally { b.disabled = false; }
  });
  document.addEventListener('click', async e => {
    const b = e.target.closest('[data-sms-cancel]'); if (!b) return;
    b.disabled = true;
    try { await api('/api/followup/command/sms/' + b.dataset.smsCancel + '/cancel', {}); b.parentElement.textContent = 'The waiting SMS was cancelled. You can send again.'; }
    catch (x) { b.parentElement.textContent = 'Error: ' + x.message; }
  });

  // "My phone": every user pairs their own Android phone (code or QR, also through the remote website) and their SMS commands leave only from it.
  window.drawQr = function (link, out) {
    if (!(link && window.qrcode)) return;
    const q = qrcode(0, 'M'); q.addData(link); q.make();
    const n = q.getModuleCount(), px = 5, cv = document.createElement('canvas'); cv.width = cv.height = (n + 8) * px;
    const g = cv.getContext('2d'); g.fillStyle = '#fff'; g.fillRect(0, 0, cv.width, cv.height); g.fillStyle = '#000';
    for (let y = 0; y < n; y++) for (let x = 0; x < n; x++) if (q.isDark(y, x)) g.fillRect((x + 4) * px, (y + 4) * px, px, px);
    out.append(document.createElement('br'), cv);
  };
  // Live: "Connected" means the phone asked the PC within the last minute. The pill, the lines and the top bar badge update on their own every 10 s.
  const phonePill = p => p ? '<span class="hpill ' + (p.connected ? 'ok">Connected' : 'bad">Not connected') + '</span>' : '<span class="hpill warn">Not paired</span>';
  const phoneLine = p => esc(p.name) + ' <span class="sub">paired ' + esc(new Date(p.pairedAt).toLocaleString()) + (p.lastSeen ? ', last seen ' + esc(new Date(p.lastSeen).toLocaleString()) : ', not seen yet') + '</span>';
  // Which phone an SMS leaves from, as the server decides it: your own while connected, else the team phone.
  const sendingPhone = list => { const mine = list.find(p => p.mine); return mine && mine.connected ? mine : list.find(p => p.team) || mine; };
  const fromWhich = async () => { const p = sendingPhone(await api('/api/followup/phone')); return !p || p.mine ? 'your phone' : 'the team phone (' + p.owner + ')'; };
  const phoneStatus = list => {
    const mine = list.find(p => p.mine), others = list.filter(p => !p.mine), team = list.find(p => p.team && !p.mine);
    return (team ? '<p><b>Team phone:</b> ' + phonePill(team) + ' ' + esc(team.owner) + '. Your SMS commands go through it unless your own phone is connected.</p>' : '') +
      (mine && privileged() ? '<label class="check"><input type="checkbox" data-team-phone' + (mine.team ? ' checked' : '') + '> Use my phone for the whole team</label>' : '') +
      (mine ? '<p>' + phoneLine(mine) + '</p>' + (mine.connected ? '' : '<p class="sub">Open the APM IA Phone app and check it says Connected.</p>') : team ? '<p class="sub">You do not need to pair a phone of your own.</p>' : '<p class="sub">Commands you send by SMS leave from your own phone and SIM. Install the APM IA Phone app on it, then press Pair my phone and scan the code.</p>') +
      (others.length && privileged() ? '<details class="fold"><summary>Other phones (' + others.filter(p => p.connected).length + ' of ' + others.length + ' connected)</summary><ul class="plain">' + others.map(p => '<li>' + phonePill(p) + ' <b>' + esc(p.owner) + '</b> ' + phoneLine(p) + '</li>').join('') + '</ul></details>' : '');
  };
  // compact (My work): one line while the phone is connected, open while it is not paired or not connected. The badge can ask for it open.
  let openPhone = false;
  async function myPhoneCard(compact) {
    let list = []; try { list = await api('/api/followup/phone'); } catch (x) { return ''; }
    const p = list.find(x => x.mine), on = !!(sendingPhone(list) || {}).connected, open = !compact || !on || openPhone; openPhone = false;
    return '<details class="card" id="my-phone" data-id="' + (p ? p.id : '') + '" data-on="' + on + '" data-compact="' + (compact ? '1' : '') + '"' + (open ? ' open' : '') + '><summary class="card-head"><h2>My phone</h2><span id="my-phone-pill">' + phonePill(p) + '</span></summary><div class="card-body"><div id="my-phone-status">' + phoneStatus(list) + '</div>' +
      '<div class="actions"><button class="button" data-myphone="code">' + (p ? 'Pair a different phone' : 'Pair my phone') + '</button>' + (p ? '<button class="button secondary" data-myphone="remove" data-id="' + p.id + '">Remove</button>' : '') + '</div><div id="my-phone-out" class="sub"></div></div></details>';
  }
  async function phoneTick() {
    if (document.hidden) return;
    try {
      const list = await api('/api/followup/phone'), mine = list.find(p => p.mine), card = $('my-phone'), via = sendingPhone(list), on = !!(via && via.connected), team = via && !via.mine;
      let b = document.getElementById('phone-badge');
      if (!b) {
        b = document.createElement('button'); b.id = 'phone-badge'; b.title = 'My phone';
        b.addEventListener('click', () => { openPhone = true; setView('mywork'); });
        const bell = document.getElementById('alert-badge'); if (bell) bell.after(b); else document.querySelector('.topbar')?.prepend(b); // the bell, added later, goes in front
      }
      b.className = 'hpill ' + (on ? 'ok' : via ? 'bad' : 'idle'); b.textContent = team ? (on ? '📱 Team phone connected' : '📱 Team phone not connected') : on ? '📱 Phone connected' : mine ? '📱 Phone not connected' : '📱 Phone not paired';
      if (!card) return;
      if (card.dataset.id !== String(mine ? mine.id : '')) { card.outerHTML = await myPhoneCard(!!card.dataset.compact); return; } // newly paired or removed: new buttons
      $('my-phone-pill').innerHTML = phonePill(mine); const open = card.querySelector('details')?.open;
      $('my-phone-status').innerHTML = phoneStatus(list); if (open) card.querySelector('details').open = true;
      if (card.dataset.compact && card.dataset.on !== String(on)) card.open = !on; // folds away on connecting, opens again when the phone drops
      card.dataset.on = String(on);
    } catch (x) { /* signed out or offline: the next tick tries again */ }
  }
  document.addEventListener('change', async e => {
    const t = e.target.closest('[data-team-phone]'); if (!t) return;
    if (t.checked && !confirm('Share your phone with the whole team? Their SMS commands, firmware included, will be sent from your SIM and shown in your phone app.')) { t.checked = false; return; }
    try { await api('/api/followup/phone/team', { on: t.checked }); toast(t.checked ? 'Your phone is now the team phone.' : 'Your phone is no longer shared.'); }
    catch (x) { t.checked = !t.checked; toast(x.message, true); }
  });
  setTimeout(phoneTick, 1500); setInterval(phoneTick, 10000);
  document.addEventListener('click', async e => {
    const b = e.target.closest('[data-myphone]'); if (!b) return;
    try {
      if (b.dataset.myphone === 'code') {
        const res = await api('/api/followup/phone/code', {}), out = $('my-phone-out');
        out.textContent = (res.link ? 'In the phone app press Scan and point it at this code. ' : 'Type the code into the phone app. ') + 'Code ' + res.code + ' works once, for ' + res.minutes + ' minutes. The app connects by itself after pairing.';
        window.drawQr(res.link, out);
      } else if (confirm('Remove your phone? It stops working at once.')) { await api('/api/followup/phone/' + b.dataset.id + '/remove', {}); toast('Phone removed.'); const c = $('my-phone'); if (c) c.outerHTML = await myPhoneCard(!!c.dataset.compact); }
    } catch (x) { toast(x.message, true); }
  });
  let cmdBatch = null, cmdTimer = 0;
  async function renderSendCommand() {
    const box = startBox(); let list = [];
    try { list = await api('/api/followup/commands'); } catch (x) { box.innerHTML = '<p>' + esc(x.message) + '</p>'; return; }
    const mine = await api('/api/followup/mine'), phoneCard = await myPhoneCard();
    box.innerHTML = '<div class="page-head"><div><div class="eyebrow">FOLLOW-UP</div><h1>Send command</h1><p class="sub">' + SENDNOTE + ' Devices are sent one at a time.</p></div></div>' + phoneCard + ('<div class="card"><div class="card-body"><form id="cmd-bulk" class="grid-form"><label>Command <select name="cmd">' + list.map(c => '<option value="' + c.id + '">' + esc(c.label) + '</option>').join('') + CUSTOM_OPT + '</select></label>' + customBox(list) +
      '<label class="wide">IMEIs <textarea name="text" rows="5" placeholder="Paste IMEIs, one per line or separated by commas"></textarea></label>' +
      '<label>Or upload a .txt / .csv <input type="file" name="file" accept=".txt,.csv"></label>' +
      (mine.length ? '<fieldset class="wide pick"><legend>Or tick devices from My work (' + mine.length + ')</legend><div class="pick-grid">' + mine.map(m => '<label class="check"><input type="checkbox" name="pick" value="' + esc(m.imei) + '"> ' + esc(m.imei) + '</label>').join('') + '</div></fieldset>' : '') +
      '<button class="button" type="submit">Check the list</button> <button class="button secondary" type="button" data-bulk-sms>Send all by SMS (phone)</button></form><p class="sub">By SMS the devices do not need to be online. The phone sends one SMS every 5 seconds, so 50 devices take about 4 minutes.</p></div></div><div id="cmd-preview"></div><div id="cmd-progress"></div><div id="sms-progress"></div>');
    const f = $('cmd-bulk'); if (!f) return;
    f.file.addEventListener('change', async () => { const t = await f.file.files[0]?.text(); if (t) f.text.value = (f.text.value ? f.text.value + '\n' : '') + t; });
    f.addEventListener('submit', async e => {
      e.preventDefault();
      const picks = [...f.querySelectorAll('input[name=pick]:checked')].map(x => x.value);
      const text = (f.text.value + '\n' + picks.join('\n')).trim();
      if (!text) { toast('Paste, upload or tick some IMEIs first.', true); return; }
      try {
        const body = { commandId: await commandId(f), text };
        const p = await api('/api/followup/command/preview', body);
        const will = p.rows.filter(r => r.willSend).length;
        const files = {}; for (const r of p.rows.filter(r => r.willSend)) files[r.imei] = await fileFor(r.imei, body.commandId);
        const fw = Object.values(files).some(x => x);
        $('cmd-preview').innerHTML = '<div class="card"><div class="card-head"><h2>Check: ' + will + ' of ' + p.rows.length + ' will be sent</h2></div><div class="card-body">' + (p.bad.length ? '<p class="sub">Not an IMEI, left out: ' + esc(p.bad.join(', ')) + '</p>' : '') +
          '<div class="table-wrap"><table class="compact"><thead><tr><th>IMEI</th><th>Result</th>' + (fw ? '<th>File to be sent</th>' : '') + '</tr></thead><tbody>' + p.rows.map(r => '<tr><td>' + imeiCell(r.imei) + '</td><td>' + (r.willSend ? '<span class="hpill ok">Will send</span>' : '<span class="hpill warn">' + esc(r.reason) + '</span>') + '</td>' + (fw ? '<td>' + esc(files[r.imei] || '') + '</td>' : '') + '</tr>').join('') + '</tbody></table></div>' +
          (will ? '<form id="cmd-go" class="inline-form"><label>Type <b>SEND ' + will + '</b> to start <input name="confirm" autocomplete="off" required></label> <button class="button" type="submit">Start</button></form>' : '') + '</div></div>';
        const go = $('cmd-go');
        if (go) go.addEventListener('submit', async ev => {
          ev.preventDefault();
          if (go.confirm.value.trim() !== 'SEND ' + will) { toast('Type exactly SEND ' + will + '.', true); return; }
          try { cmdBatch = await api('/api/followup/command/batch', { ...body, confirmCount: will }); go.querySelector('button').disabled = true; trackBatch(); } catch (x) { toast(x.message, true); }
        });
      } catch (x) { toast(x.message, true); }
    });
  }
  // Bulk by SMS: one job per device (each on the SIM its device is on); the table follows every device until it has its answer.
  const SMSLABEL = { queued: 'Waiting for the phone', handed: 'Sending', sent: 'Sent', failed: 'Failed', expired: 'Not picked up in 10 minutes' };
  document.addEventListener('click', async e => {
    const b = e.target.closest('[data-bulk-sms]'); if (!b) return;
    const f = b.form, out = $('sms-progress'); if (!f || !out) return;
    const picks = [...f.querySelectorAll('input[name=pick]:checked')].map(x => x.value);
    const text = (f.text.value + '\n' + picks.join('\n')).trim();
    const n = new Set(text.split(/[^0-9]+/).filter(x => /^\d{15}$/.test(x))).size;
    if (!n) { toast('Paste, upload or tick some IMEIs first.', true); return; }
    if (n > 50) { toast('At most 50 devices by SMS in one go (' + n + ' chosen).', true); return; }
    let files = '';
    try { const lines = []; for (const i of new Set(text.split(/[^0-9]+/).filter(x => /^\d{15}$/.test(x)))) { const l = await fileFor(i, f.cmd.value); if (l) lines.push(i + ': ' + l); } files = lines.join('\n'); }
    catch (x) { toast(x.message, true); return; }
    if (!confirm('Send this command by SMS to ' + n + ' devices from ' + await fromWhich() + '?\n\n' + (files ? files + '\n\n' : '') + 'One SMS every 5 seconds, about ' + Math.ceil(n * 5 / 60) + ' minutes. Each device gets it on the SIM it is on.')) return;
    b.disabled = true;
    try {
      const res = await api('/api/followup/command/sms/batch', { commandId: await commandId(f), text, confirmCount: n });
      const bad = res.items.filter(x => !x.jobId);
      for (let i = 0; i < 200 && out.isConnected; i++) {
        const rows = await api('/api/followup/command/sms/batch/' + res.id);
        const open = rows.filter(r => r.state === 'queued' || r.state === 'handed' || (r.state === 'sent' && !r.reply)).length;
        out.innerHTML = '<div class="card"><div class="card-head"><h2>SMS batch: ' + (rows.length - rows.filter(r => r.state === 'queued' || r.state === 'handed').length) + ' of ' + rows.length + ' sent' + (bad.length ? ' · ' + bad.length + ' not queued' : '') + '</h2></div><div class="card-body"><div class="table-wrap"><table class="compact"><thead><tr><th>IMEI</th><th>State</th><th>Answer from the device</th></tr></thead><tbody>' +
          bad.map(x => '<tr><td>' + imeiCell(x.imei) + '</td><td><span class="hpill warn">Not queued</span></td><td>' + esc(x.error) + '</td></tr>').join('') +
          rows.map(r => '<tr><td>' + imeiCell(r.imei) + '</td><td><span class="hpill ' + (r.state === 'failed' || r.state === 'expired' ? 'bad' : r.state === 'sent' ? 'ok' : 'idle') + '">' + esc(SMSLABEL[r.state] || r.state) + '</span></td><td>' + esc(r.reply || (r.state === 'sent' ? 'no answer yet' : '')) + '</td></tr>').join('') + '</tbody></table></div></div></div>';
        if (!open) break;
        await new Promise(r => setTimeout(r, 3000));
      }
    } catch (x) { toast(x.message, true); } finally { b.disabled = false; }
  });
  function drawBatch() {
    const b = cmdBatch, box = $('cmd-progress'); if (!b || !box) return;
    box.innerHTML = '<div class="card"><div class="card-head"><h2>Progress: ' + esc(b.state) + ' · ' + b.sent + ' sent · ' + b.skipped + ' not sent</h2>' + (b.state === 'running' ? '<button class="button danger" data-cmd-stop="' + b.id + '">Stop</button>' : '') + '</div><div class="card-body"><div class="table-wrap"><table class="compact"><thead><tr><th>IMEI</th><th>State</th><th>Message</th></tr></thead><tbody>' +
      b.rows.map(r => '<tr><td>' + imeiCell(r.imei) + '</td><td>' + esc(r.state) + '</td><td>' + esc(r.message || '') + '</td></tr>').join('') + '</tbody></table></div></div></div>';
  }
  function trackBatch() {
    clearInterval(cmdTimer); drawBatch();
    cmdTimer = setInterval(async () => {
      if (!$('cmd-progress')) { clearInterval(cmdTimer); return; }
      try { cmdBatch = await api('/api/followup/command/batch/' + cmdBatch.id); drawBatch(); if (cmdBatch.state !== 'running') clearInterval(cmdTimer); } catch { clearInterval(cmdTimer); }
    }, 2000);
  }
  document.addEventListener('click', async e => {
    const s = e.target.closest('[data-cmd-stop]'); if (!s) return;
    try { cmdBatch = await api('/api/followup/command/batch/' + s.dataset.cmdStop + '/stop', {}); drawBatch(); } catch (x) { toast(x.message, true); }
  });
  // ---------- Firmware update (lead and admin): bulk FOTA / MOTA ----------
  const FWSTATE = { waiting: ['Waiting', 'idle'], running: ['Running', 'idle'], updated: ['Updated', 'ok'], failed: ['Failed', 'bad'], unconfirmed: ['Not confirmed', 'warn'], review: ['Needs review', 'warn'], current: ['Already updated', 'ok'], skipped: ['Skipped', 'idle'] };
  const FWCURRENT = 'Already on the target version.'; // nothing to send: shown as its own group, not as skipped
  const FWRETRY = ['failed', 'unconfirmed', 'review', 'skipped'], FWNOTDONE = ['failed', 'unconfirmed', 'review'];
  const fw = { type: 'all', make: '', parts: 'BOTH', channel: 'sms', text: '', older: null, olderFile: '', check: null, run: null, filter: 'all', picked: new Set(), drawn: '', timer: 0, past: false };
  const fwReq = extra => ({ type: fw.type, make: fw.make, parts: fw.parts, channel: fw.channel, text: fw.text, older: !!fw.older, olderFile: fw.olderFile, ...extra });
  const fwVer = file => (String(file || '').match(/\d+(\.\d+)+/) || ['the older file'])[0];
  const fwSeg = (name, legend, options) => '<fieldset class="seg"><legend>' + legend + '</legend>' + options.map(([v, t]) => '<label><input type="radio" name="' + name + '" value="' + v + '"' + (fw[name] === v ? ' checked' : '') + '><span>' + t + '</span></label>').join('') + '</fieldset>';
  const fwVersions = (g, ga, m, ma) => [g || ga ? 'GSM ' + (g || '?') + (ga && ga !== g ? ' → ' + ga : '') : '', m || ma ? 'MCU ' + (m || '?') + (ma && ma !== m ? ' → ' + ma : '') : ''].filter(Boolean).map(esc).join('<br>') || '—';

  // xlsx-start
  // An .xlsx is a zip of XML. It is read here in the browser, so the server and the relay need no new route.
  // Gives the column of the first sheet that holds the most IMEIs, one cell per line; '' when no column has one.
  async function xlsxImeis(data) {
    const view = new DataView(data.buffer, data.byteOffset, data.byteLength), parts = {};
    let end = data.length - 22;
    while (end >= 0 && view.getUint32(end, true) !== 0x06054b50) end--;
    if (end < 0) throw new Error('not a zip');
    for (let i = 0, at = view.getUint32(end + 16, true); i < view.getUint16(end + 10, true); i++) {
      const name = new TextDecoder().decode(data.subarray(at + 46, at + 46 + view.getUint16(at + 28, true))), local = view.getUint32(at + 42, true);
      const start = local + 30 + view.getUint16(local + 26, true) + view.getUint16(local + 28, true);
      parts[name] = { method: view.getUint16(at + 10, true), bytes: data.subarray(start, start + view.getUint32(at + 20, true)) };
      at += 46 + view.getUint16(at + 28, true) + view.getUint16(at + 30, true) + view.getUint16(at + 32, true);
    }
    const xml = async name => {
      const p = parts[name]; if (!p) return null;
      const body = p.method === 8 ? new Blob([p.bytes]).stream().pipeThrough(new DecompressionStream('deflate-raw')) : new Blob([p.bytes]);
      return new DOMParser().parseFromString(await new Response(body).text(), 'application/xml');
    };
    const all = (node, tag) => node ? [...node.getElementsByTagNameNS('*', tag)] : [];
    const first = all(await xml('xl/workbook.xml'), 'sheet')[0].getAttributeNS('http://schemas.openxmlformats.org/officeDocument/2006/relationships', 'id');
    const target = all(await xml('xl/_rels/workbook.xml.rels'), 'Relationship').find(r => r.getAttribute('Id') === first).getAttribute('Target');
    const shared = all(await xml('xl/sharedStrings.xml'), 'si').map(si => all(si, 't').map(t => t.textContent).join(''));
    const columns = {};
    for (const c of all(await xml(target.startsWith('/') ? target.slice(1) : 'xl/' + target), 'c')) {
      const type = c.getAttribute('t'), raw = all(c, type === 'inlineStr' ? 't' : 'v')[0]?.textContent ?? '';
      // A number cell may be stored as 8.6E+14: 15 digits are still exact.
      const value = (type === 's' ? shared[+raw] : (!type || type === 'n') && raw && Number.isInteger(+raw) ? String(+raw) : raw).trim();
      if (value) (columns[(c.getAttribute('r') || '').replace(/\d+$/, '')] ??= []).push(value);
    }
    const count = list => list.filter(v => /^\d{15}$/.test(v)).length;
    const best = Object.values(columns).sort((a, b) => count(b) - count(a))[0];
    if (!best || !count(best)) return '';
    return (/^imei/i.test(best[0]) ? best.slice(1) : best).join('\n');
  }
  // xlsx-end

  async function renderFirmware() {
    const box = startBox(); let o;
    try { o = await api('/api/followup/firmware'); } catch (x) { box.innerHTML = '<p>' + esc(x.message) + '</p>'; return; }
    fw.runs = o.runs; if (!o.makes.includes(fw.make)) fw.make = ''; fw.check = null; fw.drawn = ''; fw.picked.clear();
    if (fw.older === null) { fw.olderFile = o.olderFile || ''; fw.older = !!fw.olderFile; }
    box.innerHTML = '<div class="page-head"><div><div class="eyebrow">FOLLOW-UP</div><h1>Firmware update</h1><p class="sub">Devices that are online and on an older version. FOTA updates the GSM firmware, MOTA the MCU (GPS) firmware.</p></div><button class="button secondary" type="button" data-fw="past">Past runs &amp; report</button></div>' +
      '<div class="card"><div class="card-body"><form id="fw-form" class="fw-form">' + fwSeg('type', 'Device type', [['all', 'All types'], ['Quicktel', 'Quicktel'], ['Neoway', 'Neoway']]) + (o.makes.length ? fwSeg('make', 'SIM make (Neoway)', [['', 'All'], ...o.makes.map(m => [esc(m), esc(m)])]) : '') + fwSeg('parts', 'Update', [['FOTA', 'FOTA (GSM)'], ['MOTA', 'MOTA (GPS)'], ['BOTH', 'Both']]) + fwSeg('channel', 'Send by', [['sms', 'SMS · phone'], ['apm', 'APM API']]) +
      '<div class="fw-older inline-form"><label><input type="checkbox" name="older"' + (fw.older ? ' checked' : '') + '> <span id="fw-older-label">Quicktel older than ' + esc(fwVer(fw.olderFile)) + ': update to it first</span></label><label>Older file <input name="olderFile" value="' + esc(fw.olderFile) + '" placeholder="e.g. QT_1.6.2.bin" autocomplete="off" spellcheck="false"></label></div>' +
      '<div class="fw-actions"><label class="button secondary">Upload IMEI list<input type="file" name="file" accept=".txt,.csv,.xlsx" class="fw-file"></label><button class="button secondary" type="button" data-fw="export">Export IMEI</button><button class="button" type="submit">Check</button></div>' +
      '<details class="fw-list"' + (fw.text ? ' open' : '') + '><summary>IMEI list (empty: every online device on an older version)</summary><textarea name="text" rows="4" aria-label="IMEI list" placeholder="Paste IMEIs, one per line or separated by commas">' + esc(fw.text) + '</textarea></details></form></div></div>' +
      '<div id="fw-past"></div><div id="fw-check"></div><div id="fw-run"></div><div id="fw-cmd"></div>';
    const f = $('fw-form');
    f.addEventListener('change', async e => {
      if (e.target.name === 'file') {
        const file = e.target.files[0]; e.target.value = ''; if (!file) return;
        let t;
        if (/\.xlsx$/i.test(file.name)) {
          try { if (file.size > 2000000) throw new Error('too big'); t = await xlsxImeis(new Uint8Array(await file.arrayBuffer())); }
          catch { toast('The Excel file could not be read (2 MB limit).', true); return; }
          if (!t) { toast('No IMEI column found in the Excel file.', true); return; }
        } else t = await file.text();
        if (!t) return;
        // Our own export has columns: take the first. Any other file is read whole, so a bad entry is still reported.
        fw.text = /^﻿?imei\s*[,;\t]/i.test(t) ? t.split(/\r?\n/).slice(1).map(l => l.split(/[,;\t]/)[0].trim()).filter(Boolean).join('\n') : t.trim();
        f.text.value = fw.text; f.querySelector('details').open = true;
      } else if (e.target.name === 'text') fw.text = e.target.value.trim();
      else if (e.target.name === 'older') fw.older = e.target.checked;
      else if (e.target.name === 'olderFile') { fw.olderFile = e.target.value.trim(); $('fw-older-label').textContent = 'Quicktel older than ' + fwVer(fw.olderFile) + ': update to it first'; }
      else fw[e.target.name] = e.target.value;
      fw.check = null; $('fw-check').innerHTML = '';
    });
    f.addEventListener('submit', async e => { e.preventDefault(); fw.text = f.text.value.trim(); await fwCheck(); });
    fw.past = false;
    if (o.active || o.runs.length) await fwLoad(o.active || o.runs[0].id);
  }

  async function fwCheck() {
    const out = $('fw-check'); out.innerHTML = '<div class="loading"><span class="spin"></span>Checking…</div>';
    try { fw.check = await api('/api/followup/firmware/check', fwReq()); fwDrawCheck(); } catch (x) { out.innerHTML = ''; toast(x.message, true); }
  }
  const fwGoing = () => fw.check.rows.filter(r => r.result !== 'skip' && (!r.sims.length || fw.slots[r.imei])).length;
  function fwDrawCheck() {
    const c = fw.check; fw.slots = {};
    const pill = r => r.result === 'skip' ? (r.reason === FWCURRENT ? '<span class="hpill ok">Already updated</span>' : '<span class="hpill idle">Skipped: ' + esc(r.reason) + '</span>') : r.sims.length ? '<label class="fw-sim">Pick the SIM <select data-fw-sim="' + esc(r.imei) + '"><option value="">Skip</option>' + r.sims.map(s => '<option value="' + s.slot + '">SIM ' + s.slot + ' ' + esc(s.operator) + '</option>').join('') + '</select></label>'
      : (r.result === 'ask' ? '<span class="hpill warn">Will ask the device first</span>' : '<span class="hpill ok">Will update</span>') + (r.via ? ' <span class="hpill ok">2 steps: ' + esc(r.via) + ' first</span>' : '') + (r.reason ? ' <span class="sub">' + esc(r.reason) + '</span>' : '');
    $('fw-check').innerHTML = '<div class="card"><div class="card-head"><h2 id="fw-count"></h2><button class="button secondary" type="button" data-fw="close-check">Close</button></div><div class="card-body">' +
      (c.problems.length ? '<ul class="fw-problems">' + c.problems.map(p => '<li>' + esc(p) + '</li>').join('') + '</ul>' : '') +
      (c.bad.length ? '<p class="sub">Not an IMEI, left out: ' + esc(c.bad.join(', ')) + '</p>' : '') +
      (c.rows.length ? '<div class="table-wrap fw-tall"><table class="compact"><thead><tr><th>IMEI</th><th>Type</th><th>SIM make</th><th>Version now</th><th>File</th><th>Result</th></tr></thead><tbody>' + c.rows.map(r => '<tr><td>' + imeiCell(r.imei) + '</td><td>' + esc(r.type) + '</td><td>' + esc(r.make || '—') + '</td><td>' + fwVersions(r.gsm, null, r.mcu, null) + '</td><td>' + esc(r.files || '—') + '</td><td>' + pill(r) + '</td></tr>').join('') + '</tbody></table></div>'
        : '<p class="sub">No online device on an older version was found.</p>') +
      '<form id="fw-go" class="inline-form"><label>Type <b id="fw-word"></b> to start <input name="confirm" autocomplete="off" required></label> <button class="button" type="submit">Start update</button></form></div></div>';
    fwCount();
    $('fw-go').addEventListener('submit', async e => {
      e.preventDefault(); const n = fwGoing(), go = e.target;
      if (go.confirm.value.trim() !== 'UPDATE ' + n) { toast('Type exactly UPDATE ' + n + '.', true); return; }
      try {
        go.querySelector('button').disabled = true;
        const res = await api('/api/followup/firmware/start', fwReq({ imeis: c.rows.map(r => r.imei), slots: fw.slots, confirmCount: n }));
        fw.check = null; $('fw-check').innerHTML = ''; fw.picked.clear(); await fwLoad(res.id);
      } catch (x) { toast(x.message, true); go.querySelector('button').disabled = false; }
    });
  }
  function fwCount() {
    const n = fwGoing(), c = fw.check;
    $('fw-count').textContent = 'Check: ' + n + ' of ' + c.rows.length + ' will be updated'; $('fw-word').textContent = 'UPDATE ' + n;
    $('fw-go').hidden = !n || !!c.problems.length;
  }
  // The same "Send command" box as on a device page: pick a saved command or type one.
  async function fwCommands(imei) {
    const box = $('fw-cmd'), card = await commandBlock(imei);
    const quick = fw.run.rows.find(r => r.imei === imei)?.type === 'Quicktel';
    box.innerHTML = '<div class="card"><div class="card-head"><h2>' + esc(imei) + '</h2><div class="fw-buttons">' + (quick ? '<button class="button secondary" type="button" data-fw="older-first" data-imei="' + esc(imei) + '">Older version first</button>' : '') + '<button class="button secondary" type="button" data-fw="close-commands">Close</button></div></div></div>' + card;
    box.scrollIntoView({ block: 'nearest' });
  }

  async function fwExport() {
    try {
      const c = fw.check || await api('/api/followup/firmware/check', fwReq());
      const cell = v => '"' + String(v ?? '').replace(/"/g, '""') + '"';
      const csv = 'imei,type,gsm,mcu,result,reason\r\n' + c.rows.map(r => [r.imei, r.type, r.gsm, r.mcu, r.result, r.reason].map((v, i) => i ? cell(v) : v).join(',')).join('\r\n');
      if (!c.rows.length) { toast('There is nothing to export.'); return; }
      const a = document.createElement('a'); a.href = URL.createObjectURL(new Blob([csv], { type: 'text/csv' })); a.download = 'firmware-imeis.csv'; a.click(); URL.revokeObjectURL(a.href);
    } catch (x) { toast(x.message, true); }
  }

  async function fwLoad(id) {
    clearTimeout(fw.timer);
    try { fw.run = await api('/api/followup/firmware/runs/' + id); } catch (x) { if ($('fw-run')) { toast(x.message, true); fw.timer = setTimeout(() => fwLoad(id), 10000); } return; }
    if (!$('fw-run')) return; // left the page
    fwDrawRun();
    if (fw.run.run.state === 'running' || fw.run.run.running) fw.timer = setTimeout(() => fwLoad(id), 3000);
  }
  function fwDrawRun() {
    const box = $('fw-run'), { run, rows } = fw.run, key = JSON.stringify([fw.run, fw.filter]);
    if (!box || key === fw.drawn) return; // nothing new: keep focus and scroll where they are
    fw.drawn = key;
    const groups = { all: rows, running: rows.filter(r => r.state === 'running' || r.state === 'waiting'), failed: rows.filter(r => r.state === 'failed'), unconfirmed: rows.filter(r => r.state === 'unconfirmed' || r.state === 'review'), current: rows.filter(r => r.state === 'skipped' && r.reason === FWCURRENT), skipped: rows.filter(r => r.state === 'skipped' && r.reason !== FWCURRENT) };
    const notDone = rows.filter(r => FWNOTDONE.includes(r.state)).length;
    const metric = (k, v) => '<div class="card metric"><div class="card-body"><div class="sub">' + k + '</div><div class="metric-value">' + v + '</div></div></div>';
    const scroll = box.querySelector('.table-wrap')?.scrollTop || 0;
    box.innerHTML = '<div class="metrics fw-metrics">' + metric('In this run', run.total) + metric('Updated', run.updated) + metric('Already updated', groups.current.length) + metric('Running', run.running) + metric('Failed', run.failed) + metric('Not confirmed', run.unconfirmed) + '</div>' +
      '<div class="card"><div class="card-head"><h2>Run ' + run.id + ' · ' + esc(run.state) + ' · ' + (run.total - run.running) + ' of ' + run.total + ' finished</h2><div class="fw-buttons">' +
      '<button class="button secondary" type="button" data-fw="retry-picked">Retry selected</button><button class="button secondary" type="button" data-fw="retry-all"' + (notDone ? '' : ' disabled') + '>Retry all failed (' + notDone + ')</button>' +
      '<a class="button secondary" href="/api/followup/firmware/runs/' + run.id + '/report.xlsx" download>Download report</a>' + (run.running ? '<button class="button danger" type="button" data-fw="stop">Stop</button>' : '') + '</div></div><div class="card-body">' +
      '<div class="fw-chips">' + Object.entries({ all: 'All', running: 'Running', failed: 'Failed', unconfirmed: 'Not confirmed', current: 'Already updated', skipped: 'Skipped' }).map(([k, t]) => '<button type="button" class="fw-chip" aria-pressed="' + (fw.filter === k) + '" data-fw="filter" data-key="' + k + '">' + t + ' ' + groups[k].length + '</button>').join('') + '</div>' +
      '<div class="table-wrap fw-tall"><table class="compact"><thead><tr><th><span class="fw-hidden">Select</span></th><th>IMEI</th><th>Version</th><th>Progress</th><th>Status</th><th></th></tr></thead><tbody>' +
      groups[fw.filter].map(r => {
        const done = r.state === 'skipped' && r.reason === FWCURRENT, [label, cls] = FWSTATE[done ? 'current' : r.state] || [r.state, 'idle'], can = !done && FWRETRY.includes(r.state), bad = r.state === 'failed' || r.state === 'review';
        return '<tr><td>' + (can ? '<input type="checkbox" data-fw-pick="' + esc(r.imei) + '" aria-label="Select ' + esc(r.imei) + '"' + (fw.picked.has(r.imei) ? ' checked' : '') + '>' : '') + '</td>' +
          '<td><button type="button" class="fw-link" data-fw="history" data-imei="' + esc(r.imei) + '" title="Show everything that happened">' + esc(r.imei) + '</button><div class="sub">' + esc(r.type) + (r.make ? ' · ' + esc(r.make) : '') + (r.attempts > 1 ? ' · attempt ' + r.attempts : '') + '</div></td>' +
          '<td>' + fwVersions(r.gsmBefore, r.gsmAfter, r.mcuBefore, r.mcuAfter) + '</td>' +
          '<td><progress class="fw-p ' + cls + '" max="100" value="' + r.progress + '" aria-label="Progress of ' + esc(r.imei) + '">' + r.progress + '%</progress><div class="sub">' + esc(r.stage) + '</div>' + (r.reply && (bad || r.state === 'running') ? '<pre class="fw-reply' + (bad ? ' bad' : '') + '">' + esc(r.reply) + '</pre>' : '') + '</td>' +
          '<td><span class="hpill ' + cls + '">' + esc(r.state === 'running' ? (r.progress <= 20 ? 'Reading version' : (r.part === 'MOTA' ? 'MOTA' : 'FOTA') + ' running') : label) + '</span></td>' +
          '<td>' + (can ? '<div class="fw-row-actions"><button type="button" class="button secondary" data-fw="retry" data-imei="' + esc(r.imei) + '">Retry</button><button type="button" class="button secondary" data-fw="commands" data-imei="' + esc(r.imei) + '">Command</button></div>' : '') + '</td></tr>';
      }).join('') + '</tbody></table></div></div></div>';
    const wrap = box.querySelector('.table-wrap'); if (wrap) wrap.scrollTop = scroll;
  }
  function fwDrawPast() {
    $('fw-past').innerHTML = !fw.past ? '' : '<div class="card"><div class="card-head"><h2>Past runs</h2></div><div class="card-body">' + (fw.runs.length ? '<div class="table-wrap"><table class="compact"><thead><tr><th>Run</th><th>Started</th><th>By</th><th>Update</th><th>Devices</th><th>Updated</th><th>Failed</th><th></th></tr></thead><tbody>' +
      fw.runs.map(r => '<tr><td>' + r.id + '</td><td>' + esc(when(r.at)) + '</td><td>' + esc(r.by) + '</td><td>' + esc(r.parts) + ' · ' + (r.channel === 'sms' ? 'SMS' : 'APM') + '</td><td>' + r.total + '</td><td>' + r.updated + '</td><td>' + (r.failed + r.unconfirmed) + '</td><td><button type="button" class="button secondary" data-fw="open" data-id="' + r.id + '">Open</button> <a class="button secondary" href="/api/followup/firmware/runs/' + r.id + '/report.xlsx" download>Report</a></td></tr>').join('') + '</tbody></table></div>' : '<p class="sub">No runs yet.</p>') + '</div></div>';
  }
  async function fwHistory(imei) {
    const list = await api('/api/followup/firmware/runs/' + fw.run.run.id + '/events/' + imei);
    const who = { app: '', sms: 'Device, by SMS', apm: 'APM' };
    $('detail-content').innerHTML = '<div class="card"><div class="card-head"><h2>' + esc(imei) + ' · run ' + fw.run.run.id + '</h2></div><div class="card-body"><ul class="timeline">' + list.map(e =>
      '<li' + (/reply|notsent/.test(e.kind) ? ' class="warn"' : '') + '><small>' + esc(when(e.at)) + (who[e.source] ? ' · ' + who[e.source] : '') + '</small>' + (e.kind === 'reply' || e.kind === 'notsent' ? '<pre class="fw-reply">' + esc(e.text) + '</pre>' : esc(e.text)) + '</li>').join('') + '</ul></div></div>';
    $('detail').showModal();
  }
  document.addEventListener('change', e => {
    const sim = e.target.closest('[data-fw-sim]');
    if (sim && fw.check) { if (sim.value) fw.slots[sim.dataset.fwSim] = +sim.value; else delete fw.slots[sim.dataset.fwSim]; fwCount(); return; }
    const pick = e.target.closest('[data-fw-pick]');
    if (pick) { if (pick.checked) fw.picked.add(pick.dataset.fwPick); else fw.picked.delete(pick.dataset.fwPick); }
  });
  document.addEventListener('click', async e => {
    const b = e.target.closest('[data-fw]'); if (!b) return;
    const a = b.dataset.fw, id = fw.run?.run.id;
    try {
      if (a === 'export') await fwExport();
      else if (a === 'close-check') { fw.check = null; $('fw-check').innerHTML = ''; }
      else if (a === 'past') { fw.past = !fw.past; fwDrawPast(); }
      else if (a === 'open') await fwLoad(+b.dataset.id);
      else if (a === 'filter') { fw.filter = b.dataset.key; fwDrawRun(); $('fw-run').querySelector('[data-key="' + fw.filter + '"]')?.focus(); }
      else if (a === 'history') await fwHistory(b.dataset.imei);
      else if (a === 'commands') await fwCommands(b.dataset.imei);
      else if (a === 'close-commands') $('fw-cmd').innerHTML = '';
      else if (a === 'older-first') {
        if (!confirm('Send ' + (fw.olderFile || 'the older file from Settings') + ' to ' + b.dataset.imei + ' first, then the normal file once it is back online?')) return;
        b.disabled = true;
        await api('/api/followup/firmware/runs/' + id + '/retry', { imeis: [b.dataset.imei], older: true, olderFile: fw.olderFile });
        $('fw-cmd').innerHTML = ''; toast('Started with the older file.'); await fwLoad(id);
      }
      else if (a === 'stop') { if (confirm('Stop this run? No new commands are sent. Devices already sent are still watched.')) { await api('/api/followup/firmware/runs/' + id + '/stop', {}); await fwLoad(id); } }
      else if (a === 'retry' || a === 'retry-all' || a === 'retry-picked') {
        const imeis = a === 'retry' ? [b.dataset.imei] : a === 'retry-picked' ? [...fw.picked] : fw.run.rows.filter(r => FWNOTDONE.includes(r.state)).map(r => r.imei);
        if (!imeis.length) { toast('Tick some devices first.', true); return; }
        b.disabled = true;
        const res = await api('/api/followup/firmware/runs/' + id + '/retry', { imeis });
        fw.picked.clear(); toast('Trying ' + res.retried + ' again.'); await fwLoad(id);
      }
    } catch (x) { toast(x.message, true); b.disabled = false; }
  });
  window.renderFirmware = renderFirmware;
  window.renderSendCommand = renderSendCommand;
  window.renderTeam = renderTeam;
  window.renderMyWork = renderMyWork;
  window.renderFollowup = () => renderFollowup();
})();
