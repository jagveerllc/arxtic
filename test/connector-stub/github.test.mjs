// Unit tests for the `github` provider (CONTRACTS C35, C41): node --test (no dependencies). The App's key is made
// here at run time, as the e2e harness makes it; nothing is committed.
import assert from 'node:assert/strict';
import { createSign, generateKeyPairSync } from 'node:crypto';
import http from 'node:http';
import { after, before, beforeEach, test } from 'node:test';
import { fixture } from './lib/fixtures.mjs';
import { shapeOf } from './lib/shape.mjs';
import { hmacSha256Hex } from './lib/signing.mjs';
import { APP, FINE_GRAINED_TOKEN } from './providers/github.mjs';
import { startStub } from './server.mjs';

const { privateKey } = generateKeyPairSync('rsa', { modulusLength: 2048 });
const PEM = privateKey.export({ type: 'pkcs1', format: 'pem' }).toString();
const other = generateKeyPairSync('rsa', { modulusLength: 2048 }).privateKey;

/** @type {import('node:http').Server} */
let server;
/** @type {import('node:http').Server} */
let receiver;
let base = '';
/** @type {{ path: string, headers: http.IncomingHttpHeaders, body: string }[]} */
const received = [];

before(async () => {
  process.env.GITHUB_APP_PRIVATE_KEY = PEM;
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
  await fetch(`${base}/_reset`, { method: 'POST', body: '{"provider":"github"}' });
});

/** @param {string} path @param {RequestInit} [init] */
const call = (path, init) => fetch(`${base}${path}`, { redirect: 'manual', ...init });
/** @param {string} path @param {unknown} body */
const control = (path, body) => call(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });

/** An App JWT as Arxtic signs it (C35.3), with `key` and these claims. */
function jwt(claims = {}, key = privateKey) {
  const now = Math.floor(Date.now() / 1000);
  const header = Buffer.from(JSON.stringify({ alg: 'RS256', typ: 'JWT' })).toString('base64url');
  const payload = Buffer.from(JSON.stringify({ iat: now - 60, exp: now + 540, iss: APP.id, ...claims })).toString('base64url');
  const signature = createSign('RSA-SHA256').update(`${header}.${payload}`).sign(key).toString('base64url');
  return `${header}.${payload}.${signature}`;
}

