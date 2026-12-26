// Unit tests for the `google` provider (CONTRACTS C36.6, C41): node --test (no dependencies).
import assert from 'node:assert/strict';
import { randomBytes } from 'node:crypto';
import { after, before, beforeEach, describe, test } from 'node:test';
import { inflateRawSync } from 'node:zlib';
import { fixture } from './lib/fixtures.mjs';
import { s256 } from './lib/oauth.mjs';
import { shapeOf } from './lib/shape.mjs';
import { CLIENT_ID, CLIENT_SECRET, DOC, DOCX, docx, SHEET } from './providers/google.mjs';
import { startStub } from './server.mjs';

const REDIRECT = 'http://localhost:8080/api/connectors/google/callback';
const DRIVE = '/google/api/drive/v3';
const SHEETS = '/google/api/sheets/v4';
const FILE_FIELDS = 'id,name,mimeType,version,trashed,size';
const FILES = fixture('google', 'files.json').files.map((/** @type {{ id: string }} */ f) => f.id);

/** @type {import('node:http').Server} */
let server;
let base = '';
let token = '';

before(async () => {
  server = await startStub(0, '127.0.0.1');
  base = `http://127.0.0.1:${/** @type {import('node:net').AddressInfo} */ (server.address()).port}`;
});

after(async () => {
  await new Promise((resolve) => server.close(resolve));
});

beforeEach(async () => {
  await fetch(`${base}/_reset`, { method: 'POST', body: '{}' });
  token = (await signIn()).access_token;
});

/** @param {string} path @param {RequestInit} [init] */
const call = (path, init) => fetch(`${base}${path}`, { redirect: 'manual', ...init });
/** @param {string} path @param {Record<string, string>} [headers] */
const api = (path, headers = {}) => call(path, { headers: { Authorization: `Bearer ${token}`, ...headers } });
/** @param {string} path @param {unknown} body */
const control = (path, body) => call(path, { method: path.startsWith('/_state') ? 'PUT' : 'POST', body: JSON.stringify(body) });
/** @param {Record<string, string>} fields */
const tokenCall = (fields) =>
  call('/google/oauth/token', {
    method: 'POST',
    headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
    body: new URLSearchParams({ client_id: CLIENT_ID, client_secret: CLIENT_SECRET, ...fields }),
  });

/** Google's sign-in as Arxtic runs it: PKCE, offline access, consent and the picker. @param {string[]} files */
async function signIn(files = FILES) {
  const verifier = randomBytes(32).toString('base64url');
  const query = new URLSearchParams({
    response_type: 'code', client_id: CLIENT_ID, redirect_uri: REDIRECT, state: 'the-state',
    scope: 'https://www.googleapis.com/auth/drive.file', code_challenge: s256(verifier),
    code_challenge_method: 'S256', access_type: 'offline', prompt: 'consent', trigger_onepick: 'true', allow_multiple: 'true',
    stub_pick: files.join(','),
  });
  const authorize = await call(`/google/accounts/o/oauth2/v2/auth?${query}`);
  assert.equal(authorize.status, 302);
  assert.equal(new URL(/** @type {string} */ (authorize.headers.get('location'))).searchParams.get('picked_file_ids'), files.join(','));
  const back = new URL(/** @type {string} */ (authorize.headers.get('location'))).searchParams;
  const response = await tokenCall({ grant_type: 'authorization_code', code: back.get('code') ?? '', redirect_uri: REDIRECT, code_verifier: verifier });
  assert.equal(response.status, 200);
  return response.json();
}

/** The file names in a ZIP's central directory, and each stored entry's bytes. @param {Buffer} bytes */
function unzip(bytes) {
  const end = bytes.lastIndexOf(Buffer.from([0x50, 0x4b, 5, 6]));
  const count = bytes.readUInt16LE(end + 10);
  let at = bytes.readUInt32LE(end + 16);
  /** @type {Record<string, Buffer>} */
  const entries = {};
  for (let i = 0; i < count; i++) {
    const method = bytes.readUInt16LE(at + 10);
    const size = bytes.readUInt32LE(at + 20);
    const nameLength = bytes.readUInt16LE(at + 28);
    const local = bytes.readUInt32LE(at + 42);
    const name = bytes.subarray(at + 46, at + 46 + nameLength).toString('utf8');
    const start = local + 30 + bytes.readUInt16LE(local + 26) + bytes.readUInt16LE(local + 28);
    const data = bytes.subarray(start, start + size);
    entries[name] = method === 8 ? inflateRawSync(data) : data;
    at += 46 + nameLength + bytes.readUInt16LE(at + 30) + bytes.readUInt16LE(at + 32);
  }
  return entries;
}

