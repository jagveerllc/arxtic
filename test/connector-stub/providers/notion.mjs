// @ts-check
// The `notion` provider (CONTRACTS C37.4): Notion's REST API as Arxtic reads it, on version 2026-12-01, from
// fixtures/notion/ (see its README for the reference pages).
//
//   GET  /notion/v1/users/me                            the integration's bot user
//   GET  /notion/v1/pages/<id>                          a page
//   GET  /notion/v1/blocks/<id>/children                a block's (or page's) children, page_size (max 100) and
//                                                       start_cursor as Notion pages them
//   GET  /notion/v1/databases/<id>                      a database, with its data_sources
//   GET  /notion/v1/data_sources/<id>                   a data source and its properties
//   POST /notion/v1/data_sources/<id>/query             its rows, newest edit first unless `sorts` names a timestamp,
//                                                       `page_size` and `start_cursor`. As on 2026-12-01, a row holds
//                                                       only its title unless `filter_properties` (names or IDs,
//                                                       repeated) names more. `filter` is accepted and not applied
//   GET  /notion/v1/oauth/authorize                     OAuth in the browser (client stub-notion-client, owner=user)
//   POST /notion/v1/oauth/token                         HTTP Basic client authentication and a JSON body, as Notion's;
//                                                       the answer has Notion's fields and no expires_in
//   POST /notion/v1/oauth/revoke                        {token}
//
// Every API call needs a Notion-Version header (else 400 missing_version) and a bearer token: the state's `token`
// (stub-notion-token, the pasted internal integration secret) or an OAuth access token. Errors are Notion's error
// objects. Controls:
//
//   PUT  /_state/notion {token, me, pages, blocks, databases, dataSources, rows}
//                                                       blocks: {<parent id>: [block]}; rows: {<data source id>: [page]}
//   POST /_notion/edit {blockId, text}                  replaces a block's text, and bumps its last_edited_time and
//                                                       its page's (deterministic)
//   POST /_notion/row {dataSourceId, title, properties?}
//                                                       adds a row (deterministic id and time), and bumps the data
//                                                       source's last_edited_time
import { fixture } from '../lib/fixtures.mjs';

export const CLIENT_ID = 'stub-notion-client';
export const CLIENT_SECRET = 'stub-notion-secret';
export const TOKEN = 'stub-notion-token';
export const VERSION = '2026-12-01';

/** @type {import('../lib/oauth.mjs').OAuthConfig} */
const oauthConfig = {
  clientId: CLIENT_ID,
  clientSecret: CLIENT_SECRET,
  pkce: false,
  // Notion's answer: the workspace beside the tokens, and no expiry.
  tokenResponse: (tokens) => {
    const me = fixture('notion', 'token.json');
    return { ...me, access_token: tokens.access_token, refresh_token: tokens.refresh_token ?? null };
  },
};

/**
 * Notion's error object.
 * @param {import('../server.mjs').Context} ctx
 * @param {number} status
 * @param {string} code
 * @param {string} message
 */
function error(ctx, status, code, message) {
  return ctx.send(status, { object: 'error', status, code, message, request_id: 'stub-request' });
}

/** @param {string} text */
function richText(text) {
  return [{
    type: 'text', text: { content: text, link: null },
    annotations: { bold: false, italic: false, strikethrough: false, underline: false, code: false, color: 'default' },
    plain_text: text, href: null,
  }];
}

