// The start page: how much is going on, and every request as it happens.
import { h, fill, icon, count, drawWhenChanged, formatBytes, formatDuration, formatNumber, formatTime } from './dom.js';
import { trafficChart } from './chart.js';
import { countryLabel } from './countries.js';
import { firstSteps } from './sites.js';
import { state } from './state.js';

const rowsToShow = 200;
const denials = {
  globalCountry: 'Global country list',
  siteCountry: 'Site country list',
  addressList: 'IP address list',
  accessRule: 'Access rule',
  rateLimit: 'Rate limit',
};
const locationName = code => code ? countryLabel(code) : 'Unknown';
const siteKey = site => site ? 'site:' + site : 'unrouted';

/** What the Result column says: a picture for what needs attention, and a few words. */
const results = {
  forwarded: ({ status }) => status >= 500 ? ['error', `${status} from server`] : [null, status === 101 ? 'WebSocket' : `${status}`],
  redirected: () => [null, 'Sent to https'],
  blocked: ({ status }) => ['blocked', status === 429 ? 'Rate limited' : 'Blocked'],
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
  const countries = countryTotals();
  const metrics = h('p', { class: 'quiet-text' });
  const period = h('select', { 'aria-label': 'Chart period', onchange: updateChart },
    h('option', { value: 'live' }, '10 minutes'),
    h('option', { value: 'hour' }, '1 hour'),
    h('option', { value: 'day' }, '24 hours'));
  const inProgress = h('span', { class: 'quiet-text' });
  const body = h('tbody');
  const nothing = h('p', { class: 'empty' });
  const search = h('input', { type: 'search', placeholder: 'Client, address or server', 'aria-label': 'Find requests', oninput: redraw });
  const kind = h('select', { 'aria-label': 'Which requests', onchange: redraw },
    h('option', { value: 'all' }, 'All requests'), h('option', { value: 'failed' }, 'Only failed'), h('option', { value: 'blocked' }, 'Only blocked'));
  const website = h('select', { 'aria-label': 'Website', onchange: redraw });
  const country = h('select', { 'aria-label': 'Country', onchange: redraw });
  const reason = h('select', { 'aria-label': 'Denial reason', onchange: redraw },
    h('option', { value: '' }, 'All denial reasons'),
    Object.entries(denials).map(([value, label]) => h('option', { value }, label)));
  const drawOptions = drawWhenChanged(([sites, codes]) => {
    const selectedSite = website.value;
    const selectedCountry = country.value;
    fill(website, h('option', { value: '' }, 'All websites'), h('option', { value: 'unrouted' }, 'No matched site'),
      sites.map(name => h('option', { value: siteKey(name) }, name)));
    fill(country, h('option', { value: '' }, 'All countries'), h('option', { value: 'unknown' }, 'Unknown'),
      codes.map(code => h('option', { value: code }, locationName(code))));
    website.value = selectedSite;
    country.value = selectedCountry;
  });
  const pause = h('button', { type: 'button', 'aria-pressed': 'false', onclick: togglePause }, 'Pause');
  const steps = h('div');
  let paused = null;
  let newest = 0;
  let started = state.live.started;

  fill(page,
    h('header', {}, h('h1', {}, title)),
    steps,
    h('section', {}, h('header', {}, h('h2', {}, 'Requests'), inProgress, period), chart.legend, chart.parts, metrics, countries.element),
    h('section', {},
      h('header', {}, h('h2', {}, 'Latest requests'), h('div', { class: 'toolbar' }, search, kind, pause)),
      h('div', { class: 'traffic-filters' }, website, country, reason),
      h('div', { class: 'table' }, h('table', { class: 'requests' },
        h('thead', {}, h('tr', {},
          h('th', { class: 'time' }, 'Time'), h('th', { class: 'client' }, 'Client'), h('th', {}, 'Address'), h('th', { class: 'result' }, 'Result'),
          h('th', { class: 'server' }, 'Website / server'), h('th', { class: 'number size' }, 'Size'), h('th', { class: 'number took' }, 'Took'))),
        body)),
      nothing));

  function matches(request) {
    if (website.value && siteKey(request.site) !== website.value) return false;
    if (country.value && (request.country ?? 'unknown') !== country.value) return false;
    if (reason.value && request.denialReason !== reason.value) return false;
    const text = search.value.trim().toLowerCase();
    return filters[kind.value](request) && (text === ''
      || [request.client, `${request.host}${request.path}`, request.server, request.site, request.detail,
        locationName(request.country), denials[request.denialReason] ?? ''].some(value => value.toLowerCase().includes(text)));
  }

  function updateOptions() {
    const records = paused ?? state.requests;
    const sites = new Set(state.config.sites.map(site => site.name));
    const codes = new Set();
    for (const request of records) {
      if (request.site) sites.add(request.site);
      if (request.country) codes.add(request.country);
    }
    // Keep selected filters even after the last matching request leaves the list.
    if (website.value.startsWith('site:')) sites.add(website.value.slice(5));
    if (country.value && country.value !== 'unknown') codes.add(country.value);
    drawOptions([[...sites].sort(), [...codes].sort((a, b) => locationName(a).localeCompare(locationName(b)))]);
  }

  function redraw() {
    const records = paused ?? state.requests;
    updateOptions();
    fill(body, records.filter(matches).slice(0, rowsToShow).map(row));
    newest = records[0]?.id ?? 0;
    started = state.live.started;
    describeNothing();
  }

  function describeNothing() {
    nothing.hidden = body.children.length > 0;
    nothing.textContent = (paused ?? state.requests).length === 0 ? 'No requests yet. They appear here as they happen.' : 'None of the latest requests match.';
  }

  function togglePause() {
    paused = paused ? null : state.requests;
    pause.textContent = paused ? 'Continue' : 'Pause';
    pause.setAttribute('aria-pressed', String(Boolean(paused)));
    if (!paused) {
      redraw();
    }
  }

  function updateChart() {
    const data = state.live.metrics[period.value];
    chart.update(data?.counts ?? state.live.history);
    countries.update([period.selectedOptions[0].textContent, data?.countries ?? []]);
    metrics.hidden = !data?.counts;
    if (data?.counts) {
      metrics.textContent = [
        count(data.requests, 'HTTP request'),
        'Mean duration ' + formatDuration(data.meanMilliseconds),
        formatBytes(data.bytes) + ' transferred',
        'History since service start, including the current interval',
      ].join(' · ');
    }
  }

  function update() {
    fill(steps, state.config.sites.length === 0 && firstSteps());
    updateChart();
    inProgress.textContent = `${count(state.live.inProgress, 'request')} in progress now`;
    const latest = state.requests[0]?.id ?? 0;
    if (paused) {
      return;
    }

    if (state.live.started !== started || latest < newest) {
      redraw();
      return;
    }

    updateOptions();
    if (latest === newest) return;
    body.prepend(...state.requests.filter(request => request.id > newest && matches(request)).map(row));
    const oldest = state.requests.at(-1)?.id ?? 0;
    while (body.children.length > rowsToShow || Number(body.lastChild?.dataset.id) < oldest) {
      body.lastChild.remove();
    }

    newest = latest;
    describeNothing();
  }

  redraw();
  return update;
}

