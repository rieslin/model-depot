// The inventory: how many files, how many recognised, which are not, and how far the background work is.
// Deliberately bare: it is here to check the scan, not to be the model library page.
import { api } from './api.js';
import { h, clear, fill, formatBytes, formatDuration } from './dom.js';
import { t, locale, joinList } from './i18n.js';
import { pageSetting, serverState } from './ui.js';
import { editOnOpen } from './dossier.js';
import { familyName } from './families.js';

const STATUS_KEYS = { civitai: 'inv.status_civitai', huggingface: 'inv.status_huggingface', linked: 'inv.status_linked',
  local: 'inv.status_local', no_check: 'inv.status_no_check', unidentified: 'inv.status_unidentified',
  waiting: 'inv.status_waiting', error: 'inv.status_error' };
const STATUS_CLASS = { civitai: 'good', huggingface: 'good', linked: '', local: 'good', no_check: 'dim', unidentified: 'warn',
  waiting: 'dim', error: 'bad' };
// The base-model column: a VAE or text encoder of the companions list shows every base model that uses it (several
// share one), whatever civitai calls it; another file its own family.
const SHARED_KINDS = new Set(['vae', 'text_encoder']);
export function familyCell(f) {
  const used = f.used_by || [];
  if (used.length && (SHARED_KINDS.has(f.kind) || f.family === 'unknown')) return joinList(used.map(familyName));
  return f.family === 'unknown' ? '' : f.family;
}
// what "identified" is made of, in this order
const SPLIT_KEYS = { civitai: 'inv.split_civitai', huggingface: 'inv.split_huggingface', linked: 'inv.split_linked',
  local: 'inv.split_local' };
// Files of other kinds (detection and face-swap models of custom nodes and the like) are not shown anywhere, here
// neither: the counts below leave them out too. The program still keeps them in its index.
// civitai's trouble in words, not codes
const WHY = { network: 'inv.why_network', rate_limited: 'inv.why_rate_limited', server: 'inv.why_server', auth: 'inv.why_auth' };
const why = (code) => t(WHY[code] || 'inv.why_other');
// between a line's counts and the state that follows them (running, the last failure, the next try)
const SEP = ' · ';
// The kinds left out are the page's setting (advanced.json "page" inventory_hidden_kinds); the rest in the server's order.
const hiddenKinds = () => pageSetting('inventory_hidden_kinds');
const kindOrder = () => serverState().kinds.filter((k) => !hiddenKinds().includes(k));
const time = (seconds) => new Date(seconds * 1000).toLocaleTimeString(locale());

// The counts without the hidden kinds.
function shownSummary(s) {
  const out = { ...s, by_kind: { ...s.by_kind } };
  for (const kind of hiddenKinds()) {
    const hidden = out.by_kind[kind];
    if (!hidden) continue;
    delete out.by_kind[kind];
    for (const key of ['files', 'bytes', 'civitai', 'huggingface', 'linked', 'local', 'identified', 'no_check', 'unidentified',
      'waiting', 'error']) out[key] -= hidden[key] || 0;
  }
  return out;
}

let timer = null;
let current = 0;      // goes up each time the view is drawn or left; an older view's refresh loop then stops itself

export function stopInventory() {
  current += 1;
  if (timer) clearTimeout(timer);
  timer = null;
}

