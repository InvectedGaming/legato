// Throwaway test UI. It uses ONLY the public v1 contract (docs/API.md):
//   state:    WebSocket /api/v1/events (snapshot + versioned deltas + meters)
//   commands: REST /api/v1/... (PATCH/PUT/POST/DELETE), errors are RFC 7807 problem+json
// It renders what the server sends and does no audio math (dB, levels, drift, health all come from the server).
'use strict';

let state = null;        // v1 State, kept current by events
let info = null;         // GET /api/v1/version
let interacting = false; // true while a slider is dragged or a name is edited: skip re-renders
let pendingRender = false;

// Per-launch API token, injected by the server into this page (same-origin loads only). Sent explicitly with every call.
const token = document.querySelector('meta[name="audiomixer-token"]')?.content || '';
const authHeaders = () => (token ? { Authorization: 'Bearer ' + token } : {});

const $ = (sel) => document.querySelector(sel);
const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const fmtDb = (db) => (db === null || db === undefined ? '-inf dB' : `${db > 0 ? '+' : ''}${db.toFixed(1)} dB`);

// ---------- REST ----------

async function api(method, path, body) {
  try {
    const r = await fetch('/api/v1' + path, {
      method,
      headers: { ...authHeaders(), ...(body === undefined ? {} : { 'Content-Type': 'application/json' }) },
      body: body === undefined ? undefined : JSON.stringify(body),
    });
    const data = await r.json().catch(() => null);
    if (!r.ok) {
      const p = data || {};
      const fields = p.errors ? ' ' + Object.entries(p.errors).map(([k, v]) => `${k}: ${v.join(' ')}`).join('; ') : '';
      alert(`${p.title || 'Error'} (${p.code || r.status}): ${p.detail || ''}${fields}`);
      return null;
    }
    return data;
  } catch (e) {
    alert('Mixer not reachable: ' + e.message);
    return null;
  }
}

// One request in flight per control; the latest value wins.
const inflight = new Map();
function sendLatest(key, fn, value) {
  const entry = inflight.get(key);
  if (entry) { entry.next = value; entry.has = true; return; }
  const e = { next: null, has: false };
  inflight.set(key, e);
  fn(value).finally(() => {
    inflight.delete(key);
    if (e.has) sendLatest(key, fn, e.next);
  });
}

// target = channel id or "master"; mix = main | monitoring | streaming
function patchFader(target, mix, change) {
  return target === 'master'
    ? api('PATCH', '/master', { [mix]: change })
    : api('PATCH', `/channels/${target}`, { [mix]: change });
}

// ---------- render ----------

function faderHtml(target, mix, label, f) {
  return `<div class="fader ${mix}">
    <span class="flabel">${label}</span>
    <span class="val" id="val-${target}-${mix}" title="${esc(fmtDb(f.gainDb))}">${Math.round(f.volume)}</span>
    <input type="range" min="${info.limits.volumeMin}" max="${info.limits.volumeMax}" step="1" value="${f.volume}" data-target="${target}" data-mix="${mix}">
    <button class="mute ${f.muted ? 'on' : ''}" data-target="${target}" data-mix="${mix}" data-muted="${f.muted}">${f.muted ? 'Muted' : 'Mute'}</button>
  </div>`;
}

function nameHtml(kind, id, name) {
  return `<div class="name" data-kind="${kind}" data-id="${id}" title="Double-click to rename">${esc(name)}</div>`;
}

function lineHtml(v, prefix) {
  return v.mapped
    ? `${prefix}VAC Line ${v.line}`
    : `<span class="warn">Line ${v.line ?? '?'} not mapped</span>`;
}

function deviceOptions(list, selectedId, emptyLabel) {
  return (selectedId ? '' : `<option>${emptyLabel}</option>`) +
    list.map((d) => `<option value="${esc(d.id)}" ${d.selected ? 'selected' : ''}>${esc(d.name)}${d.isWindowsDefault ? ' (Windows default)' : ''}</option>`).join('');
}

