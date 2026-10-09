// Throwaway EQ / presets panel. Uses only the v1 contract: state.eq and state.presets from the event stream,
// PATCH /channels/{id}/eq, PUT /channels/{id}/eq/preset, /presets CRUD, POST /presets/import/sonar, and
// GET /channels/{id}/eq/response for the curve (no DSP here). Shares state/info/api/sendLatest/esc/$ with app.js.
'use strict';

let eqChannel = 'game';
let eqCurveSeq = 0;

function eqRanges() { return info.limits.eq; }

function renderEq() {
  const root = $('#eq');
  if (!root || !state || !info) return;
  if (!info.capabilities.eq) { root.innerHTML = '<p class="muted">Not available (capabilities.eq = false).</p>'; return; }
  const r = eqRanges();
  if (!r.channelIds.includes(eqChannel)) eqChannel = r.channelIds[0];
  const ce = state.eq.find((e) => e.channel === eqChannel);
  if (!ce) return;
  const eq = ce.eq;
  const chName = (id) => state.channels.find((c) => c.id === id)?.name ?? id;
  const presets = state.presets.filter((p) => p.channel === null || p.channel === eqChannel);
  const tone = (key, label, hint) => `<label class="eq-tone" title="${esc(hint)}">${label}
      <input type="range" class="eq-tone-in" data-key="${key}" min="${r.toneMin}" max="${r.toneMax}" step="0.5" value="${eq[key]}">
      <span id="eq-val-${key}">${eq[key]} dB</span></label>`;
  const types = ['peaking', 'lowShelf', 'highShelf', 'lowPass', 'highPass', 'notch'];
  root.innerHTML = `
    <div class="eq-head">
      <select id="eq-channel">${r.channelIds.map((id) => `<option value="${id}" ${id === eqChannel ? 'selected' : ''}>${esc(chName(id))}</option>`).join('')}</select>
      <label><input type="checkbox" id="eq-enabled" ${eq.enabled ? 'checked' : ''}> EQ on</label>
      <select id="eq-preset">
        ${ce.presetId ? '' : '<option value="" selected>(custom)</option>'}
        ${presets.map((p) => `<option value="${esc(p.id)}" ${p.id === ce.presetId ? 'selected' : ''}>${esc(p.name)}${p.builtIn ? '' : p.origin === 'sonar' ? ' (Sonar)' : ' (user)'}</option>`).join('')}
      </select>
      ${ce.modified ? '<span class="pill warnpill" title="Values differ from the preset">modified</span>' : ''}
      <button id="eq-revert" ${ce.presetId && ce.modified ? '' : 'disabled'}>Revert</button>
      <button id="eq-save">Save as preset</button>
      <button id="eq-delete" ${state.presets.find((p) => p.id === ce.presetId && !p.builtIn) ? '' : 'disabled'}>Delete preset</button>
      <button id="eq-import">Import Sonar presets</button>
    </div>
    <svg id="eq-curve" viewBox="0 0 600 140" preserveAspectRatio="none"></svg>
    <div class="eq-tones">
      ${tone('preamp', 'Preamp', 'General gain before the filters')}
      ${tone('bassBoost', 'Bass', `Low shelf at ${r.bassFrequency} Hz`)}
      ${tone('trebleBoost', 'Treble', `High shelf at ${r.trebleFrequency} Hz`)}
      ${tone('voiceClarity', 'Clarity', `Peak at ${r.voiceClarityFrequency} Hz`)}
      <label title="Keeps the channel at or below ${r.limiterCeilingDb} dBFS"><input type="checkbox" id="eq-limiter" ${eq.limiter ? 'checked' : ''}> Limiter</label>
    </div>
    <table class="eq-bands"><thead><tr><th>#</th><th>On</th><th>Type</th><th>Hz</th><th>Gain</th><th></th><th>Q</th></tr></thead><tbody>
      ${eq.bands.map((b, i) => `<tr>
        <td>${i + 1}</td>
        <td><input type="checkbox" class="eq-band-on" data-i="${i}" ${b.enabled ? 'checked' : ''}></td>
        <td><select class="eq-band-type" data-i="${i}">${types.map((t) => `<option ${t === b.type ? 'selected' : ''}>${t}</option>`).join('')}</select></td>
        <td><input type="number" class="eq-band-num" data-i="${i}" data-k="frequency" min="${r.frequencyMin}" max="${r.frequencyMax}" step="1" value="${b.frequency}"></td>
        <td><input type="range" class="eq-band-gain" data-i="${i}" min="${r.gainMin}" max="${r.gainMax}" step="0.5" value="${b.gain}"></td>
        <td id="eq-gain-${i}">${b.gain} dB</td>
        <td><input type="number" class="eq-band-num" data-i="${i}" data-k="q" min="${r.qMin}" max="${r.qMax}" step="0.01" value="${b.q}"></td>
      </tr>`).join('')}
    </tbody></table>`;
  drawEqCurve();
}