describe('sign-in', () => {
  test('the token answer and the account have the fixtures\' shapes', async () => {
    const tokens = await signIn();
    assert.deepEqual(shapeOf(tokens), shapeOf(fixture('google', 'token.json')));

    assert.deepEqual(await (await api(`${DRIVE}/about?fields=user(displayName,permissionId)`)).json(), fixture('google', 'about.json'));
  });

  test('the picker offers the files of the types asked for, and the API knows only those picked', async () => {
    await call('/_reset', { method: 'POST', body: '{}' });
    const query = new URLSearchParams({
      client_id: CLIENT_ID, redirect_uri: REDIRECT, state: 's"1', code_challenge: s256('x'), code_challenge_method: 'S256',
      trigger_onepick: 'true', allow_multiple: 'true', mimetypes: `${DOC},${SHEET}`,
    });
    const page = await (await call(`/google/accounts/o/oauth2/v2/auth?${query}`)).text();
    assert.match(page, /Travel policy/);
    assert.doesNotMatch(page, /notes\.txt/);
    assert.match(page, /name="state" value="s&quot;1"/);

    const cancelled = await call(`/google/accounts/o/oauth2/v2/auth?${query}&stub_cancel=1`);
    assert.equal(new URL(cancelled.headers.get('location') ?? '').searchParams.get('error'), 'access_denied');

    token = (await signIn(['1docPolicy0123456789'])).access_token;
    assert.equal((await api(`${DRIVE}/files/1docPolicy0123456789`)).status, 200);
    assert.equal((await api(`${DRIVE}/files/1textNotes0123456789`)).status, 404);
    assert.equal((await api(`${SHEETS}/spreadsheets/1sheetPrices012345678`)).status, 404);
  });

  test('authorize needs the stub client and PKCE; a wrong secret is invalid_client', async () => {
    const response = await call(`/google/accounts/o/oauth2/v2/auth?${new URLSearchParams({ client_id: CLIENT_ID, redirect_uri: REDIRECT })}`);
    assert.equal(response.status, 400);
    const wrong = await call('/google/oauth/token', {
      method: 'POST', headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
      body: new URLSearchParams({ client_id: CLIENT_ID, client_secret: 'nope', grant_type: 'refresh_token', refresh_token: 'x' }),
    });
    assert.equal(wrong.status, 401);
  });

  test('a refresh answers a new access token; revoking the refresh token ends it', async () => {
    const tokens = await signIn();
    const refreshed = await (await tokenCall({ grant_type: 'refresh_token', refresh_token: tokens.refresh_token })).json();
    assert.ok(refreshed.access_token && refreshed.access_token !== tokens.access_token);

    const revoked = await call('/google/oauth/revoke', {
      method: 'POST', headers: { 'Content-Type': 'application/x-www-form-urlencoded' }, body: new URLSearchParams({ token: tokens.refresh_token }),
    });
    assert.equal(revoked.status, 200);
    const refused = await tokenCall({ grant_type: 'refresh_token', refresh_token: tokens.refresh_token });
    assert.equal(refused.status, 400);
    assert.deepEqual(await refused.json(), { error: 'invalid_grant' });
  });

  test('the API wants a live bearer token, and refuses one in Google\'s shape', async () => {
    const refused = await call(`${DRIVE}/files/1docPolicy0123456789`, { headers: { Authorization: 'Bearer nope' } });
    assert.equal(refused.status, 401);
    assert.deepEqual(shapeOf(await refused.json()), shapeOf(fixture('google', 'error-401.json')));
    assert.equal((await call(`${DRIVE}/files/1docPolicy0123456789`)).status, 401);
  });
});

