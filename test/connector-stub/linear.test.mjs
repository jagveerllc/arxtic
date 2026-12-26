// Unit tests for the `linear` provider (CONTRACTS C39.2, C41): node --test (no dependencies).
import assert from 'node:assert/strict';
import { randomBytes } from 'node:crypto';
import http from 'node:http';
import { after, before, beforeEach, describe, test } from 'node:test';
import { fixture } from './lib/fixtures.mjs';
import { hash8 } from './lib/http.mjs';
import { s256 } from './lib/oauth.mjs';
import { shapeOf } from './lib/shape.mjs';
import { hmacSha256Hex } from './lib/signing.mjs';
import { CLIENT_ID, CLIENT_SECRET } from './providers/linear.mjs';
import { startStub } from './server.mjs';

const REDIRECT = 'http://localhost:8080/api/connectors/linear/callback';
const API_KEY = { Authorization: 'lin_api_stub' };
const VIEWER = 'query ArxticViewer { viewer { id organization { id name } } }';
const ISSUES =
  'query ArxticIssues($filter: IssueFilter, $first: Int) { issues(filter: $filter, first: $first, orderBy: updatedAt) ' +
  '{ nodes { identifier title url state { name } assignee { name } priority createdAt updatedAt description } } }';

/** @type {import('node:http').Server} */
let server;
/** @type {import('node:http').Server} */
let receiver;
let base = '';
/** @type {{ path: string, headers: http.IncomingHttpHeaders, body: string }[]} */
const received = [];

