// The program's own updates (app-base 04, through the window's kernel): the section of the settings page and the plate
// in the top bar. Only in the Windows app, when its configuration has updates on (shell.update) and the copy is an
// installation the setup recorded its parts for (the back end's state, "updatable"); elsewhere nothing shows.
import { h } from './dom.js';
import { t } from './i18n.js';
import { inWindow } from './desktop.js';
import { call, on } from '../kit/bridge.js';

const FAIL_KEYS = { network: 'upd.failed_network', manifest: 'upd.failed_manifest', verify: 'upd.failed_verify', disk: 'upd.failed_disk' };
const MODES = ['notify', 'auto', 'off'];

let configOn = false;       // the window's configuration has updates on
let updatable = false;      // this copy is an installation with its record of installed parts (the back end says)
let enabled = false;        // both
let asked = false;          // a button was pressed in this visit: what a check or download failed on is said then only
let mode = 'notify';        // update.mode, as the window holds it
let last = null;            // the last update.state: { state, version, progress, code }
let notice = null;          // updated, or an install that failed: kept for this visit (several states arrive at a start)
let checked = false;        // a check ran in this visit, so "up to date" can be said
const listeners = new Set();

function changed() {
  enabled = configOn && updatable;
  listeners.forEach((f) => { try { f(); } catch (e) { console.error(e); } });
}

// subscribed at once: the window sends the state it holds as soon as the page connects
if (inWindow) {
  on('update.state', (s) => {
    if (s.state === 'checking') checked = true;
    if (s.state === 'updated' || (s.state === 'failed' && s.code === 'install')) notice = s;
    else if (s.state === 'ready' || s.state === 'downloading') notice = null;
    last = s;
    changed();
  });
  Promise.all([call('config.get', { key: 'shell.update' }), call('settings.get')]).then(([config, settings]) => {
    configOn = Boolean(config && config.config);
    const m = settings && settings.settings && settings.settings['update.mode'];
    if (MODES.includes(m)) mode = m;
    changed();
  }).catch(() => {});
}

export const onUpdates = (f) => { listeners.add(f); return () => listeners.delete(f); };
// From the back end's state (app.js): this copy is an installation the window can update.
export function setUpdatable(flag) {
  if (updatable === Boolean(flag)) return;
  updatable = Boolean(flag);
  changed();
}
export const updatesOn = () => enabled;
export const updateMode = () => mode;

export async function setUpdateMode(value) {
  if (!enabled || !MODES.includes(value) || value === mode) return;
  await call('settings.set', { values: { 'update.mode': value } });
  mode = value;
}

// A step asked of the window; its outcome arrives as update.state. One already under way (busy) is simply that one.
function run(method) {
  asked = true;
  call(method).catch((e) => {
    if (e.code === 'busy') return;
    // no installed-parts record (a copy run from its repository): the window does not update it (kit 0.7.2)
    if (e.code === 'unavailable') { updatable = false; changed(); return; }
    last = { state: 'failed', code: e.code || 'other', version: last ? last.version : '' };
    changed();
  });
}

// What the state says, for the top bar: { kind: 'new' | 'failed', version } or null.
export function plateState() {
  if (!enabled) return null;
  if (notice && notice.state === 'failed') return { kind: 'failed', version: notice.version };
  if (last && ['available', 'downloading', 'ready'].includes(last.state)) return { kind: 'new', version: last.version };
  return null;
}

// The plate opens the settings page at the update section.
let goto = false;
export function takeGoto() {
  const was = goto;
  goto = false;
  return was;
}

function openSection() {
  goto = true;
  if (location.hash === '#/settings') changed();      // already there: the section scrolls into view when drawn again
}

export function updatePlate() {
  const p = plateState();
  if (!p) return null;
  if (p.kind === 'failed') return h('a', { class: 'app-new fail', href: '#/settings', onclick: openSection }, h('b', null, t('upd.plate_failed')));
  return h('a', { class: 'app-new', href: '#/settings', onclick: openSection }, h('b', null, t('upd.plate_new')), h('i', null, p.version));
}

// The settings page's section. current: Model Depot's version; form.updateMode is saved with the page (see setup.js).
export function updateSection(current, form, radio) {
  if (!enabled) return null;
  const s = last || { state: 'idle' };
  const failedInstall = notice && notice.state === 'failed' ? notice : null;
  const target = s.version || (failedInstall && failedInstall.version) || '';
  const offering = ['available', 'downloading', 'ready'].includes(s.state) || failedInstall;
  const ledger = h('div', { class: 'upd-ledger' },
    h('span', null, t('upd.current'), h('b', null, current)),
    offering && target ? h('span', null, t('upd.newer'), h('b', { class: 'newer' }, target)) : null);

  const lines = [];
  const buttons = [];
  const check = (disabled) => h('button', { type: 'button', disabled, onclick: () => run('update.check') }, t('upd.check'));
  if (s.state === 'checking') {
    lines.push(h('p', { class: 'upd-state' }, h('span', { class: 'working' }, t('upd.checking'))));
    buttons.push(check(true));
  } else if (s.state === 'available') {
    buttons.push(h('button', { class: 'primary', type: 'button', onclick: () => run('update.download') }, t('upd.download')), check(false));
  } else if (s.state === 'downloading') {
    const pct = Math.round((s.progress || 0) * 100);
    lines.push(h('div', { class: 'upd-now' }, h('span', null, t('upd.downloading')), h('span', { class: 'n' }, pct + '%')),
      h('div', { class: 'upd-gauge' }, h('i', { style: 'width:' + pct + '%' })));
  } else if (s.state === 'ready') {
    lines.push(h('p', { class: 'upd-state' }, t('upd.ready')));
    buttons.push(h('button', { class: 'primary', type: 'button', onclick: () => run('update.apply') }, t('upd.apply')));
  } else if (s.state === 'installing') {
    lines.push(h('p', { class: 'upd-state' }, t('upd.installing')));
  } else if (failedInstall) {
    lines.push(h('p', { class: 'upd-state bad' }, t('upd.failed_install', { version: failedInstall.version, current })));
    buttons.push(h('button', { class: 'primary', type: 'button', onclick: () => run('update.download') }, t('upd.retry')));
  } else if (s.state === 'failed' && asked) {
    // a check or download the user asked for; one the window ran by itself (no network, nothing published yet) is not
    // reported
    lines.push(h('p', { class: 'upd-state bad' }, t(FAIL_KEYS[s.code] || 'upd.failed_other')));
    buttons.push(check(false));
  } else {
    if (notice && notice.state === 'updated') lines.push(h('p', { class: 'upd-state good' }, t('upd.updated', { version: notice.version })));
    else if (checked && s.state === 'idle') lines.push(h('p', { class: 'upd-state good' }, t('upd.latest')));
    buttons.push(check(false));
  }

  return [
    h('h2', { id: 'updates' }, t('upd.title')),
    h('div', { class: 'choices' },
      radio('upd', 'notify', form.updateMode, t('upd.mode_notify'), (v) => { form.updateMode = v; }),
      radio('upd', 'auto', form.updateMode, t('upd.mode_auto'), (v) => { form.updateMode = v; }),
      radio('upd', 'off', form.updateMode, t('upd.mode_off'), (v) => { form.updateMode = v; })),
    h('div', { class: 'note upd' }, ledger, lines, buttons.length ? h('div', { class: 'actions' }, buttons) : null),
  ];
}