function render() {
  if (!state || !info) return;
  if (interacting) { pendingRender = true; return; }
  pendingRender = false;
  const s = state;

  $('#backend').textContent = `Driver backend: ${s.engine.backend} | health: ${s.engine.status} | state v${s.version}`;
  const probs = $('#problems');
  probs.classList.toggle('hidden', s.engine.problems.length === 0);
  probs.innerHTML = s.engine.problems.map(esc).join('<br>');

  // Master strip
  const mon = s.master.monitoring;
  const str = s.master.streaming;
  $('#master').innerHTML = `
    <div class="name">Master</div>
    <div class="sub">${esc(mon.name)} output</div>
    <select id="output-select">${deviceOptions(s.devices.outputs, s.devices.selectedOutputId, '(no output device)')}</select>
    <div class="sub">${nameHtml('mix', 'streaming', str.name)} &rarr; ${str.virtualDevice ? lineHtml(str.virtualDevice, '') : ''}</div>
    <div class="meter" title="Monitoring output"><div id="meter-monitoring"></div></div>
    <div class="meter" title="Streaming output"><div id="meter-streaming"></div></div>
    <div class="faders">
      ${faderHtml('master', 'monitoring', 'Monitor', mon.fader)}
      ${faderHtml('master', 'streaming', 'Stream', str.fader)}
    </div>`;

  // Channel strips
  $('#strips').innerHTML = s.channels.map((c) => {
    const isMic = c.kind === 'microphone';
    return `<div class="strip">
      ${nameHtml('channel', c.id, c.name)}
      ${isMic ? `<select id="mic-select">${deviceOptions(s.devices.inputs, s.devices.selectedInputId, '(no microphone)')}</select>` : ''}
      <div class="sub" title="${esc(c.virtualDevice.appEndpoint)}">${lineHtml(c.virtualDevice, isMic ? 'Out to ' : '')}</div>
      <div class="meter"><div id="meter-${c.id}"></div></div>
      <div class="faders">
        ${c.main ? faderHtml(c.id, 'main', 'Mic', c.main) : ''}
        ${faderHtml(c.id, 'monitoring', isMic ? 'Sidetone' : 'Monitor', c.monitoring)}
        ${faderHtml(c.id, 'streaming', 'Stream', c.streaming)}
      </div>
      <div class="sub small" title="Total gain into each mix">mon ${esc(fmtDb(c.effective.monitoringDb))} / str ${esc(fmtDb(c.effective.streamingDb))}</div>
    </div>`;
  }).join('');

  // ChatMix
  const pairOptions = (selected) => info.limits.routableChannelIds.map((id) => {
    const n = s.channels.find((c) => c.id === id)?.name ?? id;
    return `<option value="${esc(id)}"${id === selected ? ' selected' : ''}>${esc(n)}</option>`;
  }).join('');
  for (const [sel, id] of [['#cm-left', s.chatMix.left], ['#cm-right', s.chatMix.right]]) {
    if (document.activeElement !== $(sel)) $(sel).innerHTML = pairOptions(id);
  }
  $('#cm-left-level').textContent = `${s.chatMix.leftLevel}%`;
  $('#cm-right-level').textContent = `${s.chatMix.rightLevel}%`;
  const cm = $('#chatmix');
  cm.min = info.limits.chatMixMin; cm.max = info.limits.chatMixMax;
  if (document.activeElement !== cm) cm.value = s.chatMix.balance;

  renderSessions();
  renderMic();
  if (typeof renderEq === 'function') renderEq(); // eq.js
  renderDeviceNames();

  // Engine status
  $('#engine tbody').innerHTML = s.engine.streams.map((e) => `<tr>
    <td>${esc(e.id)}</td><td>${esc(e.deviceName || e.deviceId || '')}</td>
    <td class="state-${esc(e.state)}">${esc(e.state)}</td><td>${e.sampleRate ?? ''}</td>
    <td>${e.underruns}</td><td>${e.droppedFrames}</td><td>${e.driftPpm === null ? '' : e.driftPpm + ' ppm'}</td>
    <td class="err">${esc(e.error || '')}</td></tr>`).join('');
}

function renderSessions() {
  if (document.activeElement && document.activeElement.matches('select.app-channel')) return;
  const routable = state.channels.filter((c) => info.limits.routableChannelIds.includes(c.id));
  const sessions = state.sessions;
  $('#apps tbody').innerHTML = sessions.length === 0
    ? '<tr><td colspan="5" class="muted">No apps with audio sessions.</td></tr>'
    : sessions.map((a) => `<tr>
      <td>${esc(a.displayName)}${a.displayName !== a.processName ? ` <span class="muted small">${esc(a.processName)}</span>` : ''}${a.active ? ' <span class="pill ok">playing</span>' : ''}</td>
      <td>${a.pid}</td>
      <td>${esc(a.playingOn.map((p) => p.name).join(', '))}</td>
      <td><select class="app-channel" data-pid="${a.pid}">
        <option value="" ${a.route === 'channel' ? '' : 'selected'}>Default (${a.route === 'otherDevice' ? 'pinned: ' + esc(a.pinnedDevice) : 'system'})</option>
        ${routable.map((c) => `<option value="${c.id}" ${a.channel === c.id ? 'selected' : ''}>${esc(c.name)}</option>`).join('')}
      </select></td>
      <td><button class="app-reset" data-pid="${a.pid}" ${a.route === 'default' ? 'disabled' : ''}>Reset</button></td>
    </tr>`).join('');
}