before(async () => {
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

/**
 * @param {string} operationName
 * @param {string} query
 * @param {unknown} [variables]
 * @param {Record<string, string>} [headers]
 */
const graphql = (operationName, query, variables, headers = API_KEY) =>
  call('/linear/graphql', {
    method: 'POST', headers: { ...headers, 'Content-Type': 'application/json' }, body: JSON.stringify({ query, operationName, variables }),
  });

/** @param {unknown} filter @param {number} [first] */
const identifiers = async (filter, first) =>
  (await (await graphql('ArxticIssues', ISSUES, { filter, first })).json()).data.issues.nodes.map((/** @type {any} */ n) => n.identifier);

describe('GraphQL', () => {
  test('answers have the fixtures\' shapes', async () => {
    assert.deepEqual(shapeOf(await (await graphql('ArxticViewer', VIEWER)).json()), shapeOf(fixture('linear', 'viewer.json')));
    assert.deepEqual(shapeOf(await (await graphql('ArxticIssues', ISSUES, { filter: {}, first: 50 })).json()), shapeOf(fixture('linear', 'issues.json')));
  });

  test('the operation comes from operationName, else from the query', async () => {
    const response = await call('/linear/graphql', { method: 'POST', headers: API_KEY, body: JSON.stringify({ query: VIEWER }) });
    assert.equal((await response.json()).data.viewer.organization.name, 'Acme');
    const unknown = await graphql('Mutation', 'mutation Mutation { issueDelete(id: "x") { success } }');
    assert.equal(unknown.status, 400);
    assert.equal((await unknown.json()).errors[0].extensions.code, 'GRAPHQL_VALIDATION_FAILED');
  });

  test('an API key comes bare; a wrong one, or Bearer with it, is an AUTHENTICATION_ERROR', async () => {
    for (const headers of [{}, { Authorization: 'lin_api_wrong' }, { Authorization: 'Bearer lin_api_stub' }]) {
      const response = await graphql('ArxticViewer', VIEWER, undefined, headers);
      assert.equal(response.status, 401);
      const answer = await response.json();
      assert.deepEqual(shapeOf(answer), shapeOf(fixture('linear', 'error-authentication.json')));
      assert.equal(answer.errors[0].extensions.code, 'AUTHENTICATION_ERROR');
    }
  });

  test('the call log never shows the bare API key', async () => {
    await graphql('ArxticViewer', VIEWER);

    const calls = await (await call('/_calls?provider=linear')).json();
    assert.deepEqual(calls[0].auth, { scheme: '', hash8: hash8('lin_api_stub') });
    assert.ok(!JSON.stringify(calls).includes('lin_api_stub'));
  });

  test('the filter: team, states, labels, project and the viewer\'s own issues', async () => {
    assert.deepEqual(await identifiers({}), ['ENG-12', 'ENG-11', 'ENG-10']);
    assert.deepEqual(await identifiers({}, 2), ['ENG-12', 'ENG-11']);
    assert.deepEqual(await identifiers({ team: { key: { eqIgnoreCase: 'eng' } } }), ['ENG-12', 'ENG-11', 'ENG-10']);
    assert.deepEqual(await identifiers({ team: { key: { eq: 'OPS' } } }), []);
    assert.deepEqual(await identifiers({ state: { name: { in: ['In Progress', 'Todo'] } } }), ['ENG-12', 'ENG-11']);
    assert.deepEqual(await identifiers({ labels: { some: { name: { in: ['customer'] } } } }), ['ENG-12']);
    assert.deepEqual(await identifiers({ project: { name: { eqIgnoreCase: 'q4 LAUNCH' } } }), ['ENG-12', 'ENG-10']);
    assert.deepEqual(await identifiers({ assignee: { isMe: { eq: true } } }), ['ENG-12']);
    assert.deepEqual(
      await identifiers({ team: { key: { eqIgnoreCase: 'ENG' } }, state: { name: { in: ['Done'] } }, project: { name: { eqIgnoreCase: 'Q4 launch' } } }),
      ['ENG-10'],
    );
  });

  test('a filter the connector never builds is refused, as Linear\'s schema would', async () => {
    for (const filter of [{ title: { contains: 'x' } }, { team: { name: { eq: 'Eng' } } }, { state: { name: { contains: 'Do' } } }, { or: [] }]) {
      const response = await graphql('ArxticIssues', ISSUES, { filter });
      assert.equal(response.status, 400, JSON.stringify(filter));
      assert.equal((await response.json()).errors[0].extensions.code, 'GRAPHQL_VALIDATION_FAILED');
    }
  });

  test('RATELIMITED comes through /_fail with Linear\'s error body', async () => {
    await call('/_fail', {
      method: 'POST',
      body: JSON.stringify({ provider: 'linear', path: '/linear/graphql', status: 429, times: 1, retryAfter: 60, body: fixture('linear', 'error-ratelimited.json') }),
    });

    const limited = await graphql('ArxticIssues', ISSUES, { filter: {} });
    assert.equal(limited.status, 429);
    assert.equal(limited.headers.get('retry-after'), '60');
    assert.equal((await limited.json()).errors[0].extensions.code, 'RATELIMITED');
  });
});

describe('OAuth', () => {
  /** Runs authorize and the code exchange; answers the tokens' JSON. */
  async function signIn() {
    const verifier = randomBytes(32).toString('base64url');
    const query = new URLSearchParams({
      client_id: CLIENT_ID, redirect_uri: REDIRECT, response_type: 'code', state: 's', scope: 'read', code_challenge: s256(verifier), code_challenge_method: 'S256',
    });
    const authorized = await call(`/linear/oauth/authorize?${query}`);
    assert.equal(authorized.status, 302);
    const code = new URL(/** @type {string} */ (authorized.headers.get('location'))).searchParams.get('code') ?? '';
    const response = await call('/linear/oauth/token', {
      method: 'POST',
      headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
      body: new URLSearchParams({ grant_type: 'authorization_code', code, redirect_uri: REDIRECT, code_verifier: verifier, client_id: CLIENT_ID, client_secret: CLIENT_SECRET }),
    });
    assert.equal(response.status, 200);
    return response.json();
  }

  test('a token from the sign-in opens GraphQL as Bearer, and revoke closes it', async () => {
    const tokens = await signIn();
    assert.equal(tokens.scope, 'read');
    const bearer = { Authorization: `Bearer ${tokens.access_token}` };
    assert.equal((await graphql('ArxticViewer', VIEWER, undefined, bearer)).status, 200);
    assert.equal((await graphql('ArxticViewer', VIEWER, undefined, { Authorization: tokens.access_token })).status, 401, 'bare is for API keys');

    await call('/linear/oauth/revoke', {
      method: 'POST', headers: { 'Content-Type': 'application/x-www-form-urlencoded' }, body: new URLSearchParams({ token: tokens.access_token }),
    });
    assert.equal((await graphql('ArxticViewer', VIEWER, undefined, bearer)).status, 401);
  });

  test('authorize refuses another client and a missing PKCE challenge', async () => {
    assert.equal((await call(`/linear/oauth/authorize?${new URLSearchParams({ client_id: 'other', redirect_uri: REDIRECT, code_challenge: 'x', code_challenge_method: 'S256' })}`)).status, 400);
    assert.equal((await call(`/linear/oauth/authorize?${new URLSearchParams({ client_id: CLIENT_ID, redirect_uri: REDIRECT })}`)).status, 400);
  });
});

describe('issues and deliveries', () => {
  test('a new issue gets the next identifier and is first by updatedAt', async () => {
    const response = await call('/_linear/issue', {
      method: 'POST', body: JSON.stringify({ title: 'Burndown chart', state: 'In Progress', labels: ['customer'], assignee: 'Mia Krystof', priority: 1 }),
    });

    assert.equal(response.status, 201);
    assert.equal((await response.json()).issue.identifier, 'ENG-13');
    const nodes = (await (await graphql('ArxticIssues', ISSUES, { filter: { labels: { some: { name: { in: ['customer'] } } } } })).json()).data.issues.nodes;
    assert.deepEqual(nodes.map((/** @type {any} */ n) => n.identifier), ['ENG-13', 'ENG-12']);
    assert.deepEqual(Object.keys(nodes[0]).sort(), Object.keys(fixture('linear', 'issues.json').data.issues.nodes[0]).sort());
  });

  test('a delivery is signed as Linear signs it, with a fresh webhookTimestamp, and the stub keeps no secret', async () => {
    const response = await call('/_linear/issue', {
      method: 'POST', body: JSON.stringify({ identifier: 'ENG-12', state: 'Done', deliver: { hookId: 'abcdefghijklmnopqrstuv', secret: 'lin_wh_secret' } }),
    });

    assert.equal((await response.json()).delivered.status, 202);
    const delivery = received[0];
    assert.equal(delivery?.path, '/api/hooks/s/abcdefghijklmnopqrstuv');
    assert.equal(delivery?.headers['linear-signature'], hmacSha256Hex('lin_wh_secret', delivery?.body ?? ''));
    assert.match(String(delivery?.headers['linear-delivery']), /^00000000-0000-4000-8000-\d{12}$/);
    assert.equal(delivery?.headers['linear-event'], 'Issue');
    const payload = JSON.parse(delivery?.body ?? '{}');
    assert.equal(payload.action, 'update');
    assert.equal(payload.data.identifier, 'ENG-12');
    assert.ok(Math.abs(Date.now() - payload.webhookTimestamp) < 10_000, 'real time, not the stub clock');
    assert.deepEqual(Object.keys(payload).sort(), Object.keys(fixture('linear', 'webhook-issue-update.json')).filter((k) => k !== 'updatedFrom').sort());
    const state = JSON.stringify(await (await call('/_state/linear')).json());
    const log = JSON.stringify(await (await call('/_calls')).json());
    assert.ok(!state.includes('lin_wh_secret') && !log.includes('lin_wh_secret'));
  });

  test('ageSeconds backdates the timestamp, and repeat sends the same delivery again', async () => {
    const url = `http://127.0.0.1:${/** @type {import('node:net').AddressInfo} */ (receiver.address()).port}/hook`;
    await call('/_linear/issue', { method: 'POST', body: JSON.stringify({ title: 'Old', deliver: { url, secret: 's', ageSeconds: 120, repeat: 2 } }) });

    assert.equal(received.length, 2);
    assert.equal(received[0]?.body, received[1]?.body);
    assert.equal(received[0]?.headers['linear-delivery'], received[1]?.headers['linear-delivery']);
    const age = Date.now() - JSON.parse(received[0]?.body ?? '{}').webhookTimestamp;
    assert.ok(age >= 120_000 && age < 130_000, String(age));
  });

  test('a delivery without a secret or a target is refused', async () => {
    const response = await call('/_linear/issue', { method: 'POST', body: JSON.stringify({ title: 'x', deliver: { url: 'http://127.0.0.1:1/' } }) });
    assert.equal(response.status, 400);
    assert.equal(received.length, 0);
  });
});
