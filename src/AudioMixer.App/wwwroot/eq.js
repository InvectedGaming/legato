// Throwaway EQ / presets panels. Uses only the v1 contract: state.eq and state.presets from the event stream,
// PATCH /channels/{id}/eq, PUT /channels/{id}/eq/preset, /presets CRUD, POST /presets/import/sonar, and
// GET /channels/{id}/eq/response for the curve (no DSP here). Shares state/info/api/sendLatest/esc/$ with app.js.
// One factory, two panels: the channel EQ (game/chat/media/aux, channel presets) and the mic EQ (inside the mic panel,
// mic presets only). Presets are filtered by category; the server rejects cross-category use anyway (409).
'use strict';

/**
 * @param {object} o
 * @param {string} o.root        selector of the container
 * @param {string} o.capability  capability flag that enables the panel
 * @param {string|null} o.fixed  channel id the panel is locked to (null = channel picker)
 * @param {(id: string) => boolean} o.channels  which limits.eq.channelIds the picker offers
 */
function makeEqPanel(o) {
  let channel = o.fixed;
  let curveSeq = 0;
  const ranges = () => info.limits.eq;
  const category = (id) => (id === 'mic' ? 'mic' : 'channel');
  const el = (role) => document.querySelector(`${o.root} [data-role="${role}"]`);
  const inPanel = (t) => t.closest && t.closest(o.root);
  const patchEq = (body) => api('PATCH', `/channels/${channel}/eq`, body);

  function render() {
    const root = $(o.root);
    if (!root || !state || !info) return;
    if (!info.capabilities[o.capability]) { root.innerHTML = `<p class="muted">Not available (capabilities.${o.capability} = false).</p>`; return; }
    const r = ranges();
    const ids = r.channelIds.filter(o.channels);
    if (!ids.includes(channel)) channel = ids[0];
    const ce = state.eq.find((e) => e.channel === channel);
    if (!ce) { root.innerHTML = ''; return; }
    const eq = ce.eq;
    const isMic = category(channel) === 'mic';
    const chName = (id) => state.channels.find((c) => c.id === id)?.name ?? id;
    const presets = state.presets.filter((p) => (p.category ?? 'channel') === category(channel) && (p.channel === null || p.channel === channel));
    const tone = (key, label, hint) => `<label class="eq-tone" title="${esc(hint)}">${label}
        <input type="range" class="eq-tone-in" data-key="${key}" min="${r.toneMin}" max="${r.toneMax}" step="0.5" value="${eq[key]}">
        <span data-role="val-${key}">${eq[key]} dB</span></label>`;
    const types = ['peaking', 'lowShelf', 'highShelf', 'lowPass', 'highPass', 'notch'];
    root.innerHTML = `
      <div class="eq-head">
        ${o.fixed ? `<b>${esc(chName(channel))} EQ</b>` : `<select data-role="channel">${ids.map((id) => `<option value="${id}" ${id === channel ? 'selected' : ''}>${esc(chName(id))}</option>`).join('')}</select>`}
        <label><input type="checkbox" data-role="enabled" ${eq.enabled ? 'checked' : ''}> EQ on</label>
        <select data-role="preset">
          ${ce.presetId ? '' : '<option value="" selected>(custom)</option>'}
          ${presets.map((p) => `<option value="${esc(p.id)}" ${p.id === ce.presetId ? 'selected' : ''}>${esc(p.name)}${p.builtIn ? '' : p.origin === 'sonar' ? ' (Sonar)' : ' (user)'}</option>`).join('')}
        </select>
        ${ce.modified ? '<span class="pill warnpill" title="Values differ from the preset">modified</span>' : ''}
        <button data-role="revert" ${ce.presetId && ce.modified ? '' : 'disabled'}>Revert</button>
        <button data-role="save">Save as preset</button>
        <button data-role="delete" ${state.presets.find((p) => p.id === ce.presetId && !p.builtIn) ? '' : 'disabled'}>Delete preset</button>
        ${isMic ? '' : '<button data-role="import">Import Sonar presets</button>'}
      </div>
      <svg class="eq-curve" data-role="curve" viewBox="0 0 600 140" preserveAspectRatio="none"></svg>
      <div class="eq-tones">
        ${tone('preamp', 'Preamp', 'General gain before the filters')}
        ${tone('bassBoost', 'Bass', `Low shelf at ${r.bassFrequency} Hz`)}
        ${tone('trebleBoost', 'Treble', `High shelf at ${r.trebleFrequency} Hz`)}
        ${tone('voiceClarity', 'Clarity', `Peak at ${r.voiceClarityFrequency} Hz`)}
        ${isMic
          ? '<span class="muted small">No EQ limiter: the mic chain ends in its own limiter.</span>'
          : `<label title="Keeps the channel at or below ${r.limiterCeilingDb} dBFS"><input type="checkbox" data-role="limiter" ${eq.limiter ? 'checked' : ''}> Limiter</label>`}
      </div>
      <table class="eq-bands"><thead><tr><th>#</th><th>On</th><th>Type</th><th>Hz</th><th>Gain</th><th></th><th>Q</th></tr></thead><tbody>
        ${eq.bands.map((b, i) => `<tr>
          <td>${i + 1}</td>
          <td><input type="checkbox" class="eq-band-on" data-i="${i}" ${b.enabled ? 'checked' : ''}></td>
          <td><select class="eq-band-type" data-i="${i}">${types.map((t) => `<option ${t === b.type ? 'selected' : ''}>${t}</option>`).join('')}</select></td>
          <td><input type="number" class="eq-band-num" data-i="${i}" data-k="frequency" min="${r.frequencyMin}" max="${r.frequencyMax}" step="1" value="${b.frequency}"></td>
          <td><input type="range" class="eq-band-gain" data-i="${i}" min="${r.gainMin}" max="${r.gainMax}" step="0.5" value="${b.gain}"></td>
          <td data-role="gain-${i}">${b.gain} dB</td>
          <td><input type="number" class="eq-band-num" data-i="${i}" data-k="q" min="${r.qMin}" max="${r.qMax}" step="0.01" value="${b.q}"></td>
        </tr>`).join('')}
      </tbody></table>`;
    drawCurve();
  }

  async function drawCurve() {
    const seq = ++curveSeq;
    const res = await api('GET', `/channels/${channel}/eq/response?points=150`);
    const svg = el('curve');
    if (!res || !svg || seq !== curveSeq) return;
    const r = ranges();
    const lo = Math.log(r.frequencyMin), hi = Math.log(r.frequencyMax);
    const span = Math.max(r.toneMax + r.gainMax, 6);
    const x = (f) => ((Math.log(f) - lo) / (hi - lo)) * 600;
    const y = (db) => 70 - (Math.max(-span, Math.min(span, db)) / span) * 65;
    const pts = res.points.map((p) => `${x(p.frequency).toFixed(1)},${y(p.gainDb).toFixed(1)}`).join(' ');
    const grid = [100, 1000, 10000].map((f) => `<line x1="${x(f)}" x2="${x(f)}" y1="0" y2="140" class="grid"/><text x="${x(f) + 3}" y="136" class="gridlabel">${f >= 1000 ? f / 1000 + 'k' : f}</text>`).join('');
    svg.innerHTML = `${grid}<line x1="0" x2="600" y1="70" y2="70" class="grid"/><polyline points="${pts}" class="curve ${res.enabled ? '' : 'off'}"/>`;
  }

  document.addEventListener('input', (e) => {
    const t = e.target;
    if (!inPanel(t)) return;
    if (t.matches('.eq-tone-in')) {
      const v = Number(t.value);
      el(`val-${t.dataset.key}`).textContent = `${v} dB`;
      sendLatest(`eq/${channel}/${t.dataset.key}`, (val) => patchEq({ [t.dataset.key]: val }), v);
    } else if (t.matches('.eq-band-gain')) {
      const i = Number(t.dataset.i), v = Number(t.value);
      el(`gain-${i}`).textContent = `${v} dB`;
      sendLatest(`eq/${channel}/band${i}`, (g) => patchEq({ bands: [{ index: i, gain: g }] }), v);
    }
  });

  document.addEventListener('change', (e) => {
    const t = e.target;
    if (!inPanel(t)) return;
    const role = t.dataset.role;
    if (role === 'channel') { channel = t.value; render(); }
    else if (role === 'enabled') patchEq({ enabled: t.checked });
    else if (role === 'limiter') patchEq({ limiter: t.checked });
    else if (role === 'preset' && t.value) api('PUT', `/channels/${channel}/eq/preset`, { presetId: t.value });
    else if (t.matches('.eq-band-on')) patchEq({ bands: [{ index: Number(t.dataset.i), enabled: t.checked }] });
    else if (t.matches('.eq-band-type')) patchEq({ bands: [{ index: Number(t.dataset.i), type: t.value }] });
    else if (t.matches('.eq-band-num')) patchEq({ bands: [{ index: Number(t.dataset.i), [t.dataset.k]: Number(t.value) }] });
  });

  document.addEventListener('click', async (e) => {
    const t = e.target;
    if (!inPanel(t)) return;
    const role = t.dataset.role;
    const ce = state?.eq.find((x) => x.channel === channel);
    if (role === 'revert' && ce?.presetId) api('PUT', `/channels/${channel}/eq/preset`, { presetId: ce.presetId });
    else if (role === 'save') {
      const name = prompt('Preset name', ce?.presetName && ce.modified ? ce.presetName + ' (edited)' : '');
      if (name) api('POST', '/presets', { name, channel, fromChannel: channel });
    } else if (role === 'delete' && ce?.presetId) {
      if (confirm(`Delete preset "${ce.presetName}"? Channels keep their current values.`)) api('DELETE', `/presets/${encodeURIComponent(ce.presetId)}`);
    } else if (role === 'import') {
      const all = confirm('Also import the presets SteelSeries ships with Sonar (several hundred)?\nOK = all, Cancel = only your own configs.');
      const r = await api('POST', '/presets/import/sonar', { includeBuiltIn: all });
      if (r) alert(`Imported ${r.imported.length} preset(s) from ${r.source} (${r.imported.filter((i) => i.preset.category === 'mic').length} mic).\nSkipped: ${r.skipped.length}${r.skipped.length ? ' (' + r.skipped.map((s) => `${s.name}: ${s.reason}`).join('; ') + ')' : ''}.` +
        (r.builtInSkipped ? `\nSonar built-ins not imported: ${r.builtInSkipped}.` : ''));
    }
  });

  return { render };
}

const eqPanels = [
  makeEqPanel({ root: '#eq', capability: 'eq', fixed: null, channels: (id) => id !== 'mic' }),
  makeEqPanel({ root: '#mic-eq', capability: 'micEq', fixed: 'mic', channels: (id) => id === 'mic' }),
];

function renderEq() {
  for (const p of eqPanels) p.render();
}
