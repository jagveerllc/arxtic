// @ts-check
// The `github` provider (CONTRACTS C35, C41): GitHub's REST API, the GitHub App's install page and token exchange,
// and webhook deliveries, in the shapes of fixtures/github/.
//
//   GET  /github/web/apps/<slug>/installations/new?state=   the install page: redirects at once to the App's setup URL
//                                                           (state.app.setupUrl) with a code, the installation and
//                                                           setup_action, as GitHub does with "Request user
//                                                           authorization (OAuth) during installation" on
//   GET  /github/web/login/oauth/authorize?client_id&state  the App's user authorization: redirects at once to the App's
//                                                           callback (state.app.setupUrl) with a code and the state, and
//                                                           no installation
//   POST /github/web/login/oauth/access_token               the App's client ID and secret, and a code: a user token
//   GET  /github/api/user                                   the user token's login
//   GET  /github/api/user/installations                     the user token's installations
//   GET  /github/api/user/installations/<id>/repositories   the installation's repositories the user may read
//                                                           (state.userRepositories[login], else all of them)
//   GET  /github/api/app/installations/<id>                 with the App's JWT: the installation (suspended_at set while
//                                                           suspended), or 404 once deleted
//   POST /github/api/app/installations/<id>/access_tokens   with the App's JWT (RS256, checked against
//                                                           GITHUB_APP_PRIVATE_KEY): a token for the repositories asked
//                                                           for (by name, or by ID with repository_ids); state.lastTokenRequest
//                                                           keeps what was asked for
//   GET  /github/api/repos/<owner>/<repo>[...]              the repository, its head SHA, contents, tree, commits
//                                                           and releases; a private one needs a token that may read it
//   POST /_github/push {owner, repo, branch?, files?, deliver?}
//                                                           new files (a path's text, or null to delete it) and a new
//                                                           head SHA; with deliver, a signed push delivery
//   POST /_github/release {owner, repo, tag, name?, body?, action?, deliver?}
//   POST /_github/installation {id, action, deliver?}       an installation event (deleted, suspend, unsuspend)
//
// `deliver` is {app: true} for the App's webhook (/api/hooks/github, signed with state.app.webhookSecret), or
// {hookId, secret} (or {url, secret}) for a per-source hook in GitHub mode. A fine-grained token is state.tokens
// (`token` → the repositories it reads).
import { createPrivateKey, createPublicKey, verify } from 'node:crypto';
import { fixture } from '../lib/fixtures.mjs';
import { hubSignature } from '../lib/signing.mjs';

export const APP = {
  id: 1001,
  slug: 'arxtic-e2e',
  clientId: 'stub-github-app-client',
  clientSecret: 'stub-github-app-secret',
  webhookSecret: 'stub-github-webhook-secret',
};
export const FINE_GRAINED_TOKEN = 'github_pat_stub_fine_grained';

/** The JWT's verifying key, from the PEM the e2e harness made; null without one. */
function appPublicKey() {
  const pem = process.env.GITHUB_APP_PRIVATE_KEY;
  if (!pem) return null;
  try {
    return createPublicKey(createPrivateKey(pem.replace(/\\n/g, '\n')));
  } catch {
    return null;
  }
}

const readme = Buffer.from(fixture('github', 'contents-file.json').content.replace(/\n/g, ''), 'base64').toString('utf8');

function initialState() {
  const repository = fixture('github', 'repository.json');
  return {
    app: { ...APP, setupUrl: 'http://localhost:8080/api/connectors/github/setup' },
    /** How the next install page answers: which installation, and `install` or `request` (an approval pending). */
    nextInstall: { installationId: 42, setupAction: 'install', login: 'octocat' },
    installations: fixture('github', 'user-installations.json').installations.map(
      (/** @type {any} */ i) => ({ ...i, repositories: ['octo-org/hello-world'] }),
    ),
    /** Logins and the installations they can see. */
    users: { octocat: [42] },
    /** Logins and the repositories they may read (`owner/repo`); a login not listed reads every repository it sees. */
    userRepositories: {},
    tokens: { [FINE_GRAINED_TOKEN]: ['octo-org/hello-world'] },
    repos: {
      'octo-org/hello-world': {
        repository,
        branches: { main: '0d1a26e67d8f5eaf1f6ba5c57fc3c7d91ac0fd1c' },
        files: { 'README.md': readme, 'docs/guide.md': 'The guide.\n' },
        releases: fixture('github', 'releases.json'),
        releasesVersion: 1,
      },
    },
    lastTokenRequest: null,
    /** Codes and user tokens the stub handed out, by value. */
    codes: {},
    userTokens: {},
    issued: {},
  };
}

