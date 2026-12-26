// The Arxtic Markdown dialect (CONTRACTS C2) beyond CommonMark and GFM: block tokenizers for live sections,
// Mermaid fences, GitHub alerts and <details>; inline tokenizers for mentions and raw HTML; and the renderers
// that write them back. Each piece is spread into its node's extension config, so the editor's Markdown
// extension and doc-core's own parser see the same syntax.
import { Extension, Mark, decodeHtmlEntities, encodeHtmlEntities, type JSONContent, type MarkdownParseHelpers, type MarkdownToken, type MarkdownTokenizer } from '@tiptap/core';
import { exportPath, importRef, markdownDestination } from './refs.js';
import { dropEnd, isAllowedHref, str } from './text.js';
import { MENTION_KINDS, type CalloutTone, type MentionKind } from './types.js';
import { canonicalWhiteboard } from './whiteboard.js';

type Helpers = MarkdownParseHelpers;
type RenderHelpers = { renderChildren: (nodes: JSONContent | JSONContent[], separator?: string) => string };

/** Block IDs, file IDs and mention IDs in Markdown: short and URL-safe. */
const SAFE_ID = '[A-Za-z0-9_-]{1,64}';
const UUID = '[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}';

/** The first line of `src`, without its line break. */
function firstLine(src: string): string {
  const nl = src.indexOf('\n');
  return nl < 0 ? src : src.slice(0, nl);
}

/** Where the paragraph at the start of `src` ends: at its first blank line, or at the end. */
function paragraphEnd(src: string): number {
  const m = /\n[ \t]*(?:\n|$)/.exec(src);
  return m ? m.index : src.length;
}

/**
 * marked asks a block extension where the next block may start inside `src` (it passes the source from its
 * second character), so a paragraph stops there. Only line starts count, and only up to the paragraph's end:
 * looking further would make every paragraph scan the rest of the document.
 */
const lineStart = (pattern: RegExp) => {
  const re = new RegExp(`\\n${pattern.source}`, pattern.flags.replace('g', ''));
  return (src: string): number => {
    const m = re.exec(src.slice(0, paragraphEnd(src) + 1));
    return m ? m.index + 1 : -1;
  };
};

/** The lines of `src` from the start, while `keep(line, index)` holds, as one string. */
function takeLines(src: string, keep: (line: string, index: number) => boolean): { lines: string[]; raw: string } {
  const lines: string[] = [];
  let at = 0;
  while (at <= src.length) {
    const nl = src.indexOf('\n', at);
    const line = src.slice(at, nl < 0 ? src.length : nl);
    if (!keep(line, lines.length)) break;
    lines.push(line);
    if (nl < 0) break;
    at = nl + 1;
  }
  return { lines, raw: lines.join('\n') };
}

