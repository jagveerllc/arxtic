// Unit tests for the `confluence` provider (CONTRACTS C39.3, C41): node --test (no dependencies).
import assert from 'node:assert/strict';
import { after, before, beforeEach, test } from 'node:test';
import { fixture } from './lib/fixtures.mjs';
import { shapeOf } from './lib/shape.mjs';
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

const CLOUD = `Basic ${Buffer.from('stub@example.org:stub-confluence-token').toString('base64')}`;
const BELOW = 'ancestor=98316 and type=page order by created desc';

/** @param {string} path @param {string} [authorization] */
const call = (path, authorization = CLOUD) => fetch(`${base}/confluence${path}`, { headers: { Authorization: authorization } });

/** @param {string} cql @param {number} [limit] */
const search = async (cql, limit = 50) =>
  (await call(`/wiki/rest/api/content/search?cql=${encodeURIComponent(cql)}&expand=body.view,history&limit=${limit}`)).json();

/** @param {any} answer */
const titles = (answer) => answer.results.map((/** @type {any} */ page) => page.title);

test('both kinds of site want their own sign-in, and answer with the fixtures\' shapes', async () => {
  assert.equal((await call('/wiki/rest/api/user/current', 'Basic d3Jvbmc6d3Jvbmc=')).status, 401);
  assert.equal((await call('/rest/api/user/current')).status, 401);
  assert.equal((await call('/rest/api/user/current', 'Bearer stub-confluence-pat')).status, 200);
  assert.deepEqual(shapeOf(await search(BELOW)), shapeOf({ ...fixture('confluence', 'search.json'), size: 2 }));
});

test('a page, the pages below it with the newest first, and whether there are more', async () => {
  assert.deepEqual(titles(await search('id=98316')), ['Release runbook']);
  assert.deepEqual(titles(await search(BELOW)), ['Roll back a release', 'Announce a release']);
  const one = await search(BELOW, 1);
  assert.deepEqual([titles(one), typeof one._links.next], [['Roll back a release'], 'string']);
  assert.equal((await call('/wiki/rest/api/content/search?cql=title~x')).status, 400);
});

test('the control route changes a page, and adds one below another', async () => {
  const change = (/** @type {object} */ body) => fetch(`${base}/_confluence/page`, { method: 'POST', body: JSON.stringify(body) });
  await change({ id: '98316', html: '<p>Releases go out on Thursday.</p>' });
  await change({ title: 'Fix a release', below: '98320' });
  assert.equal((await search('id=98316')).results[0].body.view.value, '<p>Releases go out on Thursday.</p>');
  assert.ok(titles(await search(BELOW)).includes('Fix a release'));
});