/** @param {any} value */
const json = (value) => JSON.stringify(value);

/**
 * The verified JWT's claims, or null (C35.3: RS256, `iss` the App ID, at most 10 minutes, not expired).
 * @param {string | undefined} token
 */
function verifyJwt(token) {
  const key = appPublicKey();
  if (!key || !token) return null;
  const parts = token.split('.');
  if (parts.length !== 3) return null;
  const [header, payload, signature] = /** @type {[string, string, string]} */ (parts);
  try {
    const head = JSON.parse(Buffer.from(header, 'base64url').toString('utf8'));
    if (head.alg !== 'RS256') return null;
    if (!verify('RSA-SHA256', Buffer.from(`${header}.${payload}`), key, Buffer.from(signature, 'base64url'))) return null;
    const claims = JSON.parse(Buffer.from(payload, 'base64url').toString('utf8'));
    const now = Math.floor(Date.now() / 1000);
    if (String(claims.iss) !== String(APP.id) || claims.exp <= now || claims.exp - claims.iat > 600 || claims.iat > now + 60) return null;
    return claims;
  } catch {
    return null;
  }
}

/** @param {import('../server.mjs').Context} ctx @param {string} fullName */
function mayRead(ctx, fullName) {
  const repo = ctx.state.repos[fullName.toLowerCase()];
  if (!repo) return false;
  const token = ctx.auth?.scheme.toLowerCase() === 'bearer' || ctx.auth?.scheme.toLowerCase() === 'token' ? ctx.auth.credentials : null;
  if (token) {
    const issued = ctx.state.issued[token];
    if (issued) return issued.expiresAt > Date.now() && issued.repositories.includes(fullName.toLowerCase());
    const pat = ctx.state.tokens[token];
    if (pat) return pat.map((/** @type {string} */ r) => r.toLowerCase()).includes(fullName.toLowerCase());
    return false;
  }
  return !repo.repository.private;
}

/** A token the stub doesn't know: GitHub's 401. @param {import('../server.mjs').Context} ctx */
function badToken(ctx) {
  const token = ctx.auth?.credentials;
  return Boolean(token) && !ctx.state.issued[token] && !ctx.state.tokens[token] && !ctx.state.userTokens[token];
}

/** @param {string} text */
const base64Lines = (text) => (Buffer.from(text, 'utf8').toString('base64').match(/.{1,60}/g) ?? ['']).join('\n') + '\n';

/**
 * @param {import('../server.mjs').Context} ctx @param {string} owner @param {string} name @param {any} repo
 * @param {string} rest the path after /repos/<owner>/<repo>
 */