// ---------- mic processing (GET/PATCH /api/v1/channels/mic/processing; ranges from limits.micProcessing) ----------

// [stage, title, [[param, label, unit, limitsKey, step], ...]]
const MIC_STAGES = [
  ['inputGain', 'Input gain', [['gainDb', 'Gain', 'dB', 'inputGainDb', 0.5]]],
  ['highPass', 'High-pass', [['frequencyHz', 'Cutoff', 'Hz', 'highPassHz', 1]]],
  ['noiseSuppression', 'Noise suppression (AI)', [['strength', 'Strength', '%', 'noiseSuppressionStrength', 1]]],
  ['gate', 'Noise gate', [['thresholdDb', 'Threshold', 'dB', 'gateThresholdDb', 1], ['hysteresisDb', 'Hysteresis', 'dB', 'gateHysteresisDb', 0.5],
    ['attackMs', 'Attack', 'ms', 'gateAttackMs', 0.1], ['holdMs', 'Hold', 'ms', 'gateHoldMs', 10], ['releaseMs', 'Release', 'ms', 'gateReleaseMs', 5],
    ['rangeDb', 'Range', 'dB', 'gateRangeDb', 1]]],
  ['compressor', 'Compressor', [['amount', 'Amount', '%', 'compressorAmount', 1], ['thresholdDb', 'Threshold', 'dB', 'compressorThresholdDb', 0.5],
    ['ratio', 'Ratio', ':1', 'compressorRatio', 0.1], ['attackMs', 'Attack', 'ms', 'compressorAttackMs', 0.5],
    ['releaseMs', 'Release', 'ms', 'compressorReleaseMs', 5], ['kneeDb', 'Knee', 'dB', 'compressorKneeDb', 0.5], ['makeupDb', 'Makeup', 'dB', 'compressorMakeupDb', 0.5]]],
  ['limiter', 'Limiter', [['ceilingDb', 'Ceiling', 'dB', 'limiterCeilingDb', 0.1], ['releaseMs', 'Release', 'ms', 'limiterReleaseMs', 1]]],
];

function renderMic() {
  if (!info.capabilities.micProcessing || !state.micProcessing) return;
  $('#mic-panel').classList.remove('hidden');
  const mp = state.micProcessing;
  const lim = info.limits.micProcessing;
  $('#mic-enabled').checked = mp.enabled;
  const ns = mp.noiseSuppression;
  $('#mic-status').textContent = `Chain: ${mp.order.join(' > ')}. Added latency now: ${mp.latencyMs} ms. ` +
    `Denoiser (${ns.engine}): ${ns.active ? 'active.' : (ns.status || 'inactive.')}`;
  $('#mic-stages').innerHTML = MIC_STAGES.map(([stage, title, params]) => {
    const st = mp[stage];
    const manual = stage !== 'compressor' || st.mode === 'manual';
    const rows = params.map(([p, label, unit, key, step]) => {
      if (stage === 'compressor' && (p === 'amount') === manual) return ''; // simple mode: amount only; manual: the rest
      const r = lim[key];
      return `<div class="mic-param"><span>${label}</span>
        <input type="range" min="${r.min}" max="${r.max}" step="${step}" value="${st[p]}" data-mic-stage="${stage}" data-mic-param="${p}">
        <span class="v" id="mpv-${stage}-${p}">${st[p]} ${unit}</span></div>`;
    }).join('');
    const extra = stage === 'compressor'
      ? `<select id="mic-comp-mode"><option value="simple"${manual ? '' : ' selected'}>simple</option><option value="manual"${manual ? ' selected' : ''}>manual</option></select>
         <div class="muted small">in effect: ${st.effective.thresholdDb} dB, ${st.effective.ratio}:1, makeup ${st.effective.makeupDb} dB</div>`
      : '';
    return `<div class="mic-stage ${st.enabled ? '' : 'off'}">
      <h3><input type="checkbox" data-mic-stage="${stage}" ${st.enabled ? 'checked' : ''}> ${title}</h3>${extra}${rows}</div>`;
  }).join('');
}

