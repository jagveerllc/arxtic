// @ts-check
// Signing as each provider signs its webhooks (CONTRACTS C34.3, C38.3, C40.2), and delivery to Arxtic. The secret
// is the test's, passed per delivery; the stub never keeps it.
import { createHmac } from 'node:crypto';

/**
 * Hex HMAC-SHA256 of `body` with the secret's UTF-8 bytes.
 * @param {string} secret
 * @param {string | Buffer} body
 */
export function hmacSha256Hex(secret, body) {
  return createHmac('sha256', Buffer.from(secret, 'utf8')).update(body).digest('hex');
}

/**
 * GitHub's `X-Hub-Signature-256` (and Jira's `X-Hub-Signature`): `sha256=<hex>`.
 * @param {string} secret
 * @param {string | Buffer} body
 */
export function hubSignature(secret, body) {
  return `sha256=${hmacSha256Hex(secret, body)}`;
}

/**
 * Slack's `X-Slack-Signature`: `v0=<hex HMAC of "v0:<timestamp>:<body>">`.
 * @param {string} secret
 * @param {string | number} timestamp
 * @param {string} body
 */
export function slackSignature(secret, timestamp, body) {
  return `v0=${hmacSha256Hex(secret, `v0:${timestamp}:${body}`)}`;
}

/**
 * Posts a delivery and answers its status. `url` wins; else `base` + `path`.
 * @param {{ url?: string, base: string, path: string, headers?: Record<string, string>, body: string | Buffer }} delivery
 * @returns {Promise<{ url: string, status: number }>}
 */
export async function deliver({ url, base, path, headers = {}, body }) {
  const target = url ?? `${base.replace(/\/$/, '')}${path}`;
  const response = await fetch(target, { method: 'POST', headers, body });
  await response.arrayBuffer();
  return { url: target, status: response.status };
}
