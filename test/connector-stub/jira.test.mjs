// Unit tests for the `jira` provider (CONTRACTS C39.1, C41): node --test (no dependencies).
import assert from 'node:assert/strict';
import http from 'node:http';
import { after, before, beforeEach, describe, test } from 'node:test';
import { fixture } from './lib/fixtures.mjs';
import { hash8 } from './lib/http.mjs';
import { shapeOf } from './lib/shape.mjs';
import { hubSignature } from './lib/signing.mjs';
import { startStub } from './server.mjs';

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

const CLOUD = { Authorization: `Basic ${Buffer.from('stub@example.org:stub-jira-token').toString('base64')}` };
const DATA_CENTER = { Authorization: 'Bearer stub-jira-pat' };
const FIELDS = ['summary', 'status', 'assignee', 'priority', 'updated', 'created', 'description', 'labels'];

/** @param {string} path @param {RequestInit} [init] */
const call = (path, init) => fetch(`${base}${path}`, { redirect: 'manual', ...init });

/**
 * @param {'2' | '3'} version
 * @param {Record<string, unknown>} body
 * @param {Record<string, string>} [headers]
 */
const searchCall = (version, body, headers = version === '3' ? CLOUD : DATA_CENTER) =>
  call(`/jira/rest/api/${version}/${version === '3' ? 'search/jql' : 'search'}`, {
    method: 'POST', headers: { ...headers, 'Content-Type': 'application/json' }, body: JSON.stringify(body),
  });

/** @param {'2' | '3'} version @param {string} jql */
const keys = async (version, jql) => (await (await searchCall(version, { jql, fields: ['summary'] })).json()).issues.map((/** @type {any} */ i) => i.key);

