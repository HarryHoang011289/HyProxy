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

test('headers preserve punctuation and reject duplicate names', () => {
  assert.equal(parseHeaders('X-Info: a, b; c:d')['X-Info'], 'a, b; c:d');
  assert.throws(() => parseHeaders('X-Test: one\nx-test: two'));
  assert.throws(() => parseHeaders('bad line'));
});
