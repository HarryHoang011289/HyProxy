import { h, fill, formatBytes } from './dom.js';
import { busy, ask, toast } from './form.js';
import { call } from './api.js';
import { replaceConfig, state } from './state.js';

export function configHistory(sync) {
  const history = h('div', { class: 'stack' });
  const error = h('div', { class: 'problem', role: 'alert' });
  function report(reason) {
    error.textContent = reason.problems?.map(item => item.message).join(' ') || reason.message;
  }

  function button(label, action) {
    const control = h('button', { type: 'button', onclick: () => {
      error.textContent = '';
      busy(control, action).catch(report);
    } }, label);
    return control;
  }

  async function download() {
    const data = await call('GET', '/api/config/export');
    const url = URL.createObjectURL(new Blob([JSON.stringify(data, null, 2)], { type: 'application/json' }));
    h('a', { href: url, download: 'config.json' }).click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  }

  async function replace(operation, description, payload, version) {
    if (await ask('Replace active settings?', description + ' This replaces sites, rules, ports and logging. A backup will be kept.', 'Replace settings')) {
      await replaceConfig(operation, payload, version);
      toast('Settings replaced.');
      // Rebuild the port and logging forms with the restored values.
      if (state.config.listen.adminPort === Number(location.port)) location.reload();
    }
  }

  const file = h('input', { type: 'file', accept: '.json,application/json', 'aria-label': 'Configuration file' });
  async function importFile() {
    const selected = file.files[0];
    if (!selected) throw new Error('Choose a JSON file first.');
    const version = state.version;
    await replace('import', 'Import ' + selected.name + '?', { json: await selected.text() }, version);
  }

  async function list() {
    const version = state.version;
    const entries = await call('GET', '/api/config/history');
    fill(history, entries.length === 0 ? 'No backups yet.' : entries.map(({ id, created, bytes }) => {
      const when = new Date(created).toLocaleString();
      return h('div', { class: 'buttons' },
        button('Restore', () => replace('restore', 'Restore ' + id + '?', { id }, version)),
        h('span', { title: id }, when + ' · ' + formatBytes(bytes)));
    }));
  }

  const writable = state.live.sync.role !== 'follower';
  return h('section', {}, h('h2', {}, 'Configuration history'), sync,
    h('p', { class: 'quiet-text' }, 'Exports include custom headers. Accounts, certificates, logs and audit history stay on this server.'),
    h('div', { class: 'buttons' }, button('Export JSON', download), writable && button('Show backups', list)),
    writable && h('div', { class: 'buttons' }, file, button('Import JSON', importFile)), error, history);
}
