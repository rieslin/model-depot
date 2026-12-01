// About Model Depot, as standard ones are: the icon, the name, the version, the copyright and the license. Opened from
// the top bar.
import { h, fill } from './dom.js';
import { t } from './i18n.js';
import { icon } from './ui.js';

let dialog = null;

// `state`: what /api/ui/state gave (the version, the license's address, the copyright line); null if it could not be read.
export function openAbout(state) {
  const s = state || {};
  const version = s.version || '';
  if (!dialog) {
    dialog = h('dialog', { class: 'about', 'aria-labelledby': 'about-title' });
    dialog.addEventListener('click', (e) => { if (e.target === dialog) dialog.close(); });    // a click on the backdrop
    document.body.append(dialog);
  }
  fill(dialog,
    h('button', { class: 'icon-btn about-close', type: 'button', title: t('about.close'), 'aria-label': t('about.close'),
      onclick: () => dialog.close() }, icon('i-x')),
    h('div', { class: 'about-body' },
      h('img', { class: 'about-icon', src: '/web/icon.svg', alt: '' }),
      h('h2', { id: 'about-title', class: 'wordmark' }, 'MODEL DEP', h('span', { class: 'o' }, 'O'), 'T'),
      h('p', null, t('about.version') + ' ' + version),
      h('p', null, s.copyright || ''),
      h('p', null, h('a', { href: s.license_url, target: '_blank', rel: 'noopener noreferrer' }, t('about.license_name')))));
  dialog.showModal();
}
