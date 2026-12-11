/* Crosstalk UI: setup wizard, dashboard, settings. Vanilla JS, talks to /api/*. */
(() => {
  const $ = (sel, root = document) => root.querySelector(sel);
  const main = $('#main');
  const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const G = window.GUIDES;

  let state = null;
  let view = localStorage.getItem('view') || 'setup';
  let activeStep = null;
  let logSeq = 0;
  let es = null;

  // ---------- helpers ----------
  async function api(method, path, body) {
    const res = await fetch('/api' + path, { method, headers: body ? { 'Content-Type': 'application/json' } : {}, body: body ? JSON.stringify(body) : undefined });
    const text = await res.text();
    let data = null;
    try { data = text ? JSON.parse(text) : null; } catch { data = { error: text }; }
    if (!res.ok) throw new Error((data && data.error) || `HTTP ${res.status}`);
    return data;
  }
  function toast(msg, kind = '') {
    const t = $('#toast');
    t.textContent = msg; t.className = 'toast ' + kind; t.hidden = false;
    clearTimeout(toast._t); toast._t = setTimeout(() => (t.hidden = true), 4500);
  }
  async function refresh() {
    state = await api('GET', '/status');
    renderSide();
    $('#version').textContent = 'v' + state.version;
    render();
  }
  const ack = id => localStorage.getItem('ack:' + id) === '1';

  // ---------- step completion ----------
  function stepDone(step) {
    const c = state.credentials;
    switch (step.id) {
      case 'twitch-app': return c.twitch.hasApp;
      case 'twitch-auth': return c.twitch.authorized;
      case 'twitch-check': return c.twitch.authorized && !!c.twitch.accountName;
      case 'twitch-bot': return c.twitchBot.authorized || ack('twitch-bot-skip');
      case 'yt-project': case 'yt-enable': case 'yt-consent': return ack(step.id) || c.youTube.hasApp;
      case 'yt-client': return c.youTube.hasApp;
      case 'yt-auth': return c.youTube.authorized;
      case 'yt-check': return c.youTube.authorized && !!c.youTube.accountName;
    }
    return false;
  }
  const allSteps = () => [...G.twitch.steps.map(s => ({ ...s, group: 'twitch' })), ...G.youtube.steps.map(s => ({ ...s, group: 'youtube' }))];

  // ---------- sidebar ----------
  function renderSide() {
    const c = state.credentials, q = state.quota, r = state.relay;
    const pill = (ok, warn, label) => `<span class="pill"><span class="dot ${ok ? 'ok' : warn ? 'warn' : ''}"></span>${label}</span>`;
    $('#sideStatus').innerHTML =
      pill(c.twitch.authorized, c.twitch.hasApp, c.twitch.authorized ? `Twitch: ${esc(c.twitch.accountName || 'linked')}${c.twitchBot.authorized ? ` + bot ${esc(c.twitchBot.accountName || '')}` : ''}` : 'Twitch: not linked') +
      pill(c.youTube.authorized, c.youTube.hasApp, c.youTube.authorized ? `YouTube: ${esc(c.youTube.accountName || 'linked')}` : 'YouTube: not linked') +
      pill(r.running && !state.settings.shadowMode, r.running, r.running ? (state.settings.shadowMode ? 'Relay: shadow mode' : 'Relay: live') : 'Relay: stopped') +
      pill(q.mode === 'Normal', q.mode === 'Conserve', `YT quota: ${q.remaining.toLocaleString()} left`);
    document.querySelectorAll('#nav button').forEach(b => b.classList.toggle('active', b.dataset.view === view));
  }
  $('#nav').addEventListener('click', e => {
    const b = e.target.closest('button'); if (!b) return;
    view = b.dataset.view; localStorage.setItem('view', view); render();
  });

  // ---------- render dispatcher ----------
  function render() {
    renderSide();
    if (view === 'setup') renderSetup();
    else if (view === 'dashboard') renderDashboard();
    else if (view === 'overlay') renderOverlay();
    else if (view === 'streams') renderStreams();
    else renderSettings();
  }

  // ---------- SETUP WIZARD ----------
  function renderSetup() {
    const steps = allSteps();
    if (activeStep === null) {
      const firstOpen = steps.findIndex(s => !stepDone(s));
      activeStep = firstOpen === -1 ? steps.length : firstOpen;
    }
    if (activeStep > steps.length) activeStep = steps.length;
    const step = steps[activeStep];

    const list = ['twitch', 'youtube'].map(g => {
      const grp = G[g];
      const groupSteps = steps.map((s, i) => ({ s, i })).filter(x => x.s.group === g);
      const done = groupSteps.every(x => stepDone(x.s));
      return `<div class="group">${esc(grp.label)} <span class="badge">${done ? 'done' : esc(grp.estimate)}</span></div>` +
        groupSteps.map(({ s, i }) => `
          <button class="step-btn ${i === activeStep ? 'active' : ''}" data-step="${i}">
            <span class="step-num ${stepDone(s) ? 'done' : ''}">${stepDone(s) ? '✓' : i + 1}</span>
            <span><div class="t">${esc(s.title)}</div><div class="d">${esc(s.time)}</div></span>
          </button>`).join('');
    }).join('');

    const allDone = steps.every(stepDone);
    main.innerHTML = `
      <h1>Setup</h1>
      <p class="lead">Crosstalk uses <strong>your own</strong> Twitch application and <strong>your own</strong> Google Cloud project, so you control the access and the quota, and nothing depends on anyone else's servers. Each step below explains exactly what to click.</p>
      <div class="wizard">
        <div class="steps">${list}
          <div class="group">Finish</div>
          <button class="step-btn ${activeStep === steps.length ? 'active' : ''}" data-step="${steps.length}">
            <span class="step-num ${allDone ? 'done' : ''}">${allDone ? '✓' : '★'}</span>
            <span><div class="t">All set</div><div class="d">what happens next</div></span>
          </button>
        </div>
        <div class="guide" id="guide"></div>
      </div>`;
    main.querySelectorAll('.step-btn').forEach(b => b.addEventListener('click', () => { activeStep = +b.dataset.step; renderSetup(); }));

    if (!step) return renderFinish(steps);
    renderGuide(step, steps);
  }

  function renderGuide(step, steps) {
    const g = $('#guide');
    const idx = steps.indexOf(step);
    const img = step.image ? `<div class="img"><img src="guides/img/${step.image}" alt="" onerror="this.parentNode.innerHTML='Screenshot coming soon: ${esc(step.image)}'"></div>` : '';
    g.innerHTML = `
      <header><h2>${esc(step.title)}</h2><span class="time">${esc(step.time)}</span></header>
      <p class="muted">${step.intro}</p>
      <div class="links">${step.links.map(l => `<a class="btn" href="${esc(l.url)}" target="_blank" rel="noopener">${esc(l.label)} ↗</a>`).join('')}</div>
      <ol>${step.steps.map(s => `<li>${s}</li>`).join('')}</ol>
      ${img}
      <div class="action" id="action"></div>
      <div class="verified"><span>Instructions last verified ${esc(G.verified)}.</span><a href="${esc(G.reportUrl)}" target="_blank" rel="noopener">Out of date? Tell us</a></div>
      <div class="wizard-nav">
        <button class="btn" id="prev" ${idx === 0 ? 'disabled' : ''}>← Back</button>
        <button class="btn primary" id="next">${idx === steps.length - 1 ? 'Finish →' : 'Next →'}</button>
      </div>`;
    $('#prev').onclick = () => { activeStep = Math.max(0, idx - 1); renderSetup(); };
    $('#next').onclick = () => { activeStep = idx + 1; renderSetup(); };
    renderForm(step);
  }

  function renderForm(step) {
    const a = $('#action');
    const c = state.credentials;
    switch (step.form) {
      case 'ack': {
        const done = stepDone(step);
        a.innerHTML = `<div class="row"><button class="btn ${done ? '' : 'primary'}" id="ack">${done ? '✓ Marked as done' : 'I have done this'}</button>
          <span class="muted small">Crosstalk cannot see inside your Google project, so this just tracks your progress. The check in step 6 is what proves it worked.</span></div>`;
        $('#ack').onclick = () => { localStorage.setItem('ack:' + step.id, '1'); activeStep++; renderSetup(); };
        break;
      }
      case 'twitchApp': {
        a.innerHTML = `
          <label class="field"><span>Twitch Client ID ${c.twitch.hasApp ? `<em>(saved: ${esc(c.twitch.clientIdHint)})</em>` : ''}</span>
            <input type="text" id="clientId" placeholder="e.g. abcd1234efgh5678ijkl9012mnop3456" autocomplete="off" spellcheck="false"></label>
          <div class="row"><button class="btn primary" id="save">Save</button><span class="muted small">Changing the Client ID signs Twitch out so you can authorize the new application.</span></div>
          <div class="result" id="res"></div>`;
        $('#save').onclick = async () => {
          try { await api('POST', '/twitch/app', { clientId: $('#clientId').value }); toast('Twitch Client ID saved', 'ok'); await refresh(); activeStep++; renderSetup(); }
          catch (e) { $('#res').innerHTML = `<div class="notice bad">${esc(e.message)}</div>`; }
        };
        break;
      }
      case 'twitchAuth': {
        if (!c.twitch.hasApp) { a.innerHTML = `<div class="notice warn">Save your Twitch Client ID in the previous step first.</div>`; break; }
        a.innerHTML = `
          ${c.twitch.authorized ? `<div class="notice ok">Twitch is authorized${c.twitch.accountName ? ` as <strong>${esc(c.twitch.accountName)}</strong>` : ''}. You can authorize again to switch accounts.</div>` : ''}
          <div class="row"><button class="btn primary" id="start">${c.twitch.authorized ? 'Authorize again' : 'Start'}</button></div>
          <div class="result" id="res"></div>`;
        $('#start').onclick = () => runDeviceFlow($('#res'), 'broadcaster', async p => { toast(`Twitch authorized as ${p.accountName || 'you'}`, 'ok'); await refresh(); activeStep++; renderSetup(); });
        break;
      }
      case 'twitchTest': {
        if (!c.twitch.authorized) { a.innerHTML = `<div class="notice warn">Authorize Twitch in the previous step first.</div>`; break; }
        a.innerHTML = `<div class="row"><button class="btn primary" id="check">Check</button></div><div class="result" id="res"></div>`;
        $('#check').onclick = () => runTwitchCheck($('#res'), 'broadcaster');
        break;
      }
      case 'twitchBot': {
        if (!c.twitch.authorized) { a.innerHTML = `<div class="notice warn">Authorize your own Twitch account in step 2 first; the bot relies on it for channel access.</div>`; break; }
        if (c.twitchBot.authorized) {
          a.innerHTML = `
            <div class="notice ok">Relayed lines will be posted by <strong>${esc(c.twitchBot.accountName || 'the bot')}</strong>.</div>
            <div class="row"><button class="btn primary" id="check">Check the bot</button><button class="btn" id="start">Authorize a different bot</button><button class="btn danger" id="remove">Stop using a bot</button></div>
            <div class="result" id="res"></div>`;
          $('#check').onclick = () => runTwitchCheck($('#res'), 'bot');
          $('#start').onclick = () => runDeviceFlow($('#res'), 'bot', async p => { toast(`Bot authorized as ${p.accountName}`, 'ok'); await refresh(); renderSetup(); });
          $('#remove').onclick = async () => { if (confirm('Stop using the bot account? Relayed lines will post as your own account again.')) { await api('DELETE', '/twitch/bot'); await refresh(); renderSetup(); } };
        } else {
          a.innerHTML = `
            <div class="row"><button class="btn primary" id="start">Start (sign in as the bot first)</button><button class="btn" id="skip">Skip, post as my own account</button></div>
            <div class="result" id="res"></div>`;
          $('#start').onclick = () => runDeviceFlow($('#res'), 'bot', async p => { toast(`Bot authorized as ${p.accountName}`, 'ok'); localStorage.removeItem('ack:twitch-bot-skip'); await refresh(); renderSetup(); });
          $('#skip').onclick = () => { localStorage.setItem('ack:twitch-bot-skip', '1'); activeStep++; renderSetup(); };
        }
        break;
      }
      case 'youtubeApp': {
        a.innerHTML = `
          <label class="field"><span>Google Client ID ${c.youTube.hasApp ? `<em>(saved: ${esc(c.youTube.clientIdHint)})</em>` : ''}</span>
            <input type="text" id="clientId" placeholder="1234567890-abc123.apps.googleusercontent.com" autocomplete="off" spellcheck="false"></label>
          <label class="field"><span>Google Client secret</span>
            <input type="password" id="clientSecret" placeholder="GOCSPX-…" autocomplete="off"></label>
          <div class="row"><button class="btn primary" id="save">Save</button><span class="muted small">Stored encrypted on this computer. Never sent anywhere except to Google.</span></div>
          <div class="result" id="res"></div>`;
        $('#save').onclick = async () => {
          try { await api('POST', '/youtube/app', { clientId: $('#clientId').value, clientSecret: $('#clientSecret').value }); toast('Google client saved', 'ok'); await refresh(); activeStep++; renderSetup(); }
          catch (e) { $('#res').innerHTML = `<div class="notice bad">${esc(e.message)}</div>`; }
        };
        break;
      }
      case 'youtubeAuth': {
        if (!c.youTube.hasApp) { a.innerHTML = `<div class="notice warn">Save your Google Client ID and secret in the previous step first.</div>`; break; }
        a.innerHTML = `
          ${c.youTube.authorized ? `<div class="notice ok">YouTube is authorized${c.youTube.accountName ? ` as <strong>${esc(c.youTube.accountName)}</strong>` : ''}. Sign in again to switch channels.</div>` : ''}
          <div class="row"><button class="btn primary" id="start">Sign in with Google</button></div>
          <div class="result" id="res"></div>`;
        $('#start').onclick = async () => {
          const res = $('#res');
          try {
            const d = await api('POST', '/youtube/auth/start');
            window.open(d.url, '_blank', 'noopener');
            res.innerHTML = `<p class="muted small">A Google sign-in tab has opened. If it did not, <a href="${esc(d.url)}" target="_blank" rel="noopener">open it here</a>. Waiting for you to finish…</p>`;
            const before = JSON.stringify([c.youTube.authorized, c.youTube.accountName]);
            const started = Date.now();
            const poll = async () => {
              if (!document.body.contains(res)) return;
              const s = await api('GET', '/status');
              const now = JSON.stringify([s.credentials.youTube.authorized, s.credentials.youTube.accountName]);
              if (s.credentials.youTube.authorized && now !== before) { toast(`YouTube authorized as ${s.credentials.youTube.accountName || 'your channel'}`, 'ok'); await refresh(); activeStep++; renderSetup(); return; }
              if (Date.now() - started < 10 * 60 * 1000) setTimeout(poll, 2000);
              else res.innerHTML = `<div class="notice warn">Still waiting. If the Google tab showed an error, it is written on that tab. Click Sign in to try again.</div>`;
            };
            setTimeout(poll, 2000);
          } catch (e) { res.innerHTML = `<div class="notice bad">${esc(e.message)}</div>`; }
        };
        break;
      }
      case 'youtubeTest': {
        if (!c.youTube.authorized) { a.innerHTML = `<div class="notice warn">Sign in with Google in the previous step first.</div>`; break; }
        a.innerHTML = `<div class="row"><button class="btn primary" id="check">Check</button></div><div class="result" id="res"></div>`;
        $('#check').onclick = async () => {
          const res = $('#res'); res.innerHTML = '<p class="muted">Asking YouTube…</p>';
          try {
            const r = await api('POST', '/youtube/test');
            res.innerHTML = `<div class="notice ok">Connected to channel <strong>${esc(r.channelTitle)}</strong>. That check cost ${r.unitsSpent} quota unit.</div>`;
            await refresh();
          } catch (e) { res.innerHTML = `<div class="notice bad">${esc(e.message)}</div>`; }
        };
        break;
      }
    }
  }

  // Twitch device-code flow for either identity ('broadcaster' or 'bot'). Shows the code, opens the activate page, polls until approved.
  async function runDeviceFlow(res, identity, onComplete) {
    try {
      const d = await api('POST', `/twitch/auth/start?identity=${identity}`);
      res.innerHTML = `<p>Enter this code at <a href="${esc(d.verificationUri)}" target="_blank" rel="noopener">${esc(d.verificationUri)}</a>${identity === 'bot' ? ' <strong>in the window where you are signed in as the bot</strong>' : ''}:</p>
        <div class="row"><span class="code-big" id="code">${esc(d.userCode)}</span><button class="btn sm" id="copy">Copy</button></div>
        <p class="muted small" id="wait">Waiting for you to approve it on Twitch…</p>`;
      $('#copy', res).onclick = () => navigator.clipboard.writeText(d.userCode).then(() => toast('Code copied'));
      if (identity !== 'bot') window.open(d.verificationUri, '_blank', 'noopener');
      const interval = Math.max(d.interval || 5, 3) * 1000;
      const poll = async () => {
        if (!document.body.contains(res)) return;
        try {
          const p = await api('POST', `/twitch/auth/poll?identity=${identity}`);
          if (p.status === 'pending') return setTimeout(poll, interval);
          if (p.status === 'complete') return onComplete(p);
          res.innerHTML = `<div class="notice bad">${esc(p.message || 'Authorization failed.')}</div>`;
        } catch (e) { res.innerHTML = `<div class="notice bad">${esc(e.message)}</div>`; }
      };
      setTimeout(poll, interval);
    } catch (e) { res.innerHTML = `<div class="notice bad">${esc(e.message)}</div>`; }
  }

  async function runTwitchCheck(res, identity) {
    res.innerHTML = '<p class="muted">Asking Twitch…</p>';
    try {
      const r = await api('POST', `/twitch/test?identity=${identity}`);
      const who = identity === 'bot' ? 'The bot is' : 'Signed in as';
      res.innerHTML = r.ok
        ? `<div class="notice ok">${who} <strong>${esc(r.displayName)}</strong> (<code>${esc(r.login)}</code>). All ${r.scopes.length} permissions present.</div>`
        : `<div class="notice warn">${who} <strong>${esc(r.displayName)}</strong>, but these permissions are missing: <code>${r.missingScopes.map(esc).join('</code> <code>')}</code>. Authorize again.</div>`;
      await refresh();
    } catch (e) { res.innerHTML = `<div class="notice bad">${esc(e.message)}</div>`; }
  }

  function renderFinish(steps) {
    const c = state.credentials;
    const allDone = steps.every(stepDone);
    $('#guide').innerHTML = `
      <header><h2>${allDone ? 'All set' : 'Almost there'}</h2></header>
      ${allDone ? `<div class="notice ok">Twitch (<strong>${esc(c.twitch.accountName)}</strong>${c.twitchBot.authorized ? `, posting as bot <strong>${esc(c.twitchBot.accountName)}</strong>` : ''}) and YouTube (<strong>${esc(c.youTube.accountName)}</strong>) are both connected.</div>`
                : `<div class="notice warn">Some steps are not finished yet. Use the list on the left to go back to them.</div>`}
      <h2 style="margin-top:18px">What happens next</h2>
      <ol>
        <li><strong>Add the overlay to OBS.</strong> Add a Browser Source with the URL <code>${esc(state.overlayUrl)}</code>, about 420 × 700. It shows both chats merged.</li>
        <li><strong>When you go live,</strong> open the Dashboard and point Crosstalk at your YouTube live chat (paste the stream URL; it costs 1 quota unit).</li>
        <li><strong>Run the first stream or two in shadow mode.</strong> Crosstalk logs what it <em>would</em> relay without posting anything, so you can see real volume against your quota before anything goes public.</li>
        <li><strong>Tell your mods</strong> a relay account will be posting with a <code>[Twitch]</code> / <code>[YT]</code> prefix, so nobody bans it.</li>
        <li><strong>Turn shadow mode off</strong> on the Dashboard when you are ready. YouTube → Twitch is free; Twitch → YouTube is metered and shows on the quota meter.</li>
      </ol>
      <div class="wizard-nav"><button class="btn" id="prev">← Back</button><button class="btn primary" id="dash">Go to Dashboard →</button></div>`;
    $('#prev').onclick = () => { activeStep = steps.length - 1; renderSetup(); };
    $('#dash').onclick = () => { view = 'dashboard'; localStorage.setItem('view', view); render(); };
  }

  // ---------- DASHBOARD ----------
  function updateBanner() {
    const u = state.update, p = state.updater || {};
    const keep = 'Your keys, settings and blocklist are kept: they live in your Windows profile, not next to the exe.';
    const manual = `<a href="${esc(u && u.url || '#')}" target="_blank" rel="noopener">Open the release page</a>, download the new Crosstalk.exe and replace the old one.`;
    let inner = null;
    if (p.phase === 'Applying') inner = `<strong>Restarting Crosstalk…</strong> ${esc(p.message || '')} This page reconnects by itself in a few seconds.`;
    else if (p.phase === 'Ready') inner = `<strong>Crosstalk v${esc(p.stagedVersion)} is downloaded and verified.</strong> Restarting takes a few seconds and stops the relay while it happens, so do it between streams. Windows may show its SmartScreen notice once for the new file. <div class="row" style="margin-top:8px"><button class="btn primary sm" id="updApply">Restart and update</button><button class="btn sm" id="updCancel">Not now</button></div>`;
    else if (p.phase === 'Downloading' || p.phase === 'Verifying') inner = `<strong>${p.phase === 'Verifying' ? 'Checking the download…' : `Downloading Crosstalk v${esc(u && u.latestVersion || '')}…`}</strong> <div class="meter"><div style="width:${p.percent || 0}%"></div></div><div class="row" style="justify-content:space-between"><span class="small muted">${p.percent || 0}%</span><button class="btn sm" id="updCancel">Cancel</button></div>`;
    else if (u && u.available) {
      const can = p.supported && u.zipUrl && u.checksumUrl;
      inner = `<strong>Crosstalk v${esc(u.latestVersion)} is available</strong> (you are on v${esc(u.currentVersion)}). ` +
        (p.phase === 'Failed' && p.message ? `<div class="notice bad" style="margin:8px 0">${esc(p.message)}</div>` : '') +
        (can ? `<div class="row" style="margin-top:8px"><button class="btn primary sm" id="updDownload">${p.phase === 'Failed' ? 'Try again' : 'Update now'}</button><a class="btn sm" href="${esc(u.url)}" target="_blank" rel="noopener">What changed</a></div><p class="small muted" style="margin:8px 0 0">Downloads the release, checks it against its published checksum, then asks before restarting. ${keep}</p>`
             : `${manual} ${p.supported ? '' : esc(p.unsupportedReason || '')} ${keep}`);
    }
    else if (p.phase === 'Failed' && p.message) inner = `<strong>Update problem.</strong> ${esc(p.message)}`;
    else if (p.justUpdatedFrom) inner = `<strong>Updated from v${esc(p.justUpdatedFrom)} to v${esc(state.version)}.</strong> ${p.canRollBack ? 'If something is off, Settings has a Roll back button.' : ''}`;
    if (inner === null) return '';
    const cls = p.phase === 'Failed' ? 'bad' : 'ok';
    return `<div class="notice ${cls}" id="updBanner">${inner}</div>`;
  }
  let updPoll = null;
  function wireUpdateBanner() {
    const dl = $('#updDownload'); if (dl) dl.onclick = async () => { try { state.updater = await api('POST', '/update/download'); } catch (e) { toast(e.message, 'bad'); return; } render(); };
    const cancel = $('#updCancel'); if (cancel) cancel.onclick = async () => { state.updater = await api('POST', '/update/cancel'); render(); };
    const apply = $('#updApply'); if (apply) apply.onclick = async () => {
      if (state.relay.running && !confirm('The relay is running. Restarting stops it for a few seconds. Update now?')) return;
      try { state.updater = await api('POST', '/update/apply'); } catch (e) { toast(e.message, 'bad'); return; }
      render(); waitForRestart();
    };
    const p = state.updater || {};
    clearTimeout(updPoll);
    if (p.phase === 'Downloading' || p.phase === 'Verifying') updPoll = setTimeout(async () => { try { state.updater = await api('GET', '/update/state'); } catch (e) { return; } render(); }, 700);
  }
  function waitForRestart() {
    const was = state.version, started = Date.now();
    const tick = async () => {
      try { const s = await api('GET', '/status'); if (s.version !== was) { location.reload(); return; } } catch (e) { /* restarting */ }
      if (Date.now() - started > 120000) { toast('Crosstalk did not come back on its own. Start Crosstalk.exe again by hand.', 'bad'); return; }
      setTimeout(tick, 1500);
    };
    setTimeout(tick, 2500);
  }
  function renderDashboard() {
    const s = state.settings, q = state.quota, r = state.relay, c = state.credentials;
    const pct = Math.min(100, Math.round((q.used / q.limit) * 100));
    const resetLocal = new Date(q.resetsAt).toLocaleString([], { weekday: 'short', hour: '2-digit', minute: '2-digit' });
    main.innerHTML = `
      <h1>Dashboard</h1>
      <p class="lead">Start the relay when you go live. Keep shadow mode on for the first streams to measure volume safely.</p>
      ${updateBanner()}
      <div class="grid-2">
        <div class="card">
          <h2>Relay</h2>
          <div class="row" style="margin-bottom:12px">
            <button class="btn ${r.running ? '' : 'primary'}" id="toggleRelay">${r.running ? 'Stop relay' : 'Start relay'}</button>
            <label class="toggle"><input type="checkbox" id="shadow" ${s.shadowMode ? 'checked' : ''}> Shadow mode <span class="muted small">(log only, post nothing)</span></label>
          </div>
          <div class="side-status" style="margin-bottom:12px" id="sources">${sourcePills(r)}</div>
          <label class="check"><input type="checkbox" id="t2y" ${s.relayTwitchToYouTube ? 'checked' : ''}><span>Twitch → YouTube <small>Costs 20 quota units per message.</small></span></label>
          <label class="check"><input type="checkbox" id="y2t" ${s.relayYouTubeToTwitch ? 'checked' : ''}><span>YouTube → Twitch <small>Free.</small></span></label>
          <div class="row" style="margin-top:12px">
            <div class="stat"><div class="v" id="statRelayed">${r.relayed}</div><div class="l">relayed</div></div>
            <div class="stat"><div class="v" id="statShadowed">${r.shadowed}</div><div class="l">shadowed</div></div>
            <div class="stat"><div class="v" id="statDropped">${r.dropped}</div><div class="l">dropped</div></div>
          </div>
        </div>
        <div class="card">
          <h2>YouTube quota today</h2>
          <div class="meter ${q.mode.toLowerCase()}"><div style="width:${pct}%"></div></div>
          <div class="row" style="justify-content:space-between">
            <span><strong>${q.used.toLocaleString()}</strong> of ${q.limit.toLocaleString()} units used</span>
            <span class="muted small">resets ${esc(resetLocal)} (midnight Pacific)</span>
          </div>
          <p class="small muted" style="margin:10px 0 0">Mode: <strong>${esc(q.mode)}</strong>. ${q.mode === 'Normal' ? `Roughly ${Math.floor(Math.max(0, q.remaining - q.reserve) / 20)} more posts to YouTube today.` : q.mode === 'Conserve' ? 'Only messages that mention the streamer are relayed to YouTube.' : 'Nothing more will be posted to YouTube today; reads keep working.'}${state.settings.maxPostsPerHour > 0 || state.settings.batchWindowSeconds > 0 ? ` Posts in the last hour: <strong>${r.postsLastHour}</strong>${state.settings.maxPostsPerHour > 0 ? ` of ${state.settings.maxPostsPerHour}` : ''}${r.queued ? `, ${r.queued} waiting for the next post` : ''}.` : ''}</p>
        </div>
        <div class="card">
          <h2>YouTube live chat</h2>
          ${s.youTubeLiveChatId ? `<div class="notice ok">Relaying to <strong>${esc(s.youTubeVideoTitle || s.youTubeVideoId)}</strong> <button class="btn sm" id="clearChat" style="margin-left:8px">Clear</button></div>` : `<div class="notice">No live chat selected. Pick one once the YouTube stream is live.</div>`}
          <label class="field"><span>Paste the YouTube stream URL (1 unit)</span><input type="text" id="ytUrl" placeholder="https://www.youtube.com/watch?v=…" ${c.youTube.authorized ? '' : 'disabled'}></label>
          <div class="row">
            <button class="btn primary" id="fromUrl" ${c.youTube.authorized ? '' : 'disabled'}>Use this stream</button>
            <button class="btn" id="detect" ${c.youTube.authorized ? '' : 'disabled'} title="Asks YouTube for your active broadcast. Costs 50 units.">Auto-detect (50 units)</button>
          </div>
          <div class="result" id="chatRes"></div>
        </div>
        <div class="card">
          <h2>${r.running ? 'This stream so far' : 'Last stream'}</h2>
          ${sessionBlock(r.running ? state.session : state.lastSession)}
        </div>
        <div class="card">
          <h2>Overlay for OBS</h2>
          <p class="small muted">Add a Browser Source in OBS with this URL. Suggested size 420 × 700. Options: <code>?max=12</code> lines, <code>&amp;ttl=60</code> seconds before a line fades (0 = never).</p>
          <div class="row"><input type="text" readonly value="${esc(state.overlayUrl)}" id="ovl"><button class="btn sm" id="copyOvl">Copy</button><a class="btn sm" href="${esc(state.overlayUrl)}" target="_blank" rel="noopener">Preview</a></div>
        </div>
      </div>
      <div class="card">
        <h2>Test injector</h2>
        <p class="small muted">Pushes a fake message through the real pipeline: echo check, filters, direction, quota, then send or shadow-log. Safe while shadow mode is on.</p>
        <div class="row">
          <select id="injPlatform" class="btn"><option value="Twitch">from Twitch</option><option value="YouTube">from YouTube</option></select>
          <input type="text" id="injAuthor" placeholder="author" style="max-width:160px" value="tester">
          <input type="text" id="injText" placeholder="message text" style="flex:1" value="hello from the other side">
          <button class="btn primary" id="inject">Send</button>
        </div>
        <div class="result" id="injRes"></div>
      </div>
      <div class="card">
        <div class="row" style="justify-content:space-between"><h2 style="margin:0">Activity</h2><button class="btn sm" id="clearLog">Clear view</button></div>
        <div class="log" id="log"></div>
      </div>
      <div class="card">
        <h2>Something not working?</h2>
        <p class="small muted">Copy diagnostics gathers the recent log, reader states, quota and settings into one block of text with tokens and secrets removed. Paste it to whoever is helping you.</p>
        <div class="row"><button class="btn primary" id="copyDiag">Copy diagnostics</button><button class="btn" id="openLogs">Open log folder</button><span class="muted small" id="diagRes"></span></div>
      </div>`;

    wireUpdateBanner();
    $('#toggleRelay').onclick = async () => { await api('POST', r.running ? '/relay/stop' : '/relay/start'); await refresh(); };
    $('#shadow').onchange = async e => { await saveSettings({ shadowMode: e.target.checked }); toast(e.target.checked ? 'Shadow mode on: nothing will be posted' : 'Shadow mode OFF: messages will be posted', e.target.checked ? 'ok' : 'bad'); };
    $('#t2y').onchange = e => saveSettings({ relayTwitchToYouTube: e.target.checked });
    $('#y2t').onchange = e => saveSettings({ relayYouTubeToTwitch: e.target.checked });
    $('#copyOvl').onclick = () => navigator.clipboard.writeText(state.overlayUrl).then(() => toast('Overlay URL copied'));
    const clearChat = $('#clearChat'); if (clearChat) clearChat.onclick = async () => { await api('DELETE', '/youtube/livechat'); await refresh(); };
    $('#fromUrl').onclick = async () => {
      const res = $('#chatRes');
      try { const d = await api('POST', '/youtube/livechat/from-url', { url: $('#ytUrl').value }); toast(`Relaying to "${d.title}"`, 'ok'); await refresh(); }
      catch (e) { res.innerHTML = `<div class="notice bad">${esc(e.message)}</div>`; }
    };
    $('#detect').onclick = async () => {
      if (!confirm('Auto-detect asks YouTube for your active broadcast and costs 50 quota units (about 2.5 relayed messages). Continue?')) return;
      const res = $('#chatRes');
      try { const d = await api('POST', '/youtube/livechat/detect'); toast(`Relaying to "${d.title}"`, 'ok'); await refresh(); }
      catch (e) { res.innerHTML = `<div class="notice bad">${esc(e.message)}</div>`; }
    };
    $('#inject').onclick = async () => {
      const res = $('#injRes');
      try { const d = await api('POST', '/relay/inject', { platform: $('#injPlatform').value, author: $('#injAuthor').value, text: $('#injText').value }); res.innerHTML = `<div class="notice">Outcome: <strong>${esc(d.outcome)}</strong></div>`; state = await api('GET', '/status'); renderSide(); }
      catch (e) { res.innerHTML = `<div class="notice bad">${esc(e.message)}</div>`; }
    };
    $('#clearLog').onclick = () => { $('#log').innerHTML = ''; };
    $('#copyDiag').onclick = async () => {
      const out = $('#diagRes'); out.textContent = 'Gathering…';
      try {
        const text = await (await fetch('/api/diagnostics')).text();
        await navigator.clipboard.writeText(text);
        out.textContent = `Copied ${text.split('\n').length} lines to the clipboard.`;
        toast('Diagnostics copied', 'ok');
      } catch (e) { out.textContent = 'Could not copy: ' + e.message; }
    };
    $('#openLogs').onclick = () => api('POST', '/diagnostics/open-folder').catch(e => toast(e.message, 'bad'));
    loadLog();
  }

  function sourcePills(r) {
    const pill = (label, st) => {
      const cls = st.state === 'Connected' ? 'ok' : (st.state === 'Connecting' || st.state === 'Reconnecting' || st.state === 'Idle') ? 'warn' : (st.state === 'Stopped' ? '' : 'bad');
      const extra = st.state === 'Connected' ? ` · ${st.messagesReceived} msgs` : st.detail ? ` · ${esc(st.detail)}` : '';
      return `<span class="pill" title="${esc(st.detail || '')}"><span class="dot ${cls}"></span>${label}: ${esc(st.state)}${extra}</span>`;
    };
    return pill('Twitch chat', r.twitch) + pill('YouTube chat', r.youTube) + pill('Ban sync', r.twitchModeration) + (state.settings.autoStart ? pill('Auto start', state.autoStart) : '');
  }
  function updateDashboardLive() {
    const r = state.relay;
    const src = $('#sources'); if (src) src.innerHTML = sourcePills(r);
    const set = (id, v) => { const el = $(id); if (el) el.textContent = v; };
    set('#statRelayed', r.relayed); set('#statShadowed', r.shadowed); set('#statDropped', r.dropped);
  }

  async function saveSettings(patch) {
    const next = { ...state.settings, ...patch };
    state.settings = await api('PUT', '/settings', next);
    renderSide();
  }

  function appendLog(e) {
    const log = $('#log'); if (!log) return;
    const ts = new Date(e.at).toLocaleTimeString([], { hour12: false });
    const el = document.createElement('div'); el.className = 'e';
    el.innerHTML = `<span class="ts">${ts}</span><span class="k ${esc(e.kind)}">${esc(e.kind)}</span><span>${e.platform ? `<span class="tag ${esc(e.platform)}">${e.platform === 'YouTube' ? 'YT' : 'TW'}</span>` : ''}${e.author ? `<strong>${esc(e.author)}</strong>: ` : ''}${esc(e.text)}${e.detail ? ` <span class="detail">— ${esc(e.detail)}</span>` : ''}</span>`;
    const atBottom = log.scrollTop + log.clientHeight >= log.scrollHeight - 8;
    log.appendChild(el);
    while (log.children.length > 400) log.removeChild(log.firstChild);
    if (atBottom) log.scrollTop = log.scrollHeight;
    logSeq = Math.max(logSeq, e.seq);
  }
  async function loadLog() {
    const entries = await api('GET', '/log?after=0');
    entries.forEach(appendLog);
    const log = $('#log'); if (log) log.scrollTop = log.scrollHeight;
  }
  function connectEvents() {
    if (es) es.close();
    es = new EventSource('/api/events');
    es.onmessage = ev => { try { const e = JSON.parse(ev.data); if (e.seq > logSeq) appendLog(e); } catch {} };
    es.onerror = () => { es.close(); setTimeout(connectEvents, 3000); };
  }

  // ---------- STREAM SUMMARIES ----------
  function sessionBlock(s) {
    if (!s) return '<p class="small muted">Nothing yet. A summary appears here after each relay run, and under Streams for earlier ones.</p>';
    const when = new Date(s.startedAt).toLocaleString([], { weekday: 'short', day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' });
    const stat = (v, l) => `<div class="stat"><div class="v">${v}</div><div class="l">${l}</div></div>`;
    return `
      <p class="small muted" style="margin:0 0 8px">${esc(when)} · ${s.minutes} min${s.shadowMode ? ' · shadow mode' : ''}</p>
      <div class="row">
        ${stat(s.twitchIn + s.youTubeIn, 'messages in')}
        ${stat(s.shadowMode ? s.shadowed : s.relayedToTwitch + s.relayedToYouTube, s.shadowMode ? 'would relay' : 'relayed')}
        ${stat(s.dropped, 'dropped')}
        ${stat(s.quotaUnitsUsed, 'YT units')}
        ${stat(s.uniqueChatters, 'chatters')}
      </div>
      ${s.topChatters && s.topChatters.length ? `<p class="small muted" style="margin:8px 0 0">Top chatters: ${s.topChatters.slice(0, 5).map(c => `<strong>${esc(c.name)}</strong> <span class="muted">(${c.platform === 'YouTube' ? 'YT' : 'TW'})</span> ${c.messages}`).join(' · ')}</p>` : ''}`;
  }
  async function renderStreams() {
    main.innerHTML = '<h1>Streams</h1><p class="lead">One summary per relay run: what came in, what went through, what it cost. Kept for the last 60 runs.</p><div id="streamList" class="muted small">Loading…</div>';
    let list = [];
    try { list = await api('GET', '/sessions'); } catch (e) { $('#streamList').textContent = e.message; return; }
    if (state.relay.running && state.session) list = [{ ...state.session, live: true }, ...list];
    if (list.length === 0) { $('#streamList').innerHTML = '<div class="card"><p class="small muted">No runs yet. Start the relay, stream, stop it, and the summary lands here.</p></div>'; return; }
    const kv = (obj) => Object.entries(obj || {}).sort((a, b) => b[1] - a[1]).map(([k, v]) => `<span class="pill">${esc(k)} · ${v}</span>`).join(' ') || '<span class="muted">none</span>';
    $('#streamList').innerHTML = list.map(s => `
      <div class="card">
        <div class="row" style="justify-content:space-between">
          <h2 style="margin:0">${new Date(s.startedAt).toLocaleString([], { weekday: 'short', day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' })} ${s.live ? '<span class="pill"><span class="dot ok"></span>live now</span>' : ''}</h2>
          ${s.live ? '' : `<a class="btn sm" href="/api/sessions/${encodeURIComponent(s.id)}/csv">Download CSV</a>`}
        </div>
        ${sessionBlock(s)}
        <details style="margin-top:10px"><summary class="small muted" style="cursor:pointer">Details</summary>
          <p class="small" style="margin:8px 0 4px"><strong>Relayed:</strong> ${s.relayedToYouTube} to YouTube · ${s.relayedToTwitch} to Twitch · ${s.shadowed} shadowed</p>
          <p class="small" style="margin:4px 0"><strong>Dropped because:</strong> ${kv(s.dropReasons)}</p>
          <p class="small" style="margin:4px 0"><strong>Events:</strong> ${kv(s.events)}</p>
          <p class="small" style="margin:4px 0"><strong>Top chatters:</strong> ${(s.topChatters || []).map(c => `<span class="pill">${esc(c.platform === 'YouTube' ? 'YT' : 'TW')} ${esc(c.name)} · ${c.messages}</span>`).join(' ') || '<span class="muted">none</span>'}</p>
        </details>
      </div>`).join('');
  }

  // ---------- OVERLAY & DOCK ----------
  function renderOverlay() {
    const o = state.settings.overlay, s = state.settings;
    const overlayUrl = state.overlayUrl, dockUrl = state.baseUrl + '/dock.html';
    const check = (id, label, on, hint) => `<label class="check"><input type="checkbox" id="${id}" ${on ? 'checked' : ''}><span>${label}${hint ? ` <small>${hint}</small>` : ''}</span></label>`;
    main.innerHTML = `
      <h1>Overlay &amp; dock</h1>
      <p class="lead">The overlay is the merged chat for your stream. The dock is the same chat for you, with moderation buttons and a send box, made for an OBS custom browser dock.</p>
      <div class="grid-2">
        <div class="card">
          <h2>Overlay appearance</h2>
          <label class="field"><span>Theme</span>
            <select id="ovTheme">${['clean', 'bubbles', 'compact'].map(t => `<option value="${t}" ${o.theme === t ? 'selected' : ''}>${t}</option>`).join('')}</select></label>
          <div class="row" style="gap:16px;flex-wrap:wrap">
            <label class="field" style="max-width:120px"><span>Font size</span><input type="number" id="ovSize" min="10" max="48" value="${o.fontSize}"></label>
            <label class="field" style="max-width:120px"><span>Max lines</span><input type="number" id="ovMax" min="1" max="50" value="${o.maxMessages}"></label>
            <label class="field" style="max-width:140px"><span>Fade after (s, 0 = never)</span><input type="number" id="ovFade" min="0" max="3600" value="${o.fadeSeconds}"></label>
            <label class="field" style="max-width:140px"><span>Newest at</span><select id="ovAlign"><option value="bottom" ${o.align === 'bottom' ? 'selected' : ''}>bottom</option><option value="top" ${o.align === 'top' ? 'selected' : ''}>top</option></select></label>
          </div>
          ${check('ovAvatars', 'Avatars', o.showAvatars)}
          ${check('ovBadges', 'Badges', o.showBadges, 'mod, VIP, subscriber, member')}
          ${check('ovPlatform', 'Platform tag', o.showPlatform, 'TW / YT')}
          ${check('ovEmotes', 'Twitch emotes as images', o.showEmotes)}
          ${check('ovEvents', 'Events', o.showEvents, 'Super Chats, subs, raids, cheers, memberships')}
          ${check('ovAnimate', 'Slide-in animation', o.animate)}
          <p class="small muted">Changes save as you make them and show in the preview and in OBS within a few seconds.</p>
        </div>
        <div class="card">
          <h2>Preview</h2>
          <div style="background:repeating-conic-gradient(#20242e 0 25%, #171a22 0 50%) 0 0/24px 24px;border-radius:10px;overflow:hidden;height:420px">
            <iframe id="ovPreview" src="overlay.html" style="width:100%;height:100%;border:0"></iframe>
          </div>
          <div class="row" style="margin-top:10px;flex-wrap:wrap;gap:6px">
            <button class="btn sm" data-test="Chat|Twitch">Twitch chat</button>
            <button class="btn sm" data-test="Chat|YouTube">YouTube chat</button>
            <button class="btn sm" data-test="SuperChat|YouTube">Super Chat</button>
            <button class="btn sm" data-test="Membership|YouTube">Member</button>
            <button class="btn sm" data-test="Sub|Twitch">Sub</button>
            <button class="btn sm" data-test="Cheer|Twitch">Cheer</button>
            <button class="btn sm" data-test="Raid|Twitch">Raid</button>
          </div>
          <p class="small muted">Test messages go through the real pipeline, so they also appear in the dock and the activity log. In shadow mode nothing is posted.</p>
        </div>
        <div class="card">
          <h2>Add to OBS</h2>
          <p class="small"><strong>Overlay</strong>: Sources, +, Browser. URL below, width 420, height 700, tick "Shutdown source when not visible" off. Resize in the preview.</p>
          <div class="row"><input type="text" readonly value="${esc(overlayUrl)}" id="ovUrl"><button class="btn sm" data-copy="ovUrl">Copy</button></div>
          <p class="small" style="margin-top:12px"><strong>Dock</strong>: View, Docks, Custom Browser Docks. Name it Crosstalk, paste the URL, Apply. Drag it next to your other docks.</p>
          <div class="row"><input type="text" readonly value="${esc(dockUrl)}" id="dockUrl"><button class="btn sm" data-copy="dockUrl">Copy</button> <a class="btn sm" href="dock.html" target="_blank">Open</a></div>
          <p class="small muted" style="margin-top:10px">Query parameters override the saved look for one source, for example <code>?theme=compact&amp;size=16&amp;events=0</code>. Handy for a second, smaller overlay.</p>
        </div>
        <div class="card">
          <h2>Event announcements</h2>
          ${check('annEvents', 'Announce events in the other chat', s.announceEvents, 'A YouTube Super Chat is announced in Twitch chat and a Twitch sub in YouTube chat. Follows the direction switches and costs YouTube quota like any other line.')}
          <label class="field"><span>Announcement template. Placeholders: <code>{platform}</code> <code>{author}</code> <code>{event}</code> <code>{text}</code></span><input type="text" id="eventFormat" value="${esc(s.eventFormat)}"></label>
          <button class="btn" id="saveEventFormat">Save template</button>
          <p class="small muted" style="margin-top:10px">Moderators and the streamer can also type <code>!both your message</code> in either chat to say something on both platforms at once.</p>
        </div>
      </div>`;

    const saveOverlay = async patch => {
      try { await saveSettings({ overlay: { ...state.settings.overlay, ...patch } }); }
      catch (e) { toast(e.message, 'bad'); }
    };
    $('#ovTheme').onchange = e => saveOverlay({ theme: e.target.value });
    $('#ovAlign').onchange = e => saveOverlay({ align: e.target.value });
    $('#ovSize').onchange = e => saveOverlay({ fontSize: +e.target.value });
    $('#ovMax').onchange = e => saveOverlay({ maxMessages: +e.target.value });
    $('#ovFade').onchange = e => saveOverlay({ fadeSeconds: +e.target.value });
    const bools = { ovAvatars: 'showAvatars', ovBadges: 'showBadges', ovPlatform: 'showPlatform', ovEmotes: 'showEmotes', ovEvents: 'showEvents', ovAnimate: 'animate' };
    Object.entries(bools).forEach(([id, key]) => { $('#' + id).onchange = e => saveOverlay({ [key]: e.target.checked }); });
    $('#annEvents').onchange = e => saveSettings({ announceEvents: e.target.checked }).catch(err => toast(err.message, 'bad'));
    $('#saveEventFormat').onclick = async () => { try { await saveSettings({ eventFormat: $('#eventFormat').value }); toast('Template saved', 'ok'); } catch (e) { toast(e.message, 'bad'); } };
    document.querySelectorAll('[data-copy]').forEach(b => b.onclick = () => { navigator.clipboard.writeText($('#' + b.dataset.copy).value); toast('Copied', 'ok'); });
    const names = ['Dave_Smith', 'pixelqueen', 'gg_mike', 'Aurora', 'nightowl42'];
    const lines = ['hello from the other side', 'that was insane LUL', 'what game is this?', 'gg', 'first time here, love the stream', 'can you do that again?'];
    document.querySelectorAll('[data-test]').forEach(b => b.onclick = async () => {
      const [kind, platform] = b.dataset.test.split('|');
      const author = names[Math.floor(Math.random() * names.length)];
      const text = kind === 'Chat' || Math.random() < 0.6 ? lines[Math.floor(Math.random() * lines.length)] : '';
      try { await api('POST', '/relay/inject', { platform, author, text, kind }); } catch (e) { toast(e.message, 'bad'); }
    });
  }

  // ---------- SETTINGS ----------
  function renderSettings() {
    const s = state.settings, c = state.credentials;
    main.innerHTML = `
      <h1>Settings</h1>
      ${updateBanner()}
      <p class="lead">Filtering keeps noise off the other platform and keeps YouTube quota for messages that matter.</p>
      <div class="grid-2">
        <div class="card">
          <h2>Message format</h2>
          <label class="field"><span>Template. Placeholders: <code>{platform}</code> <code>{author}</code> <code>{text}</code></span><input type="text" id="format" value="${esc(s.format)}"></label>
          <label class="field"><span>Maximum relayed length (YouTube allows 200)</span><input type="number" id="maxLen" min="20" max="500" value="${s.maxMessageLength}"></label>
        </div>
        <div class="card">
          <h2>Filters</h2>
          <label class="check"><input type="checkbox" id="dropCommands" ${s.dropCommands ? 'checked' : ''}><span>Drop commands <small>Lines starting with ! or /</small></span></label>
          <label class="check"><input type="checkbox" id="dropEmote" ${s.dropEmoteOnly ? 'checked' : ''}><span>Drop emote-only lines <small>No letters or digits</small></span></label>
          <label class="check"><input type="checkbox" id="dropDup" ${s.dropDuplicates ? 'checked' : ''}><span>Drop repeats <small>Same author, same text within the window</small></span></label>
          <label class="field"><span>Repeat window (seconds)</span><input type="number" id="dupWin" min="0" max="600" value="${s.duplicateWindowSeconds}"></label>
          <label class="field"><span>Ignored authors (one per line, other bots usually)</span><textarea id="ignored" rows="5">${esc(s.ignoredAuthors.join('\n'))}</textarea></label>
        </div>
        <div class="card">
          <h2>YouTube quota budget</h2>
          <label class="field"><span>Daily limit on your Google project (default 10,000; raise only if Google granted more)</span><input type="number" id="qLimit" min="1000" step="100" value="${s.quotaLimit}"></label>
          <label class="field"><span>Reserve: never spend below this</span><input type="number" id="qReserve" min="0" step="50" value="${s.quotaReserve}"></label>
          <label class="field"><span>Conserve below: only relay mentions of the streamer under this</span><input type="number" id="qConserve" min="0" step="50" value="${s.conserveBelow}"></label>
          <h3 style="margin:14px 0 6px">Make it last a long stream</h3>
          <p class="small muted" style="margin:0 0 8px">Each post to YouTube costs 20 units, so 10,000 units is 500 posts a day at most, and reading YouTube chat through the API spends more on top. These two settings stretch the budget: group Twitch messages so one post carries several, and cap how many posts go out an hour. The streamer's own lines, mod messages and events always go first; the OBS overlay shows every message regardless.</p>
          <label class="field"><span>Group Twitch chat into one YouTube post every N seconds (0 = one post per message)</span><input type="number" id="batchWin" min="0" max="60" step="1" value="${s.batchWindowSeconds}"></label>
          <label class="field"><span>Max posts to YouTube per hour (0 = no cap; 40 an hour lasts a 10-hour stream)</span><input type="number" id="postCap" min="0" max="2000" step="5" value="${s.maxPostsPerHour}"></label>
          <details style="margin-top:8px"><summary class="small" style="cursor:pointer">Need more than 10,000 units a day?</summary>
            <div class="small muted" style="margin-top:8px;line-height:1.5">
              <p style="margin:0 0 6px">10,000 units is 500 posts to YouTube a day before reading costs, and reading chat through the API costs roughly 1,000 to 1,700 units an hour. Grouping and the hourly cap above stretch it; ask Google for more if you still see Conserve or Exhausted most days.</p>
              <p style="margin:0 0 6px"><strong>1.</strong> Check real usage on Google's side: <a href="https://console.cloud.google.com/apis/api/youtube.googleapis.com/quotas" target="_blank" rel="noopener">YouTube Data API v3 → Quotas</a> in the Cloud console, with your Crosstalk project selected. The row that matters is <em>Queries per day</em>.</p>
              <p style="margin:0 0 6px"><strong>2.</strong> Google only raises it after a short review. Fill in the <a href="https://support.google.com/youtube/contact/yt_api_form" target="_blank" rel="noopener">YouTube API Services quota extension form</a>. Describe Crosstalk honestly: a chat relay running on your own PC that reads your live chat and posts cross-platform messages into it, used by you alone, no data stored or shared. Mention your channel and the daily units you actually need.</p>
              <p style="margin:0"><strong>3.</strong> Expect anywhere from a few days to a few weeks. When Google confirms the new limit, enter it in <em>Daily limit</em> above so Crosstalk's counter matches.</p>
            </div>
          </details>
        </div>
        <div class="card">
          <h2>Relay blocklist</h2>
          <p class="small muted">People on this list are never relayed, on either platform, matched by name. Bans and timeouts on Twitch and YouTube are added automatically while the relay runs. Moderators can also type <code>!relayblock name</code>, <code>!relayunblock name</code> or <code>!relayblocked</code> in either chat.</p>
          <div class="row"><input type="text" id="blockName" placeholder="name to block" style="max-width:240px"><button class="btn" id="blockAdd">Block</button></div>
          <div id="blockList" class="small" style="margin-top:10px"></div>
        </div>
        <div class="card">
          <h2>Shared word and link filters</h2>
          <p class="small muted">One set of rules for both chats. A message that hits a rule is never relayed; it can also be deleted, or the person timed out, on the platform it was posted on. Moderators and you are never filtered. Moderators can also type <code>!relayfilter add phrase</code>, <code>!relayfilter remove phrase</code> or <code>!relayfilter list</code> in either chat.</p>
          <label class="field"><span>Blocked words or phrases, one per line (a single word matches whole words only)</span><textarea id="fWords" rows="4" style="width:100%;font-family:inherit">${esc((s.filters.blockedWords || []).join('\n'))}</textarea></label>
          <label class="check"><input type="checkbox" id="fLinks" ${s.filters.blockLinks ? 'checked' : ''}><span>Block links</span></label>
          <div class="row">
            <label class="field" style="max-width:260px"><span>Links are allowed for</span><select id="fLinksFor"><option value="subscribers" ${s.filters.linksAllowedFor === 'subscribers' ? 'selected' : ''}>mods, subscribers, members and VIPs</option><option value="mods" ${s.filters.linksAllowedFor === 'mods' ? 'selected' : ''}>mods only</option></select></label>
            <label class="field" style="flex:1"><span>Allowed sites, comma separated (subdomains included)</span><input type="text" id="fDomains" placeholder="youtube.com, twitch.tv, clips.twitch.tv" value="${esc((s.filters.allowedDomains || []).join(', '))}"></label>
          </div>
          <div class="row">
            <label class="field" style="max-width:320px"><span>When a message hits a rule</span><select id="fAction"><option value="drop" ${s.filters.action === 'drop' ? 'selected' : ''}>Do not relay it (nothing else)</option><option value="delete" ${s.filters.action === 'delete' ? 'selected' : ''}>Also delete it on its own platform</option><option value="timeout" ${s.filters.action === 'timeout' ? 'selected' : ''}>Delete it and time the person out</option></select></label>
            <label class="field" style="max-width:200px"><span>Timeout (seconds)</span><input type="number" id="fTimeout" min="1" max="1209600" value="${s.filters.timeoutSeconds}"></label>
          </div>
          <p class="small muted">Deleting or timing out on YouTube costs 50 quota units each. On Twitch it is free. Crosstalk needs the streamer's own Twitch account authorised for this.</p>
          <div class="row"><input type="text" id="fTry" placeholder="try a message against the rules" style="flex:1"><button class="btn sm" id="fTryBtn">Test</button><span class="small muted" id="fTryRes"></span></div>
        </div>
        <div class="card">
          <h2>Linked viewers</h2>
          <p class="small muted">A viewer types <code>!link</code> in one chat, gets a code, and types <code>!link CODE</code> in the other chat. Crosstalk then knows both accounts are the same person: a ban or timeout on one platform is applied to the other too, and a dock block covers both. <code>!unlink</code> undoes it. Replies on YouTube cost 20 units.</p>
          <label class="check"><input type="checkbox" id="allowLink" ${s.allowLinkCommand ? 'checked' : ''}><span>Allow <code>!link</code></span></label>
          <label class="check"><input type="checkbox" id="mirrorBans" ${s.mirrorBans ? 'checked' : ''}><span>Mirror bans and timeouts between linked accounts <small>Twitch bans can be lifted from either side; YouTube bans can only be lifted in YouTube Studio.</small></span></label>
          <div id="linkList" class="small" style="margin-top:10px"></div>
        </div>
        <div class="card">
          <h2>Automation</h2>
          <label class="check"><input type="checkbox" id="autoStart" ${s.autoStart ? 'checked' : ''}><span>Start the relay when the Twitch stream goes live <small>Uses Twitch's free live/offline signal. Also looks for the YouTube broadcast a few times (50 units per look) so its chat is selected without a click.</small></span></label>
          <label class="check"><input type="checkbox" id="autoStop" ${s.autoStop ? 'checked' : ''}><span>Stop the relay after the Twitch stream ends</span></label>
          <label class="field" style="max-width:220px"><span>Wait before stopping (minutes)</span><input type="number" id="autoStopDelay" min="0" max="120" value="${s.autoStopDelayMinutes}"></label>
          <label class="check"><input type="checkbox" id="autoYt" ${s.autoDetectYouTube ? 'checked' : ''}><span>Look for the YouTube broadcast on auto start</span></label>
          <p class="small muted">Status: <strong>${esc(state.autoStart.state)}</strong>${state.autoStart.detail ? ' · ' + esc(state.autoStart.detail) : ''}</p>
        </div>
        <div class="card">
          <h2>Discord alerts</h2>
          <p class="small muted">Crosstalk posts to a Discord channel when something needs you mid-stream: a chat reader that cannot reconnect, a sign-in that expired, quota running low. Make a webhook in Discord: channel settings → Integrations → Webhooks → New Webhook → Copy Webhook URL.</p>
          ${c.discord.configured
            ? `<div class="row"><span class="pill"><span class="dot ok"></span>Webhook saved (${esc(c.discord.hint)})</span><button class="btn sm" id="discordTest">Send a test</button><button class="btn danger sm" id="discordRemove">Remove</button></div>`
            : `<div class="row"><input type="password" id="discordUrl" placeholder="https://discord.com/api/webhooks/…" style="flex:1"><button class="btn primary" id="discordSave">Save</button></div>`}
          <div style="margin-top:10px">
            <label class="check"><input type="checkbox" id="alDisc" ${s.alerts.disconnects ? 'checked' : ''}><span>Reader down for over a minute, sign-in expired, YouTube chat ended</span></label>
            <label class="check"><input type="checkbox" id="alQuota" ${s.alerts.quota ? 'checked' : ''}><span>YouTube quota low or used up</span></label>
            <label class="check"><input type="checkbox" id="alSummary" ${s.alerts.summary ? 'checked' : ''}><span>Stream summary when the relay stops</span></label>
            <label class="check"><input type="checkbox" id="alStart" ${s.alerts.startStop ? 'checked' : ''}><span>Relay started / stopped</span></label>
          </div>
        </div>
        <div class="card">
          <h2>This computer</h2>
          <label class="check"><input type="checkbox" id="startWithWindows" ${state.startup.enabled ? 'checked' : ''} ${state.startup.supported ? '' : 'disabled'}><span>Start Crosstalk with Windows <small>${state.startup.supported ? 'Starts hidden in the tray at sign-in. Remove it any time from Task Manager > Startup apps.' : 'Available when running the published Crosstalk.exe.'}</small></span></label>
          <label class="check"><input type="checkbox" id="checkUpdates" ${s.checkForUpdates ? 'checked' : ''}><span>Check for updates <small>Asks GitHub for the newest release every few hours. Nothing is downloaded until you click Update.</small></span></label>
          <p class="small muted">Running v${esc(state.version)}${state.update.checkedAt ? ` · last checked ${new Date(state.update.checkedAt).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}${state.update.error ? ' (' + esc(state.update.error) + ')' : state.update.latestVersion ? ' · newest release v' + esc(state.update.latestVersion) : ''}` : ''} <button class="btn sm" id="checkNow">Check now</button>${state.updater && state.updater.canRollBack ? ` <button class="btn sm" id="rollBack" title="Puts the previous Crosstalk.exe back and restarts">Roll back to v${esc(state.updater.previousVersion || 'previous')}</button>` : ''}</p>
          <p class="small muted">Crosstalk lives in the notification area while it runs. Closing the browser tab does not stop it; use the tray icon's Exit.</p>
        </div>
        <div class="card">
          <h2>Accounts</h2>
          <p class="small">Twitch: ${c.twitch.authorized ? `<strong>${esc(c.twitch.accountName)}</strong>` : '<span class="muted">not linked</span>'}<br>Twitch bot: ${c.twitchBot.authorized ? `<strong>${esc(c.twitchBot.accountName)}</strong>` : '<span class="muted">none, posting as the streamer</span>'}<br>YouTube: ${c.youTube.authorized ? `<strong>${esc(c.youTube.accountName)}</strong>` : '<span class="muted">not linked</span>'}</p>
          <div class="row">
            <button class="btn danger sm" id="dropTwitch">Disconnect Twitch</button>
            ${c.twitchBot.authorized ? '<button class="btn danger sm" id="dropBot">Remove Twitch bot</button>' : ''}
            <button class="btn danger sm" id="dropYt">Disconnect YouTube</button>
            <button class="btn sm" id="resetQuota" title="Only if you know the counter is wrong, e.g. after Google granted a quota increase mid-day.">Reset quota counter</button>
          </div>
          <p class="small muted" style="margin-top:10px">Disconnecting removes the saved keys and tokens from this computer. It does not delete your Twitch application or Google project; revoke access on those sites too if you want it gone everywhere.</p>
        </div>
      </div>
      <div class="row"><button class="btn primary" id="save">Save settings</button><span id="saved" class="muted small"></span></div>`;
    $('#save').onclick = async () => {
      try {
        await saveSettings({
          format: $('#format').value, maxMessageLength: +$('#maxLen').value,
          dropCommands: $('#dropCommands').checked, dropEmoteOnly: $('#dropEmote').checked, dropDuplicates: $('#dropDup').checked,
          duplicateWindowSeconds: +$('#dupWin').value, ignoredAuthors: $('#ignored').value.split('\n').map(x => x.trim()).filter(Boolean),
          quotaLimit: +$('#qLimit').value, quotaReserve: +$('#qReserve').value, conserveBelow: +$('#qConserve').value,
          batchWindowSeconds: +$('#batchWin').value, maxPostsPerHour: +$('#postCap').value,
        });
        toast('Settings saved', 'ok'); await refresh();
      } catch (e) { toast(e.message, 'bad'); }
    };
    $('#autoStart').onchange = e => saveSettings({ autoStart: e.target.checked }).then(() => toast(e.target.checked ? 'Crosstalk will start the relay when Twitch goes live' : 'Auto start off', 'ok')).catch(err => toast(err.message, 'bad'));
    $('#autoStop').onchange = e => saveSettings({ autoStop: e.target.checked });
    $('#autoStopDelay').onchange = e => saveSettings({ autoStopDelayMinutes: +e.target.value });
    $('#autoYt').onchange = e => saveSettings({ autoDetectYouTube: e.target.checked });
    const alertPatch = patch => saveSettings({ alerts: { ...state.settings.alerts, ...patch } }).catch(err => toast(err.message, 'bad'));
    $('#alDisc').onchange = e => alertPatch({ disconnects: e.target.checked });
    $('#alQuota').onchange = e => alertPatch({ quota: e.target.checked });
    $('#alSummary').onchange = e => alertPatch({ summary: e.target.checked });
    $('#alStart').onchange = e => alertPatch({ startStop: e.target.checked });
    const dSave = $('#discordSave'); if (dSave) dSave.onclick = async () => {
      try { await api('PUT', '/discord', { webhookUrl: $('#discordUrl').value }); toast('Webhook saved', 'ok'); await refresh(); } catch (e) { toast(e.message, 'bad'); }
    };
    const dTest = $('#discordTest'); if (dTest) dTest.onclick = async () => {
      dTest.disabled = true; try { await api('POST', '/discord/test'); toast('Sent. Check the Discord channel.', 'ok'); } catch (e) { toast(e.message, 'bad'); } dTest.disabled = false;
    };
    const dRemove = $('#discordRemove'); if (dRemove) dRemove.onclick = async () => { if (confirm('Remove the saved Discord webhook?')) { await api('DELETE', '/discord'); await refresh(); } };
    $('#startWithWindows').onchange = async e => {
      try { const r = await api('PUT', '/startup', { enabled: e.target.checked }); state.startup = r; toast(r.enabled ? 'Crosstalk will start with Windows' : 'Removed from Windows startup', 'ok'); }
      catch (err) { e.target.checked = !e.target.checked; toast(err.message, 'bad'); }
    };
    $('#checkUpdates').onchange = e => saveSettings({ checkForUpdates: e.target.checked });
    $('#checkNow').onclick = async () => {
      const b = $('#checkNow'); b.disabled = true; b.textContent = 'Checking…';
      try { state.update = await api('POST', '/update/check'); toast(state.update.available ? `v${state.update.latestVersion} is available` : state.update.error ? state.update.error : 'You have the newest version', state.update.available ? 'ok' : ''); }
      catch (err) { toast(err.message, 'bad'); }
      render();
    };
    wireUpdateBanner();
    const rb = $('#rollBack'); if (rb) rb.onclick = async () => {
      if (!confirm(`Go back to Crosstalk v${state.updater.previousVersion || 'previous'}? Crosstalk restarts and the relay stops for a few seconds.`)) return;
      try { state.updater = await api('POST', '/update/rollback'); } catch (e) { toast(e.message, 'bad'); return; }
      render(); waitForRestart();
    };
    const renderBlocklist = async () => {
      const list = await api('GET', '/blocklist');
      const el = $('#blockList'); if (!el) return;
      el.innerHTML = list.length === 0 ? '<span class="muted">Nobody is blocked.</span>' : list.map(e => `
        <div class="row" style="justify-content:space-between;padding:4px 0;border-top:1px solid var(--line)">
          <span><strong>${esc(e.displayName)}</strong> <span class="muted">· ${e.platform ? esc(e.platform) : 'all platforms'} · ${esc(e.source)}${e.until ? ` · until ${new Date(e.until).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}` : ''}</span></span>
          <button class="btn sm" data-unblock="${esc(e.id)}">Unblock</button>
        </div>`).join('');
      el.querySelectorAll('[data-unblock]').forEach(b => b.onclick = async () => { await api('DELETE', '/blocklist/' + encodeURIComponent(b.dataset.unblock)); renderBlocklist(); });
    };
    $('#blockAdd').onclick = async () => {
      try { await api('POST', '/blocklist', { name: $('#blockName').value }); $('#blockName').value = ''; renderBlocklist(); }
      catch (e) { toast(e.message, 'bad'); }
    };
    renderBlocklist();
    const filterPatch = patch => saveSettings({ filters: { ...state.settings.filters, ...patch } }).then(() => { state.settings.filters = { ...state.settings.filters, ...patch }; }).catch(err => toast(err.message, 'bad'));
    $('#fWords').onchange = e => filterPatch({ blockedWords: e.target.value.split('\n').map(w => w.trim()).filter(Boolean) });
    $('#fLinks').onchange = e => filterPatch({ blockLinks: e.target.checked });
    $('#fLinksFor').onchange = e => filterPatch({ linksAllowedFor: e.target.value });
    $('#fDomains').onchange = e => filterPatch({ allowedDomains: e.target.value.split(',').map(d => d.trim()).filter(Boolean) });
    $('#fAction').onchange = e => filterPatch({ action: e.target.value });
    $('#fTimeout').onchange = e => filterPatch({ timeoutSeconds: +e.target.value });
    $('#fTryBtn').onclick = async () => {
      const out = $('#fTryRes');
      try { const d = await api('POST', '/filters/test', { text: $('#fTry').value, subscriber: false }); out.textContent = d.hit ? `Blocked: ${d.hit.rule} "${d.hit.match}"` : 'Allowed'; }
      catch (e) { out.textContent = e.message; }
    };
    $('#allowLink').onchange = e => saveSettings({ allowLinkCommand: e.target.checked });
    $('#mirrorBans').onchange = e => saveSettings({ mirrorBans: e.target.checked });
    const renderLinks = async () => {
      const list = await api('GET', '/identities');
      const el = $('#linkList'); if (!el) return;
      el.innerHTML = list.length === 0 ? '<span class="muted">No linked viewers yet.</span>' : list.map(l => `
        <div class="row" style="justify-content:space-between;padding:4px 0;border-top:1px solid var(--line)">
          <span><strong>${esc(l.twitchName)}</strong> <span class="muted">(Twitch)</span> ↔ <strong>${esc(l.youTubeName)}</strong> <span class="muted">(YouTube) · ${new Date(l.linkedAt).toLocaleDateString()}</span></span>
          <button class="btn sm" data-unlink="${esc(l.id)}">Unlink</button>
        </div>`).join('');
      el.querySelectorAll('[data-unlink]').forEach(b => b.onclick = async () => { await api('DELETE', '/identities/' + encodeURIComponent(b.dataset.unlink)); renderLinks(); });
    };
    renderLinks();
    $('#dropTwitch').onclick = async () => { if (confirm('Remove the saved Twitch keys and sign out?')) { await api('DELETE', '/twitch'); activeStep = null; await refresh(); } };
    const dropBot = $('#dropBot'); if (dropBot) dropBot.onclick = async () => { if (confirm('Remove the bot account? Relayed lines will post as your own account.')) { await api('DELETE', '/twitch/bot'); await refresh(); } };
    $('#dropYt').onclick = async () => { if (confirm('Remove the saved Google keys and sign out?')) { await api('DELETE', '/youtube'); activeStep = null; await refresh(); } };
    $('#resetQuota').onclick = async () => { if (confirm('Reset today\'s YouTube quota counter to zero? Only do this if it is wrong.')) { await api('POST', '/quota/reset'); await refresh(); } };
  }

  // ---------- boot ----------
  refresh().then(connectEvents).catch(e => { main.innerHTML = `<div class="notice bad">Could not reach Crosstalk: ${esc(e.message)}</div>`; });
  setInterval(() => { if (view === 'dashboard') api('GET', '/status').then(s => { state = s; renderSide(); updateDashboardLive(); }).catch(() => {}); }, 3000);
})();
