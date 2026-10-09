// Throwaway UI. Renders engine state; every control posts a command to /api/command.
'use strict';

let state = null;
let interacting = false; // true while a slider is dragged or a name is edited: skip re-renders
let pendingRender = false;

const $ = (sel) => document.querySelector(sel);
const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

async function command(cmd) {
  try {
    const r = await fetch('/api/command', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(cmd) });
    if (!r.ok) {
      const body = await r.json().catch(() => ({}));
      alert(body.error || `Command failed (${r.status})`);
      return false;
    }
    return true;
  } catch (e) {
    alert('Mixer not reachable: ' + e.message);
    return false;
  }
}

// Throttle fader sends to one in flight per control.
const sendQueue = new Map();
function sendFader(target, bus, volume) {
  const key = target + '/' + bus;
  const entry = sendQueue.get(key);
  if (entry) { entry.next = volume; return; }
  const e = { next: null };
  sendQueue.set(key, e);
  command({ type: 'fader', target, bus, volume }).finally(() => {
    sendQueue.delete(key);
    if (e.next !== null) sendFader(target, bus, e.next);
  });
}

function faderHtml(target, bus, label, f, cls) {
  return `<div class="fader ${cls}">
    <span class="flabel">${label}</span>
    <span class="val" id="val-${target}-${bus}">${Math.round(f.volume)}</span>
    <input type="range" min="0" max="100" step="1" value="${f.volume}" data-target="${target}" data-bus="${bus}">
    <button class="mute ${f.muted ? 'on' : ''}" data-target="${target}" data-bus="${bus}" data-muted="${f.muted}">${f.muted ? 'Muted' : 'Mute'}</button>
  </div>`;
}

function nameHtml(id, name) {
  return `<div class="name" data-channel="${id}" title="Double-click to rename">${esc(name)}</div>`;
}

function render() {
  if (!state) return;
  if (interacting) { pendingRender = true; return; }
  pendingRender = false;
  const s = state;

  $('#backend').textContent = `Driver backend: ${s.backend}`;
  const probs = $('#problems');
  probs.classList.toggle('hidden', s.problems.length === 0);
  probs.innerHTML = s.problems.map(esc).join('<br>');

  // Master strip
  const m = s.master;
  const outOpts = s.outputs.map((d) => `<option value="${esc(d.id)}" ${m.outputDevice && d.id === m.outputDevice.id ? 'selected' : ''}>${esc(d.name)}</option>`).join('');
  $('#master').innerHTML = `
    <div class="name">Master</div>
    <div class="sub">Monitoring output</div>
    <select id="output-select">${m.outputDevice ? '' : '<option>(no output device)</option>'}${outOpts}</select>
    <div class="sub">Streaming: ${esc(m.streamName)} &rarr; ${m.streamEndpoint ? esc(m.streamEndpoint) : '<span class="warn">not mapped</span>'}</div>
    <div class="meter" title="Monitoring output"><div id="meter-monitor"></div></div>
    <div class="meter" title="Streaming output"><div id="meter-stream"></div></div>
    <div class="faders">
      ${faderHtml('master', 'monitor', 'Monitor', m.monitor, 'monitor')}
      ${faderHtml('master', 'stream', 'Stream', m.stream, 'stream')}
    </div>`;

  // Channel strips
  const strips = s.channels.map((c) => `
    <div class="strip">
      ${nameHtml(c.id, c.name)}
      <div class="sub" title="${esc(c.renderEndpoint)} / ${esc(c.captureEndpoint)}">${c.mapped ? `VAC Line ${c.line}` : `<span class="warn">Line ${c.line ?? '?'} not mapped</span>`}</div>
      <div class="meter"><div id="meter-${c.id}"></div></div>
      <div class="faders">
        ${faderHtml(c.id, 'monitor', 'Monitor', c.monitor, 'monitor')}
        ${faderHtml(c.id, 'stream', 'Stream', c.stream, 'stream')}
      </div>
    </div>`);

  const mic = s.mic;
  const inOpts = s.inputs.map((d) => `<option value="${esc(d.id)}" ${mic.inputDevice && d.id === mic.inputDevice.id ? 'selected' : ''}>${esc(d.name)}</option>`).join('');
  strips.push(`
    <div class="strip">
      ${nameHtml('Mic', mic.name)}
      <select id="mic-select">${mic.inputDevice ? '' : '<option>(no microphone)</option>'}${inOpts}</select>
      <div class="sub" title="${esc(mic.renderEndpoint)}">${mic.mapped ? `Out to VAC Line ${mic.line}` : `<span class="warn">Line ${mic.line ?? '?'} not mapped</span>`}</div>
      <div class="meter"><div id="meter-Mic"></div></div>
      <div class="faders">
        ${faderHtml('mic', 'main', 'Mic', mic.main, 'main')}
        ${faderHtml('mic', 'monitor', 'Sidetone', mic.monitor, 'monitor')}
        ${faderHtml('mic', 'stream', 'Stream', mic.stream, 'stream')}
      </div>
    </div>`);
  $('#strips').innerHTML = strips.join('');

  // ChatMix
  const game = s.channels.find((c) => c.id === 'Game');
  const chat = s.channels.find((c) => c.id === 'Chat');
  $('#cm-game').textContent = game ? game.name : 'Game';
  $('#cm-chat').textContent = chat ? chat.name : 'Chat';
  if (document.activeElement !== $('#chatmix')) $('#chatmix').value = Math.round(s.chatMix * 100);

  // Engine status
  $('#engine tbody').innerHTML = s.engine.map((e) => `<tr>
    <td>${esc(e.slot)}</td><td>${esc(e.deviceName || e.deviceId || '')}</td>
    <td class="state-${esc(e.state)}">${esc(e.state)}</td><td>${e.sampleRate || ''}</td>
    <td>${e.underruns}</td><td>${e.droppedFrames}</td><td>${e.correction ? ((e.correction - 1) * 1e6).toFixed(0) + ' ppm' : ''}</td>
    <td class="err">${esc(e.error || '')}</td></tr>`).join('');
  $('#settings-path').textContent = 'Settings: ' + s.settingsPath;
}

