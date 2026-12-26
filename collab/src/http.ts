// HTTP plumbing for the internal API: RFC 9457 problems, JSON bodies with a size limit, and the bearer secret
// compared in constant time.
import { createHash, timingSafeEqual } from 'node:crypto';
import type { IncomingMessage, ServerResponse } from 'node:http';
import { malformedText } from './storage-text.js';

/**
 * Problem types (C7). not-found, invalid-request, conflict, already-applied (409: a retried change that is done)
 * and too-large-to-convert (413) are the caller's; unauthorized, unavailable (503; on a change route: applied,
 * not yet stored) and internal are the service's.
 */
export type ProblemType =
  | 'not-found'
  | 'section-not-found'
  | 'invalid-request'
  | 'conflict'
  | 'already-applied'
  | 'too-large-to-convert'
  | 'unauthorized'
  | 'unavailable'
  | 'internal';

const TITLES: Record<ProblemType, string> = {
  'not-found': 'Not found',
  'section-not-found': 'Section not found',
  'invalid-request': 'Invalid request',
  conflict: 'Conflict',
  'already-applied': 'Already applied',
  'too-large-to-convert': 'Too large to convert',
  unauthorized: 'Unauthorized',
  unavailable: 'Service unavailable',
  internal: 'Internal error',
};

export class HttpError extends Error {
  constructor(
    readonly status: number,
    readonly type: ProblemType,
    readonly detail: string,
    readonly extra: Record<string, unknown> = {},
  ) {
    super(detail);
    this.name = 'HttpError';
  }
}

export const invalid = (detail: string) => new HttpError(400, 'invalid-request', detail);

export function sendJson(res: ServerResponse, status: number, body?: unknown, headers: Record<string, string> = {}): void {
  if (body === undefined) {
    res.writeHead(status, { 'Cache-Control': 'no-store', ...headers });
    res.end();
    return;
  }
  const json = JSON.stringify(body);
  res.writeHead(status, {
    'Content-Type': 'application/json; charset=utf-8',
    'Content-Length': Buffer.byteLength(json),
    'Cache-Control': 'no-store',
    ...headers,
  });
  res.end(json);
}

export function sendProblem(res: ServerResponse, error: HttpError, headers: Record<string, string> = {}): void {
  const json = JSON.stringify({ type: error.type, title: TITLES[error.type], status: error.status, detail: error.detail, ...error.extra });
  res.writeHead(error.status, {
    'Content-Type': 'application/problem+json; charset=utf-8',
    'Content-Length': Buffer.byteLength(json),
    'Cache-Control': 'no-store',
    ...headers,
  });
  res.end(json);
}

export function sendText(res: ServerResponse, status: number, contentType: string, body: string): void {
  res.writeHead(status, {
    'Content-Type': contentType,
    'Content-Length': Buffer.byteLength(body),
    'Cache-Control': 'no-store',
    'X-Content-Type-Options': 'nosniff',
  });
  res.end(body);
}

/** The request body as JSON; 413 past `maxBytes`, 400 when it isn't JSON. An empty body reads as {}. */
export async function readJson(req: IncomingMessage, maxBytes: number): Promise<unknown> {
  const declared = Number(req.headers['content-length']);
  if (Number.isFinite(declared) && declared > maxBytes) {
    req.resume();
    throw new HttpError(413, 'invalid-request', `The request body is larger than ${maxBytes} bytes.`);
  }
  const chunks: Buffer[] = [];
  let size = 0;
  for await (const chunk of req) {
    size += (chunk as Buffer).length;
    if (size > maxBytes) {
      req.resume();
      throw new HttpError(413, 'invalid-request', `The request body is larger than ${maxBytes} bytes.`);
    }
    chunks.push(chunk as Buffer);
  }
  if (!size) return {};
  const json = Buffer.concat(chunks).toString('utf8');
  let body: unknown;
  try {
    body = JSON.parse(json);
  } catch {
    throw invalid('The request body is not valid JSON.');
  }
  // In UTF-8 JSON these values can only arrive as escapes. Check the decoded strings so pairs and
  // literal backslashes remain valid, without walking large documents on the common path.
  if (/\\u(?:0000|[dD][89a-fA-F])/.test(json) && malformedText(body)) throw invalid('Text contains NUL or a lone UTF-16 surrogate.');
  return body;
}

const digest = (s: string) => createHash('sha256').update(s, 'utf8').digest();

/** Bearer <secret>, compared in constant time (hashes first, so lengths don't leak either). */
export function hasBearerSecret(req: IncomingMessage, secret: string): boolean {
  const header = req.headers.authorization;
  if (typeof header !== 'string' || !header.startsWith('Bearer ')) return false;
  return timingSafeEqual(digest(header.slice('Bearer '.length)), digest(secret));
}