async function drawEqCurve() {
  const seq = ++eqCurveSeq;
  const res = await api('GET', `/channels/${eqChannel}/eq/response?points=150`);
  const svg = document.getElementById('eq-curve');
  if (!res || !svg || seq !== eqCurveSeq) return;
  const r = eqRanges();
  const lo = Math.log(r.frequencyMin), hi = Math.log(r.frequencyMax);
  const span = Math.max(r.toneMax + r.gainMax, 6);
  const x = (f) => ((Math.log(f) - lo) / (hi - lo)) * 600;
  const y = (db) => 70 - (Math.max(-span, Math.min(span, db)) / span) * 65;
  const pts = res.points.map((p) => `${x(p.frequency).toFixed(1)},${y(p.gainDb).toFixed(1)}`).join(' ');
  const grid = [100, 1000, 10000].map((f) => `<line x1="${x(f)}" x2="${x(f)}" y1="0" y2="140" class="grid"/><text x="${x(f) + 3}" y="136" class="gridlabel">${f >= 1000 ? f / 1000 + 'k' : f}</text>`).join('');
  svg.innerHTML = `${grid}<line x1="0" x2="600" y1="70" y2="70" class="grid"/><polyline points="${pts}" class="curve ${res.enabled ? '' : 'off'}"/>`;
}

const patchEq = (body) => api('PATCH', `/channels/${eqChannel}/eq`, body);

document.addEventListener('input', (e) => {
  const t = e.target;
  if (t.matches('.eq-tone-in')) {
    const v = Number(t.value);
    $(`#eq-val-${t.dataset.key}`).textContent = `${v} dB`;
    sendLatest(`eq/${eqChannel}/${t.dataset.key}`, (val) => patchEq({ [t.dataset.key]: val }), v);
  } else if (t.matches('.eq-band-gain')) {
    const i = Number(t.dataset.i), v = Number(t.value);
    $(`#eq-gain-${i}`).textContent = `${v} dB`;
    sendLatest(`eq/${eqChannel}/band${i}`, (g) => patchEq({ bands: [{ index: i, gain: g }] }), v);
  }
});

document.addEventListener('change', (e) => {
  const t = e.target;
  if (t.id === 'eq-channel') { eqChannel = t.value; renderEq(); }
  else if (t.id === 'eq-enabled') patchEq({ enabled: t.checked });
  else if (t.id === 'eq-limiter') patchEq({ limiter: t.checked });
  else if (t.id === 'eq-preset' && t.value) api('PUT', `/channels/${eqChannel}/eq/preset`, { presetId: t.value });
  else if (t.matches('.eq-band-on')) patchEq({ bands: [{ index: Number(t.dataset.i), enabled: t.checked }] });
  else if (t.matches('.eq-band-type')) patchEq({ bands: [{ index: Number(t.dataset.i), type: t.value }] });
  else if (t.matches('.eq-band-num')) patchEq({ bands: [{ index: Number(t.dataset.i), [t.dataset.k]: Number(t.value) }] });
});

document.addEventListener('click', async (e) => {
  const t = e.target;
  const ce = state?.eq.find((x) => x.channel === eqChannel);
  if (t.id === 'eq-revert' && ce?.presetId) api('PUT', `/channels/${eqChannel}/eq/preset`, { presetId: ce.presetId });
  else if (t.id === 'eq-save') {
    const name = prompt('Preset name', ce?.presetName && ce.modified ? ce.presetName + ' (edited)' : '');
    if (name) api('POST', '/presets', { name, channel: eqChannel, fromChannel: eqChannel });
  } else if (t.id === 'eq-delete' && ce?.presetId) {
    if (confirm(`Delete preset "${ce.presetName}"? Channels keep their current values.`)) api('DELETE', `/presets/${encodeURIComponent(ce.presetId)}`);
  } else if (t.id === 'eq-import') {
    const all = confirm('Also import the presets SteelSeries ships with Sonar (several hundred)?\nOK = all, Cancel = only your own configs.');
    const r = await api('POST', '/presets/import/sonar', { includeBuiltIn: all });
    if (r) alert(`Imported ${r.imported.length} preset(s) from ${r.source}.\nSkipped: ${r.skipped.length}${r.skipped.length ? ' (' + r.skipped.map((s) => `${s.name}: ${s.reason}`).join('; ') + ')' : ''}.` +
      (r.builtInSkipped ? `\nSonar built-ins not imported: ${r.builtInSkipped}.` : ''));
  }
});