const FENCE_OPEN = /^ {0,3}(`{3,}|~{3,})(.*)$/;
/**
 * How deep live sections, callouts and <details> may nest before an opener is read as text. Each level is lexed
 * recursively, so without a limit, crafted input could exhaust the stack.
 */
const MAX_DEPTH = 16;
let depth = 0;

/** Lexes a container's body one level deeper; undefined past MAX_DEPTH. */
function nested<T>(lex: () => T): T | undefined {
  if (depth >= MAX_DEPTH) return undefined;
  depth++;
  try {
    return lex();
  } finally {
    depth--;
  }
}

/** The closing line of a fence opened by `fence` (its run of backticks or tildes). */
const fenceCloser = (fence: string) => new RegExp(`^ {0,3}${fence[0] === '`' ? '`' : '~'}{${fence.length},}[ \\t]*$`);

/**
 * Pairs the line-anchored markers of one kind in `src` (live sections or <details>), as the serializer writes
 * them, outside fenced code: each opener with the closer that ends it, innermost first. Returns the length of
 * each paired opener's block, keyed by the opener's distance from the end of `src`, so a later, shorter suffix
 * of the same source can look itself up in O(1).
 */
function pairMarkers(src: string, opener: RegExp, closer: RegExp): Map<number, number> {
  const lengths = new Map<number, number>();
  const open: number[] = [];
  let fence: RegExp | null = null;
  let at = 0;
  while (at <= src.length) {
    const nl = src.indexOf('\n', at);
    const lineEnd = nl < 0 ? src.length : nl;
    const line = src.slice(at, lineEnd);
    if (fence) {
      if (fence.test(line)) fence = null;
    } else {
      const f = FENCE_OPEN.exec(line);
      if (f && !(f[1]![0] === '`' && f[2]!.includes('`'))) fence = fenceCloser(f[1]!);
      else if (opener.test(line)) open.push(at);
      else if (closer.test(line) && open.length) {
        const start = open.pop()!;
        lengths.set(src.length - start, lineEnd - start);
      }
    }
    if (nl < 0) break;
    at = nl + 1;
  }
  return lengths;
}

/**
 * The marker pairing of the source marked is lexing. marked passes every block tokenizer the `tokens` array of
 * the current `blockTokens` call, so it identifies the source; within one call each `src` is a suffix of the
 * first. The pairing is computed once per call, so unclosed or deeply repeated markers stay linear.
 */
function pairedLength(cache: WeakMap<object, { length: number; pairs: Map<number, number> }>, src: string, tokens: unknown, opener: RegExp, closer: RegExp): number | undefined {
  const key = typeof tokens === 'object' && tokens ? tokens : null;
  let entry = key ? cache.get(key) : undefined;
  if (!entry || src.length > entry.length) {
    entry = { length: src.length, pairs: pairMarkers(src, opener, closer) };
    if (key) cache.set(key, entry);
  }
  return entry.pairs.get(src.length);
}

const emptyParagraph: JSONContent = { type: 'paragraph' };
const blockChildren = (h: Helpers, tokens: MarkdownToken[] | undefined): JSONContent[] => {
  const children = (h.parseBlockChildren ?? h.parseChildren)(tokens ?? []);
  return children.length ? children : [emptyParagraph];
};

/** A container's body without the blank lines around it (they would read as empty paragraphs). */
const trimBlankLines = (s: string) => {
  const body = s.replace(/^(?:[ \t]*\n)+/, '');
  const blank = body.indexOf('\n', dropEnd(body, ' \t\n').length);
  return blank < 0 ? body : body.slice(0, blank);
};

/** Prefixes every line, as a blockquote does (`>` alone on empty lines). */
const quoteLines = (text: string): string =>
  text
    .split('\n')
    .map((line) => (line.trim() === '' ? '>' : `> ${line}`))
    .join('\n');

// ---- Live sections: <!-- live:<uuid> --> ... <!-- /live --> -------------------------------------------------

const SECTION_ID = new RegExp(`^${UUID}$`);
const LIVE_OPEN = new RegExp(`^ {0,3}<!-- live:(${UUID}) -->[ \\t]*$`);
const LIVE_CLOSE = /^ {0,3}<!-- \/live -->[ \t]*$/;
const livePairs = new WeakMap<object, { length: number; pairs: Map<number, number> }>();

const liveSectionTokenizer: MarkdownTokenizer = {
  name: 'liveSection',
  level: 'block',
  start: lineStart(/ {0,3}<!-- live:/),
  tokenize(src, tokens, lexer) {
    const first = firstLine(src);
    const open = LIVE_OPEN.exec(first);
    if (!open) return undefined;
    // A nested marker (invalid, unwrapped later) pairs first, so this one ends at its own closer.
    const length = pairedLength(livePairs, src, tokens, LIVE_OPEN, LIVE_CLOSE);
    if (length === undefined) return undefined;
    const raw = src.slice(0, length);
    const body = raw.slice(first.length + 1, Math.max(first.length + 1, raw.lastIndexOf('\n')));
    const children = nested(() => lexer.blockTokens(trimBlankLines(body)));
    if (!children) return undefined;
    return { type: 'liveSection', raw, sectionId: open[1]!.toLowerCase(), tokens: children };
  },
};

export const liveSectionMarkdown = {
  markdownTokenizer: liveSectionTokenizer,
  parseMarkdown(token: MarkdownToken, h: Helpers) {
    return h.createNode('liveSection', { sectionId: token['sectionId'] }, blockChildren(h, token.tokens));
  },
  renderMarkdown(node: JSONContent, h: RenderHelpers) {
    const body = h.renderChildren(node.content ?? [], '\n\n');
    const sectionId = node.attrs?.['sectionId'];
    // A section ID is written into an HTML comment; anything but a UUID could end it early.
    if (typeof sectionId !== 'string' || !SECTION_ID.test(sectionId)) return body;
    return `<!-- live:${sectionId} -->\n\n${body ? `${body}\n\n` : ''}<!-- /live -->`;
  },
};

// ---- Embedded sections: <!-- arxtic:embed <uuid> --> on a line of its own (C42.1) --------------------------

const EMBED_LINE = new RegExp(`^ {0,3}<!-- arxtic:embed (${UUID}) -->[ \\t]*$`);

const sectionEmbedTokenizer: MarkdownTokenizer = {
  name: 'sectionEmbed',
  level: 'block',
  start: lineStart(/ {0,3}<!-- arxtic:embed /),
  tokenize(src) {
    const line = firstLine(src);
    const m = EMBED_LINE.exec(line);
    // A marker whose ID isn't a UUID is raw HTML, so literal text (C2).
    if (!m) return undefined;
    return { type: 'sectionEmbed', raw: line, sectionId: m[1]!.toLowerCase() };
  },
};

export const sectionEmbedMarkdown = {
  markdownTokenizer: sectionEmbedTokenizer,
  parseMarkdown(token: MarkdownToken, h: Helpers) {
    return h.createNode('sectionEmbed', { sectionId: token['sectionId'] });
  },
  renderMarkdown(node: JSONContent) {
    const sectionId = node.attrs?.['sectionId'];
    // The ID goes into an HTML comment; anything but a UUID could end it early, and isn't an embed anyway.
    return typeof sectionId === 'string' && SECTION_ID.test(sectionId) ? `<!-- arxtic:embed ${sectionId} -->` : '';
  },
};

// ---- Inline starts --------------------------------------------------------------------------------------

/** How far an inline tokenizer looks ahead for its opening characters. */
const INLINE_WINDOW = 512;

/**
 * An inline `start` that looks only `INLINE_WINDOW` characters ahead. marked calls every inline extension's
 * `start` at every text token of a paragraph; a search to the paragraph's end each time is quadratic. When
 * nothing is near, the text is cut at the window's last whitespace (cutting text only splits a text token), and
 * the next search starts there.
 */
export function inlineStart(find: (src: string) => number): (src: string) => number {
  return (src) => {
    if (src.length <= INLINE_WINDOW) return find(src);
    const window = src.slice(0, INLINE_WINDOW);
    const i = find(window);
    if (i >= 0) return i;
    const ws = Math.max(window.lastIndexOf(' '), window.lastIndexOf('\n'));
    // The window's end minus a few characters, so an opener split at the edge is found next time.
    return ws > 0 ? ws : INLINE_WINDOW - 8;
  };
}

// ---- Guards around Tiptap's own tokenizers ----------------------------------------------------------------

/**
 * Wraps a block tokenizer that would otherwise look at the whole rest of the document on every call: it runs
 * only when `firstLine` matches the first non-blank line, and sees only the source up to `extent(src)`, which
 * must reach at least as far as the block it reads.
 */
export function guardTokenizer(
  tokenizer: MarkdownTokenizer,
  opts: { firstLine: RegExp; extent: (src: string) => number; startLines?: number },
): MarkdownTokenizer {
  const { start } = tokenizer;
  return {
    ...tokenizer,
    start:
      typeof start === 'function' && opts.startLines
        ? (src: string) => {
            // Only the first lines matter to where such a block may start.
            let end = -1;
            for (let k = 0; k < opts.startLines! && end < src.length; k++) {
              const nl = src.indexOf('\n', end + 1);
              end = nl < 0 ? src.length : nl;
            }
            return start(src.slice(0, end + 1));
          }
        : start,
    tokenize(src, tokens, lexer) {
      const lead = /^(?:[ \t]*\n)*/.exec(src)![0].length;
      if (!opts.firstLine.test(firstLine(src.slice(lead)))) return undefined;
      return tokenizer.tokenize(src.slice(0, opts.extent(src)), tokens, lexer);
    },
  };
}

/** A table row's cells, as GFM counts them: split on pipes that aren't escaped, without the outer ones. */
export function tableCellCount(line: string): number {
  let row = line.trim();
  if (row.startsWith('|')) row = row.slice(1);
  if (row.endsWith('|') && !row.endsWith('\\|')) row = row.slice(0, -1);
  let count = 1;
  for (let i = 0; i < row.length; i++) {
    if (row[i] === '\\') i++;
    else if (row[i] === '|') count++;
  }
  return count;
}

/** Whether a table may start at `src`: its header row has exactly as many cells as its delimiter row has columns. */
function gfmTableHead(src: string): boolean {
  const lines = src.replace(/^(?:[ \t]*\n)*/, '').split('\n');
  return lines.length >= 2 && tableCellCount(lines[0]!) === tableCellCount(lines[1]!);
}

/**
 * Tables only as GFM reads them: a header row with more or fewer cells than its delimiter row isn't a table, so it
 * stays a paragraph with all its text. (Tiptap's tokenizer would read it as a garbled table and lose cells.)
 */
export function gfmTable(tokenizer: MarkdownTokenizer): MarkdownTokenizer {
  const { start } = tokenizer;
  return {
    ...tokenizer,
    start:
      typeof start === 'function'
        ? (src: string) => {
            const at = start(src);
            return at >= 0 && !gfmTableHead(src.slice(at)) ? -1 : at;
          }
        : start,
    tokenize(src, tokens, lexer) {
      return gfmTableHead(src) ? tokenizer.tokenize(src, tokens, lexer) : undefined;
    },
  };
}

/** A table runs to its first blank line. */
export const tableExtent = (src: string): number => {
  const lead = /^(?:[ \t]*\n)*/.exec(src)![0].length;
  return lead + paragraphEnd(src.slice(lead));
};

const TASK_ITEM = /^[ \t]*[-+*][ \t]+\[[ xX]\]/;

/** A task list runs until a blank line followed by a line that is neither indented nor a task item. */
export const taskListExtent = (src: string): number => {
  const re = /\n[ \t]*\n(?=[^ \t\n])/g;
  for (let m = re.exec(src); m; m = re.exec(src)) {
    const next = firstLine(src.slice(re.lastIndex));
    if (!TASK_ITEM.test(next)) return m.index;
  }
  return src.length;
};

const BARE_BOX = /^[ \t]*[-+*][ \t]+\[[ xX]\]$/;

/** Reads `- [ ]` with nothing after it, not even a space, as an empty task too (outside fenced code). */
export function bareTasks(tokenizer: MarkdownTokenizer): MarkdownTokenizer {
  return {
    ...tokenizer,
    tokenize(src, tokens, lexer) {
      const added: number[] = [];
      let at = 0;
      let fence: RegExp | null = null;
      const lines = src.split('\n').map((line) => {
        const text = line.trim();
        if (fence) {
          if (fence.test(text)) fence = null;
        } else {
          const open = /^(`{3,}|~{3,})/.exec(text);
          if (open) fence = fenceCloser(open[1]!);
          else if (BARE_BOX.test(line)) {
            line += ' ';
            added.push(at + line.length - 1);
          }
        }
        at += line.length + 1;
        return line;
      });
      const token = tokenizer.tokenize(added.length ? lines.join('\n') : src, tokens, lexer);
      if (!token?.raw || !added.length) return token;
      // marked goes on after `raw`, so it is what the source had.
      const length = token.raw.length;
      return { ...token, raw: src.slice(0, length - added.filter((space) => space < length).length) };
    },
  };
}

