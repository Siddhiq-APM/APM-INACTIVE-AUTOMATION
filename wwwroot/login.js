// Login gate. Shows the first-admin form, the login form or the "choose a new password" form, and loads the dashboard (app.js) only
// once there is a session. The server enforces every permission; this page only decides what to show.
(() => {
  const gate = document.getElementById('gate');
  const send = async (path, body) => {
    const r = await fetch(path, { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-APM-Request': 'local' }, body: JSON.stringify(body) });
    return { ok: r.ok, status: r.status, data: await r.json().catch(() => ({})) };
  };
  const el = (tag, attrs, ...kids) => {
    const e = document.createElement(tag);
    for (const [k, v] of Object.entries(attrs || {})) { if (k === 'text') e.textContent = v; else e.setAttribute(k, v); }
    for (const kid of kids) e.append(kid);
    return e;
  };
  const field = (label, name, type, auto) => {
    const input = el('input', { name, type, autocomplete: auto, required: '' });
    if (type !== 'password') return el('label', {}, label, input);
    const show = el('button', { type: 'button', class: 'show-pw', text: 'Show', 'aria-label': 'Show ' + label.toLowerCase() });
    show.addEventListener('click', () => { const on = input.type === 'password'; input.type = on ? 'text' : 'password'; show.textContent = on ? 'Hide' : 'Show'; show.setAttribute('aria-label', (on ? 'Hide ' : 'Show ') + label.toLowerCase()); });
    return el('label', {}, label, el('span', { class: 'pw-row' }, input, show));
  };

  let version = ''; // shown under every sign-in card, so anyone can say which build they are on
  function form(title, intro, fields, button, onSubmit) {
    const error = el('p', { class: 'gate-error', role: 'alert' });
    const submit = el('button', { class: 'button', type: 'submit', text: button });
    const f = el('form', { class: 'gate-card' }, el('img', { class: 'gate-logo', src: '/logo.png', alt: 'APM' }), el('h1', { text: title }), intro ? el('p', { class: 'sub', text: intro }) : '', ...fields, error, submit, version ? el('p', { class: 'sub', text: 'Version ' + version }) : '');
    f.addEventListener('submit', async (ev) => {
      ev.preventDefault(); error.textContent = ''; submit.disabled = true;
      const values = Object.fromEntries(new FormData(f).entries());
      try { await onSubmit(values, (m) => { error.textContent = m; }); } finally { submit.disabled = false; }
    });
    gate.replaceChildren(f); gate.hidden = false;
    f.querySelector('input').focus();
    return f;
  }

  const remember = () => el('label', { class: 'remember' }, el('input', { type: 'checkbox', name: 'remember', checked: '' }), ' Remember me on this browser');
  // "Remember me" hands the password to the browser's own password manager (Chrome asks once, then fills it and signs in by itself). The app never keeps it.
  const keep = (v) => { try { if (v.remember && window.PasswordCredential) navigator.credentials.store(new PasswordCredential({ id: v.username, password: v.password, name: v.username })); } catch { /* the browser said no */ } };
  const signIn = () => form('Sign in', 'APM Inactive Automation', [field('User name', 'username', 'text', 'username'), field('Password', 'password', 'password', 'current-password'), remember()], 'Sign in',
    async (v, fail) => {
      const r = await send('/api/auth/login', v);
      if (!r.ok) return fail(r.data.error || 'Could not sign in.');
      keep(v);
      r.data.mustChange ? changeForm(v.password) : enter();
    });
  const loginForm = () => { const f = signIn(); if (canRegister) f.append(link('New user? Register', registerForm)); };

  // New here: pick a user name and password, then wait for an admin to approve and give a role. Offered on the monitoring PC only.
  const registerForm = () => {
    const f = form('New user', 'Choose your own user name and password. An admin then approves you and gives your role.',
      [field('User name', 'username', 'text', 'username'), field('Your name', 'displayName', 'text', 'name'), field('Password', 'password', 'password', 'new-password'), field('Repeat password', 'again', 'password', 'new-password')], 'Register',
      async (v, fail) => {
        if (v.password !== v.again) return fail('The two passwords are not the same.');
        const r = await send('/api/auth/register', { username: v.username, displayName: v.displayName, password: v.password });
        if (!r.ok) return fail(r.data.error || 'Could not register.');
        loginForm(); gate.querySelector('.gate-error').textContent = 'Registered. Sign in after an admin approves you.';
      });
    f.append(link('Already registered? Sign in', loginForm));
  };
  const link = (text, go) => { const b = el('button', { type: 'button', class: 'button secondary', text }); b.addEventListener('click', go); return b; };
  let canRegister = false;

  const setupForm = () => form('Create the first admin', 'No accounts exist yet. This account manages everyone else. Use a password of at least 6 characters.',
    [field('User name', 'username', 'text', 'username'), field('Your name', 'displayName', 'text', 'name'), field('Password', 'password', 'password', 'new-password'), field('Repeat password', 'again', 'password', 'new-password')], 'Create admin',
    async (v, fail) => {
      if (v.password !== v.again) return fail('The two passwords are not the same.');
      const r = await send('/api/auth/setup', { username: v.username, displayName: v.displayName, password: v.password });
      r.ok ? enter() : fail(r.data.error || 'Could not create the admin.');
    });

  const changeForm = (current) => form('Choose a new password', 'You are using a one-time password. Pick your own: at least 6 characters, not your user name.',
    [...(current ? [] : [field('Current password', 'current', 'password', 'current-password')]), field('New password', 'next', 'password', 'new-password'), field('Repeat new password', 'again', 'password', 'new-password')], 'Save password',
    async (v, fail) => {
      if (v.next !== v.again) return fail('The two passwords are not the same.');
      const r = await send('/api/auth/password', { current: current || v.current, next: v.next });
      r.ok ? enter() : fail(r.data.error || 'Could not change the password.');
    });

  async function enter() {
    const r = await fetch('/api/me');
    if (!r.ok) return start();
    const me = await r.json(); version = me.version;
    if (me.mustChange) return changeForm();
    gate.hidden = true; gate.replaceChildren();
    window.ME = me; const ver = document.querySelector('.version'); if (ver && me.version) ver.textContent = 'APM-IA / v' + me.version;
    document.body.dataset.role = me.role;
    document.body.classList.add('role-' + me.role.toLowerCase());
    for (const g of me.grants || []) { document.body.classList.add('g-' + g); document.querySelector('.nav-item[data-view="' + g + '"]')?.classList.remove('lead-only'); } // pages an admin granted
    const out = el('button', { class: 'button secondary', type: 'button', text: 'Sign out' });
    out.addEventListener('click', async () => { try { await navigator.credentials?.preventSilentAccess(); } catch { /* nothing saved */ } await send('/api/auth/logout', {}); location.reload(); });
    document.querySelector('.topbar')?.append(el('span', { class: 'who' }, el('b', { text: me.displayName }), ' · ' + me.role + ' ', out));
    for (const src of ['/qr.js?v=2.35.0', '/followup.js?v=2.35.0', '/app.js?v=2.35.0']) { const s = el('script', { src }); s.async = false; document.body.append(s); }
  }

  async function start() {
    const me = await fetch('/api/me');
    if (me.ok) return enter();
    const state = await fetch('/api/auth/state').then((r) => r.json()).catch(() => ({}));
    canRegister = !!state.canRegister; version = state.version;
    if (state.setupNeeded) return setupForm();
    try { // a password the browser saved for this site: sign in without showing the form
      const c = window.PasswordCredential ? await navigator.credentials.get({ password: true, mediation: 'silent' }) : null;
      if (c && c.password) { const r = await send('/api/auth/login', { username: c.id, password: c.password }); if (r.ok) return r.data.mustChange ? changeForm(c.password) : enter(); }
    } catch { /* no saved password: show the form */ }
    loginForm();
  }
  start();
})();