describe('API', () => {
  test('answers have the fixtures\' shapes, on Cloud and on Data Center', async () => {
    const cloud = await (await searchCall('3', { jql: 'project = ENG ORDER BY updated DESC', maxResults: 50, fields: FIELDS })).json();
    const dataCenter = await (await searchCall('2', { jql: 'project = ENG ORDER BY updated DESC', startAt: 0, maxResults: 50, fields: FIELDS })).json();

    assert.deepEqual(shapeOf(cloud), shapeOf(fixture('jira', 'search-jql.json')));
    assert.deepEqual(shapeOf(dataCenter), shapeOf(fixture('jira', 'search-datacenter.json')));
    assert.deepEqual(shapeOf(await (await call('/jira/rest/api/3/myself', { headers: CLOUD })).json()), shapeOf(fixture('jira', 'myself-cloud.json')));
    assert.deepEqual(shapeOf(await (await call('/jira/rest/api/2/myself', { headers: DATA_CENTER })).json()), shapeOf(fixture('jira', 'myself-datacenter.json')));
  });

  test('Cloud takes Basic email:token only; Data Center takes the Bearer token only', async () => {
    assert.equal((await call('/jira/rest/api/3/myself')).status, 401);
    assert.equal((await call('/jira/rest/api/3/myself', { headers: DATA_CENTER })).status, 401);
    const wrong = { Authorization: `Basic ${Buffer.from('stub@example.org:nope').toString('base64')}` };
    assert.equal((await call('/jira/rest/api/3/myself', { headers: wrong })).status, 401);
    assert.equal((await call('/jira/rest/api/2/myself', { headers: CLOUD })).status, 401);
    assert.equal((await searchCall('3', { jql: 'project = ENG' }, DATA_CENTER)).status, 401);
    assert.equal((await call('/jira/rest/api/2/myself', { headers: DATA_CENTER })).status, 200);
  });

  test('Data Center reads the description as wiki text', async () => {
    const answer = await (await searchCall('2', { jql: 'key = ENG-1', fields: ['description', 'assignee'] })).json();

    assert.equal(answer.issues[0].fields.description, 'h2. Columns\n\nTo Do, In Progress and Done, as [~@Mia Krystof] asked.');
    assert.equal(answer.issues[0].fields.assignee.name, 'ada');
    assert.equal(answer.total, 1);
  });

  test('only the fields asked for come back, and a field no issue has is ignored', async () => {
    const answer = await (await searchCall('3', { jql: 'key = ENG-3', fields: ['summary', 'customfield_10016'] })).json();

    assert.deepEqual(answer.issues[0].fields, { summary: 'Export the sprint report as CSV' });
  });

  test('JQL: project, status, key, labels and assignee, with an ORDER BY', async () => {
    assert.deepEqual(await keys('3', 'project = ENG ORDER BY updated DESC'), ['ENG-3', 'ENG-2', 'ENG-1']);
    assert.deepEqual(await keys('3', 'project = ENG ORDER BY key ASC'), ['ENG-1', 'ENG-2', 'ENG-3']);
    assert.deepEqual(await keys('3', 'project = ENG AND status != Done ORDER BY created DESC'), ['ENG-3', 'ENG-2']);
    assert.deepEqual(await keys('3', 'status in ("To Do", "In Progress")'), ['ENG-3', 'ENG-2']);
    assert.deepEqual(await keys('3', 'status not in (Done)'), ['ENG-3', 'ENG-2']);
    assert.deepEqual(await keys('3', 'labels = customer'), ['ENG-3']);
    assert.deepEqual(await keys('3', 'assignee is EMPTY'), ['ENG-2']);
    assert.deepEqual(await keys('3', 'assignee is not EMPTY AND project = OPS'), []);
  });

  test('JQL the stub (or Jira) refuses is Jira\'s 400', async () => {
    for (const jql of ['nosuchfield = 1', 'project ~ ENG', 'project = ENG ORDER BY rank']) {
      const response = await searchCall('3', { jql });
      assert.equal(response.status, 400, jql);
      assert.deepEqual(shapeOf(await response.json()), { errorMessages: ['string'], errors: {} });
    }
    assert.match((await (await searchCall('3', { jql: 'nosuchfield = 1' })).json()).errorMessages[0], /Field 'nosuchfield' does not exist/);
  });

  test('maxResults pages the answer; Data Center also takes startAt', async () => {
    const cloud = await (await searchCall('3', { jql: 'project = ENG ORDER BY key ASC', maxResults: 2 })).json();
    assert.deepEqual(cloud.issues.map((/** @type {any} */ i) => i.key), ['ENG-1', 'ENG-2']);
    assert.equal(cloud.isLast, false);
    const second = await (await searchCall('2', { jql: 'project = ENG ORDER BY key ASC', startAt: 2, maxResults: 2 })).json();
    assert.deepEqual(second.issues.map((/** @type {any} */ i) => i.key), ['ENG-3']);
  });

  test('a 429 with Retry-After comes through /_fail', async () => {
    await call('/_fail', { method: 'POST', body: JSON.stringify({ provider: 'jira', path: '/jira/rest/api/3/search/jql', status: 429, times: 1, retryAfter: 30 }) });

    const limited = await searchCall('3', { jql: 'project = ENG' });
    assert.equal(limited.status, 429);
    assert.equal(limited.headers.get('retry-after'), '30');
    assert.equal((await searchCall('3', { jql: 'project = ENG' })).status, 200);
  });

  test('the call log tells tokens apart without showing them', async () => {
    await call('/jira/rest/api/3/myself', { headers: CLOUD });
    await call('/jira/rest/api/2/myself', { headers: DATA_CENTER });

    const calls = await (await call('/_calls?provider=jira')).json();
    assert.deepEqual(calls.map((/** @type {any} */ c) => c.auth), [
      { scheme: 'Basic', hash8: hash8(Buffer.from('stub@example.org:stub-jira-token').toString('base64')) },
      { scheme: 'Bearer', hash8: hash8('stub-jira-pat') },
    ]);
    assert.ok(!JSON.stringify(calls).includes('stub-jira-pat'));
  });
});

