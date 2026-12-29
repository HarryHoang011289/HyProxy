// The frame around all pages: signing in, the menu, notices, and asking the proxy for news every two seconds.
import { h, fill, icon, drawWhenChanged } from './dom.js';
import { ask as confirmChange, busy, Form } from './form.js';
import { ApiError, call, isSignedIn, noteActivity, onSignedOut, sessionSignal, useKey } from './api.js';
import { forget, onSaved, refresh, state } from './state.js';
import * as access from './access.js';
import * as accounts from './accounts.js';
import * as certificates from './certificates.js';
import * as events from './events.js';
import * as settings from './settings.js';
import * as sites from './sites.js';
import * as traffic from './traffic.js';

const pages = { traffic, sites, access, certificates, settings, accounts, events };
const interval = 2000;

const main = h('main');
const notices = h('ul', { class: 'notices' });
const menu = h('nav', { 'aria-label': 'Pages' });
const version = h('span');
let updatePage = () => {};
let timer;
let asking = false;
let askAgain = false;
/** The port the proxy had for this page when it was opened. */
let ownPort = null;

/** Says what needs attention, on every page. */
const drawNotices = drawWhenChanged(items => fill(notices, items.map(({ level, text, page }) => h('li', { class: level },
  icon(level), h('span', {}, text), page !== '' && page !== currentPage() && h('a', { href: `#${page}` }, `Go to ${pages[page].title}`)))));

const currentPage = () => pages[location.hash.slice(1)] === undefined ? 'traffic' : location.hash.slice(1);

function showPage() {
  if (state.live === null) {
    return;
  }

  const name = currentPage();
  document.title = `${pages[name].title} - Reverse proxy`;
  fill(menu, Object.entries(pages).map(([key, { title }]) => h('a', { href: `#${key}`, 'aria-current': key === name ? 'page' : null }, title)));
  const content = h('div', { class: 'page' });
  updatePage = pages[name].open(content);
  fill(main, notices, content);
  drawNotices([]);
  update();
  window.scrollTo(0, 0);
}

function update() {
  drawNotices(state.live.notices);
  updatePage();
}

const adminPort = () => state.live.ports.find(port => port.name === 'Admin page').open;

/** The browser keeps the sign-in for each port separately, so it can't simply go there. */
function showNewPort(port) {
  forget();
  const address = `${location.protocol}//${location.hostname}:${port}/`;
  document.body.replaceChildren(h('div', { class: 'sign-in' }, h('section', {},
    h('h1', {}, 'This page has moved'),
    h('p', {}, 'It is now at ', h('a', { href: address }, address), '. Please sign in there again.'))));
}

/** Asks for news now, and from then on regularly. */
async function poll() {
  clearTimeout(timer);
  if (!isSignedIn()) {
    return;
  }

  if (asking) {
    askAgain = true; // The answer on its way may already be out of date.
    return;
  }

  asking = true;
  askAgain = false;
  try {
    if (!document.hidden) {
      await ask();
    }
  } finally {
    asking = false;
    timer = setTimeout(poll, askAgain ? 0 : interval);
  }
}

async function ask() {
  const first = state.live === null;
  try {
    if (!await refresh()) return;
  } catch (error) {
    if (!(error instanceof ApiError)) {
      throw error;
    }

    if (error.status === 0 && !first && state.config.listen.adminPort !== ownPort) {
      // The old port was closed before this page could ask where the new one is.
      showNewPort(state.config.listen.adminPort);
    } else if (isSignedIn()) {
      drawNotices([{ level: 'error', text: `${error.message} Trying again…`, page: '' }]);
      if (first) {
        fill(document.body, h('div', { class: 'sign-in' }, notices));
      }
    }

    return;
  }

  if (first) {
    ownPort = adminPort();
    document.body.replaceChildren(frame());
    showPage();
  } else if (adminPort() !== ownPort) {
    showNewPort(adminPort());
  } else {
    update();
  }
}

function frame() {
  return h('div', { class: 'frame' },
    h('div', { class: 'menu' },
      h('div', { class: 'brand' }, h('img', { src: 'icon.svg', alt: '' }), 'Reverse proxy'),
      menu,
      h('div', { class: 'foot' }, version, h('button', { type: 'button', onclick: signOut }, 'Sign out'))),
    main);
}

async function signOut() {
  const session = sessionSignal();
  await call('POST', '/api/sign-out').catch(() => {});
  if (!session.aborted) showSignIn();
}

async function showSignIn(message) {
  forget();
  const session = sessionSignal();
  document.title = 'Sign in - Reverse proxy';
  document.body.replaceChildren();
  const hello = await call('GET', '/api/hello').catch(error => error);
  if (session.aborted) return;
  const box = h('section');
  document.body.replaceChildren(h('div', { class: 'sign-in' }, box));
  const brand = h('div', { class: 'brand' }, h('img', { src: 'icon.svg', alt: '' }), h('h1', {}, 'Reverse proxy'));
  if (hello instanceof Error || !hello.passwordSet) {
    fill(box, brand,
      hello instanceof Error ? h('p', {}, hello.message) : [
        h('p', {}, 'This page has no password yet. To set one, open PowerShell as an administrator in the program\'s folder and run:'),
        h('p', {}, h('code', {}, '.\\ReverseProxy.exe set-password')),
      ],
      h('button', { type: 'button', onclick: () => showSignIn() }, 'Try again'));
    return;
  }

  version.textContent = `Version ${hello.version}`;
  const form = new Form();
  const username = h('input', { type: 'text', autocomplete: 'username', value: 'admin', required: true, maxlength: 40, spellcheck: 'false' });
  const password = h('input', { type: 'password', autocomplete: 'current-password', required: true });
  const button = h('button', { class: 'primary' }, 'Sign in');
  fill(box, brand, message !== undefined && h('p', {}, message), h('form', {
    class: 'fields',
    onsubmit: event => {
      event.preventDefault();
      form.clear();
      busy(button, () => call('POST', '/api/sign-in', { name: username.value, password: password.value })).then(({ key, name }) => {
        useKey(key, name);
        poll();
      }, error => {
        form.showError({ problems: [{ field: 'password', message: error.message }] });
        password.select();
      });
    },
  }, form.field('name', 'Account', username), form.field('password', 'Password', password), h('div', {}, button)));
  password.focus();
}

onSignedOut(() => showSignIn('You have been signed out. This happens after an hour without use, after 12 hours in any case, and when the service restarts.'));
onSaved(() => {
  // A status poll can fail or be delayed. Use the settings returned by the write immediately.
  if (currentPage() === 'access' || currentPage() === 'sites') updatePage();
  poll();
}, review => confirmChange('Make sites inaccessible?',
  `No country will pass both trusted lists for ${review.unavailable.join(', ')}. All visitors to these sites will be denied access.`,
  'Save anyway'));
window.addEventListener('hashchange', showPage);
for (const event of ['pointerdown', 'keydown', 'input', 'wheel']) {
  document.addEventListener(event, noteActivity, { capture: true, passive: true });
}
document.addEventListener('visibilitychange', () => document.hidden || poll());

if (isSignedIn()) {
  call('GET', '/api/hello').then(hello => { version.textContent = `Version ${hello.version}`; }, () => {});
  poll();
} else {
  showSignIn();
}