export function renderInventory(root) {
  stopInventory();
  const mine = current;
  const view = { revision: -1, files: [], summary: null, progress: null, status: 'unidentified', kind: '', query: '',
    message: null, loading: false, fetchedAt: 0, fillNeeds: null, fillRunning: false, fillReading: 0, needsAt: 0,
    needsLoading: false,
    // the file whose actions are open, the links typed per file, each file's last outcome, the files acted on here
    // (they stay in the list after their status changes, so the outcome can be read), and a request under way
    open: null, drafts: {}, results: {}, touched: new Set(), busy: null };

  // What filling in the details would do: counted on the server over every model, so read when the page opens and
  // when something changed it, not with every refresh.
  async function loadNeeds() {
    if (view.needsLoading) return;
    view.needsLoading = true;
    view.needsAt = Date.now();
    try {
      const data = await api('GET', '/api/ui/fill');
      if (mine !== current) return;
      view.fillNeeds = data.needs;
      if (view.progress) { view.progress.fill = data.progress; drawWork(); }
    } catch (e) { /* the counts stay as they were */ } finally {
      view.needsLoading = false;
    }
  }

  const numbers = h('div', { class: 'numbers' });
  const work = h('div');
  const kinds = h('div');
  const filters = h('div', { class: 'bar' });
  const table = h('div');
  const message = h('p');

  fill(root,
    h('h1', null, t('inv.title')),
    numbers,
    h('h2', null, t('inv.progress')),
    work,
    message,
    h('h2', null, t('inv.by_kind')),
    kinds,
    h('h2', null, t('inv.files')),
    filters,
    table,
  );

  const act = async (fn, done) => {
    try {
      await fn();
      view.message = done ? { text: done, cls: 'dim' } : null;
    } catch (e) {
      view.message = { text: e.message, cls: 'bad' };
    }
    drawMessage();
    tick(true);
  };

  function drawMessage() {
    clear(message);
    if (view.message) { message.className = view.message.cls; message.append(view.message.text); }
  }

  function drawNumbers() {
    const s = view.summary;
    if (!s) return;
    const box = (label, value, extra) => h('div', null, h('b', null, String(value)), label, extra ? h('div', { class: 'dim' }, extra) : null);
    fill(numbers,
      box(t('inv.n_files'), s.files, formatBytes(s.bytes)),
      box(t('inv.n_identified'), s.identified, Object.keys(SPLIT_KEYS).filter((k) => k === 'civitai' || s[k])
        .map((k) => t(SPLIT_KEYS[k], { n: s[k] || 0 })).join(t('inv.split_sep'))),
      box(t('inv.n_unidentified'), s.unidentified),
      s.no_check ? box(t('inv.n_no_check'), s.no_check) : null,
      box(t('inv.n_waiting'), s.waiting),
      s.error ? box(t('inv.n_error'), s.error) : null,
    );
  }

  function drawWork() {
    const p = view.progress;
    if (!p) return;
    const lines = [];
    // scan
    const scan = p.scan;
    lines.push(h('p', null, h('b', null, t('inv.scan') + ' '),
      scan.running ? t('inv.scan_running')
        : scan.error ? h('span', { class: 'bad' }, scan.error)
          : scan.finished_at ? t('inv.scan_done', { time: time(scan.finished_at) }) : t('inv.scan_never')));
    const missing = (scan.folders || []).filter((f) => !f.exists);
    if (missing.length) lines.push(h('p', { class: 'warn' }, t('inv.folders_missing', { list: joinList(missing.map((f) => f.path), true) })));
    // fingerprints
    const hash = p.hash;
    const hashText = t('inv.hash_counts', { done: hash.done_files, total: hash.files, done_bytes: formatBytes(hash.done_bytes), total_bytes: formatBytes(hash.bytes) });
    const current = joinList(hash.current.map((c) => c.name + ' ' + Math.floor(100 * c.done / Math.max(1, c.bytes)) + '%'), true);
    lines.push(h('div', { class: 'bar' }, h('b', null, t('inv.hash')),
      h('progress', { max: Math.max(1, hash.bytes), value: hash.done_bytes }), hashText,
      hash.running && !hash.paused && hash.speed ? h('span', { class: 'dim' }, t('inv.hash_speed', { speed: formatBytes(hash.speed), eta: formatDuration(hash.eta) })) : null,
      hash.paused ? h('span', { class: 'warn' }, t('inv.hash_paused')) : null,
      hash.done_files < hash.files || hash.paused
        ? h('button', { onclick: () => act(() => api('POST', '/api/ui/hashing', { paused: !hash.paused })) }, hash.paused ? t('inv.resume') : t('inv.pause'))
        : null));
    if (current) lines.push(h('p', { class: 'dim' }, t('inv.hash_current', { name: current })));
    if (hash.errors) lines.push(h('p', { class: 'bad' }, t('inv.hash_errors', { n: hash.errors })));
    // civitai
    const civ = p.civitai;
    lines.push(h('p', null, h('b', null, t('inv.civitai') + ' '),
      t('inv.civitai_counts', { found: civ.found, not_found: civ.not_found, bundled: civ.bundled, pending: civ.pending }),
      civ.running ? SEP + t('inv.civitai_running') : '',
      civ.last_error ? h('span', { class: 'bad' }, SEP + t('inv.civitai_error', { code: why(civ.last_error) })) : null,
      civ.waiting_until ? h('span', { class: 'dim' }, SEP + t('inv.civitai_retry', { time: time(civ.waiting_until) })) : null));
    // covers
    lines.push(h('p', null, h('b', null, t('inv.covers') + ' '), t('inv.covers_counts', { ready: p.covers.ready, failed: p.covers.failed }),
      p.covers.running ? SEP + t('inv.covers_running') : ''));
    // filling in every model's page, example images and notes at once
    const fl = p.fill;
    const needs = view.fillNeeds;
    let state = '';
    if (fl.running) state = t('inv.fill_running', fl);
    else if (needs) {
      state = !needs.pages && !needs.samples && !needs.videos && !needs.notes ? t('inv.fill_complete')
        : t(needs.reader_ready ? 'inv.fill_needs' : 'inv.fill_needs_rules', needs);
    }
    const last = fl.running || !fl.finished_at ? null
      : fl.error ? h('span', { class: 'bad' }, t('inv.fill_error', { code: why(fl.error) }))
        : t(fl.stopped ? 'inv.fill_stopped' : 'inv.fill_done', { time: time(fl.finished_at) });
    lines.push(h('div', { class: 'bar' }, h('b', null, t('inv.fill')), state,
      fl.running
        ? h('button', { onclick: () => act(() => api('POST', '/api/ui/fill', { action: 'stop' })) }, t('inv.fill_stop'))
        : h('button', { onclick: () => act(() => api('POST', '/api/ui/fill', { action: 'start' })) }, t('inv.fill_start'))));
    const after = [fl.reading ? t('inv.fill_reading', { n: fl.reading }) : null, last,
      fl.failed ? t('inv.fill_failed', { n: fl.failed }) : null].filter(Boolean);
    const sep = t('list.sep_long');
    if (after.length) lines.push(h('p', { class: 'dim' }, after.flatMap((x, i) => (i ? [sep, x] : [x]))));
    // the counts of what is missing are read again when a run ends, and while the local model works through its queue
    if (view.fillRunning && !fl.running) loadNeeds();
    if (!fl.running && fl.reading !== view.fillReading && Date.now() - view.needsAt > 10000) loadNeeds();
    view.fillRunning = fl.running;
    view.fillReading = fl.reading;
    // checking every civitai page for new versions: only when the user asks (2026-10-14)
    const up = p.updates;
    if (up) {
      const counts = up.counts || { newer: 0, entries: 0 };
      const found = !up.checked_at && !up.finished_at ? t('inv.updates_never')
        : counts.newer || counts.entries ? t('inv.updates_found', counts) : t('inv.updates_none');
      lines.push(h('div', { class: 'bar' }, h('b', null, t('inv.updates')), up.running ? t('inv.updates_running', up) : found,
        up.running
          ? h('button', { onclick: () => act(() => api('POST', '/api/ui/updates', { action: 'stop' })) }, t('inv.updates_stop'))
          : h('button', { onclick: () => act(() => api('POST', '/api/ui/updates', { action: 'start' })) }, t('inv.updates_start'))));
      const minutes = Math.max(1, Math.ceil((up.pages || 0) * serverState().config.civitai.request_interval / 60));
      const when = up.checked_at ? new Date(up.checked_at * 1000).toLocaleString(locale()) : null;
      const about = up.running ? null
        : up.error ? h('span', { class: 'bad' }, t('inv.updates_error', { code: why(up.error) }))
          : up.stopped && up.finished_at ? t('inv.updates_stopped', { time: time(up.finished_at) })
            : when ? t('inv.updates_last', { time: when, pages: up.pages, minutes }) : t('inv.updates_first', { pages: up.pages, minutes });
      const tail = [about, up.failed && !up.running ? t('inv.updates_failed', { n: up.failed }) : null].filter(Boolean);
      if (tail.length) lines.push(h('p', { class: 'dim' }, tail.flatMap((x, i) => (i ? [sep, x] : [x]))));
    }
    lines.push(h('div', { class: 'actions' },
      h('button', { onclick: () => act(() => api('POST', '/api/v1/scan', {}), t('inv.rescan_started')) }, t('inv.rescan')),
      h('button', { onclick: () => act(() => api('POST', '/api/ui/recheck', { all: false }), t('inv.recheck_started')) }, t('inv.recheck')),
      h('button', { onclick: () => { if (window.confirm(t('inv.rebuild_confirm'))) act(() => api('POST', '/api/ui/rebuild', {}), t('inv.rebuild_started')); } }, t('inv.rebuild'))));
    fill(work, lines);
  }

  function drawKinds() {
    const s = view.summary;
    if (!s) return;
    const names = Object.keys(s.by_kind).sort((a, b) => kindOrder().indexOf(a) - kindOrder().indexOf(b));
    fill(kinds, h('table', null,
      h('thead', null, h('tr', null, h('th', null, t('inv.col_kind')), h('th', { class: 'num' }, t('inv.n_files')),
        h('th', { class: 'num' }, t('inv.col_size')), h('th', { class: 'num' }, t('inv.n_identified')),
        h('th', { class: 'num' }, t('inv.n_unidentified')), h('th', { class: 'num' }, t('inv.n_no_check')),
        h('th', { class: 'num' }, t('inv.n_waiting')))),
      h('tbody', null, names.map((k) => {
        const row = s.by_kind[k];
        return h('tr', null, h('td', null, t('kind.' + k)), h('td', { class: 'num' }, row.files),
          h('td', { class: 'num' }, formatBytes(row.bytes)), h('td', { class: 'num' }, row.identified),
          h('td', { class: 'num' }, row.unidentified), h('td', { class: 'num' }, row.no_check || 0),
          h('td', { class: 'num' }, row.waiting + row.error));
      }))));
  }

  // The filters are built once: redrawing them with every refresh would take the cursor out of the search box.
  filters.append(
    h('label', null, t('inv.filter_status'),
      h('select', { onchange: (e) => { view.status = e.target.value; drawTable(); } },
        ['unidentified', 'linked', 'no_check', 'local', 'huggingface', 'civitai', 'waiting', 'error', '']
          .map((s) => h('option', { value: s, selected: view.status === s }, s ? t(STATUS_KEYS[s]) : t('inv.all'))))),
    h('label', null, t('inv.filter_kind'),
      h('select', { onchange: (e) => { view.kind = e.target.value; drawTable(); } },
        h('option', { value: '' }, t('inv.all')),
        kindOrder().map((k) => h('option', { value: k }, t('kind.' + k))))),
    h('input', { type: 'text', placeholder: t('inv.search'), oninput: (e) => { view.query = e.target.value; drawTable(); } }),
  );

  // A file civitai does not name, or one the user linked or marked, opens its actions in a row below it.
  const actionable = (f) => Boolean(f.sha256) && (f.status === 'unidentified' || f.user_marked);

  async function act1(f, fn, outcome) {
    view.busy = f.sha256;
    view.touched.add(f.sha256);
    drawTable();
    try {
      const res = await fn();
      view.results[f.sha256] = outcome ? outcome(res) : null;
      if (res && res.status && res.status !== 'unidentified') delete view.drafts[f.sha256];
    } catch (e) {
      view.results[f.sha256] = { text: e.message, cls: 'bad' };
    }
    view.busy = null;
    await tick(true);
    drawTable();
  }

  function actions(f) {
    const busy = view.busy === f.sha256;
    const link = () => {
      const url = (view.drafts[f.sha256] || '').trim();
      if (!url || busy) return;
      act1(f, () => api('POST', '/api/ui/models/' + f.sha256 + '/link', { url }),
        (res) => (res.status === 'civitai' || res.status === 'huggingface' ? { text: t('inv.link_match'), cls: 'good' }
          : { text: t('inv.link_mismatch'), cls: '' }));
    };
    const input = h('input', { type: 'text', placeholder: t('inv.link_placeholder'), value: view.drafts[f.sha256] || '',
      'data-link': f.sha256, disabled: busy,
      oninput: (e) => { view.drafts[f.sha256] = e.target.value; },
      onkeydown: (e) => { if (e.key === 'Enter') link(); } });
    // civitai lists the file as something other models carry along: no check is the likely answer
    const noCheckFirst = !f.user_marked && f.bundled > 0;
    const result = view.results[f.sha256];
    return h('tr', { class: 'inv-act' }, h('td', { colspan: 7 },
      h('div', { class: 'inv-line' }, h('b', null, t('inv.link_label')), input,
        h('button', { class: noCheckFirst ? '' : 'primary', disabled: busy, onclick: link }, t('inv.link_go'))),
      result ? h('p', { class: 'inv-result ' + result.cls, role: 'status' }, result.text) : null,
      h('div', { class: 'inv-line' }, h('b', null, t('inv.more_label')),
        f.user_marked
          ? h('button', { disabled: busy, onclick: () => act1(f, () => api('PUT', '/api/ui/models/' + f.sha256 + '/mark', { no_check: false })) }, t('inv.undo'))
          : h('button', { class: noCheckFirst ? 'primary' : '', disabled: busy,
            onclick: () => act1(f, () => api('PUT', '/api/ui/models/' + f.sha256 + '/mark', { no_check: true })) }, t('inv.mark_no_check')),
        h('button', { disabled: busy, onclick: () => { editOnOpen(f.sha256); location.hash = '#/m/' + f.sha256; } }, t('dos.edit')))));
  }

  function modelCell(f) {
    if (f.link) {
      return [h('a', { href: f.link.url, target: '_blank', rel: 'noreferrer' }, f.link.repo ? f.link.repo + ' / ' + f.link.name : f.link.url)];
    }
    if (f.civitai_url || f.status === 'local') {
      return [f.civitai_url ? h('a', { href: f.civitai_url, target: '_blank', rel: 'noreferrer' }, f.title) : f.title,
        f.version_name ? h('div', { class: 'dim' }, f.version_name) : null];
    }
    return f.bundled ? h('span', { class: 'dim' }, t('inv.bundled', { n: f.bundled })) : '';
  }

  function drawTable() {
    const q = view.query.trim().toLowerCase();
    const rows = view.files.filter((f) => (!view.status || f.status === view.status || view.touched.has(f.sha256))
      && (!view.kind || f.kind === view.kind)
      && (!q || (f.name + ' ' + (f.title || '') + ' ' + f.folder).toLowerCase().includes(q)));
    // a redraw keeps the cursor where it was in a link being typed
    const typing = document.activeElement && document.activeElement.dataset ? document.activeElement.dataset.link : null;
    const caret = typing ? document.activeElement.selectionStart : null;
    if (view.open && !rows.some((f) => f.sha256 === view.open && actionable(f))) view.open = null;
    const body = [];
    for (const f of rows) {
      const can = actionable(f);
      const open = can && view.open === f.sha256;
      body.push(h('tr', { class: can ? 'inv-row' + (open ? ' inv-open' : '') : null, 'aria-expanded': can ? String(open) : null,
        onclick: can ? (e) => { if (e.target.closest('a')) return; view.open = open ? null : f.sha256; drawTable(); } : null },
        h('td', { class: 'path' }, f.name, f.shadowed ? h('span', { class: 'warn' }, ' ' + t('inv.shadowed')) : null),
        h('td', null, t('kind.' + f.kind), h('div', { class: 'dim' }, f.comfy_type)),
        h('td', null, familyCell(f), f.base_model ? h('div', { class: 'dim' }, f.base_model) : null),
        h('td', { class: 'num' }, formatBytes(f.bytes)),
        h('td', { class: STATUS_CLASS[f.status] || null }, t(STATUS_KEYS[f.status]), f.error ? h('div', null, f.error) : null),
        h('td', null, modelCell(f)),
        h('td', { class: 'path dim' }, f.folder)));
      if (open) body.push(actions(f));
    }
    fill(table,
      h('p', { class: 'dim' }, t('inv.shown', { n: rows.length, total: view.files.length })),
      h('table', null,
        h('thead', null, h('tr', null, h('th', null, t('inv.col_name')), h('th', null, t('inv.col_kind')),
          h('th', null, t('inv.col_family')), h('th', { class: 'num' }, t('inv.col_size')), h('th', null, t('inv.col_status')),
          h('th', null, t('inv.col_model')), h('th', null, t('inv.col_folder')))),
        h('tbody', null, body)));
    if (typing) {
      const again = table.querySelector('input[data-link="' + typing + '"]');
      if (again) { again.focus(); if (caret !== null) again.setSelectionRange(caret, caret); }
    }
  }

  async function tick(force) {
    if (mine !== current) return;
    if (timer) clearTimeout(timer);
    timer = null;
    try {
      const data = await api('GET', '/api/ui/progress');
      if (mine !== current) return;
      view.summary = shownSummary(data.summary);
      view.progress = data.progress;
      drawNumbers();
      drawWork();
      drawKinds();
      // The list is re-read when the library changed, but not more than every few seconds while work is going on.
      const due = force === true || (data.revision !== view.revision && Date.now() - view.fetchedAt > 5000);
      if (due && !view.loading) {
        view.loading = true;
        try {
          const inv = await api('GET', '/api/ui/inventory');
          if (mine !== current) return;
          view.files = inv.files.filter((f) => !hiddenKinds().includes(f.kind));
          view.revision = inv.revision;
          view.fetchedAt = Date.now();
          drawTable();
        } finally {
          view.loading = false;
        }
      }
    } catch (e) {
      view.message = { text: e.message, cls: 'bad' };
      drawMessage();
    }
    if (mine === current) timer = setTimeout(tick, pageSetting(view.progress && view.progress.busy ? 'inventory_busy_ms' : 'inventory_idle_ms'));
  }

  tick(true);
  loadNeeds();
}
