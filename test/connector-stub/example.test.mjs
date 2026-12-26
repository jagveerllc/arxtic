// Unit tests for the `example` provider and the OAuth helper (CONTRACTS C41.3): node --test (no dependencies).
import assert from 'node:assert/strict';
import { randomBytes } from 'node:crypto';
import http from 'node:http';
import { after, before, beforeEach, describe, test } from 'node:test';
import { fixture } from './lib/fixtures.mjs';
import { s256 } from './lib/oauth.mjs';
import { shapeOf } from './lib/shape.mjs';
import { hmacSha256Hex } from './lib/signing.mjs';
import { CLIENT_ID, CLIENT_SECRET } from './providers/example.mjs';
import { startStub } from './server.mjs';

const REDIRECT = 'http://localhost:8080/api/connectors/example/callback';

/** @type {import('node:http').Server} */
let server;
/** @type {import('node:http').Server} */
let receiver;
let base = '';
/** @type {{ path: string, headers: http.IncomingHttpHeaders, body: string }[]} */
const received = [];

before(async () => {
  // Stands in for Arxtic's hook routes.
  receiver = http.createServer((req, res) => {
    const chunks = [];
    req.on('data', (c) => chunks.push(c));
    req.on('end', () => {
      received.push({ path: req.url ?? '', headers: req.headers, body: Buffer.concat(chunks).toString('utf8') });
      res.writeHead(202);
      res.end();
    });
  });
  await new Promise((resolve) => receiver.listen(0, '127.0.0.1', () => resolve(undefined)));
  const hookBase = `http://127.0.0.1:${/** @type {import('node:net').AddressInfo} */ (receiver.address()).port}`;
  server = await startStub(0, '127.0.0.1', { hookBase });
  base = `http://127.0.0.1:${/** @type {import('node:net').AddressInfo} */ (server.address()).port}`;
});

after(async () => {
  await new Promise((resolve) => server.close(resolve));
  await new Promise((resolve) => receiver.close(resolve));
});

beforeEach(async () => {
  received.length = 0;
  await fetch(`${base}/_reset`, { method: 'POST', body: '{}' });
});

/** @param {string} path @param {RequestInit} [init] */
const call = (path, init) => fetch(`${base}${path}`, { redirect: 'manual', ...init });
/** @param {Record<string, string>} fields */
const token = (fields) =>
  call('/example/oauth/token', {
    method: 'POST',
    headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
    body: new URLSearchParams({ client_id: CLIENT_ID, client_secret: CLIENT_SECRET, ...fields }),
  });
/** @param {string} accessToken */
const me = (accessToken) => call('/example/api/me', { headers: { Authorization: `Bearer ${accessToken}` } });

/** Runs authorize with PKCE; answers the redirect's query and the verifier. */
async function authorize(extra = {}) {
  const verifier = randomBytes(32).toString('base64url');
  const query = new URLSearchParams({
    client_id: CLIENT_ID, redirect_uri: REDIRECT, response_type: 'code', state: 'the-state', scope: 'items.read',
    code_challenge: s256(verifier), code_challenge_method: 'S256', ...extra,
  });
  const response = await call(`/example/oauth/authorize?${query}`);
  return { response, verifier, back: response.status === 302 ? new URL(/** @type {string} */ (response.headers.get('location'))).searchParams : null };
}

/** A full sign-in: the tokens' JSON. */
async function signIn() {
  const { back, verifier } = await authorize();
  const response = await token({ grant_type: 'authorization_code', code: back?.get('code') ?? '', redirect_uri: REDIRECT, code_verifier: verifier });
  assert.equal(response.status, 200);
  return response.json();
}

