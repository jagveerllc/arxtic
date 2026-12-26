// @ts-check
// An OAuth 2.0 authorization server for the stub's providers (CONTRACTS C41.3): authorization codes with PKCE
// (S256), refresh tokens, revocation, and bearer checks. A provider mounts `authorize`, `token` and `revoke` at its
// own paths and may shape the token answer (`tokenResponse`) as its API does. `/_oauth` changes the next rounds:
// `deny` applies to the next authorize only; `expiresIn`, `rotateRefresh` and `revokeRefresh` hold until changed or
// reset.
import { createHash, randomBytes } from 'node:crypto';
import { parseFields, redirect, sendJson, sendText } from './http.mjs';

/**
 * @typedef {{ clientId: string, clientSecret: string, pkce?: boolean,
 *   tokenResponse?: (tokens: Record<string, unknown>, grant: Grant) => Record<string, unknown> }} OAuthConfig
 * @typedef {{ clientId: string, scope: string, subject: string }} Grant
 * @typedef {{ deny?: boolean, expiresIn?: number, rotateRefresh?: boolean, revokeRefresh?: boolean }} OAuthSettings
 * @typedef {import('../server.mjs').Context} Context
 */

/** base64url of SHA-256, as S256 computes a code challenge. */
export function s256(verifier) {
  return createHash('sha256').update(verifier, 'ascii').digest('base64url');
}

