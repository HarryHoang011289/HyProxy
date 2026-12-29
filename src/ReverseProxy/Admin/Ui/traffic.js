// The start page: how much is going on, and every request as it happens.
import { h, fill, icon, count, formatBytes, formatDuration, formatTime } from './dom.js';
import { trafficChart } from './chart.js';
import { firstSteps } from './sites.js';
import { state } from './state.js';

const rowsToShow = 200;

/** What the Result column says: a picture for what needs attention, and a few words. */
const results = {
  forwarded: ({ status }) => status >= 500 ? ['error', `${status} from server`] : [null, status === 101 ? 'WebSocket' : `${status}`],
  redirected: () => [null, 'Sent to https'],
  blocked: () => ['blocked', 'Blocked'],
  refused: () => ['blocked', 'Turned away'],
  noSite: () => ['blocked', 'No such site'],
  serverError: ({ status }) => ['error', `Failed (${status})`],
  visitorLeft: () => [null, 'Visitor left'],
};

const filters = {
  all: () => true,
  failed: request => results[request.result](request)[0] === 'error',
  blocked: request => results[request.result](request)[0] === 'blocked',
};

export const title = 'Traffic';

export function open(page) {
  const chart = trafficChart();
  const inProgress = h('span', { class: 'quiet-text' });
  const body = h('tbody');
  const nothing = h('p', { class: 'empty' });
  const search = h('input', { type: 'search', placeholder: 'Client, address or server', 'aria-label': 'Find requests', oninput: redraw });
  const kind = h('select', { 'aria-label': 'Which requests', onchange: redraw },
    h('option', { value: 'all' }, 'All requests'), h('option', { value: 'failed' }, 'Only failed'), h('option', { value: 'blocked' }, 'Only blocked'));
  const pause = h('button', { type: 'button', 'aria-pressed': 'false', onclick: togglePause }, 'Pause');
  const steps = h('div');
  let paused = false;
  let newest = 0;

  fill(page,
    h('header', {}, h('h1', {}, title)),
    steps,
    h('section', {}, h('header', {}, h('h2', {}, 'Requests in the last ten minutes'), inProgress), chart.legend, chart.parts),
    h('section', {},
      h('header', {}, h('h2', {}, 'Latest requests'), h('div', { class: 'toolbar' }, search, kind, pause)),
      h('div', { class: 'table' }, h('table', { class: 'requests' },
        h('thead', {}, h('tr', {},
          h('th', { class: 'time' }, 'Time'), h('th', { class: 'client' }, 'Client'), h('th', {}, 'Address'), h('th', { class: 'result' }, 'Result'),
          h('th', { class: 'server' }, 'Server'), h('th', { class: 'number size' }, 'Size'), h('th', { class: 'number took' }, 'Took'))),
        body)),
      nothing));

  function matches(request) {
    const text = search.value.trim().toLowerCase();
    return filters[kind.value](request) && (text === ''
      || [request.client, `${request.host}${request.path}`, request.server, request.site, request.detail].some(value => value.toLowerCase().includes(text)));
  }

  function redraw() {
    fill(body, state.requests.filter(matches).slice(0, rowsToShow).map(row));
    newest = state.requests[0]?.id ?? 0;
    describeNothing();
  }

  function describeNothing() {
    nothing.hidden = body.children.length > 0;
    nothing.textContent = state.requests.length === 0 ? 'No requests yet. They appear here as they happen.' : 'None of the latest requests match.';
  }

  function togglePause() {
    paused = !paused;
    pause.textContent = paused ? 'Continue' : 'Pause';
    pause.setAttribute('aria-pressed', String(paused));
    if (!paused) {
      redraw();
    }
  }

  function update() {
    fill(steps, state.config.sites.length === 0 && firstSteps());
    chart.update(state.live.history);
    inProgress.textContent = `${count(state.live.inProgress, 'request')} in progress now`;
    const latest = state.requests[0]?.id ?? 0;
    if (paused || latest === newest) {
      return;
    }

    if (latest < newest || newest === 0) {
      redraw();
      return;
    }

    body.prepend(...state.requests.filter(request => request.id > newest && matches(request)).map(row));
    while (body.children.length > rowsToShow) {
      body.lastChild.remove();
    }

    newest = latest;
    describeNothing();
  }

  redraw();
  return update;
}

function row(request) {
  const [picture, text] = results[request.result](request);
  const address = request.method === '' ? 'Connection attempt' : `${request.method} ${request.host}${request.path}`;
  const detail = request.result === 'blocked' ? `By the rule "${request.detail}"` : request.detail;
  const size = request.received + request.sent;
  return h('tr', {},
    h('td', {}, formatTime(new Date(request.time))),
    h('td', { title: request.client }, request.client),
    h('td', { title: address }, address, detail !== '' && h('span', { class: 'detail' }, detail)),
    h('td', {}, picture === null ? text : h('span', { class: 'with-icon' }, icon(picture), text)),
    h('td', { title: request.server }, request.server.replace(/^http:\/\//, '')),
    h('td', { class: 'number', title: `${count(request.received, 'byte')} received from the client, ${count(request.sent, 'byte')} sent` }, request.method === '' ? '' : formatBytes(size)),
    h('td', { class: 'number' }, request.method === '' ? '' : formatDuration(request.milliseconds)));
}
