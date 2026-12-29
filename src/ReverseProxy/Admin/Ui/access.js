// Who may connect, and what they may open.
import { h, fill, icon, iconButton, count, drawWhenChanged, formatTime } from './dom.js';
import { ask, busy, Form, lines, openEditor, readLines, toast } from './form.js';
import { call } from './api.js';
import { remember, save, state } from './state.js';

export const title = 'Access';

export function open(page) {
  const allowed = h('div', { class: 'table' });
  const refused = h('div');
  const rules = h('ol', { class: 'rules' });
  fill(page,
    h('header', {}, h('h1', {}, title)),
    h('section', {},
      h('h2', {}, 'Who may connect'),
      h('p', { class: 'quiet-text' }, 'Only these addresses can use the proxy. Everybody else is cut off without an answer.'),
      allowed, addressForm()),
    refused,
    h('section', {},
      h('header', {}, h('h2', {}, 'Rules'), h('button', { type: 'button', onclick: () => edit() }, 'Add rule')),
      h('p', { class: 'quiet-text' }, 'Rules block or allow requests by client, site, path or server. They are checked from top to bottom, and the first one that matches decides. Whatever no rule matches is allowed.'),
      rules),
    tryOut());

  const drawAllowed = drawWhenChanged(addresses => fill(allowed, h('table', { class: 'with-buttons' }, h('tbody', {}, addresses.map(address => h('tr', {},
    h('td', { class: 'wrap' }, address),
    h('td', { class: 'quiet-text' }, meaning[address] ?? ''),
    h('td', { class: 'number' }, h('button', { type: 'button', class: 'quiet', 'aria-label': `Remove ${address}`, onclick: () => removeAddress(address) }, 'Remove'))))))));

  const drawRefused = drawWhenChanged(clients => fill(refused, clients.length > 0 && h('section', {},
    h('h2', {}, 'Turned away recently'),
    h('p', { class: 'quiet-text' }, 'These addresses tried to connect but are not in the list above.'),
    h('div', { class: 'table' }, h('table', { class: 'with-buttons' },
      h('thead', {}, h('tr', {}, h('th', {}, 'Address'), h('th', { class: 'number' }, 'Attempts'), h('th', {}, 'Last attempt'), h('th'))),
      h('tbody', {}, clients.map(client => h('tr', {},
        h('td', { class: 'wrap' }, client.address),
        h('td', { class: 'number' }, client.attempts),
        h('td', {}, formatTime(new Date(client.last))),
        h('td', { class: 'number' }, h('button', { type: 'button', 'aria-label': `Allow ${client.address}`, onclick: event => allow(client.address, event.target) }, 'Allow'))))))))));

  const drawRules = drawWhenChanged(items => fill(rules, items.length === 0
    ? h('li', { class: 'empty' }, 'No rules yet.')
    : items.map((rule, index) => describe(rule, index, items.length))));

  return () => {
    drawAllowed(state.config.allowedClients);
    drawRefused(state.live.refused);
    drawRules(state.config.rules);
  };
}

const meaning = {
  '127.0.0.1': 'This server itself',
  '::1': 'This server itself (IPv6)',
  '0.0.0.0/0': 'Every IPv4 address',
  '::/0': 'Every IPv6 address',
};

function addressForm() {
  const form = new Form();
  const input = h('input', { placeholder: '10.0.0.0/8' });
  const button = h('button', {}, 'Allow');
  return h('form', {
    class: 'fields',
    onsubmit: event => {
      event.preventDefault();
      form.clear();
      busy(button, () => save(config => config.allowedClients.push(input.value))).then(() => {
        input.value = '';
        toast('Saved. The change is already in effect.');
      }, error => form.showError(error));
    },
  },
    h('div', { class: 'inline-form' },
      form.field('allowedClients', 'Allow an address or range', input, 'One address (10.0.0.25), a block (10.0.0.0/8) or a range (10.0.0.10-10.0.0.50)'), button),
    form.general);
}

async function allow(address, button) {
  try {
    await busy(button, () => save(config => config.allowedClients.push(address)));
    toast(`${address} may connect now.`);
  } catch (error) {
    toast(error.message);
  }
}

async function removeAddress(address) {
  if (await ask(`Remove ${address}?`, 'Visitors with this address lose access at once, unless another entry covers them.', 'Remove')) {
    await saveOrSay(config => { config.allowedClients = config.allowedClients.filter(other => other !== address); });
  }
}

async function saveOrSay(change, isSame) {
  try {
    await save(change, isSame);
  } catch (error) {
    toast(error.problems?.[0]?.message ?? error.message);
  }
}

function describe(rule, index, total) {
  const isSame = remember(config => config.rules);
  const move = to => saveOrSay(config => config.rules.splice(to, 0, ...config.rules.splice(index, 1)), isSame);
  const conditions = [
    [rule.clients, 'client', 'clients'],
    [rule.sites, 'site', 'sites'],
    [rule.paths, 'path', 'paths'],
    [rule.servers, 'server', 'servers'],
  ].filter(([entries]) => entries.length > 0).map(([entries, one, many]) => `${entries.length === 1 ? one : many} ${entries.join(', ')}`);
  return h('li', { class: rule.enabled ? '' : 'off' },
    h('span', { class: 'position' }, `${index + 1}.`),
    h('span', { class: 'with-icon action' }, icon(rule.action === 'block' ? 'blocked' : 'ok'), rule.action === 'block' ? 'Block' : 'Allow'),
    h('div', { class: 'what' }, h('h3', {}, rule.name), h('div', { class: 'quiet-text' }, conditions.length === 0 ? 'Everything' : capital(conditions.join('; ')))),
    h('div', { class: 'buttons' },
      h('label', { class: 'check' }, h('input', { type: 'checkbox', checked: rule.enabled, onchange: event => saveOrSay(config => { config.rules[index].enabled = event.target.checked; }, isSame) }), 'On'),
      iconButton('up', `Move ${rule.name} up`, () => move(index - 1), index === 0),
      iconButton('down', `Move ${rule.name} down`, () => move(index + 1), index === total - 1),
      h('button', { type: 'button', 'aria-label': `Edit ${rule.name}`, onclick: () => edit(index) }, 'Edit'),
      h('button', { type: 'button', class: 'quiet', 'aria-label': `Delete ${rule.name}`, onclick: () => remove(rule, index, isSame) }, 'Delete')));
}

