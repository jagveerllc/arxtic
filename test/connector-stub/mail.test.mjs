// Unit tests for the `mail` provider (CONTRACTS C40.6, C41): node --test (no dependencies). A local server stands in
// for Arxtic's inbound email route and records what the stub posts in each format.
import assert from 'node:assert/strict';
import http from 'node:http';
import { after, before, beforeEach, test } from 'node:test';
import { fixture } from './lib/fixtures.mjs';
import { shapeOf } from './lib/shape.mjs';
import { hmacSha256Hex } from './lib/signing.mjs';
import { startStub } from './server.mjs';

/** @type {import('node:http').Server} */
let server;
/** @type {import('node:http').Server} */
let receiver;
let base = '';
let hookBase = '';
/** @type {{ path: string, headers: http.IncomingHttpHeaders, body: Buffer }[]} */
const received = [];

before(async () => {
  receiver = http.createServer((req, res) => {
    const chunks = [];
    req.on('data', (c) => chunks.push(c));
    req.on('end', () => {
      received.push({ path: req.url ?? '', headers: req.headers, body: Buffer.concat(chunks) });
      res.writeHead(200);
      res.end();
    });
  });
  await new Promise((resolve) => receiver.listen(0, '127.0.0.1', () => resolve(undefined)));
  hookBase = `http://127.0.0.1:${/** @type {import('node:net').AddressInfo} */ (receiver.address()).port}`;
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

const ATTACHMENT = { name: 'notes.txt', type: 'text/plain', base64: Buffer.from('The board meets on Friday.').toString('base64') };

/** @param {object} input */
async function send(input) {
  const response = await fetch(`${base}/_mail/send`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ to: 'abcdefghijklmnopqrst@in.example.org', from: 'ada@example.org', fromName: 'Ada Lovelace',
      subject: 'Quarterly numbers', text: 'Revenue grew 12% this quarter.', ...input }),
  });
  return { status: response.status, json: await response.json() };
}

test('postmark: the inbound JSON in the fixture shape, with Basic auth', async () => {
  const { status, json } = await send({ format: 'postmark', cc: 'grace@example.org', html: '<p>Revenue</p>',
    attachments: [ATTACHMENT], deliver: { secret: 'postmark-secret-0123456789' } });
  assert.equal(status, 201);
  assert.deepEqual(json.delivered, { url: `${hookBase}/api/hooks/email`, status: 200 });
  const [delivery] = received;
  assert.equal(delivery?.path, '/api/hooks/email');
  assert.equal(delivery?.headers.authorization, `Basic ${Buffer.from('postmark:postmark-secret-0123456789').toString('base64')}`);
  const body = JSON.parse(delivery?.body.toString('utf8') ?? '{}');
  assert.deepEqual(shapeOf(body), shapeOf(fixture('mail', 'postmark-inbound.json')));
  assert.equal(body.OriginalRecipient, 'abcdefghijklmnopqrst@in.example.org');
  assert.equal(body.Headers.find((/** @type {any} */ h) => h.Name === 'Message-ID').Value, `<${json.messageId}>`);
  assert.equal(Buffer.from(body.Attachments[0].Content, 'base64').toString(), 'The board meets on Friday.');
  assert.equal(body.Attachments[0].ContentLength, 26);
});

test('postmark: extra headers replace the defaults (a spam verdict)', async () => {
  await send({ format: 'postmark', headers: { 'X-Spam-Status': 'Yes, score=9.1' }, deliver: { secret: 's' } });
  const body = JSON.parse(received[0]?.body.toString('utf8') ?? '{}');
  assert.deepEqual(body.Headers.filter((/** @type {any} */ h) => h.Name === 'X-Spam-Status'), [{ Name: 'X-Spam-Status', Value: 'Yes, score=9.1' }]);
});

test('mailgun: urlencoded fields in the fixture shape, signed over timestamp and token with a fresh time', async () => {
  const before = Math.floor(Date.now() / 1000);
  const { status } = await send({ format: 'mailgun', deliver: { signingKey: 'mailgun-key' } });
  assert.equal(status, 201);
  const delivery = received[0];
  assert.equal(delivery?.headers['content-type'], 'application/x-www-form-urlencoded');
  const fields = Object.fromEntries(new URLSearchParams(delivery?.body.toString('utf8')));
  assert.deepEqual(Object.keys(fields).sort(), Object.keys(fixture('mail', 'mailgun-forward.json')).sort());
  assert.equal(fields.signature, hmacSha256Hex('mailgun-key', fields.timestamp + fields.token));
  assert.ok(Math.abs(Number(fields.timestamp) - before) <= 5, 'the real time, which Arxtic checks');
  assert.match(fields.token ?? '', /^[0-9a-f]{50}$/);
  const headers = JSON.parse(fields['message-headers'] ?? '[]');
  assert.deepEqual(headers.find((/** @type {string[]} */ h) => h[0] === 'Message-Id'), ['Message-Id', '<mail-1@connector-stub>']);
  assert.equal(fields['attachment-count'], '0');

  await send({ format: 'mailgun', deliver: { signingKey: 'mailgun-key' } });
  const again = Object.fromEntries(new URLSearchParams(received[1]?.body.toString('utf8')));
  assert.notEqual(again.token, fields.token, 'a token is never used twice');
});