describe('OAuth', () => {
  test('authorize sends the browser back at once with a code and the state', async () => {
    const { response, back } = await authorize();

    assert.equal(response.status, 302);
    assert.ok(response.headers.get('location')?.startsWith(`${REDIRECT}?`));
    assert.equal(back?.get('state'), 'the-state');
    assert.match(back?.get('code') ?? '', /^example-code-\d+$/);
  });

  test('authorize refuses another client, a relative redirect URI and a missing PKCE challenge', async () => {
    for (const extra of [{ client_id: 'someone-else' }, { redirect_uri: '/relative' }, { code_challenge_method: 'plain' }, { code_challenge: '' }]) {
      const { response } = await authorize(extra);
      assert.equal(response.status, 400, JSON.stringify(extra));
    }
  });

  test('a denied consent comes back as error=access_denied, once', async () => {
    await call('/_oauth', { method: 'POST', body: JSON.stringify({ provider: 'example', deny: true }) });

    const denied = await authorize();
    assert.equal(denied.back?.get('error'), 'access_denied');
    assert.equal(denied.back?.get('state'), 'the-state');
    assert.equal(denied.back?.get('code'), null);
    assert.ok((await authorize()).back?.get('code'), 'the next round is not denied');
  });

  test('the token endpoint checks the client, the redirect URI and the verifier, and a code works once', async () => {
    const { back, verifier } = await authorize();
    const code = back?.get('code') ?? '';

    assert.equal((await token({ grant_type: 'authorization_code', code, redirect_uri: REDIRECT, code_verifier: 'wrong' })).status, 400);
    // The failed attempt used the code up.
    const fresh = await authorize();
    const freshCode = fresh.back?.get('code') ?? '';
    assert.equal((await token({ grant_type: 'authorization_code', code: freshCode, redirect_uri: `${REDIRECT}/other`, code_verifier: fresh.verifier })).status, 400);
    const third = await authorize();
    const wrongClient = await call('/example/oauth/token', {
      method: 'POST',
      headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
      body: new URLSearchParams({ grant_type: 'authorization_code', code: third.back?.get('code') ?? '', redirect_uri: REDIRECT,
        code_verifier: third.verifier, client_id: CLIENT_ID, client_secret: 'wrong' }),
    });
    assert.equal(wrongClient.status, 401);
    assert.deepEqual(await wrongClient.json(), { error: 'invalid_client' });
    assert.equal((await token({ grant_type: 'authorization_code', code, redirect_uri: REDIRECT, code_verifier: verifier })).status, 400);
  });

  test('tokens open the API; a refresh gives a new access token and keeps the refresh token unless it rotates', async () => {
    const tokens = await signIn();
    assert.deepEqual(shapeOf(tokens), { access_token: 'string', expires_in: 'number', refresh_token: 'string', scope: 'string', token_type: 'string' });
    assert.equal(tokens.expires_in, 3600);
    assert.equal((await me(tokens.access_token)).status, 200);

    const refreshed = await (await token({ grant_type: 'refresh_token', refresh_token: tokens.refresh_token })).json();
    assert.notEqual(refreshed.access_token, tokens.access_token);
    assert.equal(refreshed.refresh_token, undefined, 'without rotation the old refresh token stays valid');
    assert.equal((await token({ grant_type: 'refresh_token', refresh_token: tokens.refresh_token })).status, 200);

    await call('/_oauth', { method: 'POST', body: JSON.stringify({ provider: 'example', rotateRefresh: true }) });
    const rotated = await (await token({ grant_type: 'refresh_token', refresh_token: tokens.refresh_token })).json();
    assert.ok(rotated.refresh_token && rotated.refresh_token !== tokens.refresh_token);
    assert.equal((await token({ grant_type: 'refresh_token', refresh_token: tokens.refresh_token })).status, 400, 'the old one is used up');
    assert.equal((await token({ grant_type: 'refresh_token', refresh_token: rotated.refresh_token })).status, 200);
  });

  test('expiresIn makes short-lived tokens; revokeRefresh answers invalid_grant', async () => {
    await call('/_oauth', { method: 'POST', body: JSON.stringify({ provider: 'example', expiresIn: 1 }) });
    const tokens = await signIn();
    assert.equal(tokens.expires_in, 1);
    await new Promise((resolve) => setTimeout(resolve, 1100));
    assert.equal((await me(tokens.access_token)).status, 401, 'expired');

    await call('/_oauth', { method: 'POST', body: JSON.stringify({ provider: 'example', revokeRefresh: true }) });
    const refused = await token({ grant_type: 'refresh_token', refresh_token: tokens.refresh_token });
    assert.equal(refused.status, 400);
    assert.deepEqual(await refused.json(), { error: 'invalid_grant' });
  });

  test('revoke forgets the token', async () => {
    const tokens = await signIn();
    const revoked = await call('/example/oauth/revoke', {
      method: 'POST', headers: { 'Content-Type': 'application/x-www-form-urlencoded' }, body: new URLSearchParams({ token: tokens.access_token }),
    });
    assert.equal(revoked.status, 200);
    assert.equal((await me(tokens.access_token)).status, 401);
  });

  test('an unknown grant type is unsupported_grant_type', async () => {
    const response = await token({ grant_type: 'password' });
    assert.equal(response.status, 400);
    assert.deepEqual(await response.json(), { error: 'unsupported_grant_type' });
  });
});

