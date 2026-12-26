// @ts-check
// The `slack` provider (CONTRACTS C38.4): Slack's Web API as Arxtic reads it, from fixtures/slack/ (see its README for
// the reference pages), the "Add to Slack" OAuth, and Events API deliveries.
//
//   GET|POST /slack/api/auth.test                   the bot token's team and bot user
//   GET|POST /slack/api/conversations.list          the channels (types, exclude_archived, limit, cursor)
//   GET|POST /slack/api/conversations.history       a channel's messages, newest first (oldest, latest, limit, cursor)
//   GET|POST /slack/api/conversations.replies       a thread: its parent, then its replies (ts, oldest, limit)
//   GET|POST /slack/api/users.info                  a person (user)
//   POST     /slack/api/oauth.v2.access              the code (or a refresh token) for a bot token, client by HTTP Basic
//                                                    or in the form; refusals are 200 {ok:false, error}, as Slack's
//   POST     /slack/api/auth.revoke                  revokes the bearer token
//   GET      /slack/oauth/v2/authorize               "Add to Slack" in the browser (client stub-slack-client), also at
//                                                    /slack/oauth/authorize
//
// Every Web API call needs `Authorization: Bearer <token>`: the state's bot token (xoxb-stub-bot-token, the pasted one)
// or one from the OAuth round. Like Slack, a refusal is HTTP 200 with {ok: false, error}: invalid_auth, token_revoked,
// channel_not_found, not_in_channel (a channel whose is_member is false), user_not_found.
//
// Times: unlike the other providers (C41.3), Slack's `ts` values follow the real clock, because a source reads only the
// last days and Arxtic refuses an event signed more than 5 minutes ago. The fixtures' messages keep their spacing and
// end an hour before the stub starts (or is reset); a new message's ts is the current second, its microseconds a
// counter, so ts values stay unique and ordered.
//
// Controls:
//   PUT  /_state/slack {token, team, botUserId, botId, channels, users, messages: {<channel>: [message, newest first]}}
//   POST /_slack/message {channel, user, text, threadTs?, subtype?, deliver?: {secret, url?}}
//                                                    adds a message; with `deliver`, posts its event_callback to Arxtic
//                                                    (ARXTIC_HOOK_BASE/api/hooks/slack, or url), signed with the test's
//                                                    signing secret: {ts, eventId, delivered: {url, status}}
//   POST /_slack/verify {secret, url?}              posts a url_verification: {status, body}
//   POST /_slack/event {eventId?, deliver: {secret, url?, timestamp?}}
//                                                    posts the last event again (a replay, or with an old timestamp)
import { createHash } from 'node:crypto';
import { fixture } from '../lib/fixtures.mjs';
import { sendJson } from '../lib/http.mjs';
import { slackSignature } from '../lib/signing.mjs';

export const CLIENT_ID = 'stub-slack-client';
export const CLIENT_SECRET = 'stub-slack-secret';
export const TOKEN = 'xoxb-stub-bot-token';
export const SCOPES = 'channels:history,channels:read,groups:history,groups:read,users:read';

/** Microseconds for the next ts in this process, so two messages in one second stay ordered. */
let counter = 0;

/** The current second as Slack writes `ts`. */
function nowTs() {
  counter = (counter + 1) % 1_000_000;
  return `${Math.floor(Date.now() / 1000)}.${String(counter).padStart(6, '0')}`;
}

/**
 * The fixtures' messages moved so the newest is an hour ago, their spacing kept.
 * @param {any[]} messages
 */
function rebase(messages) {
  const newest = Math.max(...messages.map((m) => Number(m.ts)));
  const shift = Math.floor(Date.now() / 1000) - 3600 - Math.floor(newest);
  const move = (/** @type {string} */ ts) => {
    const [seconds, micro] = ts.split('.');
    return `${Number(seconds) + shift}.${micro}`;
  };
  return messages.map((m) => {
    const moved = { ...m, ts: move(m.ts) };
    if (m.thread_ts) moved.thread_ts = move(m.thread_ts);
    if (m.latest_reply) moved.latest_reply = move(m.latest_reply);
    if (m.root) moved.root = { ...m.root, ts: move(m.root.ts) };
    if (m.edited) moved.edited = { ...m.edited, ts: move(m.edited.ts) };
    return moved;
  });
}