function renderMicMeters(m) {
  setMeter('mp-input', m.input);
  setMeter('mp-output', m.output);
  const g = $('#mp-gate');
  g.textContent = m.gateOpen ? 'gate open' : 'gate closed';
  g.className = 'pill ' + (m.gateOpen ? 'open' : 'closed');
  $('#mp-gate-gr').textContent = m.gateReductionDb;
  $('#mp-comp-gr').textContent = m.compressorReductionDb;
  $('#mp-lim-gr').textContent = m.limiterReductionDb;
  $('#mp-vad').textContent = m.voiceProbability === null ? '-' : m.voiceProbability.toFixed(2);
}

const patchMic = (body) => api('PATCH', '/channels/mic/processing', body);
// Windows names of the cables (rename helper). Everything shown comes from state.deviceNames.
function renderDeviceNames() {
  const d = state.deviceNames;
  if (!d) return;
  const pill = $('#helper-status');
  pill.textContent = d.helperAvailable ? `helper ${d.helperVersion} (${d.method})` : 'helper not available: ' + (d.helperError || 'unknown reason');
  pill.className = 'pill ' + (d.helperAvailable ? 'ok' : 'bad');
  pill.title = d.helperError || '';
  if (document.activeElement !== $('#reapply')) $('#reapply').checked = d.reapplyOnStart;
  const label = (target) => target === 'streaming' ? state.master.streaming.name : (state.channels.find((c) => c.id === target)?.name ?? target);
  $('#device-names tbody').innerHTML = d.lines.map((l) => `<tr>
    <td>${l.line}</td>
    <td>${esc(label(l.target))}</td>
    <td>${esc(l.playbackName ?? '-')} / ${esc(l.recordingName ?? '-')}</td>
    <td>${esc(l.appliedName ?? '')}${l.upToDate ? '' : ' <span class="warn">(not applied)</span>'}</td>
    <td><button class="dev-rename" data-target="${esc(l.target)}" ${d.helperAvailable ? '' : 'disabled'} title="Rename to the channel name">Rename in Windows</button>
        <button class="dev-restore" data-target="${esc(l.target)}" ${d.helperAvailable && l.appliedName ? '' : 'disabled'}>Restore</button></td>
  </tr>`).join('');
}

const renamePath = (target) => (target === 'streaming' ? '/master/streaming/rename-device' : `/channels/${target}/rename-device`);

function setMeter(id, level) {
  const el = document.getElementById('meter-' + id);
  if (el) el.style.width = (level * 100).toFixed(1) + '%';
}

// ---------- UI events (delegated, so re-renders don't need re-binding) ----------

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
    const label = document.getElementById(`val-${t.dataset.target}-${t.dataset.mix}`);
    if (label) label.textContent = v;
    sendLatest(`${t.dataset.target}/${t.dataset.mix}`, (vol) => patchFader(t.dataset.target, t.dataset.mix, { volume: vol }), v);
  } else if (t.dataset.micParam) {
    const { micStage: stage, micParam: param } = t.dataset;
    const label = document.getElementById(`mpv-${stage}-${param}`);
    if (label) label.textContent = t.value;
    sendLatest(`mic/${stage}/${param}`, (v) => patchMic({ [stage]: { [param]: v } }), Number(t.value));
  } else if (t.id === 'chatmix') {
    sendLatest('chatmix', (b) => api('PUT', '/chatmix', { balance: b }), Number(t.value));
  }
});

document.addEventListener('change', (e) => {
  const t = e.target;
  if (t.id === 'cm-left') api('PUT', '/chatmix', { left: t.value }).then(() => t.blur());
  else if (t.id === 'cm-right') api('PUT', '/chatmix', { right: t.value }).then(() => t.blur());
  else if (t.id === 'output-select') api('PUT', '/devices/output', { id: t.value });
  else if (t.id === 'mic-select') api('PUT', '/devices/input', { id: t.value });
  else if (t.id === 'mic-enabled') patchMic({ enabled: t.checked });
  else if (t.id === 'mic-comp-mode') patchMic({ compressor: { mode: t.value } });
  else if (t.matches('input[type=checkbox][data-mic-stage]')) patchMic({ [t.dataset.micStage]: { enabled: t.checked } });
  else if (t.matches('select.app-channel')) {
    const pid = t.dataset.pid;
    if (t.value) api('PUT', `/sessions/${pid}/route`, { channel: t.value });
    else api('DELETE', `/sessions/${pid}/route`);
    t.blur();
  }
});