describe('API', () => {
  const pasted = { Authorization: 'Bearer stub-example-token' };

  test('answers have the fixtures\' shapes', async () => {
    const items = await (await call('/example/api/items', { headers: pasted })).json();
    const account = await (await call('/example/api/me', { headers: pasted })).json();

    assert.deepEqual(shapeOf(items), shapeOf(fixture('example', 'items.json')));
    assert.deepEqual(shapeOf(account), shapeOf(fixture('example', 'me.json')));
  });

  test('a missing or wrong token is a 401', async () => {
    assert.equal((await call('/example/api/items')).status, 401);
    assert.equal((await call('/example/api/items', { headers: { Authorization: 'Bearer nope' } })).status, 401);
    assert.equal((await call('/example/api/items', { headers: { Authorization: 'Basic c3R1Yg==' } })).status, 401);
  });

  test('the ETag is the change signal: unchanged is a 304, a new item changes it', async () => {
    const first = await call('/example/api/items', { headers: pasted });
    const etag = first.headers.get('etag') ?? '';
    assert.equal(etag, '"v1"');
    assert.equal((await call('/example/api/items', { headers: { ...pasted, 'If-None-Match': etag } })).status, 304);

    await call('/_example/item', { method: 'POST', body: JSON.stringify({ title: 'New', text: 'Fresh text' }) });
    const changed = await call('/example/api/items', { headers: { ...pasted, 'If-None-Match': etag } });
    assert.equal(changed.status, 200);
    assert.equal((await changed.json()).items[0].title, 'New');
  });

  test('POST search reads a JSON body', async () => {
    const response = await call('/example/api/search', {
      method: 'POST', headers: { ...pasted, 'Content-Type': 'application/json' }, body: JSON.stringify({ query: 'SECOND' }),
    });
    assert.deepEqual((await response.json()).items.map((/** @type {any} */ i) => i.id), ['item-2']);
  });
});

describe('pages', () => {
  test('a page needs no sign-in, has an ETag of its content, and changes through /_example/page', async () => {
    const first = await call('/example/pages/pricing');
    assert.equal(first.status, 200);
    assert.match(first.headers.get('content-type') ?? '', /^text\/html/);
    assert.match(await first.text(), /Starter costs \$10 per month/);
    const etag = first.headers.get('etag') ?? '';
    assert.equal((await call('/example/pages/pricing', { headers: { 'If-None-Match': etag } })).status, 304);

    const changed = await call('/_example/page', { method: 'POST', body: JSON.stringify({ name: 'pricing', html: '<main><p>Starter costs $15.</p></main>' }) });
    assert.equal(changed.status, 200);
    const after = await call('/example/pages/pricing', { headers: { 'If-None-Match': etag } });
    assert.equal(after.status, 200);
    assert.equal(await after.text(), '<main><p>Starter costs $15.</p></main>');
  });

  test('PUT /_state can replace the pages, and an unknown page is a 404', async () => {
    await call('/_state/example', { method: 'PUT', body: JSON.stringify({ pages: { other: '<p>Other</p>' } }) });
    assert.equal((await call('/example/pages/pricing')).status, 404);
    assert.equal(await (await call('/example/pages/other')).text(), '<p>Other</p>');
    assert.equal((await call('/_example/page', { method: 'POST', body: JSON.stringify({ name: '../x', html: '' }) })).status, 400);
  });
});

describe('deliveries', () => {
  test('a Token-mode delivery posts a bearer token to the hook route under ARXTIC_HOOK_BASE', async () => {
    const response = await call('/_example/item', {
      method: 'POST', body: JSON.stringify({ title: 'Hooked', text: 't', deliver: { hookId: 'abcdefghijklmnopqrstuv', secret: 'the-hook-secret' } }),
    });

    assert.equal(response.status, 201);
    assert.equal((await response.json()).delivered.status, 202);
    assert.equal(received.length, 1);
    assert.equal(received[0]?.path, '/api/hooks/s/abcdefghijklmnopqrstuv');
    assert.equal(received[0]?.headers.authorization, 'Bearer the-hook-secret');
    assert.deepEqual(JSON.parse(received[0]?.body ?? '{}'), { event: 'item.created', item: { id: 'item-x1' } });
  });

  test('a GitHub-mode delivery signs the body, and the stub keeps no secret', async () => {
    const url = `http://127.0.0.1:${/** @type {import('node:net').AddressInfo} */ (receiver.address()).port}/elsewhere`;
    await call('/_example/item', { method: 'POST', body: JSON.stringify({ title: 'Signed', text: 't', deliver: { url, secret: 'sig-secret', mode: 'github' } }) });

    const delivery = received[0];
    assert.equal(delivery?.path, '/elsewhere');
    assert.equal(delivery?.headers['x-hub-signature-256'], `sha256=${hmacSha256Hex('sig-secret', delivery?.body ?? '')}`);
    assert.match(String(delivery?.headers['x-github-delivery']), /^delivery-\d+$/);
    const state = JSON.stringify(await (await call('/_state/example')).json());
    const log = JSON.stringify(await (await call('/_calls')).json());
    assert.ok(!state.includes('sig-secret') && !log.includes('sig-secret'));
  });

  test('a delivery without a secret or a target is refused', async () => {
    const response = await call('/_example/item', { method: 'POST', body: JSON.stringify({ title: 'x', text: 'y', deliver: { secret: 's' } }) });
    assert.equal(response.status, 400);
    assert.equal(received.length, 0);
  });
});