/** @type {import('../lib/oauth.mjs').OAuthConfig} */
const oauthConfig = {
  clientId: CLIENT_ID,
  clientSecret: CLIENT_SECRET,
  pkce: false,
  // Slack's answer: ok, a bot token, comma-separated scopes, the team; with token rotation on, an expiry and a refresh token.
  tokenResponse: (tokens) => {
    const answer = fixture('slack', 'oauth-v2-access.json');
    return {
      ...answer,
      access_token: tokens.access_token,
      scope: SCOPES,
      expires_in: tokens.expires_in,
      refresh_token: tokens.refresh_token ?? undefined,
    };
  },
};

/** @param {import('../server.mjs').Context} ctx @param {string} error */
const refuse = (ctx, error) => ctx.send(200, { ok: false, error });

/** The request's parameters: the query, then a form or JSON body. @param {import('../server.mjs').Context} ctx */
function params(ctx) {
  /** @type {Record<string, string>} */
  const all = Object.fromEntries(ctx.query);
  if (ctx.method === 'POST' && ctx.body.length > 0) Object.assign(all, ctx.fields());
  return all;
}

/** @param {unknown} value @param {number} fallback */
function limitOf(value, fallback) {
  const n = Number(value ?? fallback);
  return Number.isInteger(n) && n >= 1 ? Math.min(n, 999) : fallback;
}

/** The team the bearer token belongs to, or null. @param {import('../server.mjs').Context} ctx */
function authorized(ctx) {
  if (ctx.oauth.bearer(ctx)) return true;
  return ctx.auth?.scheme.toLowerCase() === 'bearer' && ctx.auth.credentials === ctx.state.token && !ctx.state.revoked;
}

/**
 * A page of `items` from `cursor` (an index), with Slack's response_metadata.
 * @param {any[]} items @param {string | undefined} cursor @param {number} limit
 */
function page(items, cursor, limit) {
  const start = cursor ? Number(Buffer.from(cursor, 'base64url').toString('utf8').replace(/^next:/, '')) || 0 : 0;
  const slice = items.slice(start, start + limit);
  const more = start + limit < items.length;
  return { slice, more, next: more ? Buffer.from(`next:${start + limit}`).toString('base64url') : '' };
}

/**
 * Posts a signed Events API request to Arxtic.
 * @param {import('../server.mjs').Context} ctx @param {Record<string, unknown>} payload
 * @param {{ secret: string, url?: string, timestamp?: number }} deliver
 */
async function post(ctx, payload, deliver) {
  const body = JSON.stringify(payload);
  const timestamp = deliver.timestamp ?? Math.floor(Date.now() / 1000);
  return ctx.deliver({
    url: deliver.url,
    path: '/api/hooks/slack',
    headers: {
      'Content-Type': 'application/json',
      'X-Slack-Request-Timestamp': String(timestamp),
      'X-Slack-Signature': slackSignature(deliver.secret, timestamp, body),
    },
    body,
  });
}