const isEmptyParagraph = (node: JSONContent | undefined): boolean => node?.type === 'paragraph' && !node.content?.length;

/** Blocks that a line under them could belong to, and blocks whose first line could belong to the block above. */
const OPEN_ENDED = new Set(['bulletList', 'orderedList', 'taskList', 'blockquote', 'callout', 'table']);
const JOINS_ABOVE = new Set(['image', 'table', 'blockquote', 'callout']);

/**
 * How a list item writes its blocks: right under each other, with a blank line where the lower one would otherwise be
 * read as part of the upper one. A divider would underline a heading, a picture would go on with a quote, and a table in
 * a task or a list that starts at 3 or with an empty item would go on with a paragraph. (Nothing follows a blank line
 * under a bare marker.)
 */
export function itemHelpers<H extends { renderChild?: (node: JSONContent, index: number) => string }>(item: JSONContent, h: H): H {
  const { renderChild } = h;
  if (!renderChild) return h;
  return {
    ...h,
    renderChild(child: JSONContent, index: number) {
      const above = item.content![index - 1]!;
      const type = child.type ?? '';
      const empty = isEmptyParagraph(above);
      const blank =
        !(index === 1 && empty && item.type === 'listItem') &&
        (type === 'horizontalRule' ||
          (type === 'orderedList' && child.attrs?.['start'] !== 1) ||
          (/List$/.test(type) && type !== 'taskList' && isEmptyParagraph(child.content?.[0]?.content?.[0])) ||
          (type === 'table' && item.type === 'taskItem') ||
          (index > 1 && empty) ||
          (OPEN_ENDED.has(above.type ?? '') && JOINS_ABOVE.has(type)));
      return `${blank ? '\n' : ''}${renderChild(child, index)}`;
    },
  };
}