const capital = text => text[0].toUpperCase() + text.slice(1);

async function remove(rule, index, isSame) {
  if (await ask(`Delete the rule "${rule.name}"?`, rule.action === 'block' ? 'What it blocks becomes available again, unless another rule blocks it.' : 'What it allows is then decided by the rules below it.', 'Delete rule')) {
    await saveOrSay(config => config.rules.splice(index, 1), isSame);
  }
}

/** Opens the editor for the rule at this position, or for a new one at the end of the list. */
function edit(index) {
  const rule = state.config.rules[index] ?? { name: '', enabled: true, action: 'block', clients: [], sites: [], paths: [], servers: [] };
  // Ordering changes rule precedence. A concurrent site edit can also change
  // which destinations are included by the checkboxes in this editor.
  const isSame = remember(config => [config.rules, config.sites]);
  let read;

  openEditor(rule.name === '' ? 'Add rule' : `Edit ${rule.name}`, form => {
    const name = h('input', { value: rule.name, maxlength: 60, placeholder: 'No admin pages from outside' });
    const block = h('input', { type: 'radio', name: 'action', checked: rule.action === 'block' });
    const allowInstead = h('input', { type: 'radio', name: 'action', checked: rule.action === 'allow' });
    const clients = lines(rule.clients, 2);
    const paths = lines(rule.paths, 2);
    const sites = choices('Sites', state.config.sites.map(site => site.name), rule.sites);
    const servers = choices('Servers', [...new Set(state.config.sites.flatMap(site => site.servers.map(server => server.address)))], rule.servers);
    form.watch('sites', sites.element, sites.element);
    form.watch('servers', servers.element, servers.element);

    read = () => ({
      ...rule, name: name.value, action: block.checked ? 'block' : 'allow',
      clients: readLines(clients), paths: readLines(paths), sites: sites.read(), servers: servers.read(),
    });

    return [
      form.field('name', 'Name', name, 'Appears in the traffic log when the rule blocks something.'),
      h('fieldset', {}, h('legend', {}, 'What it does'),
        h('label', { class: 'check' }, block, 'Block the request'),
        h('label', { class: 'check' }, allowInstead, h('span', {}, 'Allow the request', h('span', { class: 'hint' }, 'Makes an exception to the rules below it.')))),
      h('p', { class: 'quiet-text' }, 'The rule applies when everything you fill in here matches. What you leave empty matches everything.'),
      form.field('clients', 'Clients', clients, 'One per line: 10.0.0.25, 10.0.0.0/8 or 10.0.0.10-10.0.0.50'),
      sites.element,
      form.field('paths', 'Paths', paths, 'One per line. /admin covers that folder and everything in it. * stands for anything, as in *.bak'),
      servers.element,
    ];
  }, () => {
    const edited = read();
    return save(config => { config.rules[index ?? config.rules.length] = edited; }, isSame);
  }, () => `rules[${index ?? state.config.rules.length}].`);
}

/** Checkboxes for a set of names. None checked means any. */
function choices(label, names, chosen) {
  const boxes = names.map(name => ({ name, control: h('input', { type: 'checkbox', checked: chosen.some(value => value.toLowerCase() === name.toLowerCase()) }) }));
  return {
    element: h('fieldset', {}, h('legend', {}, label),
      names.length === 0 ? h('span', { class: 'quiet-text' }, 'There are none yet.') : boxes.map(({ name, control }) => h('label', { class: 'check' }, control, h('span', { class: 'wrap' }, name)))),
    read: () => boxes.filter(box => box.control.checked).map(box => box.name),
  };
}

function tryOut() {
  const client = h('input', { placeholder: '10.0.0.25', id: 'try-client' });
  const url = h('input', { placeholder: 'https://intranet.example.com/admin', id: 'try-url' });
  const answer = h('div', { class: 'answer', role: 'status' });
  const button = h('button', {}, 'Check');
  return h('section', {},
    h('h2', {}, 'Try it out'),
    h('p', { class: 'quiet-text' }, 'Shows whether a client could open an address, and what decides it. No request is sent.'),
    h('form', {
      class: 'inline-form',
      onsubmit: event => {
        event.preventDefault();
        busy(button, () => call('POST', '/api/test-access', { client: client.value, url: url.value })).then(
          ({ allowed, message }) => fill(answer, icon(allowed ? 'ok' : 'blocked'), h('span', {}, h('strong', {}, allowed ? 'Allowed. ' : 'Blocked. '), message)),
          error => fill(answer, icon('error'), h('span', {}, error.message)));
      },
    },
      h('div', { class: 'field' }, h('label', { for: 'try-client' }, 'Client\'s IP address'), client),
      h('div', { class: 'field' }, h('label', { for: 'try-url' }, 'Address'), url),
      button),
    answer);
}