function setMeter(id, v) {
  const el = document.getElementById('meter-' + id);
  if (!el) return;
  // Map peak to a dB scale: -60 dB .. 0 dB
  const db = v > 0 ? 20 * Math.log10(v) : -100;
  const pct = Math.max(0, Math.min(100, ((db + 60) / 60) * 100));
  el.style.width = pct + '%';
}

// ---------- events (delegated, so re-renders don't need re-binding) ----------

document.addEventListener('pointerdown', (e) => { if (e.target.matches('input[type=range]')) interacting = true; });
document.addEventListener('pointerup', () => {
  if (!interacting || document.querySelector('.name input')) return;
  interacting = false;
  if (pendingRender) setTimeout(render, 300);
});

document.addEventListener('input', (e) => {
  const t = e.target;
  if (t.matches('.fader input[type=range]')) {
    const v = Number(t.value);
    const label = document.getElementById(`val-${t.dataset.target}-${t.dataset.bus}`);
    if (label) label.textContent = v;
    sendFader(t.dataset.target, t.dataset.bus, v);
  } else if (t.id === 'chatmix') {
    command({ type: 'chatmix', value: Number(t.value) / 100 });
  }
});

document.addEventListener('change', (e) => {
  const t = e.target;
  if (t.id === 'output-select') command({ type: 'output', id: t.value });
  else if (t.id === 'mic-select') command({ type: 'micInput', id: t.value });
  else if (t.matches('select.app-channel')) {
    command({ type: 'assignApp', pid: Number(t.dataset.pid), channel: t.value }).then(loadApps);
  }
});

document.addEventListener('click', (e) => {
  const t = e.target;
  if (t.matches('button.mute')) {
    command({ type: 'fader', target: t.dataset.target, bus: t.dataset.bus, muted: t.dataset.muted !== 'true' });
  } else if (t.matches('button.app-reset')) {
    command({ type: 'assignApp', pid: Number(t.dataset.pid), channel: 'default' }).then(loadApps);
  }
});

document.addEventListener('dblclick', (e) => {
  const el = e.target.closest('.name[data-channel]');
  if (!el || el.querySelector('input')) return;
  interacting = true;
  const old = el.textContent;
  el.innerHTML = `<input value="${esc(old)}" maxlength="40">`;
  const input = el.querySelector('input');
  input.focus();
  input.select();
  const finish = (save) => {
    interacting = false;
    if (save && input.value.trim() !== old) command({ type: 'rename', channel: el.dataset.channel, name: input.value.trim() });
    else render();
  };
  input.addEventListener('keydown', (k) => { if (k.key === 'Enter') input.blur(); if (k.key === 'Escape') { input.value = old; input.blur(); } });
  input.addEventListener('blur', () => finish(true), { once: true });
});

$('#refresh-apps').addEventListener('click', loadApps);
$('#reset-all').addEventListener('click', async () => {
  if (!confirm('Reset ALL apps to the Windows default output? This also clears per-app devices you set in Windows settings.')) return;
  await command({ type: 'resetAllApps' });
  loadApps();
});

// ---------- apps ----------

async function loadApps() {
  if (!state || (document.activeElement && document.activeElement.matches('select.app-channel'))) return;
  let apps = [];
  try { apps = await (await fetch('/api/apps')).json(); } catch { return; }
  const chans = state.channels;
  $('#apps tbody').innerHTML = apps.length === 0
    ? '<tr><td colspan="5" class="muted">No apps with audio sessions.</td></tr>'
    : apps.map((a) => `<tr>
      <td>${esc(a.displayName)}${a.displayName !== a.processName ? ` <span class="muted small">${esc(a.processName)}</span>` : ''}${a.active ? ' <span class="pill ok">playing</span>' : ''}</td>
      <td>${a.pid}</td>
      <td>${esc(a.playingOn.join(', '))}</td>
      <td><select class="app-channel" data-pid="${a.pid}">
        <option value="default" ${a.channel ? '' : 'selected'}>Default (${a.pinnedEndpoint ? 'pinned: ' + esc(a.pinnedEndpoint) : 'system'})</option>
        ${chans.map((c) => `<option value="${c.id}" ${a.channel === c.id ? 'selected' : ''}>${esc(c.name)}</option>`).join('')}
      </select></td>
      <td><button class="app-reset" data-pid="${a.pid}">Reset</button></td>
    </tr>`).join('');
}

// ---------- websocket ----------

function connect() {
  const ws = new WebSocket(`ws://${location.host}/ws`);
  const conn = $('#conn');
  ws.onopen = () => { conn.textContent = 'connected'; conn.className = 'pill ok'; };
  ws.onclose = () => {
    conn.textContent = 'disconnected'; conn.className = 'pill bad';
    setTimeout(connect, 1500);
  };
  ws.onmessage = (ev) => {
    const msg = JSON.parse(ev.data);
    if (msg.type === 'state') {
      const first = !state;
      state = msg.data;
      render();
      if (first) loadApps();
    } else if (msg.type === 'meters') {
      const m = msg.data;
      for (const [k, v] of Object.entries(m.sources)) setMeter(k, v);
      setMeter('monitor', m.monitor);
      setMeter('stream', m.stream);
    }
  };
}

connect();
setInterval(loadApps, 5000);