/** Columns line up to this width. A longer cell pushes its own row out, and doesn't make every other row as long. */
const MAX_COLUMN_WIDTH = 80;

/** A cell on one line: its line breaks as `<br>`, its pipes escaped. */
const cellMarkdown = (cell: JSONContent, h: RenderHelpers): string =>
  (cell.content ?? [])
    .map((block) => h.renderChildren([block]))
    .join('\n')
    .replace(/[^\S\r\n]+/g, ' ')
    .replace(/ ?\r?\n ?/g, '<br>')
    .replace(/\s+/g, ' ')
    .trim()
    .replace(/\\.|\|/g, (match) => (match === '|' ? '\\|' : match));

/**
 * A GFM table, its columns lined up. The first row is the header if any of its cells is one, else the header is empty.
 * A row with fewer cells than the header stays short: GFM reads the missing ones as empty.
 */
export function tableMarkdown(table: JSONContent, h: RenderHelpers): string {
  const columns: { width: number; align?: unknown }[] = [];
  const rows = (table.content ?? []).map((row) =>
    (row.content ?? []).map((cell, i) => {
      const text = cellMarkdown(cell, h);
      const column = (columns[i] ??= { width: 3 });
      column.width = Math.min(MAX_COLUMN_WIDTH, Math.max(column.width, text.length));
      column.align ??= cell.attrs?.['align'];
      return text;
    }),
  );
  if (!columns.length) return '';
  const line = (cells: string[]) => `| ${cells.map((text, i) => text.padEnd(columns[i]!.width)).join(' | ')} |`;
  const header = table.content![0]!.content?.some((cell) => cell.type === 'tableHeader') ? rows.shift()! : [];
  const rule = columns.map(({ width, align }) => {
    const dashes = '-'.repeat(width);
    if (align === 'left') return `:${dashes}`;
    if (align === 'right') return `${dashes}:`;
    return align === 'center' ? `:${dashes}:` : dashes;
  });
  return [line(columns.map((_, i) => header[i] ?? '')), `| ${rule.join(' | ')} |`, ...rows.map(line)].join('\n');
}

export const TABLE_FIRST_LINE = /\|/;
export const TASK_FIRST_LINE = TASK_ITEM;

// ---- Fenced code, and ```mermaid fences -------------------------------------------------------------------

interface Fence {
  raw: string;
  info: string;
  body: string;
}