function repoRoute(ctx, owner, name, repo, rest) {
  const fullName = `${owner}/${name}`;
  const ref = ctx.query.get('ref') ?? repo.repository.default_branch;
  const head = repo.branches[ref] ?? null;
  if (rest === '' || rest === '/') return ctx.send(200, repo.repository);

  const commit = /^\/commits\/(.+)$/.exec(rest);
  if (commit && ctx.method === 'GET') {
    const branch = decodeURIComponent(/** @type {string} */ (commit[1]));
    const sha = repo.branches[branch === 'HEAD' ? repo.repository.default_branch : branch];
    if (!sha) return ctx.send(422, { message: `No commit found for SHA: ${branch}` });
    if (String(ctx.req.headers.accept ?? '').includes('application/vnd.github.sha')) return ctx.text(200, sha, 'application/vnd.github.sha');
    return ctx.send(200, { sha, commit: { message: 'Update', author: { name: 'octocat', date: '2026-01-01T00:00:00Z' } } });
  }
  if (rest === '/commits') {
    const sha = repo.branches[ctx.query.get('sha') ?? repo.repository.default_branch];
    return ctx.send(200, sha ? [{ sha, commit: { message: 'Update', author: { name: 'octocat', date: '2026-01-01T00:00:00Z' } } }] : []);
  }

  const contents = /^\/contents\/(.+)$/.exec(rest);
  if (contents) {
    if (!head) return ctx.send(404, { message: 'No commit found for the ref' });
    const path = decodeURIComponent(/** @type {string} */ (contents[1]));
    const file = repo.files[path];
    if (typeof file === 'string') {
      return ctx.send(200, {
        ...fixture('github', 'contents-file.json'),
        name: path.split('/').at(-1),
        path,
        size: Buffer.byteLength(file),
        content: base64Lines(file),
      });
    }
    const entries = Object.keys(repo.files).filter((p) => p.startsWith(`${path}/`));
    if (entries.length === 0) return ctx.send(404, { message: 'Not Found' });
    const template = fixture('github', 'contents-directory.json')[0];
    return ctx.send(200, entries.map((p) => ({ ...template, name: p.split('/').at(-1), path: p, size: Buffer.byteLength(repo.files[p]) })));
  }

  if (/^\/git\/trees\//.test(rest)) {
    const template = fixture('github', 'tree.json');
    return ctx.send(200, {
      ...template,
      sha: head,
      tree: Object.entries(repo.files).map(([path, text]) => ({
        ...template.tree[0],
        path,
        size: Buffer.byteLength(/** @type {string} */ (text)),
        sha: Buffer.from(`${fullName}:${path}`).toString('hex').slice(0, 40).padEnd(40, '0'),
      })),
    });
  }

  if (rest === '/releases') {
    const etag = `"releases-${repo.releasesVersion}"`;
    if (ctx.req.headers['if-none-match'] === etag) return ctx.send(304, undefined, { ETag: etag });
    const perPage = Number(ctx.query.get('per_page') ?? 30);
    return ctx.send(200, repo.releases.slice(0, perPage), { ETag: etag });
  }
  return false;
}

