import { sha256 } from '@noble/hashes/sha2.js';
import { bytesToHex, utf8ToBytes } from '@noble/hashes/utils.js';

/**
 * C2's whitespace class, the same in TypeScript and .NET. Never `\s`: JS and .NET disagree on U+0085 and U+FEFF.
 */
const WS = '[\\t\\n\\v\\f\\r \\u0085\\u00A0\\u1680\\u2000-\\u200A\\u2028\\u2029\\u202F\\u205F\\u3000\\uFEFF]';
const WS_RUN = new RegExp(`${WS}+`, 'g');
const WS_EDGES = new RegExp(`^${WS}+|${WS}+$`, 'g');

/**
 * C2 text normalization, used in block hashes and by the .NET citation checks: NFKC, curly quotes to straight,
 * en and em dashes to `-`, non-breaking spaces to spaces, runs of C2 whitespace to one space, trimmed.
 */
export function normalizeText(s: string): string {
  return s
    .normalize('NFKC')
    .replace(/[\u2018\u2019\u201A\u201B]/g, "'")
    .replace(/[\u201C\u201D\u201E\u201F]/g, '"')
    .replace(/[\u2013\u2014]/g, '-')
    .replace(/\u00A0/g, ' ')
    .replace(WS_RUN, ' ')
    .replace(WS_EDGES, '');
}

/**
 * `s` without any of `chars` at its end. Unlike `/[\n]+$/`, which reads a long run of them that isn't at the end again
 * from each character in it, this is linear. For all whitespace, `trimEnd()` is.
 */
export function dropEnd(s: string, chars: string): string {
  let end = s.length;
  while (end > 0 && chars.includes(s[end - 1]!)) end--;
  return s.slice(0, end);
}

/** An attribute value as text: strings as they are, anything else (an object a client wrote) as ''. */
export function str(value: unknown): string {
  return typeof value === 'string' ? value : '';
}

/** JSON with object keys sorted, so equal documents always hash alike. */
export function canonicalJson(value: unknown): string {
  if (Array.isArray(value)) return `[${value.map(canonicalJson).join(',')}]`;
  if (value && typeof value === 'object') {
    const entries = Object.entries(value as Record<string, unknown>)
      .filter(([, v]) => v !== undefined)
      .sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0));
    return `{${entries.map(([k, v]) => `${JSON.stringify(k)}:${canonicalJson(v)}`).join(',')}}`;
  }
  return JSON.stringify(value) ?? 'null';
}

/** Lowercase hex sha256 of the UTF-8 bytes of `s`. Synchronous, and the same in browsers and in Node. */
export function sha256Hex(s: string): string {
  return bytesToHex(sha256(utf8ToBytes(s)));
}

/**
 * What a link may point to (C2): the `http:`, `https:`, `mailto:` and `arxtic-*:` schemes, and same-document
 * `#fragment` links. Anything else, including other relative URLs, loses its href.
 */
const ALLOWED_HREF = /^(?:https?:|mailto:|arxtic-[a-z]+:)/i;
const FRAGMENT = /^#[\p{L}\p{N}_\-.:~%]*$/u;
// eslint-disable-next-line no-control-regex
const CONTROL = /[\u0000-\u001F\u007F-\u009F]/;

/** Whether a link may keep this href. */
export function isAllowedHref(href: unknown): href is string {
  return typeof href === 'string' && !CONTROL.test(href) && (ALLOWED_HREF.test(href) || FRAGMENT.test(href));
}