function countryTotals() {
  const period = h('span', { class: 'hint' });
  const body = h('tbody');
  const table = h('div', { class: 'country-totals-scroll' }, h('table', { 'aria-label': 'Traffic by country' },
    h('thead', {}, h('tr', {}, h('th', {}, 'Country'), h('th', { class: 'number' }, 'Allowed'), h('th', { class: 'number' }, 'Denied'))),
    body));
  const empty = h('p', { class: 'hint' }, 'No access decisions in this period.');
  const info = h('p', { class: 'hint' }, 'Allowed includes forwarded requests and redirects. Denied includes blocks and every refused connection. Other outcomes are excluded.');
  const element = h('div', { class: 'country-totals' },
    h('header', {}, h('h2', {}, 'Traffic by country'), period), table, info, empty);
  const update = drawWhenChanged(([range, countries]) => {
    period.textContent = `All websites · Last ${range}`;
    table.hidden = info.hidden = countries.length === 0;
    empty.hidden = !table.hidden;
    const sorted = [...countries].sort((a, b) => (b.allowed + b.denied) - (a.allowed + a.denied));
    fill(body, sorted.map(entry => h('tr', {},
      h('td', {}, locationName(entry.country)),
      h('td', { class: 'number' }, formatNumber(entry.allowed)),
      h('td', { class: 'number' }, formatNumber(entry.denied)))));
  });
  return { element, update };
}

function row(request) {
  const [picture, text] = results[request.result](request);
  const address = request.method === '' ? 'Connection attempt' : `${request.method} ${request.host}${request.path}`;
  const detail = request.denialReason === 'accessRule' || request.blockedByRule ? `By the rule "${request.detail}"` : request.detail;
  const size = request.received + request.sent;
  return h('tr', { 'data-id': request.id },
    h('td', {}, formatTime(new Date(request.time))),
    h('td', { title: request.client }, request.client, h('span', { class: 'detail' }, locationName(request.country))),
    h('td', { title: address }, address, detail !== '' && h('span', { class: 'detail' }, detail)),
    h('td', {}, picture === null ? text : h('span', { class: 'with-icon' }, icon(picture), text),
      request.denialReason && request.denialReason !== 'rateLimit' && h('span', { class: 'detail' }, denials[request.denialReason])),
    h('td', { title: request.server }, request.site || '—',
      request.server && h('span', { class: 'detail' }, request.server.replace(/^http:\/\//, ''))),
    h('td', { class: 'number', title: `${count(request.received, 'byte')} received from the client, ${count(request.sent, 'byte')} sent` }, request.method === '' ? '' : formatBytes(size)),
    h('td', { class: 'number' }, request.method === '' ? '' : formatDuration(request.milliseconds)));
}
