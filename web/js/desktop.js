// The Windows app (desktop/) shows this page in a window without a title bar: the top bar takes its place. In the
// app, the bar gets the three window buttons and is where the window is dragged by; in a browser none of this shows.
// "?shell=desktop" shows the buttons in a browser too, for looking at them.
import { h, fill } from './dom.js';
import { t, currentLang } from './i18n.js';
import { icon } from './ui.js';
import { call, on } from '../kit/bridge.js';

// the window's host gives the page window.__abHost before any script runs (app-base kit)
export const inWindow = Boolean(window.__abHost);
const inApp = inWindow || new URLSearchParams(location.search).get('shell') === 'desktop';
let maximized = false;
let group = null;
let toldLang = '';

// subscribed at the top of the module: the window sends what it holds back as soon as the page connects
if (inWindow) on('shell.windowChanged', (state) => { maximized = Boolean(state.maximized); if (group) draw(); });

function act(action) {
  if (inWindow) call('shell.window', { action }).catch(() => {});
}

function draw() {
  const button = (cls, iconId, label, title, action) => h('button', { class: 'win-btn ' + cls, type: 'button', title,
    'aria-label': label, onclick: () => act(action) }, icon(iconId));
  fill(group,
    button('min', 'i-win-min', t('nav.window_min'), t('nav.window_min'), 'minimize'),
    maximized ? button('max', 'i-win-restore', t('nav.window_restore'), t('nav.window_restore'), 'toggleMaximize')
      : button('max', 'i-win-max', t('nav.window_max'), t('nav.window_max'), 'toggleMaximize'),
    button('close', 'i-win-close', t('nav.window_close'), t('nav.window_close_hint'), 'close'));
  group.setAttribute('aria-label', t('nav.window'));
}

// The window's own words (its icon's menu, the loading screen) follow the interface language.
function tellLanguage() {
  const lang = currentLang();
  const code = lang === 'zh' ? 'zh-CN' : lang === 'en' ? 'en' : '';
  if (!inWindow || !code || code === toldLang) return;
  toldLang = code;
  call('settings.set', { values: { 'general.language': code } }).catch(() => { toldLang = ''; });
}

// Puts the buttons at the end of the top bar; called again after the language changes.
export function mountWindowButtons() {
  if (!inApp) return;
  if (!group) {
    document.documentElement.classList.add('desktop');
    group = h('div', { class: 'win-ctl', role: 'group' });
    document.getElementById('top').append(group);
    // the browser's own keys are off in the app; F5 still reloads the page
    window.addEventListener('keydown', (e) => {
      if (e.key === 'F5' && !e.ctrlKey && !e.altKey) { e.preventDefault(); location.reload(); }
    });
  }
  draw();
  tellLanguage();
}

// The base models the library lists, kept by the window for the loading screen of the next start.
export function tellFamilies(families) {
  if (inWindow) call('loader.setFamilies', { families }).catch(() => {});
}