/** A fenced code block at the start of `src`, as CommonMark reads it (an unclosed fence runs to the end). */
function scanFence(src: string): Fence | undefined {
  const open = /^( {0,3})(`{3,}|~{3,})(.*)$/.exec(firstLine(src));
  if (!open) return undefined;
  const indent = open[1]!.length;
  const fence = open[2]!;
  const info = open[3]!.trim();
  if (fence[0] === '`' && info.includes('`')) return undefined;
  const close = fenceCloser(fence);
  let closed = false;
  const { lines } = takeLines(src, (line, i) => {
    if (closed) return false;
    if (i > 0 && close.test(line)) closed = true;
    return true;
  });
  const content = lines.slice(1, closed ? -1 : undefined);
  const strip = new RegExp(`^ {0,${indent}}`);
  return { raw: lines.join('\n'), info, body: content.map((line) => line.replace(strip, '')).join('\n') };
}

/** A fence of backticks (at least three) longer than any run of them in the code, so the code can't close it. */
export function fenceFor(code: string): string {
  let longest = 2;
  // Run by run: a block may hold more of them than a call takes arguments.
  for (const [run] of code.matchAll(/`+/g)) longest = Math.max(longest, run.length);
  return '`'.repeat(longest + 1);
}

/** The code as a fenced block. */
export function codeFence(language: string, code: string): string {
  const fence = fenceFor(code);
  const info = language.replace(/[`\s]/g, '');
  return `${fence}${info}\n${dropEnd(code, '\n')}\n${fence}`;
}

const mermaidTokenizer: MarkdownTokenizer = {
  name: 'mermaid',
  level: 'block',
  start: lineStart(/ {0,3}(?:`{3,}|~{3,})[ \t]*mermaid\b/i),
  tokenize(src) {
    const fence = scanFence(src);
    if (!fence || fence.info.split(/\s+/)[0]!.toLowerCase() !== 'mermaid') return undefined;
    return { type: 'mermaid', raw: fence.raw, text: fence.body };
  },
};

export const mermaidMarkdown = {
  // Mermaid gets its own token type: marked's `code` token goes to codeBlock, whose handler runs first.
  markdownTokenName: 'mermaid',
  markdownTokenizer: mermaidTokenizer,
  parseMarkdown(token: MarkdownToken, h: Helpers) {
    return h.createNode('mermaid', { source: token.text ?? '' });
  },
  renderMarkdown(node: JSONContent) {
    return codeFence('mermaid', str(node.attrs?.['source']));
  },
};

