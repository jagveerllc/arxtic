// Unit tests for the `slack` provider (CONTRACTS C38.4): node --test (no dependencies).
import assert from 'node:assert/strict';
import http from 'node:http';
import { after, before, beforeEach, describe, test } from 'node:test';
import { fixture } from './lib/fixtures.mjs';
import { shapeOf } from './lib/shape.mjs';
import { slackSignature } from './lib/signing.mjs';
import { CLIENT_ID, CLIENT_SECRET, SCOPES, TOKEN } from './providers/slack.mjs';
import { startStub } from './server.mjs';

const REDIRECT = 'http://localhost:8080/api/connectors/slack/callback';
const CHANNEL = 'C0STUB0001';
const SECRET = 'stub-slack-signing-secret';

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
      const body = Buffer.concat(chunks).toString('utf8');
      received.push({ path: req.url ?? '', headers: req.headers, body });
      const payload = JSON.parse(body);
      if (payload.type === 'url_verification') {
        res.writeHead(200, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ challenge: payload.challenge }));
        return;
      }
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
/** @param {string} method @param {Record<string, string>} [query] @param {string} [token] */
const api = async (method, query = {}, token = TOKEN) =>
  (await call(`/slack/api/${method}?${new URLSearchParams(query)}`, { headers: { Authorization: `Bearer ${token}` } })).json();
/** @param {string} path @param {unknown} body */
const control = async (path, body) => call(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });

describe('Web API', () => {
  test("answers have the fixtures' shapes", async () => {
    assert.deepEqual(shapeOf(await api('auth.test')), shapeOf(fixture('slack', 'auth-test.json')));
    assert.deepEqual(shapeOf(await api('conversations.list', { types: 'public_channel,private_channel' })), shapeOf(fixture('slack', 'conversations-list.json')));
    assert.deepEqual(shapeOf(await api('users.info', { user: 'U0ADA00001' })), shapeOf(fixture('slack', 'users-info.json')));
    const history = await api('conversations.history', { channel: CHANNEL, limit: '1' });
    assert.deepEqual(Object.keys(history).sort(), Object.keys(fixture('slack', 'conversations-history.json')).sort());
    const thread = await api('conversations.replies', { channel: CHANNEL, ts: history.messages.length ? (await api('conversations.history', { channel: CHANNEL })).messages.find((/** @type {any} */ m) => m.reply_count)?.ts : '' });
    assert.deepEqual(Object.keys(thread).sort(), Object.keys(fixture('slack', 'conversations-replies.json')).sort());
    assert.equal(thread.messages.length, 3, 'the parent and its two replies');
  });

  test('refusals are 200 with ok:false, as Slack answers them', async () => {
    const wrong = await call('/slack/api/auth.test', { headers: { Authorization: 'Bearer xoxb-wrong' } });
    assert.equal(wrong.status, 200);
    assert.deepEqual(await wrong.json(), fixture('slack', 'error-invalid-auth.json'));
    assert.deepEqual(await api('conversations.history', { channel: 'C0NOPE0001' }), fixture('slack', 'error-channel-not-found.json'));
    assert.equal((await api('users.info', { user: 'U0NOBODY01' })).error, 'user_not_found');

    const state = await (await call('/_state/slack')).json();
    state.channels[0].is_member = false;
    await call('/_state/slack', { method: 'PUT', body: JSON.stringify(state) });
    assert.deepEqual(await api('conversations.history', { channel: CHANNEL }), fixture('slack', 'error-not-in-channel.json'));
  });

  test("history is newest first, within the last days (the fixtures' times follow the real clock), and pages", async () => {
    const now = Date.now() / 1000;
    const all = (await api('conversations.history', { channel: CHANNEL })).messages;
    assert.ok(all.length >= 6);
    assert.ok(Number(all[0].ts) < now - 3500 && Number(all[0].ts) > now - 3700, 'the newest is an hour old');
    assert.deepEqual(all.map((/** @type {any} */ m) => m.ts), [...all.map((/** @type {any} */ m) => m.ts)].sort().reverse());
    assert.ok(!all.some((/** @type {any} */ m) => m.thread_ts && m.thread_ts !== m.ts && m.subtype !== 'thread_broadcast'), 'replies stay in their threads');

    const first = await api('conversations.history', { channel: CHANNEL, limit: '2' });
    assert.equal(first.messages.length, 2);
    assert.equal(first.has_more, true);
    const second = await api('conversations.history', { channel: CHANNEL, limit: '2', cursor: first.response_metadata.next_cursor });
    assert.equal(second.messages[0].ts, all[2].ts);

    const recent = await api('conversations.history', { channel: CHANNEL, oldest: String(Number(all[1].ts)) });
    assert.deepEqual(recent.messages.map((/** @type {any} */ m) => m.ts), [all[0].ts]);
  });

  test('auth.revoke ends the bot token', async () => {
    const revoked = await call('/slack/api/auth.revoke', { method: 'POST', headers: { Authorization: `Bearer ${TOKEN}` } });
    assert.deepEqual(await revoked.json(), { ok: true, revoked: true });
    assert.equal((await api('auth.test')).error, 'token_revoked');
  });
});

