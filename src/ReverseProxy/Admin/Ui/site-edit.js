// Edit rules and sites as a single change. Row identity survives removal and insertion.
const key = value => value.trim().toLowerCase();

export function changeSite(config, index, edited, originalAddresses = []) {
  const old = config.sites[index];
  if (edited) {
    config.sites[index ?? config.sites.length] = edited;
  } else {
    config.sites.splice(index, 1);
  }
  if (!old) return [];

  const names = new Map(config.sites.map(site => [key(site.name), site.name.trim()]));
  const addresses = new Map(config.sites.flatMap(site => site.servers.map(server => [key(server.address), server.address.trim()])));
  const renamed = new Map();
  originalAddresses.forEach((address, position) => {
    if (address) renamed.set(key(address), edited.servers[position].address.trim());
  });

  const affected = [];
  config.rules = config.rules.flatMap(rule => {
    const sites = rule.sites.map(name =>
      edited && key(name) === key(old.name) ? edited.name.trim() : names.get(key(name))).filter(Boolean);
    const servers = rule.servers.map(address => {
      // A rule scoped to the edited site follows its server. Global rules retain
      // a shared address while another site still uses it.
      const local = rule.sites.length === 1 && key(rule.sites[0]) === key(old.name);
      return (local && renamed.get(key(address))) || addresses.get(key(address)) || renamed.get(key(address));
    }).filter(Boolean);

    // Empty conditions mean "any". Never turn a restricted rule into an unrestricted one.
    if ((rule.sites.length && !sites.length) || (rule.servers.length && !servers.length)) {
      affected.push('Remove rule "' + rule.name + '"');
      return [];
    }
    if (sites.length !== rule.sites.length || servers.length !== rule.servers.length ||
        servers.some((address, i) => address !== rule.servers[i])) {
      affected.push('Change rule "' + rule.name + '"');
    }
    return [{ ...rule, sites, servers }];
  });
  return affected;
}

export function parseHeaders(text) {
  const headers = Object.create(null);
  const used = new Set();
  for (const line of text.split(/\r?\n/)) {
    if (!line.trim()) continue;
    const colon = line.indexOf(':');
    if (colon <= 0) throw new Error('Enter one header per line in the form Name: value.');
    const name = line.slice(0, colon).trim();
    if (used.has(key(name))) throw new Error('The header "' + name + '" is repeated.');
    used.add(key(name));
    headers[name] = line.slice(colon + 1).trim();
  }
  return headers;
}