const whiteboardTokenizer: MarkdownTokenizer = {
  name: 'whiteboard',
  level: 'block',
  start: lineStart(/ {0,3}(?:`{3,}|~{3,})[ \t]*whiteboard\b/i),
  tokenize(src) {
    const fence = scanFence(src);
    if (!fence || fence.info.split(/\s+/)[0]!.toLowerCase() !== 'whiteboard') return undefined;
    return { type: 'whiteboard', raw: fence.raw, text: fence.body };
  },
};

/** ```whiteboard fences hold a whiteboard's scene as JSON (C2); what doesn't fit is dropped on the way in. */
export const whiteboardMarkdown = {
  markdownTokenName: 'whiteboard',
  markdownTokenizer: whiteboardTokenizer,
  parseMarkdown(token: MarkdownToken, h: Helpers) {
    return h.createNode('whiteboard', { scene: canonicalWhiteboard(token.text ?? '') });
  },
  renderMarkdown(node: JSONContent) {
    return codeFence('whiteboard', canonicalWhiteboard(node.attrs?.['scene']));
  },
};

// ---- Images: ![alt](arxtic-file:<fileId>) -----------------------------------------------------------------

const FILE_HREF = new RegExp(`^arxtic-file:(${SAFE_ID})$`);

const escapeBrackets = (s: string) => s.replace(/[\\[\]]/g, '\\$&');
/** Text inside `[...]`: brackets escaped and HTML encoded, so other renderers can't read markup into it. */
const bracketText = (s: string) => escapeBrackets(encodeHtmlEntities(s));
const SAFE_ID_ONLY = new RegExp(`^${SAFE_ID}$`);

export const imageMarkdown = {
  parseMarkdown(token: MarkdownToken) {
    const href = String(token['href'] ?? '');
    const alt = decodeHtmlEntities(String(token.text ?? ''));
    const file = FILE_HREF.exec(href);
    if (file) return { type: 'image', attrs: { fileId: file[1], alt: alt || null } } satisfies JSONContent;
    // An archive import (C48) keeps a relative image as a placeholder for the caller to store.
    const ref = importRef(href, 'image');
    if (ref) return { type: 'image', attrs: { fileId: ref, alt: alt || null } } satisfies JSONContent;
    // Any other image becomes a link to it (if its scheme is allowed), so nothing is loaded from elsewhere.
    const text = alt || href;
    if (!text) return [];
    return isAllowedHref(href)
      ? ({ type: 'text', text, marks: [{ type: 'link', attrs: { href } }] } satisfies JSONContent)
      : ({ type: 'text', text } satisfies JSONContent);
  },
  renderMarkdown(node: JSONContent) {
    const fileId = node.attrs?.['fileId'];
    if (typeof fileId !== 'string' || !SAFE_ID_ONLY.test(fileId)) return '';
    // An archive export (C48) writes the image's path in the archive.
    const path = exportPath('file', fileId);
    if (path) return `![${bracketText(str(node.attrs?.['alt']))}](${markdownDestination(path)})`;
    return `![${bracketText(str(node.attrs?.['alt']))}](arxtic-file:${fileId})`;
  },
};

// ---- Callouts: GitHub alerts ------------------------------------------------------------------------------

const ALERT_TONES: Record<string, CalloutTone> = {
  NOTE: 'info',
  IMPORTANT: 'info',
  TIP: 'success',
  WARNING: 'warning',
  CAUTION: 'danger',
};
const TONE_ALERTS: Record<CalloutTone, string> = { info: 'NOTE', success: 'TIP', warning: 'WARNING', danger: 'CAUTION' };
const ALERT_OPEN = /^ {0,3}> ?\[!(NOTE|IMPORTANT|TIP|WARNING|CAUTION)\][ \t]*$/i;

const calloutTokenizer: MarkdownTokenizer = {
  name: 'callout',
  level: 'block',
  start: lineStart(/ {0,3}> ?\[!(?:NOTE|IMPORTANT|TIP|WARNING|CAUTION)\][ \t]*(?:\n|$)/i),
  tokenize(src, _tokens, lexer) {
    const open = ALERT_OPEN.exec(firstLine(src));
    if (!open) return undefined;
    const { lines, raw } = takeLines(src, (line) => /^ {0,3}>/.test(line));
    const inner = lines
      .slice(1)
      .map((line) => line.replace(/^ {0,3}> ?/, ''))
      .join('\n');
    const children = nested(() => lexer.blockTokens(trimBlankLines(inner)));
    if (!children) return undefined;
    return { type: 'callout', raw, tone: ALERT_TONES[open[1]!.toUpperCase()], tokens: children };
  },
};

export const calloutMarkdown = {
  markdownTokenizer: calloutTokenizer,
  parseMarkdown(token: MarkdownToken, h: Helpers) {
    return h.createNode('callout', { tone: token['tone'] ?? 'info' }, blockChildren(h, token.tokens));
  },
  renderMarkdown(node: JSONContent, h: RenderHelpers) {
    const tone = (node.attrs?.['tone'] as CalloutTone | undefined) ?? 'info';
    const body = h.renderChildren(node.content ?? [], '\n\n');
    return `> [!${TONE_ALERTS[tone] ?? 'NOTE'}]\n${quoteLines(body)}`;
  },
};

// ---- Details: <details><summary>...</summary> ... </details> -------------------------------------------------

const DETAILS_OPEN = /^ {0,3}<details(?:\s+open(?:\s*=\s*(?:""|''|"open"|'open'|open))?)?\s*>/i;
/** As the serializer writes it: `</details>` on a line of its own. */
const DETAILS_CLOSE = /^ {0,3}<\/details>[ \t]*$/i;
const detailsPairs = new WeakMap<object, { length: number; pairs: Map<number, number> }>();

const detailsTokenizer: MarkdownTokenizer = {
  name: 'details',
  level: 'block',
  start: lineStart(/ {0,3}<details[\s>]/i),
  tokenize(src, tokens, lexer) {
    const open = DETAILS_OPEN.exec(firstLine(src));
    if (!open) return undefined;
    // The matching </details> line, counting nested <details> and skipping fenced code.
    const length = pairedLength(detailsPairs, src, tokens, DETAILS_OPEN, DETAILS_CLOSE);
    if (length === undefined) return undefined;
    const raw = src.slice(0, length);
    let inner = raw.slice(open[0].length, raw.lastIndexOf('\n'));
    let summary = '';
    const sm = /^[ \t]*\n?[ \t]*<summary>([^\n]*?)<\/summary>[ \t]*(?:\n|$)/i.exec(inner);
    if (sm) {
      summary = sm[1]!.trim();
      inner = inner.slice(sm[0].length);
    }
    const children = nested(() => lexer.blockTokens(trimBlankLines(inner)));
    if (!children) return undefined;
    return { type: 'details', raw, summaryTokens: summary ? lexer.inlineTokens(summary) : [], tokens: children };
  },
};

// DetailsSummary and DetailsContent come with `:::` tokenizers from Tiptap; `null` switches them off (an
// `undefined` field would fall back to the parent extension's).
const off = null as unknown as undefined;

export const detailsMarkdown = {
  details: {
    markdownTokenizer: detailsTokenizer,
    parseMarkdown(token: MarkdownToken, h: Helpers) {
      return h.createNode('details', {}, [
        h.createNode('detailsSummary', {}, h.parseInline(token['summaryTokens'] ?? [])),
        h.createNode('detailsContent', {}, blockChildren(h, token.tokens)),
      ]);
    },
    renderMarkdown(node: JSONContent, h: RenderHelpers) {
      const summary = node.content?.find((c) => c.type === 'detailsSummary');
      const content = node.content?.find((c) => c.type === 'detailsContent');
      const summaryMd = summary ? h.renderChildren(summary.content ?? []).replace(/\s+/g, (run) => (run.includes('\n') ? ' ' : run)) : '';
      const body = content ? h.renderChildren(content.content ?? [], '\n\n') : '';
      return `<details>\n<summary>${summaryMd}</summary>\n\n${body ? `${body}\n\n` : ''}</details>`;
    },
  },
  summary: { markdownTokenizer: off, parseMarkdown: off, renderMarkdown: off },
  content: { markdownTokenizer: off, parseMarkdown: off, renderMarkdown: off },
};

// ---- Mentions: @[label](arxtic-user:<id>), arxtic-document and arxtic-value ---------------------------------

/** A label is at most 256 characters, so an unclosed `@[` can't make the search run to the paragraph's end. */
const MENTION = new RegExp(`^@\\[((?:\\\\.|[^\\\\\\]\\n]){0,256})\\]\\(arxtic-(${MENTION_KINDS.join('|')}):(${SAFE_ID})\\)`);

export const mentionMarkdown = {
  markdownTokenizer: {
    name: 'mention',
    level: 'inline',
    start: inlineStart((src) => src.indexOf('@[')),
    tokenize(src: string) {
      const m = MENTION.exec(src);
      if (!m) return undefined;
      return { type: 'mention', raw: m[0], label: decodeHtmlEntities(m[1]!.replace(/\\(.)/g, '$1')), kind: m[2], id: m[3] };
    },
  } satisfies MarkdownTokenizer,
  parseMarkdown(token: MarkdownToken, h: Helpers) {
    return h.createNode('mention', { kind: token['kind'], id: token['id'], label: token['label'] });
  },
  renderMarkdown(node: JSONContent) {
    const kind = node.attrs?.['kind'] as MentionKind;
    const id = str(node.attrs?.['id']);
    const label = bracketText(str(node.attrs?.['label']));
    // A mention that can't be written as one keeps its label, as text.
    if (!MENTION_KINDS.includes(kind) || !SAFE_ID_ONLY.test(id)) return kind === 'value' ? label : `@${label}`;
    return `@[${label}](arxtic-${kind}:${id})`;
  },
};

// ---- Links -----------------------------------------------------------------------------------------------

const DOCUMENT_HREF = new RegExp(`^arxtic-document:(${UUID})$`);

/**
 * `[text](href)`. A destination with spaces, parentheses or angle brackets is written in `<...>` (where only
 * angle brackets and backslashes need care), so it reads back unchanged.
 */
export function renderLinkMarkdown(text: string, href: unknown): string {
  // An archive export (C48) writes a link to another document of the archive as its relative path.
  const document = typeof href === 'string' ? DOCUMENT_HREF.exec(href) : null;
  const path = document ? exportPath('document', document[1]!.toLowerCase()) : undefined;
  if (path) return `[${text}](${markdownDestination(path)})`;
  if (!isAllowedHref(href)) return text;
  if (!/[\s()<>\\]/.test(href)) return `[${text}](${href})`;
  const dest = href.replace(/\\/g, '\\\\').replace(/</g, '%3C').replace(/>/g, '%3E');
  return `[${text}](<${dest}>)`;
}

// ---- Paragraphs ------------------------------------------------------------------------------------------

/**
 * Escapes line starts that would make a paragraph's Markdown read as another block: ATX headings, quotes, list
 * markers, thematic breaks and setext underlines. (`*`, `_`, `` ` ``, `~` and `<` are already escaped or
 * encoded by the serializer.)
 */
export function escapeParagraphStart(markdown: string): string {
  return markdown
    .split('\n')
    .map((line, i) => {
      // Leading whitespace is kept as an entity: a paragraph would drop it, and four spaces would make code.
      if (/^[ \t]/.test(line)) return `${line[0] === '\t' ? '&#9;' : '&#32;'}${line.slice(1)}`;
      const indent = '';
      const rest = line;
      if (/^#{1,6}(?:[ \t]|$)/.test(rest)) return `${indent}\\${rest}`;
      if (/^>/.test(rest)) return `${indent}\\${rest}`;
      if (/^[-+](?:[ \t]|$)/.test(rest)) return `${indent}\\${rest}`;
      if (/^(?:-[ \t]*){3,}$/.test(rest)) return `${indent}\\${rest}`;
      if (i > 0 && /^=+[ \t]*$/.test(rest)) return `${indent}\\${rest}`;
      const ordered = /^(\d{1,9})([.)])(?:[ \t]|$)/.exec(rest);
      if (ordered) return `${indent}${ordered[1]}\\${rest.slice(ordered[1]!.length)}`;
      return line;
    })
    .join('\n');
}

// ---- Raw HTML ---------------------------------------------------------------------------------------------

const ATTR = `\\s+[A-Za-z_:][\\w.:-]*(?:\\s*=\\s*(?:[^\\s"'=<>\`]+|'[^']*'|"[^"]*"))?`;
const INLINE_HTML = new RegExp(
  [
    `^<[A-Za-z][A-Za-z0-9-]*(?:${ATTR})*\\s*\\/?>`,
    `^<\\/[A-Za-z][A-Za-z0-9-]*\\s*>`,
    `^<!---->|^<!--(?:-?[^>-])(?:-?[^-])*-->`,
    `^<\\?[\\s\\S]*?\\?>`,
    `^<![A-Za-z]+[^>]*>`,
    `^<!\\[CDATA\\[[\\s\\S]*?\\]\\]>`,
  ].join('|'),
);
const HTML_MARKS: Record<string, string> = { strong: 'bold', em: 'italic', u: 'underline', del: 'strike', mark: 'highlight' };
const HTML_MARK_TAGS = Object.keys(HTML_MARKS).join('|');
const HTML_MARK_OPEN = new RegExp(`^<(${HTML_MARK_TAGS})>`, 'i');

/** The writer's marks for text that needs a tag in place of a mark's delimiters: `<strong>` for bold, by the tag's name. */
export const TAG_MARKS = Object.keys(HTML_MARKS).map((tag) =>
  Mark.create({ name: tag, renderMarkdown: (node, h) => `<${tag}>${h.renderChildren(node.content ?? [])}</${tag}>` }),
);
/** The tag of a mark. */
export const tagOf = (mark: string): string | undefined => Object.keys(HTML_MARKS).find((tag) => HTML_MARKS[tag] === mark);

/** Closers of the marks' tags in the paragraph being lexed, by distance from its end (descending). */
const closers = new WeakMap<object, { length: number; at: Record<string, number[]> }>();

/**
 * Where the first `</tag>` after `from` is in `src`, or -1. Computed once per paragraph (marked passes the
 * same `tokens` array for one inline run), so an unclosed `<u>` repeated thousands of times stays linear.
 */
function closerAfter(src: string, tokens: unknown, tag: string, from: number): number {
  const key = typeof tokens === 'object' && tokens ? tokens : {};
  let entry = closers.get(key);
  if (!entry || src.length > entry.length) {
    const at: Record<string, number[]> = Object.fromEntries(Object.keys(HTML_MARKS).map((t) => [t, []]));
    for (const m of src.matchAll(new RegExp(`</(${HTML_MARK_TAGS})>`, 'gi'))) at[m[1]!.toLowerCase()]!.push(src.length - m.index);
    entry = { length: src.length, at };
    closers.set(key, entry);
  }
  // The first closer at or after `from` has the largest distance from the end that is <= length - from.
  const list = entry.at[tag]!;
  const limit = src.length - from;
  let lo = 0;
  let hi = list.length;
  while (lo < hi) {
    const mid = (lo + hi) >> 1;
    if (list[mid]! > limit) lo = mid + 1;
    else hi = mid;
  }
  return lo < list.length ? src.length - list[lo]! : -1;
}

/**
 * Inline HTML is literal text (C2), except the tags the serializer itself writes: `<br>` for line breaks, `<u>`,
 * and `<strong>`, `<em>`, `<del>` and `<mark>` around text that can't have the marks' own delimiters. This runs before marked's own HTML tokenizer, so a
 * browser (where @tiptap/markdown would hand HTML to the DOM parser) reads Markdown exactly as Node does.
 */
export const InlineHtml = Extension.create({
  name: 'arxticInlineHtml',
  markdownTokenName: 'arxticHtml',
  markdownTokenizer: {
    name: 'arxticHtml',
    level: 'inline',
    start: inlineStart((src) => src.indexOf('<')),
    tokenize(src, tokens, lexer) {
      if (/^<br\s*\/?>/i.test(src)) return { type: 'arxticHtml', raw: /^<br\s*\/?>/i.exec(src)![0], kind: 'br' };
      const open = HTML_MARK_OPEN.exec(src);
      if (open) {
        const tag = open[1]!.toLowerCase();
        const close = closerAfter(src, tokens, tag, open[0].length);
        if (close > open[0].length) {
          return {
            type: 'arxticHtml',
            raw: src.slice(0, close + tag.length + 3),
            kind: 'mark',
            mark: HTML_MARKS[tag],
            tokens: lexer.inlineTokens(src.slice(open[0].length, close)),
          };
        }
      }
      const html = INLINE_HTML.exec(src);
      return html ? { type: 'arxticHtml', raw: html[0], kind: 'text', text: html[0] } : undefined;
    },
  },
  parseMarkdown(token, h) {
    if (token['kind'] === 'br') return { type: 'hardBreak' };
    if (token['kind'] === 'mark') return h.applyMark(String(token['mark']), h.parseInline(token.tokens ?? []));
    return h.createTextNode(String(token.text ?? ''));
  },
});

/** Block-level HTML (other than <details> and live-section markers) is a paragraph of literal text (C2). */
export const BlockHtml = Extension.create({
  name: 'arxticBlockHtml',
  markdownTokenName: 'html',
  parseMarkdown(token, h) {
    const text = String(token.text ?? token.raw ?? '').trimEnd();
    return text ? h.createNode('paragraph', {}, [h.createTextNode(text)]) : [];
  },
});

/**
 * A block-level `text` token (marked's paragraph in a tight list item, as after a bare `-` marker) is a paragraph
 * of its inline tokens. @tiptap/markdown's Text handler would keep its source as literal text, so `-\n  **b**`
 * read back as "**b**". Runs before it (higher priority); a token without inline tokens falls through to it.
 */
export const BlockText = Extension.create({
  name: 'arxticBlockText',
  priority: 1000,
  markdownTokenName: 'text',
  parseMarkdown(token, h) {
    return token.tokens?.length ? h.createNode('paragraph', undefined, h.parseInline(token.tokens)) : [];
  },
});
