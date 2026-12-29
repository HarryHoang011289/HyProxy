// Shared by Access and the website editor. Only the draft changes until the operator saves.
import { h, fill, icon, count } from './dom.js';
import { call } from './api.js';

const regions = Intl.DisplayNames && new Intl.DisplayNames('en', { type: 'region' });
export function countryLabel(code) {
  // Some addresses still use AN. Browsers otherwise give AN and CW the same name.
  if (code === 'AN') return 'Netherlands Antilles (AN)';
  const name = regions?.of(code);
  return name && name !== code ? `${name} (${code})` : code;
}

export const trustedWarning = 'HyProxy blocks requests to all sites from other countries and unknown locations, including private and loopback IP addresses. The local admin page stays accessible.';

export function countrySettings({ requireTrustedCountry = false, trustedCountries = [], trustedCountryGroups = [] }) {
  return { requireTrustedCountry, trustedCountries, trustedCountryGroups };
}

// ConfigCheck canonicalizes references. Prefer exact spellings before handling older mixed-case names.
export function findGroup(groups, name) {
  return groups.find(group => group.name === name)
    ?? groups.find(group => group.name.toLowerCase() === name.toLowerCase());
}

/** Keep assignments separate from their members so that a later group edit still takes effect. */
export function countryCodes({ trustedCountries = [], trustedCountryGroups = [] }, groups = []) {
  const codes = new Set(trustedCountries);
  for (const name of trustedCountryGroups) {
    for (const code of findGroup(groups, name)?.countries ?? []) codes.add(code);
  }
  return [...codes].sort();
}

/** A null list means unrestricted. An empty intersection denies every country. */
export function effectiveCountries(site, globalSettings) {
  const groups = globalSettings.countryGroups;
  const local = site.requireTrustedCountry ? countryCodes(site, groups) : null;
  if (!globalSettings.requireTrustedCountry) return local;
  const shared = countryCodes(globalSettings, groups);
  return local ? local.filter(code => shared.includes(code)) : shared;
}

export async function getCountries() {
  const { codes, updated, version } = await call('GET', '/api/countries');
  if (!Array.isArray(codes) || !codes.length || (!updated && !version?.problem)) throw new Error('The proxy returned an incomplete country list.');
  return { codes, updated, version };
}

export function countryList(form, codes, { initial, field, title, individual = false }, onChange) {
  const options = [...new Set([...codes, ...initial])].map(code => {
    const label = countryLabel(code);
    const control = h('input', { type: 'checkbox', checked: initial.includes(code) });
    return { code, label, control, row: h('label', { class: 'check' }, control, label) };
  }).sort((a, b) => a.label.localeCompare(b.label, 'en'));
  const selected = () => options.filter(option => option.control.checked);
  const list = h('div', { class: 'country-list', oninput: () => {
    onChange(selected().map(option => option.code).sort());
    drawSelected();
  } });
  const total = h('strong', { role: 'status' });
  const chips = h('div', { class: 'country-selection' });
  const clear = h('button', { type: 'button', class: 'quiet', onclick: () => uncheck(selected()) },
    individual ? 'Clear all individual countries' : 'Clear all');
  const search = h('input', {
    type: 'search', id: 'find-country', placeholder: 'Name or two-letter code', autocomplete: 'off',
    oninput: event => {
      // Filtering alone does not change the settings.
      event.stopPropagation();
      showMatches();
    },
    onkeydown: event => {
      if (event.key === 'Enter') {
        event.preventDefault();
        list.querySelector('input')?.focus();
      }
    },
  });

  function showMatches() {
    const term = search.value.trim().toUpperCase();
    const matches = options.filter(option => option.label.toUpperCase().includes(term));
    const exact = matches.find(option => option.code === term);
    fill(list, matches.length === 0 ? h('p', { class: 'empty', role: 'status' }, 'No matching countries.') :
      [exact?.row, matches.filter(option => option !== exact).map(option => option.row)]);
    list.scrollTop = 0;
  }

  function uncheck(items) {
    for (const item of items) item.control.checked = false;
    list.dispatchEvent(new Event('input', { bubbles: true }));
    search.focus();
  }

  function drawSelected() {
    const items = selected();
    const number = individual ? count(items.length, 'individual country', 'individual countries') : count(items.length, 'country', 'countries');
    total.textContent = `${number} selected`;
    clear.disabled = items.length === 0;
    fill(chips, items.map(item => h('button', {
      type: 'button', 'aria-label': `Remove ${item.label}`, onclick: () => uncheck([item]),
    }, item.label, icon('remove'))));
  }

  drawSelected();
  showMatches();
  const group = h('fieldset', { tabindex: -1 },
    h('legend', {}, title),
    h('div', { class: 'field' }, h('label', { for: search.id }, 'Find a country'), search),
    list, h('div', { class: 'buttons' }, total, clear), chips);
  form.watch(field, group, group);
  return group;
}

