// @ts-check
// The end-to-end connector stub (CONTRACTS C41), for tests only: never shipped, no dependencies. One process plays
// every provider the connectors reach (GitHub, Google, Notion, Slack, Jira, Confluence, Linear, the mail providers and a browser's push service), each under
// its own path prefix, with one control API for the tests. Its answers follow each provider's published shapes, from
// the same fixtures as the backend tests (fixtures/<provider>/).
//
//   /<provider>/...                 the provider (providers/<provider>.mjs; providers/index.mjs lists them)
//   /_<provider>/...                that provider's own control routes (a push, an edit, a message)
//   GET  /health                    200 {"status": "ok"}
//   GET  /_calls?provider=&since=   every provider call, oldest first: {seq, at, provider, method, path, query,
//                                   auth: {scheme, hash8} | null, bodyBytes, status}. Never a header value, a token or
//                                   a body: query values that are secrets or codes show as hash8:<8 hex>
//   POST /_reset {provider?}        clears the state, the OAuth grants, pending failures and the call log (one provider,
//                                   or all, which also restarts the deterministic counters)
//   PUT  /_state/<provider>         replaces a provider's state with the body; GET reads it
//   POST /_fail {provider, path?, status, times, retryAfter?, delayMs?, body?}
//                                   the next `times` calls to the provider (under `path`, when given) answer `status`,
//                                   with Retry-After in seconds, after delayMs, with body (JSON) when given
//   POST /_oauth {provider, deny?, expiresIn?, rotateRefresh?, revokeRefresh?}
//                                   how the next OAuth rounds go (lib/oauth.mjs)
//
// Environment: STUB_HOST (127.0.0.1), PORT (8080), ARXTIC_HOOK_BASE (where deliveries go unless a delivery names its
// url; http://frontend:8080 in compose, so they pass nginx), GITHUB_APP_PRIVATE_KEY (the PEM the e2e harness makes,
// for the github provider to check App JWTs).
import http from 'node:http';
import { pathToFileURL } from 'node:url';
import { createCallLog } from './lib/calls.mjs';
import { createClock } from './lib/clock.mjs';
import { createFailures } from './lib/failures.mjs';
import { parseAuthorization, parseFields, readBody, redirect, sendJson, sendText } from './lib/http.mjs';
import { createOAuth } from './lib/oauth.mjs';
import { deliver } from './lib/signing.mjs';
import { createStateStore } from './lib/state.mjs';
import { providers as defaultProviders } from './providers/index.mjs';

/**
 * What a provider module exports as its default (providers/example.mjs is the template).
 * @typedef {{
 *   name: string,
 *   initialState?: () => unknown,
 *   handle: (ctx: Context) => Promise<boolean | void> | boolean | void,
 *   control?: (ctx: Context) => Promise<boolean | void> | boolean | void,
 * }} Provider
 *
 * What a provider's handlers get for one request. `path` is relative to the provider's prefix (`/api/items` for
 * `/example/api/items`). A handler answers through `res` (or the send helpers) and returns false when it has no
 * such route, for a 404.
 * @typedef {{
 *   provider: string, req: http.IncomingMessage, res: http.ServerResponse, method: string, path: string,
 *   fullPath: string, query: URLSearchParams, body: Buffer, auth: { scheme: string, credentials: string } | null,
 *   state: any, clock: import('./lib/clock.mjs').Clock, oauth: import('./lib/oauth.mjs').OAuth, hookBase: string,
 *   json: () => any, fields: () => Record<string, any>,
 *   send: (status: number, body?: unknown, headers?: Record<string, string>) => void,
 *   text: (status: number, text: string, contentType?: string, headers?: Record<string, string>) => void,
 *   redirect: (location: string) => void,
 *   deliver: (delivery: { url?: string, path: string, headers?: Record<string, string>, body: string | Buffer }) =>
 *     Promise<{ url: string, status: number }>,
 * }} Context
 */

/**
 * The stub's request handler and its parts, for tests to start in-process.
 * @param {{ providers?: Provider[], hookBase?: string }} [options]
 */
