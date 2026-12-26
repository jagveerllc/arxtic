// Unit tests for the connector stub's framework and control API (CONTRACTS C41.3): node --test (no dependencies).
import assert from 'node:assert/strict';
import { after, before, beforeEach, describe, test } from 'node:test';
import { hash8 } from './lib/http.mjs';
import { shapeOf } from './lib/shape.mjs';
import { startStub } from './server.mjs';

/** @type {import('node:http').Server} */
let server;
let base = '';

before(async () => {
  server = await startStub(0, '127.0.0.1');
  const address = /** @type {import('node:net').AddressInfo} */ (server.address());
  base = `http://127.0.0.1:${address.port}`;
});

after(() => new Promise((resolve) => server.close(resolve)));

beforeEach(() => fetch(`${base}/_reset`, { method: 'POST', body: '{}' }));

/** @param {string} path @param {RequestInit} [init] */
const call = (path, init) => fetch(`${base}${path}`, init);
/** @param {string} path @param {unknown} body @param {string} [method] */
const post = (path, body, method = 'POST') =>
  call(path, { method, headers: { 'Content-Type': 'application/json', Authorization: 'Bearer stub-example-token' }, body: JSON.stringify(body) });
const items = (token = 'stub-example-token') => call('/example/api/items', { headers: { Authorization: `Bearer ${token}` } });

describe('routing', () => {
  test('health', async () => {
    const response = await call('/health');
    assert.equal(response.status, 200);
    assert.deepEqual(await response.json(), { status: 'ok' });
  });

  test('an unknown provider, route or control route is a 404 with a reason', async () => {
    for (const path of ['/nobody/api', '/example/nothing-here', '/_nobody/push', '/']) {
      const response = await call(path);
      assert.equal(response.status, 404, path);
      assert.match((await response.json()).error, /No /);
    }
  });
});

describe('the call log', () => {
  test('records each provider call, oldest first, without header values, tokens or bodies', async () => {
    await items();
    await post('/example/api/search', { query: 'second secret words' });
    await call('/example/api/items?code=one-time-code&page=2', { headers: { Authorization: 'Bearer wrong' } });

    const calls = await (await call('/_calls')).json();
    assert.deepEqual(
      calls.map((/** @type {any} */ c) => [c.seq, c.provider, c.method, c.path, c.status]),
      [
        [1, 'example', 'GET', '/example/api/items', 200],
        [2, 'example', 'POST', '/example/api/search', 200],
        [3, 'example', 'GET', '/example/api/items', 401],
      ],
    );
    assert.deepEqual(calls[0].auth, { scheme: 'Bearer', hash8: hash8('stub-example-token') });
    assert.equal(calls[1].bodyBytes, Buffer.byteLength(JSON.stringify({ query: 'second secret words' })));
    assert.deepEqual(calls[2].query, { code: `hash8:${hash8('one-time-code')}`, page: '2' }, 'a code shows only as its hash8');
    const text = JSON.stringify(calls);
    for (const secret of ['stub-example-token', 'second secret words', 'one-time-code', 'application/json'])
      assert.ok(!text.includes(secret), `the log holds no ${secret}`);
    assert.deepEqual(shapeOf(calls[0]), {
      at: 'string', auth: { hash8: 'string', scheme: 'string' }, bodyBytes: 'number', method: 'string', path: 'string',
      provider: 'string', query: {}, seq: 'number', status: 'number',
    });
  });

  test('filters by provider and by sequence, and leaves control calls out', async () => {
    await items();
    await items();
    await call('/_state/example');

    assert.equal((await (await call('/_calls?since=1')).json()).length, 1);
    assert.equal((await (await call('/_calls?provider=example')).json()).length, 2);
    assert.equal((await (await call('/_calls?provider=github')).json()).length, 0);
  });
});

describe('state', () => {
  test('PUT replaces a provider state, GET reads it, and reset restores the fixtures', async () => {
    const original = await (await call('/_state/example')).json();
    assert.equal(original.items.length, 2);

    const put = await post('/_state/example', { ...original, items: [], version: 'empty' }, 'PUT');
    assert.equal(put.status, 200);
    assert.deepEqual((await (await items()).json()).items, []);

    await post('/_reset', { provider: 'example' });
    assert.equal((await (await items()).json()).items.length, 2);
  });

  test('refuses a state that is not an object, and an unknown provider', async () => {
    assert.equal((await post('/_state/example', 'text', 'PUT')).status, 400);
    assert.equal((await call('/_state/nobody')).status, 404);
    assert.equal((await post('/_reset', { provider: 'nobody' })).status, 404);
  });

  test('IDs and times are deterministic: a reset run gives the same values', async () => {
    const first = await (await post('/_example/item', { title: 'A', text: 'a' })).json();
    await post('/_reset', {});
    const again = await (await post('/_example/item', { title: 'A', text: 'a' })).json();

    assert.deepEqual(again, first);
    assert.equal(first.item.id, 'item-x1');
    assert.equal(first.item.updatedAt, '2026-01-01T00:00:01.000Z');
  });
});

describe('failure injection', () => {
  test('the next `times` calls fail as asked, then calls succeed again', async () => {
    assert.equal((await post('/_fail', { provider: 'example', status: 429, times: 2, retryAfter: 30 })).status, 204);

    const first = await items();
    assert.equal(first.status, 429);
    assert.equal(first.headers.get('retry-after'), '30');
    assert.equal((await items()).status, 429);
    assert.equal((await items()).status, 200);
  });

  test('a path limits the failure to matching calls, and the body and delay are as given', async () => {
    await post('/_fail', { provider: 'example', path: '/api/search', status: 500, times: 1, delayMs: 150, body: { error: 'boom' } });

    assert.equal((await items()).status, 200, 'another path is untouched');
    const started = Date.now();
    const failed = await post('/example/api/search', { query: 'x' }, 'POST');
    assert.ok(Date.now() - started >= 140, 'answered after the delay');
    assert.equal(failed.status, 500);
    assert.deepEqual(await failed.json(), { error: 'boom' });
  });

  test('a full path matches too, and a reset clears pending failures', async () => {
    await post('/_fail', { provider: 'example', path: '/example/api/items', status: 401, times: 5 });
    assert.equal((await items()).status, 401);
    await post('/_reset', { provider: 'example' });
    assert.equal((await items()).status, 200);
  });

  test('refuses a failure without a known provider or a status', async () => {
    assert.equal((await post('/_fail', { provider: 'nobody', status: 500 })).status, 400);
    assert.equal((await post('/_fail', { provider: 'example' })).status, 400);
    assert.equal((await post('/_oauth', { provider: 'nobody' })).status, 400);
  });
});
