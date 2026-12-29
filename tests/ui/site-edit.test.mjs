import test from 'node:test';
import assert from 'node:assert/strict';
import { changeSite, parseHeaders } from '../../src/ReverseProxy/Admin/Ui/site-edit.js';

const site = (name, ...addresses) => ({ name, servers: addresses.map(address => ({ address })) });
const setup = () => ({
  sites: [site('Intranet', 'a', 'b'), site('Other', 'c')],
  rules: [{ name: 'Block', sites: ['intranet'], servers: ['a'], action: 'block' }],
});

test('an unrelated site edit preserves a mixed-case block rule', () => {
  const config = setup();
  assert.deepEqual(changeSite(config, 1, site('Elsewhere', 'c'), ['c']), []);
  assert.equal(config.rules[0].action, 'block');
  assert.deepEqual(config.rules[0].sites, ['Intranet']);
});

test('replacement rows do not inherit a deleted destination restriction', () => {
  const config = setup();
  assert.equal(changeSite(config, 0, site('Intranet', 'b', 'd'), ['b', '']).length, 1);
  assert.deepEqual(config.rules, []);
});

test('renamed rows keep their restrictions across insertions and site renames', () => {
  const config = setup();
  changeSite(config, 0, site('Portal', 'b', 'd', 'new'), ['b', 'a', '']);
  assert.deepEqual(config.rules[0].servers, ['d']);
  assert.deepEqual(config.rules[0].sites, ['Portal']);
});

test('a shared address survives in global rules but a scoped rule follows the edited site', () => {
  const config = setup();
  config.sites[1] = site('Other', 'a');
  config.rules.push({ name: 'Shared', sites: [], servers: ['a'] });
  changeSite(config, 0, site('Intranet', 'd', 'b'), ['a', 'b']);
  assert.deepEqual(config.rules.map(rule => rule.servers), [['d'], ['a']]);
  changeSite(config, 0, null);
  assert.deepEqual(config.rules.map(rule => rule.name), ['Shared']);
});

test('multi-site and global rules warn about lost coverage even when their lists stay unchanged', () => {
  const config = setup();
  config.sites[1] = site('Other', 'a');
  config.rules[0].sites.push('OTHER');
  config.rules.push({ name: 'Shared', action: 'allow', sites: [], servers: ['A'] });
  const changes = changeSite(config, 0, site('Intranet', 'd', 'b'), ['a', 'b']);
  assert.deepEqual(changes, [
    'The block rule "Block" no longer covers Intranet on a',
    'The allow rule "Shared" no longer covers Intranet on a',
  ]);
  assert.deepEqual(config.rules.map(rule => rule.servers), [['a'], ['a']]);
});

test('server aliases are normalized before comparing newly covered site and server pairs', () => {
  const config = setup();
  config.rules[0].sites = [];
  assert.deepEqual(changeSite(config, undefined, site('Public', 'HTTP://A:80/')),
    ['The block rule "Block" now covers Public on HTTP://A:80/']);
  assert.deepEqual(changeSite(config, 2, site('Public', 'a'), ['HTTP://A:80/']), []);
});

test('Unicode and punycode server names remain distinct rule targets across unrelated edits', () => {
  const unicode = 'http://büro.test';
  const ascii = 'http://xn--bro-hoa.test';
  const config = {
    sites: [site('Intranet', unicode), site('Other', ascii), site('Third', 'c')],
    rules: [{ name: 'Block', action: 'block', sites: ['Intranet'], servers: [unicode] }],
  };
  assert.deepEqual(changeSite(config, 2, site('Third', 'd'), ['c']), []);
  assert.deepEqual(config.rules[0].servers, [unicode]);
  config.rules[0].sites = [];
  assert.deepEqual(changeSite(config, 0, site('Intranet', ascii), [unicode]),
    [`The block rule "Block" no longer covers Intranet on ${unicode}, now covers Intranet on ${ascii}, now covers Other on ${ascii}`]);
});

test('a renamed backend cannot silently extend a rule to an existing site', () => {
  const config = setup();
  config.rules[0].sites.push('Other');
  const changes = changeSite(config, 0, site('Intranet', 'c', 'b'), ['a', 'b']);
  assert.match(changes[0], /now covers Other on c/);
});

test('headers preserve punctuation and reject duplicate names', () => {
  assert.equal(parseHeaders('X-Info: a, b; c:d')['X-Info'], 'a, b; c:d');
  assert.throws(() => parseHeaders('X-Test: one\nx-test: two'));
  assert.throws(() => parseHeaders('bad line'));
});

globalThis.sessionStorage = { getItem: () => null };
const { state, remember, save, replaceConfig, refresh } = await import('../../src/ReverseProxy/Admin/Ui/state.js');

test('a conflicting rule edit cancels the retry of a site deletion', async t => {
  Object.assign(state, { version: 'old', config: setup(), live: { sync: { role: 'standalone' } } });
  const fresh = setup();
  fresh.rules[0].action = 'allow';
  const calls = [];
  t.mock.method(globalThis, 'fetch', async (path, { method }) => {
    calls.push(method);
    return method === 'PUT' ? Response.json({}, { status: 409 }) : Response.json({ version: 'new', config: fresh });
  });
  await assert.rejects(save(config => changeSite(config, 0, null), remember(config => [config.sites, config.rules])), { status: 409 });
  assert.deepEqual(calls, ['PUT', 'GET']);
  assert.deepEqual(state.config, fresh);
});

test('a stale full restore is never retried', async t => {
  const send = t.mock.method(globalThis, 'fetch', async () => Response.json({}, { status: 409 }));
  await assert.rejects(replaceConfig('restore', { id: 'backup' }, 'old'), { status: 409 });
  assert.equal(send.mock.callCount(), 1);
});

test('a delayed poll cannot overwrite a completed save', async t => {
  Object.assign(state, { version: 'old', config: setup(), live: { sync: { role: 'standalone' } } });
  const reading = Promise.withResolvers();
  const release = Promise.withResolvers();
  t.mock.method(globalThis, 'fetch', async path => {
    if (path.startsWith('/api/live')) return Response.json({ version: 'polled', requests: [] });
    reading.resolve();
    await release.promise;
    return Response.json({ version: 'polled', config: setup() });
  });
  const waiting = refresh();
  await reading.promise;
  state.version = 'saved';
  release.resolve();
  await waiting;
  assert.equal(state.version, 'saved');
});
