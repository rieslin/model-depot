// The setup wizard, which is also the settings page: where the models are, the language, the civitai key, the
// network route. The settings page keeps each section as it is changed: a choice at once, a text field when it is left
// or Enter is pressed, a problem shown beside its section (the user's call). The first-run setup is saved as a whole
// by its button at the end.
import { api } from './api.js';
import { h, fill, formatBytes } from './dom.js';
import { t, textIn, languages, currentLang } from './i18n.js';
import { backdropOffered, lookDefault, lookList } from './look.js';
import { pickPath } from './picker.js';
import { pageSetting } from './ui.js';
import { onUpdates, setUpdateMode, takeGoto, updateMode, updateSection } from './update.js';

const SOURCE_KEYS = { builtin: 'setup.source_builtin', extra: 'setup.source_extra', output: 'setup.source_output', unlisted: 'setup.source_unlisted',
  manual: 'setup.source_manual', saved: 'setup.source_saved' };
const INSTALLING = ['starting', 'downloading', 'extracting', 'verifying', 'configuring'];      // a download of the local model under way
const THEMES = { system: 'setup.theme_system', dark: 'setup.theme_dark', light: 'setup.theme_light' };
// Windows 11's material behind the Windows app
const BACKDROPS = { none: 'setup.backdrop_none', mica: 'setup.backdrop_mica', acrylic: 'setup.backdrop_acrylic' };
// the shipped backgrounds' names; one a data folder adds carries its own (catalog/looks.json name_zh, name_en)
const LOOK_NAMES = { grey: 'look.grey', green: 'look.green', oxblood: 'look.oxblood', ink: 'look.ink', night: 'look.night' };

// the sections of the settings page, each saved whole; a problem the program reports is shown beside the section of its
// field (problems[].field, by its first part)
const SECTIONS = ['language', 'look', 'folders', 'token', 'net', 'reader'];
const FIELD_SECTION = { language: 'language', appearance: 'look', comfyui: 'folders', folders: 'folders', civitai: 'token',
  network: 'net', reader: 'reader' };