export function createStub(options = {}) {
  const list = options.providers ?? defaultProviders;
  /** @type {Map<string, Provider>} */
  const providers = new Map(list.map((p) => [p.name, p]));
  const hookBase = options.hookBase ?? process.env.ARXTIC_HOOK_BASE ?? 'http://127.0.0.1:8080';
  const calls = createCallLog();
  const clock = createClock();
  const failures = createFailures();
  const oauth = createOAuth();
  const states = createStateStore(providers);

  /** @param {string} [provider] */
  function reset(provider) {
    states.reset(provider);
    oauth.reset(provider);
    failures.clear(provider);
    calls.clear(provider);
    if (!provider) clock.reset();
  }

  /**
   * @param {http.IncomingMessage} req
   * @param {http.ServerResponse} res
   * @param {string} name
   * @param {string} path
   * @param {URL} url
   * @param {Buffer} body
   */
  function context(req, res, name, path, url, body) {
    return /** @type {Context} */ ({
      provider: name,
      req,
      res,
      method: req.method ?? 'GET',
      path,
      fullPath: url.pathname,
      query: url.searchParams,
      body,
      auth: parseAuthorization(req.headers.authorization),
      state: states.get(name),
      clock,
      oauth,
      hookBase,
      json: () => JSON.parse(body.toString('utf8') || 'null'),
      fields: () => parseFields(body, req.headers['content-type']),
      send: (status, payload, headers) => sendJson(res, status, payload, headers),
      text: (status, text, contentType, headers) => sendText(res, status, text, contentType, headers),
      redirect: (location) => redirect(res, location),
      deliver: (delivery) => deliver({ ...delivery, base: hookBase }),
    });
  }

  /** @param {http.IncomingMessage} req @param {http.ServerResponse} res @param {URL} url @param {Buffer} body */
  async function control(req, res, url, body) {
    const path = url.pathname;
    /** @returns {any} */
    const json = () => {
      try {
        return JSON.parse(body.toString('utf8') || '{}');
      } catch {
        return null;
      }
    };
    if (path === '/_calls' && req.method === 'GET') {
      return sendJson(res, 200, calls.list({ provider: url.searchParams.get('provider'), since: Number(url.searchParams.get('since') ?? 0) }));
    }
    if (path === '/_reset' && req.method === 'POST') {
      const provider = json()?.provider;
      if (provider && !providers.has(provider)) return sendJson(res, 404, { error: `No provider ${provider}.` });
      reset(provider);
      return sendJson(res, 204);
    }
    const stateMatch = /^\/_state\/([a-z0-9-]+)$/.exec(path);
    if (stateMatch) {
      const name = /** @type {string} */ (stateMatch[1]);
      if (!providers.has(name)) return sendJson(res, 404, { error: `No provider ${name}.` });
      if (req.method === 'GET') return sendJson(res, 200, states.get(name));
      if (req.method === 'PUT') {
        const value = json();
        if (value === null || typeof value !== 'object') return sendJson(res, 400, { error: 'The state is a JSON object.' });
        states.set(name, value);
        return sendJson(res, 200, states.get(name));
      }
      return sendJson(res, 405, { error: 'Use GET or PUT.' });
    }
    if (path === '/_fail' && req.method === 'POST') {
      const failure = json();
      if (!failure || !providers.has(failure.provider) || !Number.isInteger(failure.status))
        return sendJson(res, 400, { error: 'Give a known provider and an integer status.' });
      failures.add(failure);
      return sendJson(res, 204);
    }
    if (path === '/_oauth' && req.method === 'POST') {
      const { provider, ...next } = json() ?? {};
      if (!providers.has(provider)) return sendJson(res, 400, { error: 'Give a known provider.' });
      oauth.configure(provider, next);
      return sendJson(res, 204);
    }

    // A provider's own control routes: /_<provider>/...
    const own = /^\/_([a-z0-9-]+)(\/.*)?$/.exec(path);
    const provider = own ? providers.get(/** @type {string} */ (own[1])) : undefined;
    if (provider?.control && (await provider.control(context(req, res, provider.name, own?.[2] ?? '/', url, body))) !== false) return;
    return sendJson(res, 404, { error: `No control route ${req.method} ${path}.` });
  }

  /** @type {http.RequestListener} */
  async function handler(req, res) {
    const url = new URL(req.url ?? '/', 'http://connector-stub');
    try {
      if (url.pathname === '/health' && req.method === 'GET') return sendJson(res, 200, { status: 'ok' });
      const body = await readBody(req);
      if (url.pathname.startsWith('/_')) return await control(req, res, url, body);

      const match = /^\/([a-z0-9-]+)(\/.*)?$/.exec(url.pathname);
      const provider = match ? providers.get(/** @type {string} */ (match[1])) : undefined;
      if (!provider) return sendJson(res, 404, { error: `No provider at ${url.pathname}.` });
      const path = match?.[2] ?? '/';
      const auth = parseAuthorization(req.headers.authorization);
      res.on('finish', () =>
        calls.record({ provider: provider.name, method: req.method ?? 'GET', path: url.pathname, query: url.searchParams, auth, bodyBytes: body.length, status: res.statusCode }),
      );

      const failure = failures.take(provider.name, url.pathname, path);
      if (failure) {
        if (failure.delayMs) await new Promise((resolve) => setTimeout(resolve, failure.delayMs));
        /** @type {Record<string, string>} */
        const headers = failure.retryAfter === undefined ? {} : { 'Retry-After': String(failure.retryAfter) };
        return sendJson(res, failure.status, failure.body ?? { error: `Injected ${failure.status}.` }, headers);
      }

      if ((await provider.handle(context(req, res, provider.name, path, url, body))) === false && !res.headersSent)
        return sendJson(res, 404, { error: `No route ${req.method} ${url.pathname}.` });
    } catch (error) {
      if (!res.headersSent) sendJson(res, 500, { error: error instanceof Error ? error.message : 'Stub failure.' });
      else res.end();
    }
  }

  return { handler, calls, clock, failures, oauth, states, reset, providers };
}

/**
 * Starts the stub; resolves with the server once it listens.
 * @param {number} [port]
 * @param {string} [host]
 * @param {{ providers?: Provider[], hookBase?: string }} [options]
 * @returns {Promise<http.Server>}
 */
export function startStub(port = Number(process.env.PORT ?? 8080), host = process.env.STUB_HOST || '127.0.0.1', options = {}) {
  const stub = createStub(options);
  const server = http.createServer(stub.handler);
  return new Promise((resolve) => server.listen(port, host, () => resolve(server)));
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) {
  const server = await startStub();
  const address = server.address();
  console.log(`connector stub on :${typeof address === 'object' && address ? address.port : ''} (${defaultProviders.map((p) => p.name).join(', ')})`);
  const stop = () => server.close(() => process.exit(0));
  process.on('SIGTERM', stop);
  process.on('SIGINT', stop);
}