describe('Drive', () => {
  test('files.get answers only the fields asked for, in the fixture\'s shape', async () => {
    const doc = await (await api(`${DRIVE}/files/1docPolicy0123456789?fields=${encodeURIComponent(FILE_FIELDS)}&supportsAllDrives=true`)).json();
    assert.deepEqual(shapeOf(doc), shapeOf(fixture('google', 'file.json')));
    assert.equal(doc.version, '7');
    assert.equal(doc.size, undefined, 'a Google Doc has no size');

    const text = await (await api(`${DRIVE}/files/1textNotes0123456789?fields=${encodeURIComponent(FILE_FIELDS)}`)).json();
    assert.equal(text.size, '33');
    assert.deepEqual(Object.keys(await (await api(`${DRIVE}/files/1textNotes0123456789`)).json()), ['kind', 'id', 'name', 'mimeType']);
  });

  test('an unknown or unshared file is Drive\'s 404, in the fixture\'s shape', async () => {
    await control('/_google/edit', { id: '1textNotes0123456789', access: 'none' });
    for (const id of ['1missing0123456789', '1textNotes0123456789']) {
      const response = await api(`${DRIVE}/files/${id}`);
      assert.equal(response.status, 404, id);
      assert.deepEqual(shapeOf(await response.json()), shapeOf(fixture('google', 'error-404.json')));
    }
  });

  test('alt=media answers a file\'s bytes, and a Range with 206; Google\'s own types refuse it', async () => {
    const full = await api(`${DRIVE}/files/1textNotes0123456789?alt=media`);
    assert.equal(full.status, 200);
    assert.match(full.headers.get('content-type') ?? '', /^text\/plain/);
    assert.equal(await full.text(), 'Standup moves to 9:30 on Mondays.');

    const part = await api(`${DRIVE}/files/1textNotes0123456789?alt=media`, { Range: 'bytes=0-6' });
    assert.equal(part.status, 206);
    assert.equal(part.headers.get('content-range'), 'bytes 0-6/33');
    assert.equal(await part.text(), 'Standup');

    const doc = await api(`${DRIVE}/files/1docPolicy0123456789?alt=media`);
    assert.equal(doc.status, 403);
    assert.equal((await doc.json()).error.errors[0].reason, 'fileNotDownloadable');
  });

  test('a Doc exports as Markdown, plain text and a Word file; noDownload refuses with 403', async () => {
    assert.match(await (await api(`${DRIVE}/files/1docPolicy0123456789/export?mimeType=text/markdown`)).text(), /^# Travel policy\n/);
    assert.match(await (await api(`${DRIVE}/files/1docPolicy0123456789/export?mimeType=text/plain`)).text(), /^Travel policy\n/);
    const word = await api(`${DRIVE}/files/1docPolicy0123456789/export?mimeType=${encodeURIComponent(DOCX)}`);
    assert.equal(word.headers.get('content-type'), DOCX);
    const entries = unzip(Buffer.from(await word.arrayBuffer()));
    assert.ok(entries['[Content_Types].xml']?.toString().includes('wordprocessingml.document.main+xml'));
    assert.match(entries['word/document.xml']?.toString() ?? '', /<w:pStyle w:val="Heading1"\/><\/w:pPr><w:r><w:t xml:space="preserve">Travel policy</);

    assert.equal((await api(`${DRIVE}/files/1slidesDeck012345678/export?mimeType=text/markdown`)).status, 400);
    await control('/_google/edit', { id: '1docPolicy0123456789', access: 'noDownload' });
    const refused = await api(`${DRIVE}/files/1docPolicy0123456789/export?mimeType=text/markdown`);
    assert.equal(refused.status, 403);
    assert.equal((await refused.json()).error.errors[0].reason, 'cannotDownloadFile');
  });

  test('a Word file holds its images; a docx in the state is answered as it is', () => {
    const png = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 1, 2, 3]).toString('base64');
    const entries = unzip(docx('# Title\n\nText', [png]));
    assert.deepEqual(entries['word/media/image1.png'], Buffer.from(png, 'base64'));
    assert.match(entries['word/_rels/document.xml.rels']?.toString() ?? '', /Id="rIdImage1".*Target="media\/image1.png"/);
    assert.match(entries['word/document.xml']?.toString() ?? '', /<a:blip r:embed="rIdImage1"\/>/);
  });

  test('/_google/edit bumps the version and the modified time', async () => {
    const edited = await (await control('/_google/edit', { id: '1docPolicy0123456789', content: '# Travel policy\n\nBook 21 days ahead.' })).json();
    assert.equal(edited.version, '8');
    assert.equal(edited.modifiedTime, '2026-01-01T00:00:01.000Z', 'the stub clock is deterministic');
    assert.match(await (await api(`${DRIVE}/files/1docPolicy0123456789/export?mimeType=text/markdown`)).text(), /21 days/);

    assert.equal((await control('/_google/edit', { id: 'nope' })).status, 404);
  });
});