export function renderSetup(root, ctx) {
  let cfg = ctx.state.config;
  const form = {
    language: ctx.lang,
    theme: (cfg.appearance && cfg.appearance.theme) || 'system',
    background: (cfg.appearance && cfg.appearance.background) || lookDefault(),
    backdrop: (cfg.appearance && cfg.appearance.backdrop) || 'acrylic',
    comfyDir: cfg.comfyui.dir || '',
    modelsDir: '',
    detection: null,
    comfyRead: cfg.comfyui.dir || '',              // the ComfyUI folder and models folder as last read: what is saved
    modelsRead: cfg.comfyui.models_dir || '',
    folders: cfg.folders.map((f) => ({ path: f.path, comfy_type: f.comfy_type, enabled: f.enabled, source: 'saved' })),
    tokenSource: cfg.civitai.token_source,
    token: '',
    envFile: cfg.civitai.env_file || '',
    envVar: cfg.civitai.env_var || ctx.state.defaults.env_var,
    netMode: cfg.network.mode,
    proxy: cfg.network.proxy || '',
    readerMode: cfg.reader.mode,
    readerServer: cfg.reader.managed.server || '',
    readerModel: cfg.reader.managed.model_file || '',
    readerContext: cfg.reader.managed.context,
    readerArgs: cfg.reader.managed.args || '',
    endpointUrl: cfg.reader.endpoint.url || '',
    endpointModel: cfg.reader.endpoint.model || '',
    endpointKey: '',
    updateMode: updateMode(),     // the window's setting, saved with the page
    updateTouched: false,
  };
  const messages = { detect: null, add: null, env: null, save: null, probe: null, install: null };
  let configProblem = Boolean(ctx.state.config_problem);
  let problemLine = null;       // "the settings file could not be read": gone once a section is saved
  let system = null;            // the proxy Windows is set to use (/api/ui/network), shown beside "use the system proxy"
  let netTest = null;           // the last connection test: { busy } or its result, or { error }
  let reader = null;            // what /api/ui/reader says: the card, the recommendation, a download under way
  let readerTimer = null;
  let statusNode = null;        // the local model's state, refreshed in place while the page is open (no redraw of the form)
  let installSlot = null;       // the local model's state or its download, under its settings
  let foldersBox = null;        // what reading ComfyUI found, and the folder list: redrawn alone
  let addNote = null;
  // the program's updates: refreshed in place on every state the window sends (a download sends up to a hundred)
  const updatesNode = h('div', { class: 'upd-wrap' });
  let updateError = null;
  function fillUpdates() {
    if (!form.updateTouched) form.updateMode = updateMode();
    fill(updatesNode, updateSection(ctx.state.version, form, (name, value, current, label, onPick) => h('label', null,
      h('input', { type: 'radio', name, checked: current === value,
        onchange: () => { form.updateTouched = true; onPick(value); fillUpdates(); keepUpdateMode(); } }), label)),
    updateError ? h('p', { class: 'bad', role: 'alert' }, updateError) : null);
    if (updatesNode.firstChild && updatesNode.isConnected && takeGoto()) updatesNode.scrollIntoView({ block: 'start' });
  }
  // the way the program updates itself is the window's own setting: kept at once
  async function keepUpdateMode() {
    if (ctx.firstRun) return;
    try {
      await setUpdateMode(form.updateMode);
      form.updateTouched = false;
      updateError = null;
    } catch (e) {
      updateError = e.message;
    }
    if (root.isConnected) fillUpdates();
  }
  const stopUpdates = onUpdates(() => { if (root.isConnected) fillUpdates(); else stopUpdates(); });

  async function fetchReader() {
    try {
      reader = await api('GET', '/api/ui/reader');
    } catch (e) {
      reader = null;
    }
  }

  // A download is followed every second (the whole page is drawn again); a model that is set up, every few seconds
  // (only its state line, so that nothing being typed is disturbed).
  function followReader() {
    if (readerTimer) clearTimeout(readerTimer);
    readerTimer = null;
    if (!root.isConnected || !reader) return;
    if (reader.install && INSTALLING.includes(reader.install.state)) readerTimer = setTimeout(loadReader, pageSetting('setup_install_ms'));
    else if (reader.mode === 'managed' && reader.ready) readerTimer = setTimeout(refreshStatus, pageSetting('setup_status_ms'));
  }

  // A download of the local model that ends while the page is open has saved its model in the settings: the page shows
  // it as saved. One that ended before (the settings may have been changed since) is not taken again.
  let installWas = null;
  async function loadReader() {
    await fetchReader();
    const install = reader && reader.install;
    const state = (install && install.state) || '';
    if (state === 'done' && reader.managed && installWas !== null && installWas !== 'done') {
      form.readerMode = 'managed';
      form.readerServer = reader.managed.server;
      form.readerModel = reader.managed.model_file;
      sent.reader = JSON.stringify(sectionBody('reader'));
    }
    installWas = state;
    if (root.isConnected) draw();
    followReader();
  }

  async function refreshStatus() {
    await fetchReader();
    if (statusNode && statusNode.isConnected) fillStatus();
    followReader();
  }

  async function stopReader() {
    messages.install = null;
    try {
      reader = await api('POST', '/api/ui/reader/stop', {});
    } catch (e) {
      messages.install = { text: e.message, cls: 'bad' };
    }
    loadReader();
  }

  async function installModel() {
    messages.install = null;
    try {
      await api('POST', '/api/ui/reader/install', { model: reader && reader.recommended });
    } catch (e) {
      messages.install = { text: e.message, cls: 'bad' };
    }
    loadReader();
  }

  async function probe() {
    messages.probe = { text: t('setup.reading'), cls: 'dim' };
    draw();
    try {
      const r = await api('POST', '/api/ui/reader/probe', { url: form.endpointUrl, key: form.endpointKey });
      if (r.models.length && !form.endpointModel) form.endpointModel = r.models[0];
      messages.probe = { text: r.models.length ? t('setup.reader_probe_ok', { list: r.models.join(', ') }) : t('setup.reader_probe_none'),
        cls: r.models.length ? 'good' : 'warn' };
    } catch (e) {
      messages.probe = { text: e.message, cls: 'bad' };
    }
    draw();
    commit('reader');
  }

  // The local model's settings were saved: the program says again whether that model is in place (its state, or the
  // download), shown in place.
  async function readerSaved() {
    await fetchReader();
    if (installSlot && installSlot.isConnected) fill(installSlot, installBlock());
  }

  const typeLabel = (name) => {
    const key = 'type.' + name;
    const text = t(key);
    return text === key ? t('type.other', { name }) : text;
  };

  function typeSelect(value, onChange) {
    const names = [...ctx.state.types];
    if (value && !names.includes(value)) names.push(value);
    const select = h('select', {
      onchange: () => {
        if (select.value === '__custom') {
          const name = (window.prompt(t('setup.custom_type_prompt'), value || '') || '').trim();
          onChange(name || value);
        } else onChange(select.value);
      },
    }, names.map((n) => h('option', { value: n, selected: n === value }, typeLabel(n))),
    h('option', { value: '__custom' }, t('setup.custom_type')));
    return select;
  }

  // Reading ComfyUI's folders: asked by the button, and by changing the ComfyUI or models folder. On the settings page
  // what it finds is kept at once, with the folders' ticks as they were.
  async function detect() {
    messages.detect = { text: t('setup.reading'), cls: 'dim' };
    drawFolders();
    try {
      const result = await api('POST', '/api/ui/detect', { comfy_dir: form.comfyDir, models_dir: form.modelsDir });
      form.detection = result;
      if (!result.found && !result.models_dir) {
        messages.detect = { text: t('setup.not_comfy'), cls: 'bad' };
      } else {
        const before = new Map(form.folders.map((f) => [f.path.toLowerCase() + '|' + f.comfy_type, f]));
        const detected = result.folders.map((d) => {
          const old = before.get(d.path.toLowerCase() + '|' + d.comfy_type);
          return { ...d, enabled: old ? old.enabled : d.exists };
        });
        const keys = new Set(detected.map((d) => d.path.toLowerCase() + '|' + d.comfy_type));
        const kept = form.folders.filter((f) => !keys.has(f.path.toLowerCase() + '|' + f.comfy_type)
          && (f.source === 'manual' || f.source === 'saved'));
        form.folders = [...detected, ...kept];
        form.comfyRead = form.comfyDir;
        form.modelsRead = result.models_dir;
        messages.detect = null;
        commit('folders');
      }
    } catch (e) {
      messages.detect = { text: e.message, cls: 'bad' };
    }
    drawFolders();
  }

  async function addFolder(path, type) {
    if (!path) return;
    try {
      const info = await api('POST', '/api/ui/check-folder', { path });
      if (!info.exists) {
        messages.add = { text: t('setup.folder_missing', { path: info.path }), cls: 'bad' };
      } else {
        const comfyType = type || info.suggested_type || 'checkpoints';
        const dup = form.folders.some((f) => f.path.toLowerCase() === info.path.toLowerCase() && f.comfy_type === comfyType);
        if (!dup) form.folders.push({ path: info.path, comfy_type: comfyType, enabled: true, source: 'manual',
          exists: true, files: info.files, bytes: info.bytes });
        messages.add = dup ? { text: t('setup.folder_duplicate'), cls: 'warn' } : null;
        if (!dup) commit('folders');
      }
    } catch (e) {
      messages.add = { text: e.message, cls: 'bad' };
    }
    drawFolders();
    if (addNote) fill(addNote, note(messages.add));
  }

  async function checkEnv() {
    try {
      const r = await api('POST', '/api/ui/check-env', { env_file: form.envFile, env_var: form.envVar });
      messages.env = r.ok ? { text: t('setup.env_ok'), cls: 'good' }
        : { text: t(r.problem === 'file_missing' ? 'setup.env_file_missing' : 'setup.env_var_missing'), cls: 'bad' };
    } catch (e) {
      messages.env = { text: e.message, cls: 'bad' };
    }
    draw();
  }

  // what one section saves
  function sectionBody(section) {
    switch (section) {
      case 'language': return { language: form.language };
      case 'look': return { appearance: { theme: form.theme, background: form.background, backdrop: form.backdrop } };
      case 'folders': return { comfyui: { dir: form.comfyRead, models_dir: form.modelsRead },
        folders: form.folders.map((f) => ({ path: f.path, comfy_type: f.comfy_type, enabled: !!f.enabled })) };
      case 'token': return { civitai: { token_source: form.tokenSource, token: form.token, env_file: form.envFile, env_var: form.envVar } };
      case 'net': return { network: { mode: form.netMode, proxy: form.proxy } };
      case 'reader': return { reader: { mode: form.readerMode,
        managed: { server: form.readerServer, model_file: form.readerModel, context: Number(form.readerContext), args: form.readerArgs },
        endpoint: { url: form.endpointUrl, model: form.endpointModel, key: form.endpointKey } } };
      default: return null;
    }
  }

  // The first-run setup: everything at once, then the library.
  async function save() {
    messages.save = { text: t('setup.saving'), cls: 'dim' };
    draw();
    try {
      await api('PUT', '/api/ui/config', Object.assign({ setup_done: true },
        ...SECTIONS.map(sectionBody), { comfyui: { dir: form.comfyDir, models_dir: form.modelsRead } }));
      if (form.updateTouched) await setUpdateMode(form.updateMode);
      messages.save = null;
      await ctx.onSaved();
    } catch (e) {
      const details = e.data && e.data.problems ? e.data.problems.map((p) => p.message).join(' ') : '';
      messages.save = { text: [e.message, details].filter(Boolean).join(' '), cls: 'bad' };
      draw();
    }
  }

  // ---- the settings page keeps each section as it changes -------------------------------------------------------
  // One request at a time; sections changed meanwhile go together in the next. A choice that needs its field filled in
  // first (the proxy's address, the .env file, the local model's two files, the service's address) waits for it. A
  // failed save leaves the values on the page with the problem beside them, to be corrected and kept again.
  const sent = {};              // section -> its body as last saved (JSON): a commit with nothing new sends nothing
  for (const s of SECTIONS) sent[s] = JSON.stringify(sectionBody(s));
  const errors = {};            // section -> the problem shown beside it
  const errorSlots = {};        // section -> where it is shown (filled in place: nothing else on the page is redrawn)
  let queued = {};
  let sending = false;
  let flushTimer = null;

  function waiting(section) {
    if (section === 'net') return form.netMode === 'proxy' && !form.proxy.trim();
    if (section === 'token') {
      if (form.tokenSource === 'env_file') return !form.envFile.trim();
      if (form.tokenSource === 'value') return !form.token.trim() && !(cfg.civitai.has_token && cfg.civitai.token_source === 'value');
    }
    if (section === 'reader') {
      if (form.readerMode === 'managed') return !form.readerServer.trim() || !form.readerModel.trim();
      if (form.readerMode === 'endpoint') return !form.endpointUrl.trim();
    }
    return false;
  }

  // delay: the folder ticks, so that a few made in a row start one new scan
  function commit(section, delay = 0) {
    if (ctx.firstRun) return;
    if (waiting(section)) { showError(section, null); return; }
    const body = sectionBody(section);
    if (!(section in queued) && sent[section] === JSON.stringify(body)) return;
    queued[section] = body;
    clearTimeout(flushTimer);
    flushTimer = setTimeout(flush, delay);
  }

  async function flush() {
    flushTimer = null;
    const sections = Object.keys(queued);
    if (sending || !sections.length) return;
    const bodies = queued;
    queued = {};
    sending = true;
    let saved = null;
    try {
      saved = await api('PUT', '/api/ui/config', Object.assign({}, ...sections.map((s) => bodies[s])));
      cfg = saved.config;
      for (const s of sections) { sent[s] = JSON.stringify(bodies[s]); showError(s, null); }
      if (configProblem) { configProblem = false; if (problemLine) problemLine.hidden = true; }
    } catch (e) {
      const problems = (e.data && e.data.problems) || [];
      const lines = {};
      for (const p of problems) {
        const own = FIELD_SECTION[String(p.field).split('.')[0]];
        const s = sections.includes(own) ? own : sections[0];
        (lines[s] = lines[s] || []).push(p.message);
      }
      if (!problems.length) for (const s of sections) lines[s] = [e.message];
      for (const s of sections) {
        showError(s, lines[s] ? lines[s].join(' ') : null);
        // a section sent along with one that has a problem is sent again on its own
        if (!lines[s] && !(s in queued)) queued[s] = bodies[s];
      }
      if (lines.look) {
        form.theme = (cfg.appearance && cfg.appearance.theme) || 'system';
        form.background = (cfg.appearance && cfg.appearance.background) || lookDefault();
        form.backdrop = (cfg.appearance && cfg.appearance.backdrop) || 'acrylic';
        ctx.showSaved();
        drawLook();
      }
    }
    sending = false;
    if (saved) {
      ctx.onChanged(saved);
      if (sections.includes('reader')) readerSaved();
    }
    if (Object.keys(queued).length) flush();
  }

  function errorSlot(section) {
    const el = h('p', { class: 'bad', role: 'alert', hidden: !errors[section] }, errors[section] || '');
    errorSlots[section] = el;
    return el;
  }

  function showError(section, text) {
    errors[section] = text || null;
    const el = errorSlots[section];
    if (el) { el.textContent = text || ''; el.hidden = !text; }
  }

  // Leaving the page keeps whatever was typed and not yet kept (a field left by a click elsewhere, or redrawn while a
  // download of the local model was followed).
  const leave = () => {
    window.removeEventListener('hashchange', leave);
    for (const s of SECTIONS) commit(s);
  };
  if (!ctx.firstRun) window.addEventListener('hashchange', leave);

  // ---- the network route, and the connection test --------------------------------------------------------------
  const NET_FAIL = { name: 'setup.net_fail_name', proxy_name: 'setup.net_fail_proxy_name',
    connect_timeout: 'setup.net_fail_connect_timeout', connect_refused: 'setup.net_fail_connect_refused',
    proxy_connect_timeout: 'setup.net_fail_proxy_connect_timeout', proxy_refused: 'setup.net_fail_proxy_refused',
    proxy_said_no: 'setup.net_fail_proxy_said_no', tls: 'setup.net_fail_tls', tls_timeout: 'setup.net_fail_tls_timeout',
    no_answer: 'setup.net_fail_no_answer', proxy_no_answer: 'setup.net_fail_proxy_no_answer', broken: 'setup.net_fail_broken', refused: 'setup.net_fail_refused',
    busy: 'setup.net_fail_busy', server: 'setup.net_fail_server', not_data: 'setup.net_fail_not_data' };
  const NET_STEPS = [['resolve', 'setup.net_step_resolve'], ['connect', 'setup.net_step_connect'], ['tls', 'setup.net_step_tls'],
    ['answer', 'setup.net_step_answer']];

  async function loadSystem() {
    try {
      system = (await api('GET', '/api/ui/network')).system;
    } catch (e) {
      system = null;
    }
    if (root.isConnected) draw();
  }

  async function testNet() {
    netTest = { busy: true };
    draw();
    try {
      netTest = await api('POST', '/api/ui/network/test', { mode: form.netMode, proxy: form.proxy });
      system = netTest.system;
    } catch (e) {
      netTest = { error: e.message };
    }
    if (root.isConnected) draw();
  }

  function systemLine() {
    if (!system) return null;
    if (system.proxy) return h('p', { class: 'dim indent' }, t(system.from_pac ? 'setup.net_system_pac_proxy' : 'setup.net_system_now', { proxy: system.proxy }));
    if (system.pac) return h('p', { class: 'warn indent' }, t('setup.net_system_pac'));
    if (system.socks_only) return h('p', { class: 'warn indent' }, t('setup.net_system_socks'));
    return h('p', { class: 'dim indent' }, t('setup.net_system_none'));
  }

  function netResults() {
    if (!netTest) return null;
    if (netTest.busy) return h('p', { class: 'dim', role: 'status' }, t('setup.net_testing'));
    if (netTest.error) return h('p', { class: 'bad', role: 'status' }, netTest.error);
    const cell = (step) => {
      if (!step || step.state === 'skipped') return h('td', { class: 'dim' }, t('setup.net_skipped'));
      return h('td', { class: step.state === 'ok' ? 'good' : 'bad' }, t(step.state === 'ok' ? 'setup.net_ok' : 'setup.net_failed'));
    };
    const rows = netTest.results.map((r) => {
      const steps = new Map(r.steps.map((s) => [s.step, s]));
      return h('tr', null, h('td', null, r.site), NET_STEPS.map(([name]) => cell(steps.get(name))),
        h('td', { class: r.ok ? 'good' : 'bad' }, r.ok ? t('setup.net_reached', { s: Math.max(0.1, r.ms / 1000).toFixed(1) }) : t('setup.net_failed')));
    });
    const failures = netTest.results.filter((r) => !r.ok).map((r) => h('p', { class: 'bad' },
      r.site + ' · ' + t(NET_FAIL[r.code] || 'setup.net_fail_broken', { status: r.status || '' })));
    const hint = netTest.mode === 'direct' && failures.length && netTest.system && netTest.system.proxy
      ? h('p', null, t('setup.net_hint_system', { proxy: netTest.system.proxy })) : null;
    return h('div', { class: 'note', role: 'status' },
      h('p', { class: 'dim' }, netTest.proxy ? t('setup.net_tested_proxy', { proxy: netTest.proxy }) : t('setup.net_tested_direct')),
      h('table', { class: 'tiers' },
        h('thead', null, h('tr', null, h('th', null, t('setup.net_col_site')), NET_STEPS.map(([, key]) => h('th', null, t(key))),
          h('th', null, t('setup.net_col_result')))),
        h('tbody', null, rows)),
      failures, hint);
  }

  const note = (m) => (m ? h('p', { class: m.cls }, m.text) : null);
  // a choice: the page shows what it opens, and the section is kept
  const radio = (name, value, current, label, onPick, section) => h('label', null,
    h('input', { type: 'radio', name, checked: current === value, onchange: () => { onPick(value); draw(); if (section) commit(section); } }), label);
  // a text field of a section: kept when it is left or Enter is pressed (the browser's change event)
  const text = (attrs, section, set) => h('input', { type: 'text', ...attrs,
    oninput: (e) => set(e.target.value), onchange: () => commit(section) });

  function folderTable() {
    if (!form.folders.length) return h('p', { class: 'dim' }, t('setup.no_folders'));
    return h('table', null,
      h('thead', null, h('tr', null,
        h('th', null, t('setup.col_use')), h('th', null, t('setup.col_folder')), h('th', null, t('setup.col_type')),
        h('th', { class: 'num' }, t('setup.col_files')), h('th', null, t('setup.col_source')), h('th', null, ''))),
      h('tbody', null, form.folders.map((f, i) => h('tr', null,
        h('td', null, h('input', { type: 'checkbox', checked: !!f.enabled, onchange: (e) => { f.enabled = e.target.checked; commit('folders', 600); } })),
        h('td', { class: 'path' }, f.path, f.exists === false ? h('span', { class: 'warn' }, ' ' + t('setup.missing')) : null),
        h('td', null, typeSelect(f.comfy_type, (v) => { f.comfy_type = v; drawFolders(); commit('folders'); })),
        h('td', { class: 'num' }, f.files === undefined || f.files === null ? '' : f.files + ' · ' + formatBytes(f.bytes)),
        h('td', null, t(SOURCE_KEYS[f.source] || 'setup.source_saved')),
        h('td', null, h('button', { onclick: () => { form.folders.splice(i, 1); drawFolders(); commit('folders'); } }, t('setup.remove')))))));
  }

  function drawFolders() {
    if (!foldersBox) return;
    fill(foldersBox, note(messages.detect), detectionNotes(),
      h('h3', null, t('setup.folders_heading')),
      h('p', { class: 'dim' }, t('setup.folders_help')),
      folderTable());
  }

  function detectionNotes() {
    const d = form.detection;
    if (!d || (!d.found && !d.models_dir)) return null;
    const lines = [];
    const sourceKey = { default: 'setup.models_default', launcher: 'setup.models_launcher', manual: 'setup.models_manual' }[d.models_dir_source];
    lines.push(h('p', null, t('setup.models_dir_is', { path: d.models_dir }), ' ', h('span', { class: 'dim' }, t(sourceKey))));
    for (const hint of d.hints) {
      lines.push(h('p', { class: 'dim' }, t('setup.hint_line', { file: hint.file, option: hint.option, value: hint.value })));
    }
    for (const f of d.extra_files) {
      lines.push(h('p', { class: f.ok ? 'dim' : 'bad' },
        f.ok ? t('setup.extra_ok', { path: f.path, n: f.entries }) : t('setup.extra_bad', { path: f.path, error: f.error })));
    }
    return h('div', { class: 'note' }, lines);
  }

  // ---- the local model that reads the authors' notes -----------------------------------------------------------
  const INSTALL_ERRORS = { unsupported: 'setup.install_err_unsupported', no_release: 'setup.install_err_no_release',
    not_found: 'setup.install_err_not_found', network: 'setup.install_err_network', disk_full: 'setup.install_err_disk_full',
    checksum: 'setup.install_err_checksum', cancelled: 'setup.install_err_cancelled', settings: 'setup.install_err_settings',
    disk: 'setup.install_err_disk' };
  const INSTALL_STEPS = { starting: 'setup.install_starting', downloading: 'setup.install_downloading',
    extracting: 'setup.install_extracting', verifying: 'setup.install_verifying', configuring: 'setup.install_configuring' };

  function gb(mb) { return mb ? Math.round(mb / 1024) : 0; }

  function hardwareLine() {
    if (!reader) return null;
    const hw = reader.hardware || {};
    const gpu = (hw.gpus || [])[0];
    const ram = hw.ram_mb ? t('setup.reader_ram', { gb: gb(hw.ram_mb) }) : '';
    if (hw.assumed_vram_mb) return h('p', null, t('setup.reader_gpu_assumed', { gb: gb(hw.assumed_vram_mb) }) + ram);
    return h('p', null, gpu ? t('setup.reader_gpu', { name: gpu.name, gb: gb(gpu.vram_mb) }) + ram : t('setup.reader_no_gpu') + ram);
  }

  function tierTable() {
    if (!reader) return null;
    const rows = reader.tiers.map((tier) => {
      const m = reader.models[tier.model];
      return h('tr', { class: tier.model === reader.recommended ? 'chosen' : null },
        h('td', null, t('setup.reader_tier', { gb: tier.vram_gb })), h('td', null, m.label),
        h('td', { class: 'num' }, m.gb + ' GB'), h('td', { class: 'num' }, t('setup.reader_tier_ram', { gb: m.ram })));
    });
    return h('table', { class: 'tiers' },
      h('thead', null, h('tr', null, h('th', null, t('setup.reader_col_card')), h('th', null, t('setup.reader_col_model')),
        h('th', { class: 'num' }, t('setup.reader_col_size')), h('th', { class: 'num' }, t('setup.reader_col_ram')))),
      h('tbody', null, rows));
  }

  function idleText(seconds) {
    const s = Number(seconds);
    return s % 60 === 0 ? t('setup.idle_min', { n: s / 60 }) : t('setup.idle_sec', { n: s });
  }

  // The model in the settings is the one saved, and its files are there: its state instead of the download, so that
  // nobody downloads 15 GB again by mistake (the user's choice of the drafts, 2026-10-02).
  function modelInPlace() {
    return Boolean(reader && reader.mode === 'managed' && reader.ready && reader.managed
      && form.readerServer === reader.managed.server && form.readerModel === reader.managed.model_file);
  }

  function fillStatus() {
    const idle = idleText(reader.idle_stop);
    const parts = [];
    if (reader.install && reader.install.state === 'done') parts.push(h('p', { class: 'good' }, t('setup.install_done')));
    if (reader.server_running) {
      parts.push(h('p', null, t('setup.reader_running', { idle })),
        h('div', { class: 'actions' }, h('button', { onclick: stopReader }, t('setup.reader_stop_now'))));
    } else {
      parts.push(h('p', { class: 'good' }, t('setup.reader_ready')), h('p', { class: 'dim' }, t('setup.reader_ready_help', { idle })));
    }
    parts.push(note(messages.install));
    fill(statusNode, parts);
  }

  function statusBlock() {
    statusNode = h('div', { class: 'note', role: 'status' });
    fillStatus();
    return statusNode;
  }

  function installBlock() {
    if (!reader) return null;
    if (modelInPlace()) return statusBlock();
    const install = reader.install || {};
    const running = INSTALLING.includes(install.state);
    const model = reader.recommended && reader.models[reader.recommended];
    const parts = [h('p', { class: 'dim' }, t(reader.install_dir_default ? 'setup.reader_install_help' : 'setup.reader_install_help_custom'))];
    if (running) {
      const total = install.bytes_total;
      const share = total ? Math.floor((install.bytes_done / total) * 100) : null;
      parts.push(h('p', null, t(INSTALL_STEPS[install.state]), install.file ? ' · ' + install.file : '',
        share !== null ? ' · ' + share + '%' : '', install.speed ? ' · ' + formatBytes(install.speed) + '/s' : ''),
      h('div', { class: 'actions' }, h('button', { onclick: async () => { await api('POST', '/api/ui/reader/install/cancel', {}); loadReader(); } },
        t('common.cancel'))));
    } else {
      if (install.state === 'done') parts.push(h('p', { class: 'good' }, t('setup.install_done')));
      if (install.state === 'failed' || install.state === 'cancelled') {
        parts.push(h('p', { class: install.state === 'failed' ? 'bad' : 'warn' }, t(INSTALL_ERRORS[install.error] || 'setup.install_err_network'),
          install.detail ? h('span', { class: 'dim' }, ' (' + install.detail + ')') : null));
      }
      parts.push(h('div', { class: 'actions' }, h('button', { class: 'primary', disabled: !model, onclick: installModel },
        model ? t('setup.reader_install', { model: model.label, gb: model.gb }) : t('setup.reader_install_none'))));
    }
    parts.push(note(messages.install));
    return h('div', { class: 'note' }, parts);
  }

  function readerSection() {
    const rec = reader && reader.recommended && reader.models[reader.recommended];
    return [
      h('h2', null, t('setup.reader')),
      h('p', { class: 'dim' }, t('setup.reader_intro')),
      hardwareLine(),
      reader ? h('p', null, rec ? t('setup.reader_recommend', { model: rec.label })
        : h('span', { class: 'bad' }, t('setup.reader_recommend_none', { gb: reader.min_vram_gb }))) : null,
      tierTable(),
      h('div', { class: 'choices' },
        radio('reader', 'rules', form.readerMode, t('setup.reader_rules'), (v) => { form.readerMode = v; }, 'reader'),
        radio('reader', 'managed', form.readerMode, t('setup.reader_managed'), (v) => { form.readerMode = v; }, 'reader'),
        form.readerMode === 'managed' ? h('div', { class: 'indent' },
          h('div', { class: 'field' }, h('span', null, t('setup.reader_server')),
            text({ value: form.readerServer, placeholder: t('setup.reader_server_placeholder') }, 'reader', (v) => { form.readerServer = v; }),
            h('button', { onclick: async () => { const p = await pickPath({ start: form.readerServer, files: true }); if (p) { form.readerServer = p; draw(); commit('reader'); } } }, t('common.browse'))),
          h('div', { class: 'field' }, h('span', null, t('setup.reader_model_file')),
            text({ value: form.readerModel, placeholder: t('setup.reader_model_placeholder') }, 'reader', (v) => { form.readerModel = v; }),
            h('button', { onclick: async () => { const p = await pickPath({ start: form.readerModel, files: true }); if (p) { form.readerModel = p; draw(); commit('reader'); } } }, t('common.browse'))),
          h('div', { class: 'field' }, h('span', null, t('setup.reader_context')),
            h('input', { type: 'number', min: ctx.state.limits.context[0], max: ctx.state.limits.context[1], step: 1024,
              value: form.readerContext, oninput: (e) => { form.readerContext = e.target.value; }, onchange: () => commit('reader') })),
          h('div', { class: 'field' }, h('span', null, t('setup.reader_args')),
            text({ value: form.readerArgs }, 'reader', (v) => { form.readerArgs = v; })),
          installSlot = h('div', null, installBlock())) : null,
        radio('reader', 'endpoint', form.readerMode, t('setup.reader_endpoint'), (v) => { form.readerMode = v; }, 'reader'),
        form.readerMode === 'endpoint' ? h('div', { class: 'indent' },
          h('div', { class: 'field' }, h('span', null, t('setup.reader_url')),
            text({ value: form.endpointUrl, placeholder: t('setup.reader_url_placeholder') }, 'reader', (v) => { form.endpointUrl = v; })),
          h('div', { class: 'field' }, h('span', null, t('setup.reader_model_name')),
            text({ value: form.endpointModel }, 'reader', (v) => { form.endpointModel = v; }),
            h('button', { onclick: probe }, t('setup.check'))),
          h('div', { class: 'field' }, h('span', null, t('setup.reader_key')),
            text({ type: 'password', autocomplete: 'off', value: form.endpointKey,
              placeholder: cfg.reader.endpoint.has_key ? t('setup.token_kept') : t('setup.reader_key_placeholder') }, 'reader', (v) => { form.endpointKey = v; })),
          note(messages.probe)) : null),
      errorSlot('reader'),
    ];
  }

  // ---- appearance: shown and kept at once ------------------------------------------------------------------------
  const lookBox = h('div');
  // the window says only after a moment whether this Windows shows a material: the section is drawn again then
  const onBackdrop = () => { if (lookBox.isConnected) drawLook(); else document.removeEventListener('backdrop', onBackdrop); };
  document.addEventListener('backdrop', onBackdrop);
  function drawLook() {
    const looks = lookList();
    const current = looks.find((l) => l.id === form.background) || looks[0];
    const single = Boolean(current && current.single);
    const choose = (change) => {
      Object.assign(form, change);
      ctx.previewLook({ theme: form.theme, background: form.background, backdrop: form.backdrop });
      drawLook();
      commit('look');
    };
    const name = (l) => (LOOK_NAMES[l.id] ? t(LOOK_NAMES[l.id]) : l['name_' + currentLang()] || l.name_en || l.id);
    const theme = (value) => h('button', { type: 'button', 'aria-pressed': String(!single && form.theme === value), disabled: single,
      onclick: () => choose({ theme: value }) }, t(THEMES[value]));
    const focused = [...lookBox.querySelectorAll('button')].indexOf(document.activeElement);   // kept across the redraw
    fill(lookBox,
      h('h2', null, t('setup.appearance')),
      h('div', { class: 'field' }, h('span', null, t('setup.theme')),
        h('div', { class: 'seg', role: 'group', 'aria-label': t('setup.theme') }, Object.keys(THEMES).map(theme))),
      h('div', { class: 'field' }, h('span', null, t('setup.background')),
        h('div', { class: 'swatches', role: 'group', 'aria-label': t('setup.background') }, looks.map((l) =>
          h('button', { class: 'swatch', type: 'button', 'aria-pressed': String(l.id === (current && current.id)), onclick: () => choose({ background: l.id }),
            style: `--sw-light: ${l.single ? l.dark.raised : l.light.bg}; --sw-dark: ${l.dark.panel}` },
            h('i', { 'aria-hidden': 'true' }), name(l))))),
      // the material only where the window can show one
      backdropOffered() ? h('div', { class: 'field' }, h('span', null, t('setup.backdrop')),
        h('div', { class: 'seg', role: 'group', 'aria-label': t('setup.backdrop') }, Object.keys(BACKDROPS).map((value) =>
          h('button', { type: 'button', 'aria-pressed': String(form.backdrop === value), onclick: () => choose({ backdrop: value }) },
            t(BACKDROPS[value]))))) : null,
      errorSlot('look'));
    const again = focused >= 0 && lookBox.querySelectorAll('button')[focused];
    if (again && !again.disabled) again.focus();
    return lookBox;
  }

  function draw() {
    // the ComfyUI folder and the models folder are read when changed (Enter, or the field left), chosen, or by the button
    const comfyInput = h('input', { type: 'text', value: form.comfyDir, placeholder: t('setup.comfy_placeholder'),
      oninput: (e) => { form.comfyDir = e.target.value; }, onchange: detect });
    const modelsInput = h('input', { type: 'text', value: form.modelsDir, placeholder: t('setup.models_placeholder'),
      oninput: (e) => { form.modelsDir = e.target.value; }, onchange: detect });
    const addInput = h('input', { type: 'text', placeholder: t('setup.add_placeholder'),
      onkeydown: (e) => { if (e.key === 'Enter') add(); } });
    let addType = '';
    const addSelect = h('select', { onchange: (e) => { addType = e.target.value; } },
      h('option', { value: '' }, t('setup.type_by_name')),
      ctx.state.types.map((n) => h('option', { value: n }, typeLabel(n))));
    const add = async () => {
      await addFolder(addInput.value.trim(), addType);
      if (!messages.add) addInput.value = '';
    };
    foldersBox = h('div');
    addNote = h('div', null, note(messages.add));
    problemLine = configProblem ? h('p', { class: 'bad' }, t('setup.config_unreadable')) : null;

    fill(root,
      h('h1', null, ctx.firstRun ? t('setup.title_first') : t('setup.title')),
      ctx.firstRun ? h('p', null, t('setup.intro')) : null,
      problemLine,

      h('h2', null, t('setup.language')),
      h('div', { class: 'field' },
        h('select', { onchange: (e) => { form.language = e.target.value; ctx.setLanguage(e.target.value); draw(); commit('language'); } },
          languages().map((lang) => h('option', { value: lang, selected: form.language === lang }, textIn(lang, 'meta.lang_name'))))),
      errorSlot('language'),

      ctx.firstRun ? null : drawLook(),

      h('h2', null, t('setup.models')),
      h('h3', null, t('setup.comfy_heading')),
      h('p', { class: 'dim' }, t('setup.comfy_help')),
      h('div', { class: 'field' }, h('span', null, t('setup.comfy_dir')), comfyInput,
        h('button', { onclick: async () => { const p = await pickPath({ start: form.comfyDir }); if (p) { form.comfyDir = comfyInput.value = p; detect(); } } }, t('common.browse')),
        h('button', { class: 'primary', onclick: detect }, t('setup.read'))),
      h('div', { class: 'field' }, h('span', null, t('setup.models_dir')), modelsInput,
        h('button', { onclick: async () => { const p = await pickPath({ start: form.modelsDir || form.comfyDir }); if (p) { form.modelsDir = modelsInput.value = p; detect(); } } }, t('common.browse'))),
      foldersBox,
      h('div', { class: 'field' }, h('span', null, t('setup.add_folder')), addInput,
        h('button', { onclick: async () => { const p = await pickPath({ start: addInput.value }); if (p) addInput.value = p; } }, t('common.browse')),
        addSelect,
        h('button', { onclick: add }, t('setup.add'))),
      addNote,
      errorSlot('folders'),

      h('h2', null, t('setup.civitai')),
      h('p', { class: 'dim' }, t('setup.civitai_help')),
      h('div', { class: 'choices' },
        radio('token', 'none', form.tokenSource, t('setup.token_none'), (v) => { form.tokenSource = v; }, 'token'),
        radio('token', 'value', form.tokenSource, t('setup.token_value'), (v) => { form.tokenSource = v; }, 'token'),
        form.tokenSource === 'value' ? h('div', { class: 'field indent' },
          text({ type: 'password', autocomplete: 'off', value: form.token,
            placeholder: cfg.civitai.has_token && cfg.civitai.token_source === 'value' ? t('setup.token_kept') : t('setup.token_placeholder') },
          'token', (v) => { form.token = v; })) : null,
        radio('token', 'env_file', form.tokenSource, t('setup.token_env'), (v) => { form.tokenSource = v; }, 'token'),
        form.tokenSource === 'env_file' ? h('div', { class: 'indent' },
          h('div', { class: 'field' }, h('span', null, t('setup.env_file')),
            text({ value: form.envFile }, 'token', (v) => { form.envFile = v; }),
            h('button', { onclick: async () => { const p = await pickPath({ start: '', files: true }); if (p) { form.envFile = p; draw(); commit('token'); } } }, t('common.browse'))),
          h('div', { class: 'field' }, h('span', null, t('setup.env_var')),
            text({ value: form.envVar }, 'token', (v) => { form.envVar = v; }),
            h('button', { onclick: checkEnv }, t('setup.check'))),
          note(messages.env)) : null),
      errorSlot('token'),

      h('h2', null, t('setup.network')),
      h('div', { class: 'choices' },
        radio('net', 'system', form.netMode, t('setup.net_system'), (v) => { form.netMode = v; netTest = null; }, 'net'),
        form.netMode === 'system' ? systemLine() : null,
        radio('net', 'direct', form.netMode, t('setup.net_direct'), (v) => { form.netMode = v; netTest = null; }, 'net'),
        radio('net', 'proxy', form.netMode, t('setup.net_proxy'), (v) => { form.netMode = v; netTest = null; }, 'net'),
        form.netMode === 'proxy' ? h('div', { class: 'field indent' },
          text({ value: form.proxy, placeholder: t('setup.proxy_placeholder') }, 'net', (v) => { form.proxy = v; })) : null),
      errorSlot('net'),
      h('div', { class: 'actions' }, h('button', { disabled: Boolean(netTest && netTest.busy), onclick: testNet }, t('setup.net_test'))),
      netResults(),

      ctx.firstRun ? null : readerSection(),
      ctx.firstRun ? null : updatesNode,

      // the end of the page: where the data is; in the first-run setup, the button that saves it all, under a rule
      // without a heading (the user's choice: a heading over a button of the same word said it twice)
      h('div', { class: 'page-end' },
        h('p', { class: 'dim' }, t('setup.data_dir', { path: ctx.state.data_dir })),
        ctx.firstRun ? note(messages.save) : null,
        ctx.firstRun ? h('div', { class: 'actions' }, h('button', { class: 'primary', onclick: save }, t('setup.save_first'))) : null),
    );
    drawFolders();
  }

  draw();
  fillUpdates();
  loadSystem();
  if (!ctx.firstRun) loadReader();
  // a first start after the Windows setup: the folders came from install.json without their file counts, and the
  // ones that do not exist were not marked; reading ComfyUI again shows both, and keeps the ticks as they were
  else if (form.comfyDir && form.folders.length) detect();
}