describe('OAuth', () => {
  async function install() {
    const query = new URLSearchParams({ client_id: CLIENT_ID, scope: SCOPES, redirect_uri: REDIRECT, state: 's' });
    const response = await call(`/slack/oauth/v2/authorize?${query}`);
    assert.equal(response.status, 302);
    return new URL(response.headers.get('location') ?? '').searchParams.get('code') ?? '';
  }
  const basic = `Basic ${Buffer.from(`${CLIENT_ID}:${CLIENT_SECRET}`).toString('base64')}`;
  /** @param {Record<string, string>} fields @param {string} [authorization] */
  const access = (fields, authorization = basic) =>
    call('/slack/api/oauth.v2.access', {
      method: 'POST', headers: { Authorization: authorization, 'Content-Type': 'application/x-www-form-urlencoded' }, body: new URLSearchParams(fields),
    });

  test("installing gives a bot token shaped like Slack's answer, which opens the API", async () => {
    const code = await install();
    const tokens = await (await access({ grant_type: 'authorization_code', code, redirect_uri: REDIRECT })).json();
    assert.deepEqual(shapeOf(tokens), shapeOf(fixture('slack', 'oauth-v2-access.json')));
    assert.equal(tokens.token_type, 'bot');
    assert.equal(tokens.scope, SCOPES);
    assert.equal((await api('auth.test', {}, tokens.access_token)).team_id, 'T0STUB0001');

    const refreshed = await (await access({ grant_type: 'refresh_token', refresh_token: tokens.refresh_token })).json();
    assert.equal(refreshed.ok, true);
    assert.notEqual(refreshed.access_token, tokens.access_token);
  });

  test("refusals are Slack's: 200 with invalid_code, invalid_client_id or invalid_refresh_token", async () => {
    assert.deepEqual(await (await access({ grant_type: 'authorization_code', code: 'nope', redirect_uri: REDIRECT })).json(), { ok: false, error: 'invalid_code' });
    const code = await install();
    const wrongClient = await access({ grant_type: 'authorization_code', code, redirect_uri: REDIRECT }, `Basic ${Buffer.from(`${CLIENT_ID}:wrong`).toString('base64')}`);
    assert.equal(wrongClient.status, 200);
    assert.deepEqual(await wrongClient.json(), { ok: false, error: 'invalid_client_id' });
    assert.deepEqual(await (await access({ grant_type: 'refresh_token', refresh_token: 'nope' })).json(), { ok: false, error: 'invalid_refresh_token' });
  });

  test('authorize needs the bot scopes', async () => {
    const response = await call(`/slack/oauth/v2/authorize?${new URLSearchParams({ client_id: CLIENT_ID, redirect_uri: REDIRECT })}`);
    assert.equal(response.status, 400);
  });
});

describe('controls', () => {
  test('message adds a message now and delivers its event, signed as Slack signs', async () => {
    const before = Date.now() / 1000;
    const answer = await (await control('/_slack/message', { channel: CHANNEL, user: 'U0ADA00001', text: 'Ship it.', deliver: { secret: SECRET } })).json();

    assert.ok(Number(answer.ts) >= Math.floor(before));
    assert.equal(answer.delivered.status, 202);
    const delivery = received.at(-1);
    assert.equal(delivery?.path, '/api/hooks/slack');
    const timestamp = String(delivery?.headers['x-slack-request-timestamp']);
    assert.ok(Math.abs(Number(timestamp) - Date.now() / 1000) < 5, 'signed with the real time');
    assert.equal(delivery?.headers['x-slack-signature'], slackSignature(SECRET, timestamp, delivery?.body ?? ''));
    const event = JSON.parse(delivery?.body ?? '{}');
    const expected = fixture('slack', 'event-message.json');
    assert.deepEqual(Object.keys(event).sort(), Object.keys(expected).filter((k) => k !== 'event_context').sort());
    for (const key of Object.keys(expected.event)) assert.ok(key in event.event, `the event has ${key}`);
    assert.equal(event.type, 'event_callback');
    assert.equal(event.event.channel, CHANNEL);
    assert.equal(event.team_id, 'T0STUB0001');

    const history = await api('conversations.history', { channel: CHANNEL, limit: '1' });
    assert.equal(history.messages[0].ts, answer.ts);
  });

  test('a reply goes into its thread; event replays the last delivery, optionally with an old timestamp', async () => {
    const parent = (await api('conversations.history', { channel: CHANNEL })).messages.find((/** @type {any} */ m) => m.reply_count);
    const reply = await (await control('/_slack/message', { channel: CHANNEL, user: 'U0LIN00002', text: 'Done.', threadTs: parent.ts })).json();
    const thread = await api('conversations.replies', { channel: CHANNEL, ts: parent.ts });
    assert.equal(thread.messages.at(-1).ts, reply.ts);
    assert.equal(thread.messages[0].reply_count, 3);

    await control('/_slack/event', { deliver: { secret: SECRET } });
    await control('/_slack/event', { deliver: { secret: SECRET, timestamp: Math.floor(Date.now() / 1000) - 600 } });
    assert.equal(received.length, 2);
    assert.equal(received[0]?.body, received[1]?.body, 'the same event');
    assert.notEqual(received[0]?.headers['x-slack-request-timestamp'], received[1]?.headers['x-slack-request-timestamp']);
  });

  test('verify posts a signed url_verification and reports the answer', async () => {
    const answer = await (await control('/_slack/verify', { secret: SECRET })).json();
    assert.equal(answer.status, 200);
    assert.deepEqual(JSON.parse(answer.body), { challenge: answer.challenge });
    const delivery = received.at(-1);
    assert.equal(delivery?.headers['x-slack-signature'],
      slackSignature(SECRET, String(delivery?.headers['x-slack-request-timestamp']), delivery?.body ?? ''));
  });
});
