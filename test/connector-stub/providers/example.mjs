// @ts-check
// The `example` provider: the template for the real ones (CONTRACTS C41). It has what a provider usually needs:
//
//   GET  /example/oauth/authorize       OAuth with PKCE, in the browser (client stub-example-client)
//   POST /example/oauth/token           authorization_code and refresh_token (client secret stub-example-secret)
//   POST /example/oauth/revoke          RFC 7009
//   GET  /example/api/me                the account: a bearer token, either an OAuth access token or the pasted
//                                       token in the state (`token`, stub-example-token)
//   GET  /example/api/items             the items, with an ETag (the state's version); If-None-Match answers 304
//   POST /example/api/search {query}    the items whose title or text holds the query, case-insensitively
//   GET  /example/pages/<name>          a web page from the state's `pages` (HTML, no sign-in), with an ETag of its
//                                       content; If-None-Match answers 304. For web page sources reached through
//                                       Sources:Outbound:AllowedHosts
//   POST /_example/page {name, html}    replaces one page (PUT /_state/example replaces the whole state)
//   POST /_example/item {title, text, deliver?: {url?, hookId?, secret, mode?: "token" | "github"}}
//                                       adds an item (deterministic id and time) and, with `deliver`, posts a hook to
//                                       Arxtic: to url, else ARXTIC_HOOK_BASE/api/hooks/s/<hookId>, signed with the
//                                       test's secret as the mode says (Token: a bearer token; GitHub: X-Hub-Signature-256)
//
// Every API answer is shaped like fixtures/example/, which example.test.mjs checks.
import { createHash } from 'node:crypto';
import { fixture } from '../lib/fixtures.mjs';
import { hubSignature } from '../lib/signing.mjs';

export const CLIENT_ID = 'stub-example-client';
export const CLIENT_SECRET = 'stub-example-secret';

/** @type {import('../lib/oauth.mjs').OAuthConfig} */
const oauthConfig = { clientId: CLIENT_ID, clientSecret: CLIENT_SECRET, pkce: true };

/** @param {import('../server.mjs').Context} ctx */
function authorized(ctx) {
  if (ctx.oauth.bearer(ctx)) return true;
  return ctx.auth?.scheme.toLowerCase() === 'bearer' && ctx.auth.credentials === ctx.state.token;
}

/** @type {import('../server.mjs').Provider} */
export default {
  name: 'example',

  initialState: () => ({
    token: 'stub-example-token',
    me: fixture('example', 'me.json'),
    pages: fixture('example', 'pages.json'),
    ...fixture('example', 'items.json'),
  }),

  async handle(ctx) {
    const route = `${ctx.method} ${ctx.path}`;
    if (route === 'GET /oauth/authorize') return ctx.oauth.authorize(ctx, oauthConfig);
    if (route === 'POST /oauth/token') return ctx.oauth.token(ctx, oauthConfig);
    if (route === 'POST /oauth/revoke') return ctx.oauth.revoke(ctx);
    const page = /^\/pages\/([A-Za-z0-9_-]+)$/.exec(ctx.path);
    if (page && ctx.method === 'GET') {
      const html = ctx.state.pages?.[/** @type {string} */ (page[1])];
      if (typeof html !== 'string') return ctx.text(404, 'No such page.');
      const etag = `"${createHash('sha256').update(html).digest('hex').slice(0, 16)}"`;
      if (ctx.req.headers['if-none-match'] === etag) return ctx.send(304, undefined, { ETag: etag });
      return ctx.text(200, html, 'text/html; charset=utf-8', { ETag: etag });
    }
    if (!ctx.path.startsWith('/api/')) return false;

    if (!authorized(ctx)) return ctx.send(401, { error: 'invalid_token' }, { 'WWW-Authenticate': 'Bearer' });
    if (route === 'GET /api/me') return ctx.send(200, ctx.state.me);
    if (route === 'GET /api/items') {
      const etag = `"${ctx.state.version}"`;
      if (ctx.req.headers['if-none-match'] === etag) return ctx.send(304, undefined, { ETag: etag });
      return ctx.send(200, { version: ctx.state.version, items: ctx.state.items ?? [] }, { ETag: etag });
    }
    if (route === 'POST /api/search') {
      const query = String(ctx.json()?.query ?? '').toLowerCase();
      const items = (ctx.state.items ?? []).filter(
        (/** @type {{ title: string, text: string }} */ item) =>
          item.title.toLowerCase().includes(query) || item.text.toLowerCase().includes(query),
      );
      return ctx.send(200, { version: ctx.state.version, items });
    }
    return false;
  },

  async control(ctx) {
    if (`${ctx.method} ${ctx.path}` === 'POST /page') {
      const { name, html } = ctx.json() ?? {};
      if (typeof name !== 'string' || !/^[A-Za-z0-9_-]+$/.test(name) || typeof html !== 'string')
        return ctx.send(400, { error: 'Give a page name (letters, digits, - and _) and its html.' });
      ctx.state.pages = { ...(ctx.state.pages ?? {}), [name]: html };
      return ctx.send(200, { name });
    }
    if (`${ctx.method} ${ctx.path}` !== 'POST /item') return false;
    const { title, text, deliver } = ctx.json() ?? {};
    if (typeof title !== 'string' || typeof text !== 'string') return ctx.send(400, { error: 'Give a title and a text.' });

    const item = { id: ctx.clock.nextId('item-x'), title, text, updatedAt: ctx.clock.nextIso() };
    ctx.state.items = [item, ...(ctx.state.items ?? [])];
    ctx.state.version = ctx.clock.nextId('v-');
    if (!deliver) return ctx.send(201, { item, version: ctx.state.version });

    if (typeof deliver.secret !== 'string' || (!deliver.url && !deliver.hookId))
      return ctx.send(400, { error: 'A delivery needs a secret, and a url or a hookId.' });
    const body = JSON.stringify({ event: 'item.created', item: { id: item.id } });
    /** @type {Record<string, string>} */
    const headers = { 'Content-Type': 'application/json' };
    if (deliver.mode === 'github') {
      headers['X-Hub-Signature-256'] = hubSignature(deliver.secret, body);
      headers['X-GitHub-Delivery'] = ctx.clock.nextId('delivery-');
    } else headers.Authorization = `Bearer ${deliver.secret}`;
    const delivered = await ctx.deliver({ url: deliver.url, path: `/api/hooks/s/${deliver.hookId}`, headers, body });
    return ctx.send(201, { item, version: ctx.state.version, delivered });
  },
};