/** A UUID's dashed lower-case form, from 32 hex characters with or without dashes. @param {string} id */
function uuid(id) {
  const hex = id.replace(/-/g, '').toLowerCase();
  if (!/^[0-9a-f]{32}$/.test(hex)) return id;
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

/**
 * One page of `items` from `start_cursor` (the next item's id), as Notion's list answers.
 * @param {any[]} items
 * @param {string | null} cursor
 * @param {number} size
 */
function paginate(items, cursor, size) {
  const start = cursor ? Math.max(0, items.findIndex((i) => i.id === cursor)) : 0;
  const results = items.slice(start, start + size);
  const next = items[start + size];
  return { results, next_cursor: next ? next.id : null, has_more: Boolean(next) };
}

/** @param {unknown} value */
function pageSize(value) {
  const size = Number(value ?? 100);
  return Number.isInteger(size) && size >= 1 ? Math.min(size, 100) : 100;
}

/** @param {import('../server.mjs').Context} ctx */
function authorized(ctx) {
  if (ctx.oauth.bearer(ctx)) return true;
  return ctx.auth?.scheme.toLowerCase() === 'bearer' && ctx.auth.credentials === ctx.state.token;
}

/** @type {import('../server.mjs').Provider} */
export default {
  name: 'notion',

  initialState: () => {
    const page = fixture('notion', 'page.json');
    const database = fixture('notion', 'database.json');
    const dataSource = fixture('notion', 'data-source.json');
    /** @type {Record<string, any[]>} */
    const blocks = { [page.id]: fixture('notion', 'block-children.json').results };
    for (const [id, list] of Object.entries(fixture('notion', 'block-children-nested.json'))) blocks[id] = list.results;
    // The fixture rows hold the properties a query names; the stub's rows hold every property.
    const rows = fixture('notion', 'data-source-query.json').results.map((/** @type {any} */ row, /** @type {number} */ i) => ({
      ...row,
      properties: {
        ...row.properties,
        Tags: { id: 't%5Bg2', type: 'multi_select', multi_select: i === 0 ? [{ id: 'm1', name: 'web', color: 'blue' }] : [] },
        Ticket: { id: 'k%40i7', type: 'unique_id', unique_id: { prefix: 'LAUNCH', number: 2 - i } },
      },
    }));
    return {
      token: TOKEN,
      me: fixture('notion', 'users-me.json'),
      pages: { [page.id]: page },
      blocks,
      databases: { [database.id]: database },
      dataSources: { [dataSource.id]: dataSource },
      rows: { [dataSource.id]: rows },
    };
  },

  async handle(ctx) {
    const route = `${ctx.method} ${ctx.path}`;
    if (route === 'GET /v1/oauth/authorize') {
      if (ctx.query.get('owner') !== 'user') return ctx.text(400, 'owner=user is required.');
      return ctx.oauth.authorize(ctx, oauthConfig);
    }
    if (route === 'POST /v1/oauth/token') {
      if (ctx.auth?.scheme.toLowerCase() !== 'basic') return error(ctx, 401, 'invalid_client', 'Client authentication failed.');
      if (!(ctx.req.headers['content-type'] ?? '').includes('json')) return error(ctx, 400, 'invalid_request', 'The body must be JSON.');
      return ctx.oauth.token(ctx, oauthConfig);
    }
    if (route === 'POST /v1/oauth/revoke') {
      if (ctx.auth?.scheme.toLowerCase() !== 'basic') return error(ctx, 401, 'invalid_client', 'Client authentication failed.');
      return ctx.oauth.revoke(ctx);
    }
    if (!ctx.path.startsWith('/v1/')) return false;

    if (!ctx.req.headers['notion-version'])
      return error(ctx, 400, 'missing_version', 'Notion-Version header failed validation: Notion-Version header should be defined.');
    if (!authorized(ctx)) return error(ctx, 401, 'unauthorized', 'API token is invalid.');
    const state = ctx.state;

    if (route === 'GET /v1/users/me') return ctx.send(200, state.me);

    let match = /^\/v1\/pages\/([^/]+)$/.exec(ctx.path);
    if (match && ctx.method === 'GET') {
      const page = state.pages?.[uuid(decodeURIComponent(/** @type {string} */ (match[1])))];
      return page ? ctx.send(200, page) : error(ctx, 404, 'object_not_found', 'Could not find page.');
    }

    match = /^\/v1\/blocks\/([^/]+)\/children$/.exec(ctx.path);
    if (match && ctx.method === 'GET') {
      const id = uuid(decodeURIComponent(/** @type {string} */ (match[1])));
      const children = state.blocks?.[id];
      if (!children) return error(ctx, 404, 'object_not_found', 'Could not find block.');
      const page = paginate(children, ctx.query.get('start_cursor'), pageSize(ctx.query.get('page_size')));
      return ctx.send(200, { object: 'list', ...page, type: 'block', block: {} });
    }

    match = /^\/v1\/databases\/([^/]+)$/.exec(ctx.path);
    if (match && ctx.method === 'GET') {
      const database = state.databases?.[uuid(decodeURIComponent(/** @type {string} */ (match[1])))];
      return database ? ctx.send(200, database) : error(ctx, 404, 'object_not_found', 'Could not find database.');
    }

    match = /^\/v1\/data_sources\/([^/]+)(\/query)?$/.exec(ctx.path);
    if (match) {
      const id = uuid(decodeURIComponent(/** @type {string} */ (match[1])));
      const dataSource = state.dataSources?.[id];
      if (!dataSource) return error(ctx, 404, 'object_not_found', 'Could not find data source.');
      if (!match[2] && ctx.method === 'GET') return ctx.send(200, dataSource);
      if (!match[2] || ctx.method !== 'POST') return false;

      const body = ctx.json() ?? {};
      if (body.filter !== undefined && (typeof body.filter !== 'object' || Array.isArray(body.filter)))
        return error(ctx, 400, 'validation_error', 'body failed validation: body.filter should be an object.');
      /** @type {any[]} */
      let rows = (state.rows?.[id] ?? []).filter((/** @type {any} */ r) => !r.in_trash);
      const timestamp = Array.isArray(body.sorts) ? body.sorts.find((/** @type {any} */ s) => s?.timestamp) : null;
      const key = timestamp?.timestamp ?? 'last_edited_time';
      const sign = timestamp?.direction === 'ascending' ? 1 : -1;
      rows = [...rows].sort((a, b) => sign * String(a[key]).localeCompare(String(b[key])));

      const named = ctx.query.getAll('filter_properties');
      const schema = Object.entries(dataSource.properties ?? {});
      const titleName = schema.find(([, p]) => /** @type {any} */ (p).type === 'title')?.[0];
      const wanted = new Set(
        schema
          .filter(([name, p]) => name === titleName || named.includes(name) || named.includes(/** @type {any} */ (p).id))
          .map(([name]) => name),
      );
      const page = paginate(rows, body.start_cursor ?? null, pageSize(body.page_size));
      page.results = page.results.map((row) => ({
        ...row,
        properties: Object.fromEntries(Object.entries(row.properties ?? {}).filter(([name]) => wanted.has(name))),
      }));
      return ctx.send(200, { object: 'list', ...page, type: 'page_or_data_source', page_or_data_source: {} });
    }
    return false;
  },

  async control(ctx) {
    const route = `${ctx.method} ${ctx.path}`;
    const state = ctx.state;
    if (route === 'POST /edit') {
      const { blockId, text } = ctx.json() ?? {};
      if (typeof blockId !== 'string' || typeof text !== 'string') return ctx.send(400, { error: 'Give a blockId and a text.' });
      const id = uuid(blockId);
      for (const [parent, children] of Object.entries(state.blocks ?? {})) {
        const block = children.find((/** @type {any} */ b) => b.id === id);
        if (!block) continue;
        const body = block[block.type];
        if (!body || !('rich_text' in body)) return ctx.send(400, { error: `A ${block.type} block has no text to edit.` });
        const at = ctx.clock.nextIso();
        body.rich_text = richText(text);
        block.last_edited_time = at;
        const page = state.pages?.[parent];
        if (page) page.last_edited_time = at;
        return ctx.send(200, { blockId: id, last_edited_time: at });
      }
      return ctx.send(404, { error: `No block ${blockId}.` });
    }
    if (route === 'POST /row') {
      const { dataSourceId, title, properties } = ctx.json() ?? {};
      const id = typeof dataSourceId === 'string' ? uuid(dataSourceId) : '';
      const dataSource = state.dataSources?.[id];
      if (!dataSource || typeof title !== 'string') return ctx.send(400, { error: 'Give a known dataSourceId and a title.' });
      const titleName = Object.entries(dataSource.properties ?? {}).find(([, p]) => /** @type {any} */ (p).type === 'title')?.[0] ?? 'Name';
      const at = ctx.clock.nextIso();
      const seq = String(Number(ctx.clock.nextId('notion-row-').slice('notion-row-'.length))).padStart(12, '0');
      const row = {
        object: 'page', id: `d0d0d0d0-0000-4000-8000-${seq}`, created_time: at, last_edited_time: at,
        created_by: { object: 'user', id: state.me?.id }, last_edited_by: { object: 'user', id: state.me?.id },
        cover: null, icon: null, parent: { type: 'data_source_id', data_source_id: id, database_id: dataSource.parent?.database_id },
        in_trash: false, is_locked: false,
        properties: { [titleName]: { id: 'title', type: 'title', title: richText(title) }, ...(properties ?? {}) },
        url: `https://www.notion.so/${title.replace(/[^A-Za-z0-9]+/g, '-')}-d0d0d0d0000040008000${seq}`,
        public_url: null,
      };
      state.rows = { ...(state.rows ?? {}), [id]: [row, ...(state.rows?.[id] ?? [])] };
      dataSource.last_edited_time = at;
      return ctx.send(201, row);
    }
    return false;
  },
};