describe('Sheets', () => {
  test('spreadsheets.get lists the sheets\' properties in the fixture\'s shape', async () => {
    const answer = await (await api(`${SHEETS}/spreadsheets/1sheetPrices012345678?fields=sheets.properties`)).json();
    assert.deepEqual(shapeOf(answer), shapeOf(fixture('google', 'spreadsheet.json')));
    assert.deepEqual(answer.sheets.map((/** @type {any} */ s) => s.properties.title), ['Prices', 'Plans, 2027']);
  });

  test('values.get reads an A1 range of a quoted sheet, in the fixture\'s shape', async () => {
    const range = encodeURIComponent("'Prices'!A1:C3");
    const answer = await (await api(`${SHEETS}/spreadsheets/1sheetPrices012345678/values/${range}?majorDimension=ROWS`)).json();
    assert.deepEqual(answer, fixture('google', 'values.json'));

    const other = await (await api(`${SHEETS}/spreadsheets/1sheetPrices012345678/values/${encodeURIComponent("'Plans, 2027'!B1:AY2001")}`)).json();
    assert.deepEqual(other.values, [['Price'], ['$12']]);
    assert.equal(other.range, "'Plans, 2027'!B1:B2");
    const empty = await (await api(`${SHEETS}/spreadsheets/1sheetPrices012345678/values/${encodeURIComponent('Prices!Z50:Z60')}`)).json();
    assert.equal(empty.values, undefined, 'Sheets leaves out the values of an empty range');
  });

  test('an unknown sheet is 400 INVALID_ARGUMENT, an unknown spreadsheet 404, in Sheets\' shape', async () => {
    const bad = await api(`${SHEETS}/spreadsheets/1sheetPrices012345678/values/${encodeURIComponent("'Missing'!A1:AY2001")}`);
    assert.equal(bad.status, 400);
    assert.deepEqual(shapeOf(await bad.json()), shapeOf(fixture('google', 'sheets-error-400.json')));
    assert.equal((await api(`${SHEETS}/spreadsheets/1missing0123456789`)).status, 404);
    assert.equal((await api(`${SHEETS}/spreadsheets/1docPolicy0123456789`)).status, 400);
  });

  test('a new sheet in the state is served; a Sheet exports its first sheet as CSV', async () => {
    await control('/_state/google', {
      picked: ['1sheetOther012345678', '1docPolicy0123456789'],
      files: [{ id: '1sheetOther012345678', name: 'Other', mimeType: SHEET, version: '1', sheets: [{ title: 'Data', rows: [['a', 'b,c'], ['1', '2']] }] }],
    });
    assert.equal(await (await api(`${DRIVE}/files/1sheetOther012345678/export?mimeType=text/csv`)).text(), 'a,"b,c"\r\n1,2');
    assert.equal((await api(`${DRIVE}/files/1docPolicy0123456789`)).status, 404, 'the state was replaced');
    assert.equal((await (await api(`${DRIVE}/about`)).json()).user.displayName, 'Ada Stub', 'the account falls back to the fixture');
  });
});

describe('failures and the call log', () => {
  test('/_fail injects a 429 with Retry-After, and /_calls never shows the token', async () => {
    await control('/_fail', { provider: 'google', path: `${DRIVE}/files/1docPolicy0123456789`, status: 429, times: 1, retryAfter: 30 });
    const limited = await api(`${DRIVE}/files/1docPolicy0123456789`);
    assert.equal(limited.status, 429);
    assert.equal(limited.headers.get('retry-after'), '30');
    assert.equal((await api(`${DRIVE}/files/1docPolicy0123456789`)).status, 200);

    const log = JSON.stringify(await (await call('/_calls?provider=google')).json());
    assert.ok(!log.includes(token), 'no token in the call log');
    assert.match(log, /"path":"\/google\/api\/drive\/v3\/files\/1docPolicy0123456789"/);
  });
});