/** @type {import('../server.mjs').Provider} */
export default {
  name: 'github',

  initialState,

  async handle(ctx) {
    const { state } = ctx;

    // ---- The web side: the install page and the token exchange ----
    const install = /^\/web\/apps\/([a-z0-9-]+)\/installations\/new$/.exec(ctx.path);
    if (install && ctx.method === 'GET') {
      if (install[1] !== state.app.slug) return ctx.send(404, { message: 'Not Found' });
      const next = state.nextInstall;
      const code = ctx.clock.nextId('stub-github-code-');
      state.codes[code] = { login: next.login };
      const target = new URL(state.app.setupUrl);
      target.searchParams.set('code', code);
      target.searchParams.set('installation_id', String(next.installationId));
      target.searchParams.set('setup_action', next.setupAction);
      const st = ctx.query.get('state');
      if (st) target.searchParams.set('state', st);
      return ctx.redirect(target.toString());
    }
    if (ctx.path === '/web/login/oauth/authorize' && ctx.method === 'GET') {
      if (ctx.query.get('client_id') !== state.app.clientId) return ctx.send(404, { message: 'Not Found' });
      const code = ctx.clock.nextId('stub-github-code-');
      state.codes[code] = { login: state.nextInstall.login };
      const target = new URL(state.app.setupUrl);
      target.searchParams.set('code', code);
      const st = ctx.query.get('state');
      if (st) target.searchParams.set('state', st);
      return ctx.redirect(target.toString());
    }
    if (ctx.path === '/web/login/oauth/access_token' && ctx.method === 'POST') {
      const fields = ctx.fields();
      if (fields.client_id !== state.app.clientId || fields.client_secret !== state.app.clientSecret)
        return ctx.send(200, { error: 'incorrect_client_credentials', error_description: 'The client_id and/or client_secret passed are incorrect.' });
      const grant = state.codes[fields.code];
      if (!grant) return ctx.send(200, { error: 'bad_verification_code', error_description: 'The code passed is incorrect or expired.' });
      delete state.codes[fields.code];
      const token = ctx.clock.nextId('ghu_stub_');
      state.userTokens[token] = grant.login;
      return ctx.send(200, { ...fixture('github', 'oauth-token.json'), access_token: token });
    }
    if (!ctx.path.startsWith('/api/')) return false;
    const api = ctx.path.slice('/api'.length);

    // ---- The App ----
    if (api === '/user' && ctx.method === 'GET') {
      const login = ctx.auth ? state.userTokens[ctx.auth.credentials] : undefined;
      if (!login) return ctx.send(401, { message: 'Bad credentials' });
      return ctx.send(200, { ...fixture('github', 'user.json'), login });
    }
    /** A repository's ID: its own, else one made from its name, the same every time. */
    const repoId = (/** @type {string} */ name) => {
      const own = state.repos[name.toLowerCase()]?.repository.id;
      if (own) return own;
      let hash = 0;
      for (const c of name.toLowerCase()) hash = (hash * 31 + c.charCodeAt(0)) % 1_000_000;
      return 2_000_000 + hash;
    };
    const listed = /^\/user\/installations\/(\d+)\/repositories$/.exec(api);
    if (listed && ctx.method === 'GET') {
      const login = ctx.auth ? state.userTokens[ctx.auth.credentials] : undefined;
      if (!login) return ctx.send(401, { message: 'Bad credentials' });
      const installation = state.installations.find((/** @type {any} */ i) => i.id === Number(listed[1]));
      if (!installation || !(state.users[login] ?? []).includes(installation.id)) return ctx.send(404, { message: 'Not Found' });
      const readable = /** @type {string[] | undefined} */ (state.userRepositories[login])?.map((r) => r.toLowerCase());
      const names = installation.repositories.filter((/** @type {string} */ r) => !readable || readable.includes(r.toLowerCase()));
      const perPage = Number(ctx.query.get('per_page') ?? 30);
      const page = Number(ctx.query.get('page') ?? 1);
      const template = fixture('github', 'installation-repositories.json');
      return ctx.send(200, {
        total_count: names.length,
        repository_selection: installation.repository_selection,
        repositories: names.slice((page - 1) * perPage, page * perPage).map((/** @type {string} */ name) =>
          state.repos[name.toLowerCase()]?.repository ?? { ...template.repositories[0], id: repoId(name), name: name.split('/')[1], full_name: name }),
      });
    }
    if (api === '/user/installations' && ctx.method === 'GET') {
      const login = ctx.auth ? state.userTokens[ctx.auth.credentials] : undefined;
      if (!login) return ctx.send(401, { message: 'Bad credentials' });
      const visible = state.installations.filter((/** @type {any} */ i) => (state.users[login] ?? []).includes(i.id));
      const perPage = Number(ctx.query.get('per_page') ?? 30);
      const page = Number(ctx.query.get('page') ?? 1);
      const installations = visible.slice((page - 1) * perPage, page * perPage).map(({ repositories: _repositories, ...rest }) => rest);
      return ctx.send(200, { total_count: visible.length, installations });
    }
    const appInstallation = /^\/app\/installations\/(\d+)$/.exec(api);
    if (appInstallation && ctx.method === 'GET') {
      if (!verifyJwt(ctx.auth?.credentials)) return ctx.send(401, { message: 'A JSON web token could not be decoded' });
      const installation = state.installations.find((/** @type {any} */ i) => i.id === Number(appInstallation[1]));
      if (!installation) return ctx.send(404, { message: 'Not Found' });
      const { repositories: _repositories, ...shown } = installation;
      return ctx.send(200, { ...fixture('github', 'installation.json'), ...shown, suspended_at: installation.suspended_at ?? null });
    }
    const tokens = /^\/app\/installations\/(\d+)\/access_tokens$/.exec(api);
    if (tokens && ctx.method === 'POST') {
      if (!verifyJwt(ctx.auth?.credentials)) return ctx.send(401, { message: 'A JSON web token could not be decoded' });
      const installation = state.installations.find((/** @type {any} */ i) => i.id === Number(tokens[1]));
      const asked = ctx.json() ?? {};
      state.lastTokenRequest = {
        installationId: Number(tokens[1]),
        repositories: asked.repositories ?? null,
        repositoryIds: asked.repository_ids ?? null,
        permissions: asked.permissions ?? null,
      };
      if (!installation) return ctx.send(404, { message: 'Not Found' });
      if (installation.suspended_at) return ctx.send(403, { message: 'This installation has been suspended' });
      const owner = installation.account.login.toLowerCase();
      const covered = installation.repositories.map((/** @type {string} */ x) => x.toLowerCase());
      const byId = Array.isArray(asked.repository_ids)
        ? asked.repository_ids.map((/** @type {number} */ id) => covered.find((/** @type {string} */ r) => repoId(r) === id) ?? null)
        : null;
      const names = Array.isArray(asked.repositories) ? asked.repositories : installation.repositories.map((/** @type {string} */ r) => r.split('/')[1]);
      const repositories = byId ?? names.map((/** @type {string} */ n) => `${owner}/${String(n).toLowerCase()}`);
      if (repositories.some((/** @type {string | null} */ r) => r === null || !covered.includes(r)))
        return ctx.send(422, { message: 'There is at least one repository that does not exist or is not accessible to the parent installation.' });
      const token = ctx.clock.nextId('ghs_stub_');
      const expiresAt = Date.now() + 3600_000;
      state.issued[token] = { installationId: installation.id, repositories, expiresAt };
      const template = fixture('github', 'installation-token.json');
      return ctx.send(201, {
        ...template,
        token,
        expires_at: new Date(expiresAt).toISOString().replace(/\.\d{3}Z$/, 'Z'),
        permissions: asked.permissions ?? template.permissions,
        repositories: repositories.map((/** @type {string} */ r) => ({
          ...template.repositories[0],
          id: repoId(r),
          name: r.split('/')[1],
          full_name: state.repos[r]?.repository.full_name ?? r,
        })),
      });
    }

    // ---- Repositories ----
    const repoMatch = /^\/repos\/([^/]+)\/([^/]+)(\/.*)?$/.exec(api);
    if (repoMatch && ctx.method === 'GET') {
      if (badToken(ctx)) return ctx.send(401, { message: 'Bad credentials' });
      const [, owner, name, rest = ''] = repoMatch;
      const fullName = `${decodeURIComponent(/** @type {string} */ (owner))}/${decodeURIComponent(/** @type {string} */ (name))}`;
      const repo = state.repos[fullName.toLowerCase()];
      if (!repo || !mayRead(ctx, fullName)) return ctx.send(404, { message: 'Not Found' });
      return repoRoute(ctx, fullName.split('/')[0], fullName.split('/')[1], repo, rest);
    }
    return false;
  },

  async control(ctx) {
    const { state } = ctx;
    const route = `${ctx.method} ${ctx.path}`;
    const body = ctx.json() ?? {};

    /** Posts a delivery as GitHub would. @param {string} event @param {any} payload @param {any} deliver */
    async function send(event, payload, deliver) {
      if (!deliver) return null;
      const text = json(payload);
      const secret = deliver.app ? state.app.webhookSecret : deliver.secret;
      if (typeof secret !== 'string' || (!deliver.app && !deliver.url && !deliver.hookId)) return 'invalid';
      const delivery = deliver.delivery ?? `00000000-0000-4000-8000-${String(ctx.clock.nextId('d')).slice(1).padStart(12, '0')}`;
      return ctx.deliver({
        url: deliver.url,
        path: deliver.app ? '/api/hooks/github' : `/api/hooks/s/${deliver.hookId}`,
        headers: {
          'Content-Type': 'application/json',
          'User-Agent': 'GitHub-Hookshot/stub',
          'X-GitHub-Event': event,
          'X-GitHub-Delivery': delivery,
          'X-Hub-Signature-256': hubSignature(secret, text),
          ...(deliver.app ? { 'X-GitHub-Hook-Installation-Target-Type': 'integration' } : {}),
        },
        body: text,
      });
    }

    /** @param {string} owner @param {string} repo */
    const repoOf = (owner, repo) => state.repos[`${owner}/${repo}`.toLowerCase()];
    const installationOf = (/** @type {string} */ fullName) =>
      state.installations.find((/** @type {any} */ i) => i.repositories.map((/** @type {string} */ r) => r.toLowerCase()).includes(fullName.toLowerCase()));

    if (route === 'POST /push') {
      const repo = repoOf(body.owner, body.repo);
      if (!repo) return ctx.send(404, { error: `No repository ${body.owner}/${body.repo}.` });
      const branch = body.branch ?? repo.repository.default_branch;
      const before = repo.branches[branch] ?? '0000000000000000000000000000000000000000';
      const after = ctx.clock.nextSha(`${body.owner}/${body.repo}/${branch}`);
      /** @type {{ added: string[], modified: string[], removed: string[] }} */
      const changed = { added: [], modified: [], removed: [] };
      for (const [path, text] of Object.entries(body.files ?? {})) {
        if (text === null) {
          delete repo.files[path];
          changed.removed.push(path);
        } else {
          (path in repo.files ? changed.modified : changed.added).push(path);
          repo.files[path] = String(text);
        }
      }
      repo.branches[branch] = after;
      const template = fixture('github', 'push-event.json');
      const commit = { ...template.commits[0], id: after, message: body.message ?? 'Update', timestamp: ctx.clock.nextIso(), ...changed };
      const installation = installationOf(repo.repository.full_name);
      const payload = {
        ...template,
        ref: `refs/heads/${branch}`,
        before,
        after,
        commits: [commit],
        head_commit: commit,
        repository: { ...template.repository, full_name: repo.repository.full_name, name: repo.repository.name, default_branch: repo.repository.default_branch },
        installation: installation ? { ...template.installation, id: installation.id } : undefined,
      };
      const delivered = await send('push', payload, body.deliver);
      if (delivered === 'invalid') return ctx.send(400, { error: 'A delivery needs app: true, or a secret and a hookId or url.' });
      return ctx.send(201, { sha: after, delivered });
    }

    if (route === 'POST /release') {
      const repo = repoOf(body.owner, body.repo);
      if (!repo || typeof body.tag !== 'string') return ctx.send(400, { error: 'Give a known owner and repo, and a tag.' });
      const template = fixture('github', 'release-event.json');
      const release = {
        ...template.release,
        id: 100 + Number(ctx.clock.nextId('release-').slice('release-'.length)),
        tag_name: body.tag,
        name: body.name ?? body.tag,
        body: body.body ?? '',
        published_at: ctx.clock.nextIso(),
      };
      const action = body.action ?? 'published';
      if (action === 'deleted') repo.releases = repo.releases.filter((/** @type {any} */ r) => r.tag_name !== body.tag);
      else repo.releases.unshift(release);
      repo.releasesVersion += 1;
      const installation = installationOf(repo.repository.full_name);
      const delivered = await send('release', {
        ...template,
        action,
        release,
        repository: { ...template.repository, full_name: repo.repository.full_name },
        installation: installation ? { ...template.installation, id: installation.id } : undefined,
      }, body.deliver);
      if (delivered === 'invalid') return ctx.send(400, { error: 'A delivery needs app: true, or a secret and a hookId or url.' });
      return ctx.send(201, { release, delivered });
    }

    if (route === 'POST /installation') {
      const installation = state.installations.find((/** @type {any} */ i) => i.id === Number(body.id));
      if (!installation || !['deleted', 'suspend', 'unsuspend'].includes(body.action))
        return ctx.send(400, { error: 'Give a known installation id and deleted, suspend or unsuspend.' });
      if (body.action === 'deleted') state.installations = state.installations.filter((/** @type {any} */ i) => i !== installation);
      else installation.suspended_at = body.action === 'suspend' ? ctx.clock.nextIso() : null;
      const template = fixture('github', 'installation-event.json');
      const { repositories: _repositories, ...shown } = installation;
      const delivered = await send('installation', { ...template, action: body.action, installation: { ...template.installation, ...shown } }, body.deliver);
      return ctx.send(201, { delivered });
    }
    return false;
  },
};
