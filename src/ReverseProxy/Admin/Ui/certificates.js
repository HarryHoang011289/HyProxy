// The certificates in the Windows certificate store, and which of them the proxy uses.
import { h, fill, icon, formatDay } from './dom.js';
import { call } from './api.js';
import { state } from './state.js';

export const title = 'Certificates';

export function open(page) {
  const list = h('div', { class: 'fields' });
  const reload = h('button', { type: 'button', onclick: load }, 'Look again');
  fill(page,
    h('header', {}, h('h1', {}, title), reload),
    h('section', {},
      h('p', { class: 'quiet-text' }, 'For https://, the proxy uses the certificates in the Windows certificate store of this server and picks the right one by its name. A renewed certificate is used within a minute, without a restart.'),
      list),
    h('section', {},
      h('h2', {}, 'Add a certificate'),
      h('ol', { class: 'steps' },
        h('li', {}, 'On this server, run ', h('code', {}, 'certlm.msc'), ' (Certificates, Local Computer).'),
        h('li', {}, 'Open Personal, then Certificates. Right-click and choose All Tasks, Import.'),
        h('li', {}, 'Import the certificate as a .pfx file, which contains its private key. If the proxy has the key, the certificate appears here.')),
      h('p', {}, 'For automatic enrollment and renewal through Windows, see renew-certificate.ps1 in the installation folder and the README.'),
      h('p', { class: 'quiet-text' }, 'Certificates that were requested on this server through your company\'s certificate authority, or by tools such as win-acme, work as well.')));

  async function load() {
    reload.disabled = true;
    try {
      draw(await call('GET', '/api/certificates'));
    } catch (error) {
      fill(list, h('p', { class: 'answer' }, icon('error'), h('span', {}, error.message)));
    }

    reload.disabled = false;
  }

  function draw({ storeError, items }) {
    const missing = state.live.sites.flatMap(site => site.certificates.filter(certificate => !certificate.found).map(certificate => certificate.host));
    fill(list,
      storeError !== null && h('div', { class: 'answer' }, icon('error'), h('span', {}, `The certificate store can't be read: ${storeError}`)),
      state.config.listen.httpsPort !== null && missing.length > 0 && h('div', { class: 'answer' }, icon('info'), h('span', {}, `There is no certificate for ${[...new Set(missing)].join(', ')}, so https:// does not work for ${missing.length === 1 ? 'this name' : 'these names'}.`)),
      items.length === 0
        ? h('p', { class: 'empty' }, 'There are no certificates with a private key in the store.')
        : h('div', { class: 'table' }, h('table', {},
          h('thead', {}, h('tr', {}, h('th', {}, 'Names'), h('th', {}, 'Valid until'), h('th', {}, 'Issued by'), h('th', {}, 'Used for'))),
          h('tbody', {}, items.map(row)))));
  }

  load();
  return () => {};
}

function row(item) {
  const [picture, note] = item.problem !== null ? ['error', item.problem]
    : !item.valid ? ['error', 'Not valid at the moment']
    : item.soon ? ['warning', 'Expires soon']
    : !item.trusted ? ['warning', 'This server does not trust the issuer']
    : ['ok', ''];
  return h('tr', { title: `Thumbprint ${item.thumbprint}` },
    h('td', { class: 'wrap' }, item.names.map(name => h('div', {}, name))),
    h('td', {}, h('span', { class: 'with-icon' }, icon(picture), formatDay(new Date(item.expires))), note !== '' && h('div', { class: 'quiet-text' }, note)),
    h('td', { class: 'wrap' }, item.issuer),
    h('td', { class: 'wrap' }, item.usedFor.length === 0 ? h('span', { class: 'quiet-text' }, 'Not used') : item.usedFor.map(host => h('div', {}, host))));
}