/** @type {import('../server.mjs').Provider} */
export default {
  name: 'slack',

  initialState: () => {
    const auth = fixture('slack', 'auth-test.json');
    const ada = fixture('slack', 'users-info.json').user;
    const lin = fixture('slack', 'users-info-no-display-name.json').user;
    const history = rebase([
      ...fixture('slack', 'conversations-history.json').messages,
      ...fixture('slack', 'conversations-replies.json').messages,
    ]);
    const channels = fixture('slack', 'conversations-list.json').channels;
    // History holds the channel's messages and broadcasts; replies live under their thread.
    const launch = channels[0].id;
    const seen = new Set();
    const all = history.filter((m) => (seen.has(m.ts) ? false : (seen.add(m.ts), true)));
    return {
      token: TOKEN,
      revoked: false,
      team: { id: auth.team_id, name: auth.team, domain: new URL(auth.url).hostname.split('.')[0] },
      botUserId: auth.user_id,
      botId: auth.bot_id,
      channels,
      users: { [ada.id]: ada, [lin.id]: lin },
      messages: { [launch]: all.sort((a, b) => Number(b.ts) - Number(a.ts)) },
      lastEvent: null,
    };
  },

  async handle(ctx) {
    const route = `${ctx.method} ${ctx.path}`;
    if (route === 'GET /oauth/v2/authorize' || route === 'GET /oauth/authorize') {
      if (!ctx.query.get('scope')?.includes('channels:history')) return ctx.text(400, 'The bot scopes are missing.');
      return ctx.oauth.authorize(ctx, oauthConfig);
    }
    if (!ctx.path.startsWith('/api/')) return false;
    const method = ctx.path.slice('/api/'.length);
    const state = ctx.state;

    if (method === 'oauth.v2.access' && ctx.method === 'POST') {
      // The helper answers RFC 6749 errors with 4xx; Slack answers 200 {ok: false, error} with its own codes.
      const refreshing = String(ctx.fields().grant_type ?? '') === 'refresh_token';
      /** @type {any} */
      const res = {
        status: 200,
        writeHead(/** @type {number} */ status) {
          this.status = status;
          return this;
        },
        end(/** @type {string | undefined} */ text) {
          let body = text ? JSON.parse(String(text)) : {};
          let status = this.status;
          if (status !== 200 && body.error) {
            /** @type {Record<string, string>} */
            const codes = { invalid_client: 'invalid_client_id', invalid_grant: refreshing ? 'invalid_refresh_token' : 'invalid_code', unsupported_grant_type: 'invalid_grant_type' };
            body = { ok: false, error: codes[body.error] ?? body.error };
            status = 200;
          }
          sendJson(ctx.res, status, body);
        },
      };
      return ctx.oauth.token({ ...ctx, res }, oauthConfig);
    }

    if (!authorized(ctx)) return refuse(ctx, state.revoked ? 'token_revoked' : ctx.auth ? 'invalid_auth' : 'not_authed');
    const p = params(ctx);

    if (method === 'auth.revoke' && ctx.method === 'POST') {
      if (ctx.auth?.credentials === state.token) state.revoked = true;
      else ctx.oauth.revoke({ ...ctx, query: new URLSearchParams({ token: ctx.auth?.credentials ?? '' }), body: Buffer.alloc(0) });
      return ctx.send(200, fixture('slack', 'auth-revoke.json'));
    }
    if (method === 'auth.test') {
      return ctx.send(200, {
        ok: true, url: `https://${state.team.domain}.slack.com/`, team: state.team.name, user: 'arxtic',
        team_id: state.team.id, user_id: state.botUserId, bot_id: state.botId, is_enterprise_install: false,
      });
    }
    if (method === 'conversations.list') {
      const types = String(p.types ?? 'public_channel').split(',');
      const channels = (state.channels ?? []).filter(
        (/** @type {any} */ c) => (c.is_private ? types.includes('private_channel') : types.includes('public_channel')) && !(p.exclude_archived === 'true' && c.is_archived),
      );
      const { slice, next } = page(channels, p.cursor, limitOf(p.limit, 100));
      return ctx.send(200, { ok: true, channels: slice, response_metadata: { next_cursor: next } });
    }
    if (method === 'users.info') {
      const user = state.users?.[String(p.user ?? '')];
      return user ? ctx.send(200, { ok: true, user }) : refuse(ctx, 'user_not_found');
    }
    if (method === 'conversations.history' || method === 'conversations.replies') {
      const channel = (state.channels ?? []).find((/** @type {any} */ c) => c.id === p.channel);
      if (!channel) return refuse(ctx, 'channel_not_found');
      if (!channel.is_member) return refuse(ctx, 'not_in_channel');
      /** @type {any[]} */
      const messages = state.messages?.[channel.id] ?? [];
      const oldest = Number(p.oldest ?? 0);
      const latest = p.latest === undefined ? Infinity : Number(p.latest);
      const inWindow = (/** @type {any} */ m) => Number(m.ts) > oldest && Number(m.ts) < latest;
      if (method === 'conversations.history') {
        // Top-level messages and thread broadcasts; replies stay in their threads.
        const top = messages.filter((m) => inWindow(m) && (!m.thread_ts || m.thread_ts === m.ts || m.subtype === 'thread_broadcast'));
        const { slice, more, next } = page(top, p.cursor, limitOf(p.limit, 100));
        return ctx.send(200, {
          ok: true, messages: slice, has_more: more, pin_count: 0, channel_actions_ts: null, channel_actions_count: 0,
          response_metadata: { next_cursor: next },
        });
      }
      const parent = messages.find((m) => m.ts === p.ts);
      if (!parent) return refuse(ctx, 'thread_not_found');
      const thread = [parent, ...messages.filter((m) => m.thread_ts === p.ts && m.ts !== p.ts && Number(m.ts) > oldest)
        .sort((a, b) => Number(a.ts) - Number(b.ts))];
      const { slice, more, next } = page(thread, p.cursor, limitOf(p.limit, 100));
      return ctx.send(200, { ok: true, messages: slice, has_more: more, response_metadata: { next_cursor: next } });
    }
    return refuse(ctx, 'unknown_method');
  },

  async control(ctx) {
    const route = `${ctx.method} ${ctx.path}`;
    const state = ctx.state;
    if (route === 'POST /message') {
      const { channel, user, text, threadTs, subtype, deliver } = ctx.json() ?? {};
      if (typeof channel !== 'string' || typeof text !== 'string' || (user !== undefined && typeof user !== 'string'))
        return ctx.send(400, { error: 'Give a channel, a text and a user.' });
      if (deliver && typeof deliver.secret !== 'string') return ctx.send(400, { error: 'A delivery needs the signing secret.' });
      const ts = nowTs();
      /** @type {Record<string, unknown>} */
      const message = { type: 'message', user: user ?? 'U0ADA00001', text, ts, team: state.team.id };
      if (typeof subtype === 'string') message.subtype = subtype;
      if (typeof threadTs === 'string') message.thread_ts = threadTs;
      const messages = state.messages?.[channel] ?? [];
      if (typeof threadTs === 'string') {
        const parent = messages.find((/** @type {any} */ m) => m.ts === threadTs);
        if (!parent) return ctx.send(404, { error: `No thread ${threadTs} in ${channel}.` });
        parent.thread_ts = threadTs;
        parent.reply_count = (parent.reply_count ?? 0) + 1;
        parent.latest_reply = ts;
      }
      state.messages = { ...(state.messages ?? {}), [channel]: [message, ...messages] };
      const eventId = `Ev${createHash('sha256').update(ts).digest('hex').slice(0, 10).toUpperCase()}`;
      const event = {
        token: 'one-time-verification-token-unused', team_id: state.team.id, context_team_id: state.team.id, api_app_id: 'A0STUB0001',
        event: { ...message, event_ts: ts, channel, channel_type: 'channel' }, type: 'event_callback', event_id: eventId,
        event_time: Math.floor(Date.now() / 1000),
        authorizations: [{ enterprise_id: null, team_id: state.team.id, user_id: state.botUserId, is_bot: true, is_enterprise_install: false }],
        is_ext_shared_channel: false,
      };
      state.lastEvent = event;
      if (!deliver) return ctx.send(201, { ts, eventId });
      const delivered = await post(ctx, event, deliver);
      return ctx.send(201, { ts, eventId, delivered });
    }
    if (route === 'POST /event') {
      const { eventId, deliver } = ctx.json() ?? {};
      if (!state.lastEvent || typeof deliver?.secret !== 'string') return ctx.send(400, { error: 'Send a message first, and give the signing secret.' });
      const event = typeof eventId === 'string' ? { ...state.lastEvent, event_id: eventId } : state.lastEvent;
      return ctx.send(200, { delivered: await post(ctx, event, deliver) });
    }
    if (route === 'POST /verify') {
      const { secret, url } = ctx.json() ?? {};
      if (typeof secret !== 'string') return ctx.send(400, { error: 'Give the signing secret.' });
      const payload = fixture('slack', 'event-url-verification.json');
      const body = JSON.stringify(payload);
      const timestamp = Math.floor(Date.now() / 1000);
      const target = url ?? `${ctx.hookBase.replace(/\/$/, '')}/api/hooks/slack`;
      const response = await fetch(target, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-Slack-Request-Timestamp': String(timestamp), 'X-Slack-Signature': slackSignature(secret, timestamp, body) },
        body,
      });
      return ctx.send(200, { status: response.status, body: await response.text(), challenge: payload.challenge });
    }
    return false;
  },
};
