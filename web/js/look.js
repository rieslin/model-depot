// The page's colours: a background of catalog/looks.json, in its dark or light set, chosen by the theme (light, dark, or
// as Windows is set). app.css carries the default background in both sets for the first paint; once the settings
// are known every colour is written on the root element, and the window's ground follows (the kit keeps it for the
// next start, so a dark page does not open on a light window).
import { call } from '../kit/bridge.js';
import { inWindow } from './desktop.js';

const darkQuery = window.matchMedia('(prefers-color-scheme: dark)');
let looks = null;
let saved = { theme: 'system', background: '', backdrop: '' };
let backdropWorks = null;      // whether this Windows shows a material behind the window (null: not known yet)
let shown = null;               // what is on screen: the saved choice, or a preview from the settings page

const mix = (a, b, t) => {
  const p = (x) => [1, 3, 5].map((i) => parseInt(x.slice(i, i + 2), 16));
  const x = p(a), y = p(b);
  return '#' + x.map((v, i) => Math.round(v + (y[i] - v) * t).toString(16).padStart(2, '0')).join('');
};

// the tokens of app.css from one set
function tokens(s, light) {
  return {
    '--ground': s.bg, '--paper': s.panel, '--stock': light ? mix(s.panel, '#ffffff', 0.45) : s.raised, '--well': s.raised2,
    '--ink': s.ink, '--ink-2': s.ink2, '--ink-3': mix(s.ink2, s.ink3, 0.5), '--ink-4': s.ink3,
    '--rule': s.line2, '--rule-soft': s.line, '--row-hover': light ? mix(s.panel, s.ink, 0.06) : s.raised2,
    '--dots': s.line2, '--ink-hover': mix(s.ink, s.bg, 0.16), '--on-ink': light ? '#ffffff' : s.bg,
    '--block': s.panel, '--block-lit': light ? mix(s.panel, s.ink, 0.08) : s.raised2, '--block-rule': s.line,
    '--block-hover': light ? mix(s.panel, s.ink, 0.04) : s.raised, '--block-line': s.line2,
    '--on-block': s.ink, '--on-block-2': s.ink3, '--on-block-meta': s.ink2,
  };
}

export function lookList() {
  if (!looks) return [];
  return Object.entries(looks.looks).map(([id, l]) => ({ id, single: Boolean(l.single), dark: l.dark, light: l.light || l.dark,
    name_zh: l.name_zh, name_en: l.name_en }));
}

export function lookDefault() { return (looks && looks.default) || 'grey'; }

// light or dark, as the theme and the background have it
export function schemeOf(choice) {
  const id = choice.background || lookDefault();
  const look = looks && (looks.looks[id] || looks.looks[lookDefault()]);
  if (look && look.single) return 'dark';
  if (choice.theme === 'dark' || choice.theme === 'light') return choice.theme;
  return darkQuery.matches ? 'dark' : 'light';
}

function apply(choice) {
  shown = choice;
  if (!looks) return;
  const id = looks.looks[choice.background] ? choice.background : lookDefault();
  const look = looks.looks[id];
  if (!look) return;
  const scheme = schemeOf({ ...choice, background: id });
  const set = scheme === 'light' && look.light ? look.light : look.dark;
  const root = document.documentElement;
  for (const [k, v] of Object.entries(tokens(set, scheme === 'light'))) root.style.setProperty(k, v);
  const changed = root.dataset.scheme !== scheme || root.style.getPropertyValue('--ground') !== set.bg;
  root.dataset.scheme = scheme;
  root.style.colorScheme = scheme;
  if (changed) document.dispatchEvent(new Event('look'));       // the dossier's flowing colour follows the theme
  // The material behind the window (Windows 11; the user's choice of the settings, the kit's shell.window.backdrop):
  // the window answers with the one in effect, none where the system has none, and app.css makes the grounds
  // translucent over it.
  if (inWindow) {
    const wanted = choice.backdrop || null;
    call('shell.setChrome', { scheme, ground: set.bg, chrome: set.panel, text: set.ink, ...(wanted ? { backdrop: wanted } : {}) })
      .then((r) => {
        const now = (r && r.backdrop) || 'none';
        root.dataset.backdrop = now;
        const works = now !== 'none' ? true : wanted && wanted !== 'none' ? false : backdropWorks;
        if (works !== backdropWorks) { backdropWorks = works; document.dispatchEvent(new Event('backdrop')); }
      }).catch(() => {});
  }
}

// Whether the settings offer the material: in the window, on a Windows that shows one (null until the window answers)
export function backdropOffered() { return inWindow && backdropWorks !== false; }

const choiceOf = (appearance) => ({ theme: (appearance && appearance.theme) || 'system',
  background: (appearance && appearance.background) || '', backdrop: (appearance && appearance.backdrop) || '' });

// the settings from /api/ui/state: the catalog of backgrounds and the saved choice
export function setLooks(catalog, appearance) {
  looks = catalog && catalog.looks ? catalog : null;
  saved = choiceOf(appearance);
  apply(saved);
}

// The settings page shows a choice at once and saves it: keepLook() records it once saved (what is shown is left as it
// is, so a choice made in the meantime is not undone); showSaved() goes back to the saved one when saving failed.
export function previewLook(choice) { apply({ ...saved, ...choice }); }
export function keepLook(appearance) { saved = choiceOf(appearance); }
export function showSaved() { apply(saved); }

darkQuery.addEventListener('change', () => { if (shown) apply(shown); });