document.addEventListener('click', (e) => {
  const t = e.target;
  if (t.matches('button.mute')) {
    patchFader(t.dataset.target, t.dataset.mix, { muted: t.dataset.muted !== 'true' });
  } else if (t.matches('button.app-reset')) {
    api('DELETE', `/sessions/${t.dataset.pid}/route`);
  } else if (t.matches('button.dev-rename')) {
    api('POST', renamePath(t.dataset.target), {});
  } else if (t.matches('button.dev-restore')) {
    api('POST', renamePath(t.dataset.target), { restore: true });
  }
});

document.addEventListener('dblclick', (e) => {
  const el = e.target.closest('.name[data-id]');
  if (!el || el.querySelector('input') || !info.capabilities.channelRename) return;
  interacting = true;
  const old = el.textContent;
  el.innerHTML = `<input value="${esc(old)}" maxlength="${info.limits.nameMaxLength}">`;
  const input = el.querySelector('input');
  input.focus();
  input.select();
  const finish = (save) => {
    interacting = false;
    const name = input.value;
    if (save && name.trim() !== old) {
      if (el.dataset.kind === 'mix') api('PATCH', '/master', { [el.dataset.id]: { name } });
      else api('PATCH', `/channels/${el.dataset.id}`, { name });
    } else render();
  };
  input.addEventListener('keydown', (k) => { if (k.key === 'Enter') input.blur(); if (k.key === 'Escape') { input.value = old; input.blur(); } });
  input.addEventListener('blur', () => finish(true), { once: true });
});

$('#mic-reset').addEventListener('click', () => api('POST', '/channels/mic/processing/reset'));
$('#refresh-devices').addEventListener('click', () => api('POST', '/devices/refresh'));
$('#helper-check').addEventListener('click', () => api('GET', '/device-names'));
$('#reapply').addEventListener('change', (e) => api('PATCH', '/device-names', { reapplyOnStart: e.target.checked }));
$('#reset-all').addEventListener('click', () => {
  if (!confirm('Reset ALL apps to the Windows default output? This also clears per-app devices you set in Windows settings.')) return;
  api('POST', '/sessions/reset-routes');
});

// ---------- events ----------

function apply(e) {
  switch (e.type) {
    case 'snapshot': state = e.data; break;
    case 'channel.updated': state.channels = state.channels.map((c) => (c.id === e.data.id ? e.data : c)); break;
    case 'master.updated': state.master = e.data; break;
    case 'chatmix.updated': state.chatMix = e.data; break;
    case 'devices.changed': state.devices = e.data; break;
    case 'sessions.changed': state.sessions = e.data; break;
    case 'engine.status': state.engine = e.data; break;
    case 'eq.updated': state.eq = state.eq.map((q) => (q.channel === e.data.channel ? e.data : q)); break;
    case 'presets.changed': state.presets = e.data; break;
    case 'mic.processing.updated': state.micProcessing = e.data; break;
    case 'devices.renamed': state.deviceNames = e.data; break;
    default: return false; // unknown event types are ignored (forward compatible)
  }
  state.version = e.version;
  return true;
}

function connect() {
  // Browsers cannot set headers on a WebSocket: the token travels as the subprotocol pair "audiomixer.bearer, <token>".
  const ws = new WebSocket(`ws://${location.host}/api/v1/events`, ['audiomixer.bearer', token]);
  const conn = $('#conn');
  ws.onopen = () => { conn.textContent = 'connected'; conn.className = 'pill ok'; };
  ws.onclose = () => {
    conn.textContent = 'disconnected'; conn.className = 'pill bad';
    state = null;
    setTimeout(connect, 1500);
  };
  ws.onmessage = (ev) => {
    const e = JSON.parse(ev.data);
    if (e.type === 'meters') {
      for (const [k, v] of Object.entries(e.data)) if (typeof v === 'number') setMeter(k, v);
      if (e.data.micProcessing) renderMicMeters(e.data.micProcessing);
      return;
    }
    if (e.type !== 'snapshot' && (!state || e.version !== state.version + 1)) {
      ws.close(4000, 'version gap'); // missed an update: reconnect for a fresh snapshot
      return;
    }
    if (apply(e)) render();
  };
}

(async function start() {
  info = await api('GET', '/version');
  if (!info) { setTimeout(start, 1500); return; }
  const settings = await api('GET', '/settings');
  if (settings) $('#settings-path').textContent = 'Settings: ' + settings.path;
  connect();
})();