describe('issues and deliveries', () => {
  test('a new issue gets the next key and is first by updated', async () => {
    const response = await call('/_jira/issue', {
      method: 'POST', body: JSON.stringify({ summary: 'Burndown chart', description: 'Points per day.', labels: ['reporting'], assignee: 'Ada Lovelace' }),
    });

    assert.equal(response.status, 201);
    assert.equal((await response.json()).issue.key, 'ENG-4');
    const answer = await (await searchCall('3', { jql: 'project = ENG ORDER BY updated DESC', fields: FIELDS })).json();
    const first = answer.issues[0];
    assert.equal(first.key, 'ENG-4');
    assert.equal(first.fields.status.name, 'To Do');
    assert.equal(first.fields.assignee.displayName, 'Ada Lovelace');
    assert.deepEqual(first.fields.description, { type: 'doc', version: 1, content: [{ type: 'paragraph', content: [{ type: 'text', text: 'Points per day.' }] }] });
    assert.match(first.fields.updated, /^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}\+0000$/);
    assert.deepEqual(shapeOf(answer), shapeOf(fixture('jira', 'search-jql.json')));
  });

  test('an update changes the issue and its updated time', async () => {
    const before = (await (await searchCall('3', { jql: 'key = ENG-2', fields: ['updated'] })).json()).issues[0].fields.updated;

    const response = await call('/_jira/issue', { method: 'POST', body: JSON.stringify({ key: 'ENG-2', status: 'In Progress' }) });

    assert.equal(response.status, 200);
    const after = (await (await searchCall('3', { jql: 'key = ENG-2', fields: ['updated', 'status'] })).json()).issues[0].fields;
    assert.notEqual(after.updated, before);
    assert.equal(after.status.name, 'In Progress');
  });

  test('a delivery is signed as Jira signs it, with a webhook identifier, and the stub keeps no secret', async () => {
    const response = await call('/_jira/issue', {
      method: 'POST', body: JSON.stringify({ key: 'ENG-3', status: 'Done', deliver: { hookId: 'abcdefghijklmnopqrstuv', secret: 'jira-hook-secret' } }),
    });

    assert.equal((await response.json()).delivered.status, 202);
    const delivery = received[0];
    assert.equal(delivery?.path, '/api/hooks/s/abcdefghijklmnopqrstuv');
    assert.equal(delivery?.headers['x-hub-signature'], hubSignature('jira-hook-secret', delivery?.body ?? ''));
    assert.match(String(delivery?.headers['x-atlassian-webhook-identifier']), /^jira-delivery-\d+$/);
    const payload = JSON.parse(delivery?.body ?? '{}');
    assert.equal(payload.webhookEvent, 'jira:issue_updated');
    assert.equal(payload.issue.key, 'ENG-3');
    const state = JSON.stringify(await (await call('/_state/jira')).json());
    const log = JSON.stringify(await (await call('/_calls')).json());
    assert.ok(!state.includes('jira-hook-secret') && !log.includes('jira-hook-secret'));
  });

  test('repeat sends the same delivery again, for replay tests', async () => {
    const url = `http://127.0.0.1:${/** @type {import('node:net').AddressInfo} */ (receiver.address()).port}/hook`;
    await call('/_jira/issue', { method: 'POST', body: JSON.stringify({ summary: 'New', deliver: { url, secret: 's', repeat: 2 } }) });

    assert.equal(received.length, 2);
    assert.equal(received[0]?.body, received[1]?.body);
    assert.equal(received[0]?.headers['x-atlassian-webhook-identifier'], received[1]?.headers['x-atlassian-webhook-identifier']);
    assert.equal(JSON.parse(received[0]?.body ?? '{}').webhookEvent, 'jira:issue_created');
  });

  test('a delivery without a secret or a target is refused', async () => {
    const response = await call('/_jira/issue', { method: 'POST', body: JSON.stringify({ summary: 'x', deliver: { secret: 's' } }) });
    assert.equal(response.status, 400);
    assert.equal(received.length, 0);
  });
});