export function createOAuth() {
  /** @type {Map<string, OAuthSettings>} */
  const settings = new Map();
  /** @type {Map<string, { provider: string, clientId: string, redirectUri: string, challenge: string | null, scope: string, subject: string }>} */
  const codes = new Map();
  /** @type {Map<string, { provider: string, grant: Grant, expiresAt: number }>} */
  const accessTokens = new Map();
  /** @type {Map<string, { provider: string, grant: Grant }>} */
  const refreshTokens = new Map();

  /** @param {string} provider */
  const settingsOf = (provider) => settings.get(provider) ?? {};

  /**
   * Issues an access token (and a refresh token when `withRefresh`).
   * @param {string} provider
   * @param {Grant} grant
   * @param {boolean} withRefresh
   */
  function issue(provider, grant, withRefresh) {
    const expiresIn = settingsOf(provider).expiresIn ?? 3600;
    const accessToken = `stub-${provider}-access-${randomBytes(12).toString('base64url')}`;
    accessTokens.set(accessToken, { provider, grant, expiresAt: Date.now() + expiresIn * 1000 });
    /** @type {Record<string, unknown>} */
    const tokens = { access_token: accessToken, token_type: 'Bearer', expires_in: expiresIn, scope: grant.scope };
    if (withRefresh) {
      const refreshToken = `stub-${provider}-refresh-${randomBytes(12).toString('base64url')}`;
      refreshTokens.set(refreshToken, { provider, grant });
      tokens.refresh_token = refreshToken;
    }
    return tokens;
  }

  /**
   * The client the request authenticates as: HTTP Basic, else `client_id` and `client_secret` in the body.
   * @param {Context} ctx
   * @param {Record<string, any>} fields
   */
  function clientOf(ctx, fields) {
    if (ctx.auth?.scheme.toLowerCase() === 'basic') {
      const decoded = Buffer.from(ctx.auth.credentials, 'base64').toString('utf8');
      const colon = decoded.indexOf(':');
      return { id: decodeURIComponent(decoded.slice(0, colon)), secret: decodeURIComponent(decoded.slice(colon + 1)) };
    }
    return { id: String(fields.client_id ?? ''), secret: String(fields.client_secret ?? '') };
  }

  return {
    /**
     * @param {string} provider
     * @param {OAuthSettings} next
     */
    configure(provider, next) {
      settings.set(provider, { ...settingsOf(provider), ...next });
    },

    /** @param {string} [provider] */
    reset(provider) {
      for (const map of [settings, codes, accessTokens, refreshTokens]) {
        for (const [key, value] of map) {
          if (!provider || key === provider || /** @type {any} */ (value).provider === provider) map.delete(key);
        }
      }
    },

    /** Whether the next authorize is refused (`deny`). @param {Context} ctx */
    denies: (ctx) => settingsOf(ctx.provider).deny === true,

    /**
     * GET authorize, in the browser: checks the client, the redirect URI and (with PKCE) the challenge, then sends
     * the browser back at once with a code (and `answer`'s parameters), or with `error=access_denied`.
     * @param {Context} ctx
     * @param {OAuthConfig} config
     * @param {{ subject?: string, answer?: Record<string, string>, cancelled?: boolean }} [account]
     */
    authorize(ctx, config, account = {}) {
      const q = ctx.query;
      const redirectUri = q.get('redirect_uri') ?? '';
      if (q.get('client_id') !== config.clientId) return sendText(ctx.res, 400, 'Unknown client_id.');
      if (!/^https?:\/\//.test(redirectUri)) return sendText(ctx.res, 400, 'redirect_uri must be an absolute URL.');
      const challenge = q.get('code_challenge');
      if (config.pkce && (!challenge || q.get('code_challenge_method') !== 'S256'))
        return sendText(ctx.res, 400, 'PKCE (code_challenge with S256) is required.');

      const back = new URL(redirectUri);
      const state = q.get('state');
      if (state !== null) back.searchParams.set('state', state);
      const current = settingsOf(ctx.provider);
      if (current.deny || account.cancelled) {
        settings.set(ctx.provider, { ...current, deny: false });
        back.searchParams.set('error', 'access_denied');
        return redirect(ctx.res, back.toString());
      }
      const code = ctx.clock.nextId(`${ctx.provider}-code-`);
      codes.set(code, {
        provider: ctx.provider, clientId: config.clientId, redirectUri, challenge: challenge ?? null,
        scope: q.get('scope') ?? '', subject: account.subject ?? `${ctx.provider}-user-1`,
      });
      back.searchParams.set('code', code);
      for (const [name, value] of Object.entries(account.answer ?? {})) back.searchParams.set(name, value);
      return redirect(ctx.res, back.toString());
    },

    /**
     * POST token: `authorization_code` (checking the redirect URI and the PKCE verifier) or `refresh_token`.
     * Errors follow RFC 6749 §5.2.
     * @param {Context} ctx
     * @param {OAuthConfig} config
     */
    token(ctx, config) {
      const fields = parseFields(ctx.body, ctx.req.headers['content-type']);
      const client = clientOf(ctx, fields);
      const fail = (/** @type {number} */ status, /** @type {string} */ error) => sendJson(ctx.res, status, { error });
      if (client.id !== config.clientId || client.secret !== config.clientSecret) return fail(401, 'invalid_client');
      /** @param {Record<string, unknown>} tokens @param {Grant} grant */
      const answer = (tokens, grant) => sendJson(ctx.res, 200, config.tokenResponse ? config.tokenResponse(tokens, grant) : tokens);

      if (fields.grant_type === 'authorization_code') {
        const code = codes.get(String(fields.code ?? ''));
        codes.delete(String(fields.code ?? ''));
        if (!code || code.provider !== ctx.provider || code.clientId !== client.id) return fail(400, 'invalid_grant');
        if (code.redirectUri !== fields.redirect_uri) return fail(400, 'invalid_grant');
        if (code.challenge && s256(String(fields.code_verifier ?? '')) !== code.challenge) return fail(400, 'invalid_grant');
        const grant = { clientId: client.id, scope: code.scope, subject: code.subject };
        return answer(issue(ctx.provider, grant, true), grant);
      }

      if (fields.grant_type === 'refresh_token') {
        const refreshToken = String(fields.refresh_token ?? '');
        const stored = refreshTokens.get(refreshToken);
        if (!stored || stored.provider !== ctx.provider) return fail(400, 'invalid_grant');
        const current = settingsOf(ctx.provider);
        if (current.revokeRefresh) {
          refreshTokens.delete(refreshToken);
          return fail(400, 'invalid_grant');
        }
        const tokens = issue(ctx.provider, stored.grant, Boolean(current.rotateRefresh));
        if (current.rotateRefresh) refreshTokens.delete(refreshToken);
        return answer(tokens, stored.grant);
      }

      return fail(400, 'unsupported_grant_type');
    },

    /**
     * POST revoke (RFC 7009): forgets an access or refresh token; 200 either way.
     * @param {Context} ctx
     */
    revoke(ctx) {
      const fields = parseFields(ctx.body, ctx.req.headers['content-type']);
      const token = String(fields.token ?? ctx.query.get('token') ?? '');
      accessTokens.delete(token);
      refreshTokens.delete(token);
      return sendJson(ctx.res, 200, {});
    },

    /**
     * The grant behind the request's bearer token, when it's a live access token of this provider; else null.
     * @param {Context} ctx
     * @returns {Grant | null}
     */
    bearer(ctx) {
      if (ctx.auth?.scheme.toLowerCase() !== 'bearer') return null;
      const stored = accessTokens.get(ctx.auth.credentials);
      if (!stored || stored.provider !== ctx.provider) return null;
      if (stored.expiresAt <= Date.now()) {
        accessTokens.delete(ctx.auth.credentials);
        return null;
      }
      return stored.grant;
    },
  };
}

/** @typedef {ReturnType<typeof createOAuth>} OAuth */
