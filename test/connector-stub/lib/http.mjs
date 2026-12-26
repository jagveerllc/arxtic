// @ts-check
// Small HTTP helpers for the stub and its providers.
import { createHash } from 'node:crypto';

/** The largest request body the stub reads, in bytes. */
export const MAX_BODY_BYTES = 25 * 1024 * 1024;

/**
 * The request's body, at most `limit` bytes (a longer one rejects).
 * @param {import('node:http').IncomingMessage} req
 * @param {number} [limit]
 * @returns {Promise<Buffer>}
 */
export function readBody(req, limit = MAX_BODY_BYTES) {
  return new Promise((resolve, reject) => {
    /** @type {Buffer[]} */
    const chunks = [];
    let size = 0;
    req.on('data', (/** @type {Buffer} */ chunk) => {
      size += chunk.length;
      if (size > limit) {
        reject(new Error(`Request body over ${limit} bytes.`));
        req.destroy();
        return;
      }
      chunks.push(chunk);
    });
    req.on('end', () => resolve(Buffer.concat(chunks)));
    req.on('error', reject);
  });
}

/**
 * Sends `body` as JSON (or nothing when it's undefined).
 * @param {import('node:http').ServerResponse} res
 * @param {number} status
 * @param {unknown} [body]
 * @param {Record<string, string>} [headers]
 */
export function sendJson(res, status, body, headers = {}) {
  if (body === undefined) {
    res.writeHead(status, headers);
    res.end();
    return;
  }
  res.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8', ...headers });
  res.end(JSON.stringify(body));
}

/**
 * @param {import('node:http').ServerResponse} res
 * @param {number} status
 * @param {string} text
 * @param {string} [contentType]
 * @param {Record<string, string>} [headers]
 */
export function sendText(res, status, text, contentType = 'text/plain; charset=utf-8', headers = {}) {
  res.writeHead(status, { 'Content-Type': contentType, ...headers });
  res.end(text);
}

/**
 * A 302 to `location`.
 * @param {import('node:http').ServerResponse} res
 * @param {string} location
 */
export function redirect(res, location) {
  res.writeHead(302, { Location: location });
  res.end();
}

/**
 * An `Authorization` header split into its scheme and credentials, or null. A value without a scheme (Linear's bare API
 * key) is all credentials, with an empty scheme, so the call log never shows it.
 * @param {string | undefined} header
 * @returns {{ scheme: string, credentials: string } | null}
 */
export function parseAuthorization(header) {
  if (!header) return null;
  const space = header.indexOf(' ');
  if (space <= 0) return { scheme: '', credentials: header.trim() };
  return { scheme: header.slice(0, space).trim(), credentials: header.slice(space + 1).trim() };
}

/**
 * The first 8 hex characters of a value's SHA-256: tells tokens apart in the call log without showing them.
 * @param {string} value
 */
export function hash8(value) {
  return createHash('sha256').update(value, 'utf8').digest('hex').slice(0, 8);
}

/**
 * A form or JSON body as an object of strings (arrays and objects of JSON kept as they are).
 * @param {Buffer} body
 * @param {string | undefined} contentType
 * @returns {Record<string, any>}
 */
export function parseFields(body, contentType) {
  const text = body.toString('utf8');
  if ((contentType ?? '').toLowerCase().includes('json')) {
    try {
      const parsed = JSON.parse(text || '{}');
      return parsed && typeof parsed === 'object' ? parsed : {};
    } catch {
      return {};
    }
  }
  return Object.fromEntries(new URLSearchParams(text));
}
