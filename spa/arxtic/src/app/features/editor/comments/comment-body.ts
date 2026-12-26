/**
 * Comment bodies are plain text (C19.6): `http(s)` URLs become links, and C2's mentions
 * (`@[label](arxtic-user:<id>)`, `@[label](arxtic-document:<id>)`) show as their label. Nothing is ever read as HTML
 * or Markdown; the parts are rendered with interpolation.
 */

export type BodyPart =
  | { kind: 'text'; text: string }
  | { kind: 'link'; text: string; href: string }
  | { kind: 'mention'; mention: 'user' | 'document'; id: string; label: string };

/** Labels are only for display, and cut to 100 characters (C19.6). */
export const MAX_MENTION_LABEL = 100;

const UUID = '[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}';
// A mention (its label may hold any character but `]` and line breaks), or a URL up to whitespace or `<`.
const TOKEN = new RegExp(
  `@\\[([^\\]\\n]{1,200})\\]\\(arxtic-(user|document):(${UUID})\\)|https?:\\/\\/[^\\s<>"]+`,
  'gi'
);
/** Characters that usually end a sentence rather than a URL. */
const TRAILING = /[.,;:!?'")\]]+$/;

export function bodyParts(body: string): BodyPart[] {
  const parts: BodyPart[] = [];
  const text = (value: string) => {
    if (!value) return;
    const last = parts[parts.length - 1];
    if (last?.kind === 'text') last.text += value;
    else parts.push({ kind: 'text', text: value });
  };
  let at = 0;
  for (const match of body.matchAll(TOKEN)) {
    const index = match.index ?? 0;
    text(body.slice(at, index));
    const [whole, label, kind, id] = match;
    if (label !== undefined && kind && id) {
      parts.push({
        kind: 'mention',
        mention: kind.toLowerCase() as 'user' | 'document',
        id: id.toLowerCase(),
        label: label.slice(0, MAX_MENTION_LABEL),
      });
      at = index + whole.length;
      continue;
    }
    // A URL: closing punctuation stays text, except a `)` the URL opened.
    let url = whole;
    const trailing = TRAILING.exec(url)?.[0] ?? '';
    url = url.slice(0, url.length - trailing.length);
    let rest = trailing;
    if (rest.startsWith(')') && (url.match(/\(/g)?.length ?? 0) > (url.match(/\)/g)?.length ?? 0)) {
      url += ')';
      rest = rest.slice(1);
    }
    if (isHttpUrl(url)) parts.push({ kind: 'link', text: url, href: url });
    else text(url);
    text(rest);
    at = index + whole.length;
  }
  text(body.slice(at));
  return parts;
}

function isHttpUrl(value: string): boolean {
  try {
    const url = new URL(value);
    return url.protocol === 'http:' || url.protocol === 'https:';
  } catch {
    return false;
  }
}

/** A person picked from the mention menu while writing: `@label` in the text stands for them. */
export interface PickedMention {
  id: string;
  label: string;
}

/** A label as it goes into the mention syntax: no brackets or line breaks, at most 100 characters. */
export function mentionLabel(name: string): string {
  return (
    name
      .replace(/[[\]\n\r]+/g, ' ')
      .replace(/ {2,}/g, ' ')
      .trim() || $localize`Someone`
  ).slice(0, MAX_MENTION_LABEL);
}

/**
 * What the composer shows becomes the body sent: each `@label` of a picked person becomes C2's mention syntax.
 * Longer labels go first, so "@Ada Lovelace" isn't taken for "@Ada".
 */
export function toBody(text: string, picked: readonly PickedMention[]): string {
  const byLength = [...picked].sort((a, b) => b.label.length - a.label.length);
  if (byLength.length === 0) return text;
  const pattern = new RegExp(
    `@(${byLength.map((p) => escapeRegExp(p.label)).join('|')})(?![\\p{L}\\p{N}_])`,
    'gu'
  );
  return text.replace(pattern, (whole, label: string) => {
    const person = byLength.find((p) => p.label === label);
    return person ? `@[${label}](arxtic-user:${person.id})` : whole;
  });
}

/** The other way, for editing a comment: its mentions show as `@label`, and are picked already. */
export function fromBody(body: string): { text: string; picked: PickedMention[] } {
  const picked: PickedMention[] = [];
  let text = '';
  for (const part of bodyParts(body)) {
    if (part.kind === 'mention') {
      const label = mentionLabel(part.label);
      if (part.mention === 'user' && !picked.some((p) => p.id === part.id))
        picked.push({ id: part.id, label });
      text += part.mention === 'user' ? `@${label}` : `@[${label}](arxtic-document:${part.id})`;
    } else {
      text += part.text;
    }
  }
  return { text, picked };
}

function escapeRegExp(value: string): string {
  return value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}