export function countryPicker(form, draft, { codes, updated, version }, { globalSettings, restrictedSites, groups = globalSettings?.countryGroups ?? [], bulk = false }) {
  const required = form.check('requireTrustedCountry', 'Only allow trusted countries', draft.requireTrustedCountry);
  const explanation = h('div', { role: 'status' });
  const overlap = h('div', { class: 'stack', role: 'status' });
  const assigned = new Set(draft.trustedCountryGroups.map(name => findGroup(groups, name)));
  const choices = groups.map(group => {
    const checked = assigned.has(group);
    const control = h('input', { type: 'checkbox', checked, 'aria-label': group.name });
    return { group, control };
  });
  const assignments = h('fieldset', { tabindex: -1 },
    h('legend', {}, 'Country groups'),
    h('p', { class: 'hint' }, 'Each group adds its countries to the individual selections below. Changes to the group apply automatically.'),
    h('div', { class: 'country-choices', oninput: () => {
      draft.trustedCountryGroups = choices.filter(item => item.control.checked).map(item => item.group.name);
      individual.dispatchEvent(new Event('input'));
      showOverlap();
    } }, choices.map(({ group, control }) =>
      h('label', { class: 'check' }, control, h('span', { class: 'wrap' }, group.name,
        h('span', { class: 'hint' }, group.countries.map(countryLabel).sort().join(', ')))))));
  if (groups.length) form.watch('trustedCountryGroups', assignments, assignments);
  const individual = countryList(form, codes, {
    initial: draft.trustedCountries, field: 'trustedCountries', individual: groups.length > 0,
    title: groups.length ? 'Individual countries' : 'Trusted countries',
  }, selected => {
    draft.trustedCountries = selected;
    assignments.dispatchEvent(new Event('input'));
    showOverlap();
  });

  function showOverlap() {
    const selected = countryCodes(draft, groups);
    const summary = draft.requireTrustedCountry && draft.trustedCountryGroups.length > 0
      && h('p', { class: 'country-summary' }, 'Selected countries · ', selected.map(countryLabel).sort().join(', '));
    if (restrictedSites) {
      const unavailable = draft.requireTrustedCountry && selected.length
        ? restrictedSites.filter(site => !countryCodes(site, groups).some(code => selected.includes(code)))
        : [];
      fill(overlap, summary, unavailable.length > 0 && h('div', { class: 'with-icon' }, icon('warning'),
        h('span', {}, 'No country will pass both checks for ', unavailable.map(site => site.name).join(', '), '.')));
    } else if (globalSettings.requireTrustedCountry) {
      const allowed = effectiveCountries(draft, globalSettings);
      fill(overlap,
        h('p', { class: 'hint' }, draft.requireTrustedCountry
          ? 'The visitor’s country must be on both this list and the global list in Access.'
          : 'The global list in Access still applies.'),
        allowed.length
          ? h('p', { class: 'country-summary' }, 'Allowed by country checks · ', allowed.map(countryLabel).sort().join(', '))
          : h('div', { class: 'with-icon' }, icon('warning'), 'No country passes both checks. ',
            bulk ? 'The selected sites will be inaccessible.' : 'This site will be inaccessible.'));
    } else {
      fill(overlap, summary);
    }
    overlap.hidden = !overlap.hasChildNodes();
  }

  function showRestriction() {
    draft.requireTrustedCountry = required.control.checked;
    assignments.hidden = !draft.requireTrustedCountry;
    individual.hidden = !draft.requireTrustedCountry;
    const warning = globalSettings
      ? `${bulk ? 'Selected sites' : 'This site'} will deny requests from other countries and unknown locations, including private and loopback IP addresses.`
      : trustedWarning;
    fill(explanation, draft.requireTrustedCountry
      ? h('div', { class: 'with-icon' }, icon('warning'), h('span', {}, warning))
      : bulk ? 'Turn off country checks on the selected sites. Each site keeps its saved choices. Global settings still apply.'
      : globalSettings
        ? 'This site uses the global Access settings. Your selection is saved for next time.'
        : 'Each site can still have its own trusted countries. Your global selection is saved for next time.',
      !bulk && !draft.requireTrustedCountry && draft.trustedCountryGroups.length > 0 &&
        h('p', { class: 'hint' }, 'Saved groups · ', draft.trustedCountryGroups.join(', '),
          '. To remove a group, turn this check on, uncheck the group and switch the check back off before saving.'));
    showOverlap();
  }
  required.control.addEventListener('input', () => {
    individual.dispatchEvent(new Event('input'));
    assignments.dispatchEvent(new Event('input'));
    showRestriction();
  });
  showRestriction();
  return [required.field, explanation, overlap, groups.length > 0 && assignments, individual, h('div', { class: 'stack' },
    h('p', { class: 'hint' }, 'The IP address list and access rules still apply to trusted countries.'),
    h('p', { class: 'hint' }, 'HyProxy estimates the country from the connecting IP address and ignores forwarded headers. A VPN, proxy or NAT can hide a visitor’s location.'),
    version?.problem ? h('p', { class: 'problem' }, version.problem) :
      h('p', { class: 'hint' }, `IP database updated ${updated} · ${count(version.ageDays, 'day', 'days')} old · ${version.sha256.slice(0, 12)}`))];
}