test('mailgun: a given timestamp and token are used as they are (a replay, a stale delivery)', async () => {
  await send({ format: 'mailgun', deliver: { signingKey: 'k', timestamp: '1700000000', token: 'fixed-token' } });
  const fields = Object.fromEntries(new URLSearchParams(received[0]?.body.toString('utf8')));
  assert.equal(fields.timestamp, '1700000000');
  assert.equal(fields.token, 'fixed-token');
  assert.equal(fields.signature, hmacSha256Hex('k', '1700000000fixed-token'));
});

test('mailgun: multipart with attachment-1 when there are attachments', async () => {
  await send({ format: 'mailgun', attachments: [ATTACHMENT], deliver: { signingKey: 'k' } });
  const delivery = received[0];
  assert.match(String(delivery?.headers['content-type']), /^multipart\/form-data; boundary=/);
  const text = delivery?.body.toString('utf8') ?? '';
  assert.match(text, /Content-Disposition: form-data; name="attachment-1"; filename="notes.txt"\r\nContent-Type: text\/plain\r\n\r\nThe board meets on Friday\./);
  assert.match(text, /name="attachment-count"\r\n\r\n1\r\n/);
  assert.match(text, /name="signature"\r\n\r\n[0-9a-f]{64}\r\n/);
});

test('mime: the raw message, with a bearer secret, encoded words and attachments', async () => {
  const { json } = await send({ format: 'mime', fromName: 'Zoë', subject: 'Prévisions', html: '<p>hi</p>', attachments: [ATTACHMENT],
    messageId: 'given@example.org', deliver: { secret: 'mime-secret' } });
  const delivery = received[0];
  assert.equal(json.messageId, 'given@example.org');
  assert.equal(delivery?.headers['content-type'], 'message/rfc822');
  assert.equal(delivery?.headers.authorization, 'Bearer mime-secret');
  const raw = delivery?.body.toString('utf8') ?? '';
  assert.match(raw, /^From: =\?UTF-8\?B\?Wm\/Dqw==\?= <ada@example\.org>\r\n/);
  assert.match(raw, /\r\nSubject: =\?UTF-8\?B\?UHLDqXZpc2lvbnM=\?=\r\n/);
  assert.match(raw, /\r\nMessage-ID: <given@example\.org>\r\n/);
  assert.match(raw, /Content-Type: multipart\/mixed; boundary="mixed-boundary-1"/);
  assert.match(raw, /Content-Type: multipart\/alternative; boundary="alt-boundary-1"/);
  assert.match(raw, /Content-Disposition: attachment; filename="notes.txt"\r\n\r\nVGhlIGJvYXJkIG1lZXRzIG9uIEZyaWRheS4=\r\n/);
});

test('deliveries go to deliver.url when given, and their IDs are deterministic', async () => {
  await send({ format: 'mime', deliver: { secret: 's', url: `${hookBase}/elsewhere` } });
  assert.equal(received[0]?.path, '/elsewhere');
  const { json } = await send({ format: 'mime', deliver: { secret: 's' } });
  assert.equal(json.messageId, 'mail-2@connector-stub');
});

test('refusals: unknown or ses format, missing secret or key, bad attachments', async () => {
  assert.equal((await send({ format: 'ses', deliver: { secret: 's' } })).status, 400);
  assert.equal((await send({ format: 'smtp', deliver: { secret: 's' } })).status, 400);
  assert.equal((await send({ format: 'mime', deliver: {} })).status, 400);
  assert.equal((await send({ format: 'mailgun', deliver: { secret: 's' } })).status, 400);
  assert.equal((await send({ format: 'mime', attachments: [{ name: 'x' }], deliver: { secret: 's' } })).status, 400);
  assert.equal((await send({ format: 'mime', to: undefined, deliver: { secret: 's' } })).status, 400);
  assert.equal(received.length, 0);
});