/** @param {string} token @param {object} [body] */
const mint = (token, body = { repositories: ['hello-world'], permissions: { contents: 'read', metadata: 'read' } }) =>
  call('/github/api/app/installations/42/access_tokens', {
    method: 'POST',
    headers: { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });

/** Installs the App through the browser's round trip; answers the setup redirect's parameters. */
async function install(state = 'the-state') {
  const res = await call(`/github/web/apps/${APP.slug}/installations/new?state=${state}`);
  assert.equal(res.status, 302);
  return new URL(/** @type {string} */ (res.headers.get('location'))).searchParams;
}

test('the install page sends the browser to the setup URL with a code, the installation and the state', async () => {
  const params = await install('s-1');
  assert.equal(params.get('installation_id'), '42');
  assert.equal(params.get('setup_action'), 'install');
  assert.equal(params.get('state'), 's-1');
  assert.match(params.get('code') ?? '', /^stub-github-code-\d+$/);
  assert.equal((await call('/github/web/apps/another-app/installations/new')).status, 404);
});

test('the code exchange needs the App client and a fresh code; the user token lists their installations', async () => {
  const code = (await install()).get('code');
  const exchange = (/** @type {Record<string, string>} */ fields) =>
    call('/github/web/login/oauth/access_token', { method: 'POST', headers: { Accept: 'application/json' }, body: new URLSearchParams(fields) });

  const wrong = await (await exchange({ client_id: APP.clientId, client_secret: 'nope', code: code ?? '' })).json();
  assert.equal(wrong.error, 'incorrect_client_credentials');
  const ok = await (await exchange({ client_id: APP.clientId, client_secret: APP.clientSecret, code: code ?? '' })).json();
  assert.deepEqual(shapeOf(ok), shapeOf(fixture('github', 'oauth-token.json')));
  const again = await (await exchange({ client_id: APP.clientId, client_secret: APP.clientSecret, code: code ?? '' })).json();
  assert.equal(again.error, 'bad_verification_code', 'a code works once');

  const listed = await call('/github/api/user/installations?per_page=100&page=1', { headers: { Authorization: `Bearer ${ok.access_token}` } });
  const body = await listed.json();
  assert.deepEqual(shapeOf(body), shapeOf(fixture('github', 'user-installations.json')));
  assert.deepEqual(body.installations.map((/** @type {any} */ i) => i.id), [42]);
  assert.equal((await call('/github/api/user/installations', { headers: { Authorization: 'Bearer ghu_unknown' } })).status, 401);
});

/** A user token for `login`, through the install page and the code exchange. */
async function userToken(login = 'octocat') {
  const state = await (await call('/_state/github')).json();
  state.nextInstall = { ...state.nextInstall, login };
  await call('/_state/github', { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(state) });
  const code = (await install()).get('code') ?? '';
  const res = await call('/github/web/login/oauth/access_token', {
    method: 'POST',
    headers: { Accept: 'application/json' },
    body: new URLSearchParams({ client_id: APP.clientId, client_secret: APP.clientSecret, code }),
  });
  return (await res.json()).access_token;
}

test('the user token reads its login, and the repositories of an installation it may read', async () => {
  const state = await (await call('/_state/github')).json();
  state.installations[0].repositories = ['octo-org/hello-world', 'octo-org/handbook'];
  state.users.mallory = [42];
  state.userRepositories = { mallory: ['octo-org/handbook'] };
  await call('/_state/github', { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(state) });

  const octocat = await userToken('octocat');
  const user = await (await call('/github/api/user', { headers: { Authorization: `Bearer ${octocat}` } })).json();
  assert.deepEqual(shapeOf(user), shapeOf(fixture('github', 'user.json')));
  assert.equal(user.login, 'octocat');
  const all = await (await call('/github/api/user/installations/42/repositories?per_page=100&page=1', { headers: { Authorization: `Bearer ${octocat}` } })).json();
  assert.deepEqual(shapeOf(all), shapeOf(fixture('github', 'installation-repositories.json')));
  assert.deepEqual(all.repositories.map((/** @type {any} */ r) => r.full_name), ['octo-org/hello-world', 'octo-org/handbook']);

  const mallory = await userToken('mallory');
  const some = await (await call('/github/api/user/installations/42/repositories', { headers: { Authorization: `Bearer ${mallory}` } })).json();
  assert.deepEqual(some.repositories.map((/** @type {any} */ r) => r.full_name), ['octo-org/handbook'], 'only what mallory may read');
  assert.equal(some.total_count, 1);

  assert.equal((await call('/github/api/user/installations/7/repositories', { headers: { Authorization: `Bearer ${mallory}` } })).status, 404);
  assert.equal((await call('/github/api/user', { headers: { Authorization: 'Bearer ghu_unknown' } })).status, 401);
  assert.equal((await call('/github/api/user/installations/42/repositories')).status, 401);
});

test("the App's user authorization comes back to the callback with a code and the state, and no installation", async () => {
  const res = await call(`/github/web/login/oauth/authorize?client_id=${APP.clientId}&state=s-2`);
  assert.equal(res.status, 302);
  const params = new URL(/** @type {string} */ (res.headers.get('location'))).searchParams;
  assert.equal(params.get('state'), 's-2');
  assert.match(params.get('code') ?? '', /^stub-github-code-\d+$/);
  assert.equal(params.get('installation_id'), null);
  assert.equal((await call('/github/web/login/oauth/authorize?client_id=another&state=s')).status, 404);
});

test('an installation token needs the App JWT, is narrowed to the repository, and is recorded for the tests', async () => {
  assert.equal((await mint(jwt({}, other))).status, 401, 'signed with another key');
  assert.equal((await mint(jwt({ iss: 999 }))).status, 401, 'another App');
  assert.equal((await mint(jwt({ exp: Math.floor(Date.now() / 1000) + 3600 }))).status, 401, 'over ten minutes');
  assert.equal((await mint('not.a.jwt')).status, 401);

  const res = await mint(jwt());
  assert.equal(res.status, 201);
  const token = await res.json();
  assert.deepEqual(shapeOf(token), shapeOf(fixture('github', 'installation-token.json')));
  assert.deepEqual(token.repositories.map((/** @type {any} */ r) => r.full_name), ['octo-org/hello-world']);
  const state = await (await call('/_state/github')).json();
  assert.deepEqual(state.lastTokenRequest, {
    installationId: 42,
    repositories: ['hello-world'],
    repositoryIds: null,
    permissions: { contents: 'read', metadata: 'read' },
  });

  const byId = await mint(jwt(), { repository_ids: [1296269], permissions: { contents: 'read', metadata: 'read' } });
  assert.equal(byId.status, 201);
  assert.deepEqual(
    (await byId.json()).repositories.map((/** @type {any} */ r) => [r.id, r.full_name]),
    [[1296269, 'octo-org/hello-world']],
  );
  assert.equal((await mint(jwt(), { repository_ids: [7] })).status, 422, 'an ID outside the installation');

  assert.equal((await mint(jwt(), { repositories: ['elsewhere'] })).status, 422, 'a repository outside the installation');
  assert.equal(
    (await call('/github/api/app/installations/7/access_tokens', { method: 'POST', headers: { Authorization: `Bearer ${jwt()}` }, body: '{}' })).status,
    404,
  );

  const repo = await call('/github/api/repos/octo-org/hello-world', { headers: { Authorization: `Bearer ${token.token}` } });
  assert.equal(repo.status, 200);
  assert.deepEqual(shapeOf(await repo.json()), shapeOf(fixture('github', 'repository.json')));
});

test("the App reads an installation's state with its JWT: suspended, active again, then gone", async () => {
  const get = (/** @type {string} */ token) => call('/github/api/app/installations/42', { headers: { Authorization: `Bearer ${token}` } });
  assert.equal((await get(jwt({}, other))).status, 401);
  const active = await (await get(jwt())).json();
  assert.deepEqual(shapeOf(active), shapeOf(fixture('github', 'installation.json')));
  assert.equal(active.suspended_at, null);

  await control('/_github/installation', { id: 42, action: 'suspend' });
  assert.equal(typeof (await (await get(jwt())).json()).suspended_at, 'string');
  await control('/_github/installation', { id: 42, action: 'unsuspend' });
  assert.equal((await (await get(jwt())).json()).suspended_at, null);
  await control('/_github/installation', { id: 42, action: 'deleted' });
  assert.equal((await get(jwt())).status, 404);
});

test('a private repository: 404 without access, 401 for an unknown token, readable with a fine-grained token', async () => {
  assert.equal((await call('/github/api/repos/octo-org/hello-world')).status, 404);
  assert.equal((await call('/github/api/repos/octo-org/hello-world', { headers: { Authorization: 'Bearer ghp_unknown' } })).status, 401);
  const auth = { headers: { Authorization: `Bearer ${FINE_GRAINED_TOKEN}` } };

  const sha = await call('/github/api/repos/octo-org/hello-world/commits/HEAD', { headers: { ...auth.headers, Accept: 'application/vnd.github.sha' } });
  assert.equal(sha.status, 200);
  assert.match(await sha.text(), /^[0-9a-f]{40}$/);

  const file = await (await call('/github/api/repos/octo-org/hello-world/contents/README.md', auth)).json();
  assert.deepEqual(shapeOf(file), shapeOf(fixture('github', 'contents-file.json')));
  assert.match(Buffer.from(file.content, 'base64').toString('utf8'), /^# Hello world/);
  const dir = await (await call('/github/api/repos/octo-org/hello-world/contents/docs', auth)).json();
  assert.deepEqual(shapeOf(dir), shapeOf(fixture('github', 'contents-directory.json')));

  const tree = await (await call('/github/api/repos/octo-org/hello-world/git/trees/HEAD?recursive=1', auth)).json();
  assert.deepEqual(shapeOf(tree), shapeOf(fixture('github', 'tree.json')));

  const releases = await call('/github/api/repos/octo-org/hello-world/releases?per_page=20', auth);
  assert.deepEqual(shapeOf(await releases.json()), shapeOf(fixture('github', 'releases.json')));
  const etag = releases.headers.get('etag') ?? '';
  assert.equal((await call('/github/api/repos/octo-org/hello-world/releases', { headers: { ...auth.headers, 'If-None-Match': etag } })).status, 304);
});

test('a push moves the head, changes the files and posts a signed delivery to the App hook', async () => {
  const auth = { headers: { Authorization: `Bearer ${FINE_GRAINED_TOKEN}`, Accept: 'application/vnd.github.sha' } };
  const before = await (await call('/github/api/repos/octo-org/hello-world/commits/main', auth)).text();

  const pushed = await control('/_github/push', {
    owner: 'octo-org', repo: 'hello-world', files: { 'README.md': '# Hello again\n' }, deliver: { app: true },
  });
  assert.equal(pushed.status, 201);
  const { sha, delivered } = await pushed.json();
  assert.equal(delivered.status, 202);
  assert.notEqual(sha, before);
  assert.equal(await (await call('/github/api/repos/octo-org/hello-world/commits/main', auth)).text(), sha);

  const [delivery] = received;
  assert.equal(delivery?.path, '/api/hooks/github');
  assert.equal(delivery?.headers['x-github-event'], 'push');
  assert.match(String(delivery?.headers['x-github-delivery']), /^[0-9a-f-]{36}$/);
  assert.equal(delivery?.headers['x-hub-signature-256'], `sha256=${hmacSha256Hex(APP.webhookSecret, delivery?.body ?? '')}`);
  const payload = JSON.parse(delivery?.body ?? '{}');
  assert.deepEqual(shapeOf(payload), shapeOf(fixture('github', 'push-event.json')));
  assert.equal(payload.ref, 'refs/heads/main');
  assert.equal(payload.installation.id, 42);
  assert.deepEqual(payload.commits[0].modified, ['README.md']);

  await control('/_github/push', { owner: 'octo-org', repo: 'hello-world', files: { 'docs/new.md': 'New.\n', 'docs/guide.md': null }, deliver: { app: true } });
  const next = JSON.parse(received[1]?.body ?? '{}');
  assert.deepEqual([next.commits[0].added, next.commits[0].removed, next.before], [['docs/new.md'], ['docs/guide.md'], sha]);
});

test('a push to a per-source hook is signed with the test\'s secret; a release and an installation event deliver too', async () => {
  await control('/_github/push', { owner: 'octo-org', repo: 'hello-world', deliver: { hookId: 'abc', secret: 'the-hook-secret' } });
  assert.equal(received[0]?.path, '/api/hooks/s/abc');
  assert.equal(received[0]?.headers['x-hub-signature-256'], `sha256=${hmacSha256Hex('the-hook-secret', received[0]?.body ?? '')}`);

  const release = await control('/_github/release', { owner: 'octo-org', repo: 'hello-world', tag: 'v1.1.0', deliver: { app: true } });
  assert.equal(release.status, 201);
  assert.equal(received[1]?.headers['x-github-event'], 'release');
  assert.deepEqual(shapeOf(JSON.parse(received[1]?.body ?? '{}')), shapeOf(fixture('github', 'release-event.json')));

  const removed = await control('/_github/installation', { id: 42, action: 'deleted', deliver: { app: true } });
  assert.equal(removed.status, 201);
  assert.equal(JSON.parse(received[2]?.body ?? '{}').action, 'deleted');
  assert.equal((await mint(jwt())).status, 404, 'the installation is gone');

  assert.equal((await control('/_github/push', { owner: 'octo-org', repo: 'hello-world', deliver: { hookId: 'abc' } })).status, 400);
});
