// Unit tests for the `notion` provider (CONTRACTS C37.4): node --test (no dependencies).
import assert from 'node:assert/strict';
import { after, before, beforeEach, describe, test } from 'node:test';
import { fixture } from './lib/fixtures.mjs';
import { shapeOf } from './lib/shape.mjs';
import { CLIENT_ID, CLIENT_SECRET, TOKEN, VERSION } from './providers/notion.mjs';
import { startStub } from './server.mjs';

const REDIRECT = 'http://localhost:8080/api/connectors/notion/callback';
const PAGE = '59833787-2cf9-4fdf-8782-e53db20768a5';
const DATABASE = 'a1d8501e-1ac1-43e9-a6bd-ea9fe6c8822b';
const DATA_SOURCE = 'c174b72c-d782-432f-8dc0-b647e1c96df6';

/** @type {import('node:http').Server} */
let server;
let base = '';

before(async () => {
  server = await startStub(0, '127.0.0.1');
  base = `http://127.0.0.1:${/** @type {import('node:net').AddressInfo} */ (server.address()).port}`;
});

after(async () => {
  await new Promise((resolve) => server.close(resolve));
});

beforeEach(async () => {
  await fetch(`${base}/_reset`, { method: 'POST', body: '{}' });
});

/** @param {string} path @param {RequestInit} [init] */
const call = (path, init) => fetch(`${base}${path}`, { redirect: 'manual', ...init });
const headers = (token = TOKEN) => ({ Authorization: `Bearer ${token}`, 'Notion-Version': VERSION });
/** @param {string} path @param {string} [token] */
const get = (path, token) => call(`/notion/v1/${path}`, { headers: headers(token) });
/** @param {string} path @param {unknown} body @param {string} [token] */
const post = (path, body, token) =>
  call(`/notion/v1/${path}`, { method: 'POST', headers: { ...headers(token), 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
const basic = `Basic ${Buffer.from(`${CLIENT_ID}:${CLIENT_SECRET}`).toString('base64')}`;

describe('API', () => {
  test("answers have the fixtures' shapes", async () => {
    assert.deepEqual(shapeOf(await (await get('users/me')).json()), shapeOf(fixture('notion', 'users-me.json')));
    assert.deepEqual(shapeOf(await (await get(`pages/${PAGE}`)).json()), shapeOf(fixture('notion', 'page.json')));
    assert.deepEqual(shapeOf(await (await get(`blocks/${PAGE}/children`)).json()), shapeOf(fixture('notion', 'block-children.json')));
    assert.deepEqual(shapeOf(await (await get(`databases/${DATABASE}`)).json()), shapeOf(fixture('notion', 'database.json')));
    assert.deepEqual(shapeOf(await (await get(`data_sources/${DATA_SOURCE}`)).json()), shapeOf(fixture('notion', 'data-source.json')));

    const names = ['Done', 'Due', 'Estimate', 'Owner', 'Priority', 'Spec', 'Status'];
    const query = await (await post(`data_sources/${DATA_SOURCE}/query?${names.map((n) => `filter_properties=${n}`).join('&')}`, {})).json();
    assert.deepEqual(shapeOf(query), shapeOf(fixture('notion', 'data-source-query.json')));
  });

  test('a page ID works with or without dashes; an unknown one is object_not_found', async () => {
    assert.equal((await get(`pages/${PAGE.replace(/-/g, '')}`)).status, 200);
    const missing = await get('pages/00000000000000000000000000000000');
    assert.equal(missing.status, 404);
    assert.deepEqual(shapeOf(await missing.json()), shapeOf(fixture('notion', 'error-404.json')));
  });

  test('a missing or wrong token is unauthorized, and a missing Notion-Version is missing_version', async () => {
    const wrong = await get('users/me', 'nope');
    assert.equal(wrong.status, 401);
    assert.deepEqual(shapeOf(await wrong.json()), shapeOf(fixture('notion', 'error-401.json')));
    const unversioned = await call('/notion/v1/users/me', { headers: { Authorization: `Bearer ${TOKEN}` } });
    assert.equal(unversioned.status, 400);
    assert.equal((await unversioned.json()).code, 'missing_version');
  });

  test("a block's children page as Notion pages them", async () => {
    const first = await (await get(`blocks/${PAGE}/children?page_size=5`)).json();
    assert.equal(first.results.length, 5);
    assert.equal(first.has_more, true);
    const second = await (await get(`blocks/${PAGE}/children?page_size=100&start_cursor=${first.next_cursor}`)).json();
    assert.equal(second.results[0].id, first.next_cursor);
    assert.equal(second.has_more, false);
    assert.equal(second.next_cursor, null);
    const all = fixture('notion', 'block-children.json').results;
    assert.equal(first.results.length + second.results.length, all.length);
  });

  test('a query returns only the title unless filter_properties names more (by name or ID)', async () => {
    const bare = await (await post(`data_sources/${DATA_SOURCE}/query`, {})).json();
    assert.deepEqual(Object.keys(bare.results[0].properties), ['Name']);

    const named = await (await post(`data_sources/${DATA_SOURCE}/query?filter_properties=Status&filter_properties=${encodeURIComponent('e%3Fs4')}`, {})).json();
    assert.deepEqual(Object.keys(named.results[0].properties).sort(), ['Estimate', 'Name', 'Status']);
  });

  test('a query sorts by the last edit, newest first, honours page_size, and refuses a filter that is not an object', async () => {
    const rows = (await (await post(`data_sources/${DATA_SOURCE}/query`, { page_size: 1 })).json());
    assert.equal(rows.results.length, 1);
    assert.equal(rows.has_more, true);
    assert.equal(rows.results[0].properties.Name.title[0].plain_text, 'Write the launch post');
    const ascending = await (await post(`data_sources/${DATA_SOURCE}/query`, { sorts: [{ timestamp: 'last_edited_time', direction: 'ascending' }] })).json();
    assert.equal(ascending.results[0].properties.Name.title[0].plain_text, 'Freeze the API');

    const refused = await post(`data_sources/${DATA_SOURCE}/query`, { filter: [] });
    assert.equal(refused.status, 400);
    assert.equal((await refused.json()).code, 'validation_error');
  });
});

describe('controls', () => {
  test('edit replaces a block\'s text and bumps its last edit, deterministically', async () => {
    const blocks = fixture('notion', 'block-children.json').results;
    const paragraph = blocks.find((/** @type {any} */ b) => b.type === 'paragraph');
    const edited = await call('/_notion/edit', { method: 'POST', body: JSON.stringify({ blockId: paragraph.id, text: 'Ship v3 instead.' }) });
    assert.equal(edited.status, 200);
    assert.equal((await edited.json()).last_edited_time, '2026-01-01T00:00:01.000Z');

    const children = await (await get(`blocks/${PAGE}/children`)).json();
    const after = children.results.find((/** @type {any} */ b) => b.id === paragraph.id);
    assert.equal(after.paragraph.rich_text[0].plain_text, 'Ship v3 instead.');
    assert.equal((await (await get(`pages/${PAGE}`)).json()).last_edited_time, '2026-01-01T00:00:01.000Z');

    const divider = blocks.find((/** @type {any} */ b) => b.type === 'divider');
    assert.equal((await call('/_notion/edit', { method: 'POST', body: JSON.stringify({ blockId: divider.id, text: 'x' }) })).status, 400);
    assert.equal((await call('/_notion/edit', { method: 'POST', body: JSON.stringify({ blockId: 'nope', text: 'x' }) })).status, 404);
  });

  test('row adds a row at the top of a data source', async () => {
    const added = await call('/_notion/row', { method: 'POST', body: JSON.stringify({ dataSourceId: DATA_SOURCE, title: 'Plan the party' }) });
    assert.equal(added.status, 201);
    const row = await added.json();
    assert.equal(row.id, 'd0d0d0d0-0000-4000-8000-000000000001');

    const rows = await (await post(`data_sources/${DATA_SOURCE}/query`, {})).json();
    assert.equal(rows.results[0].id, row.id);
    assert.equal(rows.results.length, 3);
    assert.equal((await (await get(`data_sources/${DATA_SOURCE}`)).json()).last_edited_time, row.created_time);
  });
});

describe('OAuth', () => {
  /** Runs authorize; answers the code. */
  async function authorize(extra = {}) {
    const query = new URLSearchParams({ client_id: CLIENT_ID, redirect_uri: REDIRECT, response_type: 'code', owner: 'user', state: 's', ...extra });
    const response = await call(`/notion/v1/oauth/authorize?${query}`);
    return { response, code: response.status === 302 ? new URL(response.headers.get('location') ?? '').searchParams.get('code') : null };
  }

  /** @param {unknown} body @param {string} [authorization] @param {string} [type] */
  const token = (body, authorization = basic, type = 'application/json') =>
    call('/notion/v1/oauth/token', {
      method: 'POST', headers: { Authorization: authorization, 'Content-Type': type, 'Notion-Version': VERSION }, body: JSON.stringify(body),
    });

  test('authorize needs owner=user; the token answer is shaped like Notion\'s and opens the API', async () => {
    assert.equal((await authorize({ owner: 'workspace' })).response.status, 400);
    const { code } = await authorize();
    const response = await token({ grant_type: 'authorization_code', code, redirect_uri: REDIRECT });
    assert.equal(response.status, 200);
    const tokens = await response.json();
    assert.deepEqual(shapeOf(tokens), shapeOf(fixture('notion', 'token.json')));
    assert.equal(tokens.expires_in, undefined);
    assert.equal((await get('users/me', tokens.access_token)).status, 200);

    const refreshed = await (await token({ grant_type: 'refresh_token', refresh_token: tokens.refresh_token })).json();
    assert.notEqual(refreshed.access_token, tokens.access_token);
  });

  test('the token endpoint needs Basic client authentication and a JSON body', async () => {
    const { code } = await authorize();
    assert.equal((await token({ grant_type: 'authorization_code', code, redirect_uri: REDIRECT }, 'Bearer x')).status, 401);
    const second = await authorize();
    assert.equal((await token({ grant_type: 'authorization_code', code: second.code, redirect_uri: REDIRECT }, basic, 'application/x-www-form-urlencoded')).status, 400);
  });

  test('revoke forgets the token', async () => {
    const { code } = await authorize();
    const tokens = await (await token({ grant_type: 'authorization_code', code, redirect_uri: REDIRECT })).json();
    const revoked = await call('/notion/v1/oauth/revoke', {
      method: 'POST', headers: { Authorization: basic, 'Content-Type': 'application/json' }, body: JSON.stringify({ token: tokens.access_token }),
    });
    assert.equal(revoked.status, 200);
    assert.equal((await get('users/me', tokens.access_token)).status, 401);
  });
});
