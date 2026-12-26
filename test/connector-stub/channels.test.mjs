// Unit tests for the `channels` provider (CONTRACTS C47, C41): node --test (no dependencies).
import assert from 'node:assert/strict';
import { after, before, beforeEach, test } from 'node:test';
import { startStub } from './server.mjs';

/** @type {import('node:http').Server} */
let server;
let base = '';

before(async () => {
  server = await startStub(0, '127.0.0.1');
  base = `http://127.0.0.1:${/** @type {import('node:net').AddressInfo} */ (server.address()).port}`;
});

after(() => new Promise((resolve) => server.close(resolve)));

beforeEach(() => fetch(`${base}/_reset`, { method: 'POST', body: '{}' }));

/** @param {string} name @param {string} body @param {Record<string, string>} [headers] */
const post = (name, body, headers = {}) =>
  fetch(`${base}/channels/in/${name}`, { method: 'POST', headers: { 'Content-Type': 'application/json', ...headers }, body });

/** @param {string} [name] */
const posts = async (name) => (await fetch(`${base}/_channels/posts${name ? `?name=${name}` : ''}`)).json();

test('keeps each post with its webhook headers and raw body, and answers ok as Slack does', async () => {
  const res = await post('team', '{"text":"Hello"}', { 'webhook-id': 'd-1', 'webhook-timestamp': '1', Authorization: 'Bearer no' });
  assert.equal(res.status, 200);
  assert.equal(await res.text(), 'ok');
  await post('other', '{"text":"Elsewhere"}');

  const kept = await posts('team');
  assert.equal(kept.length, 1);
  assert.equal(kept[0].name, 'team');
  assert.equal(kept[0].body, '{"text":"Hello"}');
  assert.deepEqual(Object.keys(kept[0].headers).sort(), ['content-type', 'user-agent', 'webhook-id', 'webhook-timestamp']);
  assert.equal(kept[0].headers['webhook-id'], 'd-1');
  assert.equal((await posts()).length, 2, 'without a name, every post');
});

test('answers what /_fail says, without keeping the post', async () => {
  await fetch(`${base}/_fail`, { method: 'POST', body: JSON.stringify({ provider: 'channels', status: 410, times: 1, body: { error: 'channel_is_archived' } }) });

  assert.equal((await post('gone', '{}')).status, 410);
  assert.equal((await post('gone', '{}')).status, 200);
  assert.equal((await posts('gone')).length, 1);
});

test('only POSTs to a plain name are routes', async () => {
  assert.equal((await fetch(`${base}/channels/in/team`)).status, 404);
  assert.equal((await post('a/b', '{}')).status, 404);
  assert.equal((await post('bad.name', '{}')).status, 404);
});
