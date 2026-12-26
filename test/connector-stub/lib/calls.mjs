// @ts-check
// The call log (CONTRACTS C41.3): what each provider was asked, never a header value, a token or a body.
import { hash8 } from './http.mjs';

/** Query parameters whose values are credentials or one-time codes; the log keeps only their hash8. */
export const SECRET_QUERY_KEYS = new Set([
  'access_token', 'api_key', 'apikey', 'client_secret', 'code', 'code_verifier', 'key', 'password', 'refresh_token',
  'secret', 'sig', 'signature', 'token',
]);

/**
 * @typedef {{ seq: number, at: string, provider: string, method: string, path: string,
 *   query: Record<string, string>, auth: { scheme: string, hash8: string } | null, bodyBytes: number,
 *   status: number }} Call
 */

/** A log of calls, oldest first, with a sequence number per call. */
export function createCallLog() {
  /** @type {Call[]} */
  const calls = [];
  let seq = 0;
  return {
    /**
     * @param {{ provider: string, method: string, path: string, query: URLSearchParams,
     *   auth: { scheme: string, credentials: string } | null, bodyBytes: number, status: number }} call
     */
    record(call) {
      /** @type {Record<string, string>} */
      const query = {};
      for (const [key, value] of call.query) {
        query[key] = SECRET_QUERY_KEYS.has(key.toLowerCase()) ? `hash8:${hash8(value)}` : value;
      }
      calls.push({
        seq: ++seq,
        at: new Date().toISOString(),
        provider: call.provider,
        method: call.method,
        path: call.path,
        query,
        auth: call.auth ? { scheme: call.auth.scheme, hash8: hash8(call.auth.credentials) } : null,
        bodyBytes: call.bodyBytes,
        status: call.status,
      });
      if (calls.length > 10_000) calls.splice(0, calls.length - 10_000);
    },
    /** @param {{ provider?: string | null, since?: number }} [filter] */
    list(filter = {}) {
      return calls.filter((c) => (!filter.provider || c.provider === filter.provider) && c.seq > (filter.since ?? 0));
    },
    /** Forgets one provider's calls, or every call (and then numbering starts again at 1). @param {string} [provider] */
    clear(provider) {
      if (!provider) {
        calls.length = 0;
        seq = 0;
      }
      else for (let i = calls.length - 1; i >= 0; i--) if (calls[i]?.provider === provider) calls.splice(i, 1);
    },
  };
}
