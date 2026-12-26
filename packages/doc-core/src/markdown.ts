// Markdown in and out (CONTRACTS C2 dialect), through @tiptap/markdown's MarkdownManager: no editor, no DOM.
import type { JSONContent } from '@tiptap/core';
import { MarkdownManager } from '@tiptap/markdown';
import { Mark, type Node as PMNode } from '@tiptap/pm/model';
import { Marked, Tokenizer, type Tokens } from 'marked';
import { COMMENT_MARKS, SUGGESTION_MARK_TYPES, acceptedView, withoutMarks } from './accepted.js';
import { assignBlockIds } from './ids.js';
import { importRef, withExportPaths, withImportRefs, type ExportPaths, type ImportRef } from './refs.js';
import { TAG_MARKS, tagOf } from './markdown-syntax.js';
import { arxticExtensions, getArxticSchema } from './schema.js';
import { dropEnd, isAllowedHref, str } from './text.js';
import { mentionText } from './values.js';

/** Markdown that doesn't make a valid document, or patch Markdown that isn't allowed (a live section). */
export class InvalidMarkdownError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'InvalidMarkdownError';
  }
}

let manager: MarkdownManager | null = null;

/** How far an emphasis or strikethrough opener looks for its closer. */
const EMPHASIS_WINDOW = 10_000;

/**
 * marked's emphasis (`*`, `_`) and strikethrough (`~~`) tokenizers search the rest of the paragraph for a closer
 * at every opener, which is quadratic on crafted input (8,000 unclosed `*` take 11 s). Here each search looks at
 * most EMPHASIS_WINDOW characters ahead, and failed searches in one paragraph share a budget proportional to
 * its length; past it, the paragraph's remaining delimiters are plain text.
 */
function guardedMarked(): Marked {
  const instance = new Marked();
  const budget = { masked: '', spent: 0, limit: 0 };
  type Delimited = (this: Tokenizer, src: string, maskedSrc: string, prevChar?: string) => Tokens.Generic | undefined;
  const guard = (name: 'emStrong' | 'del', opener: 'emStrongLDelim' | 'delLDelim'): Delimited =>
    function (src, maskedSrc, prevChar) {
      // marked computes `maskedSrc` once per paragraph, so the same string means the same paragraph.
      if (maskedSrc !== budget.masked) Object.assign(budget, { masked: maskedSrc, spent: 0, limit: 2 * maskedSrc.length + 100_000 });
      const rules = (this as unknown as { rules: { inline: Record<string, RegExp> } }).rules.inline;
      if (budget.spent > budget.limit || !rules[opener]!.exec(src)) return undefined;
      const w = Math.min(src.length, EMPHASIS_WINDOW);
      // marked aligns `maskedSrc` with the end of `src`; so does the window.
      const original = (Tokenizer.prototype as unknown as Record<string, Delimited>)[name]!;
      const token = original.call(this, src.slice(0, w), maskedSrc.slice(0, maskedSrc.length - src.length + w), prevChar);
      if (!token) budget.spent += w;
      return token ?? undefined;
    };
  // Every inline HTML tag marked finds is literal text (C2), whatever the raw-HTML tokenizer missed (comments with
  // `--`, `<!-->`, `</a:b>`): an `html` token would reach @tiptap/markdown's DOM parser in a browser.
  const tag = function (this: Tokenizer, src: string) {
    const token = (Tokenizer.prototype as unknown as { tag: (s: string) => Tokens.Tag | undefined }).tag.call(this, src);
    return token ? ({ type: 'text', raw: token.raw, text: token.raw, escaped: true } as Tokens.Text) : undefined;
  };
  // A paragraph of nothing but a line break is `<br>`, which marked would take for a block of HTML.
  const html = (src: string) => (/^ {0,3}<br\s*\/?>/i.test(src) ? undefined : false);
  // marked reads `- ` at the start of a list as text, although `-` starts one: the space goes.
  const list = function (this: Tokenizer, src: string) {
    const marker = /^( {0,3}(?:[-+*]|\d{1,9}[.)]))[ \t](?=\n|$)/.exec(src)?.[1];
    if (!marker) return false;
    const token = Tokenizer.prototype.list.call(this, marker + src.slice(marker.length + 1));
    return token && { ...token, raw: src.slice(0, token.raw.length + 1) };
  };
  instance.use({ tokenizer: { emStrong: guard('emStrong', 'emStrongLDelim'), del: guard('del', 'delLDelim'), tag, html, list } as never });
  return instance;
}

/**
 * One manager with its own marked instance. @tiptap/markdown otherwise registers every tokenizer on marked's
 * global singleton, which the editor's Markdown extension shares.
 */
function md(): MarkdownManager {
  if (!manager) {
    // Tiptap types its injected lexer as its own marked singleton, but accepts a private
    // Marked instance too. Keep its bundled parser isolated from doc-core's tokenizers.
    type Lexer = NonNullable<ConstructorParameters<typeof MarkdownManager>[0]>['marked'];
    manager = new MarkdownManager({
      marked: guardedMarked() as unknown as Lexer,
      extensions: [...arxticExtensions(), ...TAG_MARKS],
    });
    // Plain text with `==` would read back as a highlight: escape it, as the serializer escapes `*` and `_`.
    const target = manager as unknown as { escapeMarkdownSyntax: (text: string) => string };
    const escape = target.escapeMarkdownSyntax.bind(manager);
    target.escapeMarkdownSyntax = (text) => escape(text).replace(/={2,}/g, (run) => run.replace(/=/g, '\\='));
  }
  return manager;
}

const BLOCK_CONTAINERS = new Set([
  'doc',
  'liveSection',
  'blockquote',
  'callout',
  'detailsContent',
  'listItem',
  'taskItem',
  'tableCell',
  'tableHeader',
]);
const INLINE_TYPES = new Set(['text', 'mention', 'hardBreak']);

/** Inline content reduced to plain text (for places that only hold text). */
const asText = (node: JSONContent): JSONContent | null => {
  if (node.type === 'text') return node;
  if (node.type === 'mention') return { type: 'text', text: mentionText(node.attrs), marks: node.marks };
  if (node.type === 'hardBreak') return { type: 'text', text: ' ', marks: node.marks };
  if (node.type === 'image' && str(node.attrs?.['alt'])) return { type: 'text', text: str(node.attrs?.['alt']) };
  return null;
};

/**
 * Marks folded through the schema's exclusion rules (C2), so no combination is an invalid set: one per type (in
 * nested `*a *b* c*` or a link inside a link, the outer one wins; @tiptap/markdown adds outer marks last), and
 * `code` drops the formatting marks around it (`**a `b` c**` keeps `code` on `b`). Links keep only an allowed
 * href; unknown marks go.
 */
const sanitizeMarks = (marks: JSONContent['marks']): JSONContent['marks'] => {
  if (!marks) return marks;
  const schema = getArxticSchema();
  let set: readonly Mark[] = Mark.none;
  for (const m of marks) {
    const type = Object.prototype.hasOwnProperty.call(schema.marks, m.type) ? schema.marks[m.type] : undefined;
    if (!type || (m.type === 'link' && !isAllowedHref(m.attrs?.['href']))) continue;
    set = type.create(m.type === 'link' ? { href: m.attrs?.['href'] } : m.attrs).addToSet(set);
  }
  return set.length ? set.map((m) => m.toJSON() as NonNullable<JSONContent['marks']>[number]) : undefined;
};

const FORMATTING = new Set(['bold', 'italic', 'underline', 'strike', 'highlight']);

/**
 * Whitespace at the edge of a formatted run belongs outside it, as the serializer writes it (`**a `b` c**` comes
 * back as `**a** `b` **c**`), unless the neighbour keeps the same formatting. Without this, a document and its
 * own round trip would differ.
 */
function liftEdgeWhitespace(nodes: JSONContent[]): JSONContent[] {
  const has = (node: JSONContent | undefined, type: string) => !!node?.marks?.some((m) => m.type === type);
  const out: JSONContent[] = [];
  nodes.forEach((n, i) => {
    if (n.type !== 'text' || !n.marks?.some((m) => FORMATTING.has(m.type))) {
      out.push(n);
      return;
    }
    const text = n.text ?? '';
    const lead = /^\s*/.exec(text)![0];
    const trail = text.length > lead.length ? text.slice(text.trimEnd().length) : '';
    const core = text.slice(lead.length, text.length - trail.length);
    const edge = (neighbour: JSONContent | undefined, t: string): JSONContent => {
      const marks = n.marks!.filter((m) => !FORMATTING.has(m.type) || has(neighbour, m.type));
      return marks.length ? { type: 'text', text: t, marks } : { type: 'text', text: t };
    };
    if (lead) out.push(edge(nodes[i - 1], lead));
    if (core) out.push({ ...n, text: core });
    if (trail) out.push(edge(nodes[i + 1], trail));
  });
  // Adjacent text with the same marks joins again.
  return out.reduce<JSONContent[]>((acc, n) => {
    const last = acc[acc.length - 1];
    if (last?.type === 'text' && n.type === 'text' && JSON.stringify(last.marks ?? []) === JSON.stringify(n.marks ?? [])) {
      acc[acc.length - 1] = { ...last, text: (last.text ?? '') + (n.text ?? '') };
    } else acc.push(n);
    return acc;
  }, []);
}

/** Markdown can't hold spaces next to a line break, so they go (or a round trip would change them). */
function trimAroundBreaks(nodes: JSONContent[]): JSONContent[] {
  if (!nodes.some((n) => n.type === 'hardBreak')) return nodes;
  return nodes
    .map((n, i) => {
      if (n.type !== 'text') return n;
      let text = n.text ?? '';
      if (nodes[i + 1]?.type === 'hardBreak') text = dropEnd(text, ' \t');
      if (nodes[i - 1]?.type === 'hardBreak') text = text.replace(/^[ \t]+/, '');
      return text === n.text ? n : { ...n, text };
    })
    .filter((n) => n.type !== 'text' || n.text);
}

function trimEdges(nodes: JSONContent[]): JSONContent[] {
  const out = [...nodes];
  const first = out[0];
  if (first?.type === 'text') out[0] = { ...first, text: (first.text ?? '').replace(/^\s+/, '') };
  const last = out[out.length - 1];
  if (last?.type === 'text') out[out.length - 1] = { ...last, text: (last.text ?? '').trimEnd() };
  return out.filter((n) => n.type !== 'text' || n.text);
}

const isBlank = (nodes: JSONContent[]) => nodes.every((n) => n.type === 'text' && !(n.text ?? '').trim());

/**
 * Makes parsed Markdown fit the schema: live sections only at the top (nested markers are unwrapped), embeds only
 * at the top (nested ones are dropped), headings
 * at levels 1 to 3, images as blocks (a paragraph around one is split), stray inline content wrapped in a
 * paragraph, summaries as plain text, and only allowed link hrefs.
 */
function normalizeNode(node: JSONContent, parent: string): JSONContent[] {
  const type = node.type ?? '';
  if (type === 'text') {
    const marks = sanitizeMarks(node.marks);
    if (!node.text) return [];
    return [marks ? { ...node, marks } : { type: 'text', text: node.text }];
  }
  if (type === 'liveSection' && parent !== 'doc') return normalizeChildren(node.content ?? [], parent);
  // An embed is read only as a top-level line (C42.1): anywhere else (a section, a list, a quote) it's dropped.
  if (type === 'sectionEmbed' && parent !== 'doc') return [];

  if (type === 'paragraph') {
    // An image is a block: split the paragraph around it.
    const out: JSONContent[] = [];
    let run: JSONContent[] = [];
    let split = false;
    const flush = (force: boolean) => {
      run = liftEdgeWhitespace(trimAroundBreaks(run));
      // A paragraph split around an image loses the whitespace at its new edges.
      if (split) run = trimEdges(run);
      if (force || !isBlank(run)) out.push({ ...node, content: run.length ? run : undefined });
      run = [];
    };
    for (const child of node.content ?? []) {
      if (child.type === 'image') {
        split = true;
        flush(false);
        out.push(...normalizeNode(child, parent));
      } else run.push(...normalizeNode(child, type));
    }
    if (run.length || out.length === 0) flush(out.length === 0);
    return out;
  }
  if (type === 'heading' || type === 'detailsSummary') {
    const content: JSONContent[] = [];
    for (const child of node.content ?? []) {
      const kept = type === 'heading' && child.type !== 'image' ? child : asText(child);
      if (kept) content.push(...normalizeNode(kept, type));
    }
    const attrs = type === 'heading' ? { ...node.attrs, level: Math.min(3, Math.max(1, Number(node.attrs?.['level']) || 1)) } : node.attrs;
    const lifted = liftEdgeWhitespace(content);
    return [{ ...node, attrs, content: lifted.length ? lifted : undefined }];
  }
  if (type === 'codeBlock') {
    const text = (node.content ?? []).map((c) => c.text ?? '').join('');
    return [{ ...node, content: text ? [{ type: 'text', text }] : undefined }];
  }
  if (!node.content) return [node];
  return [{ ...node, content: normalizeChildren(node.content, type) }];
}

function normalizeChildren(children: JSONContent[], parent: string): JSONContent[] {
  if (!BLOCK_CONTAINERS.has(parent)) return children.flatMap((c) => normalizeNode(c, parent));
  const out: JSONContent[] = [];
  let inline: JSONContent[] = [];
  const flush = () => {
    if (!isBlank(inline)) out.push({ type: 'paragraph', content: inline });
    inline = [];
  };
  for (const child of children) {
    if (INLINE_TYPES.has(child.type ?? '')) inline.push(...normalizeNode(child, 'paragraph'));
    else {
      flush();
      out.push(...normalizeNode(child, parent));
    }
  }
  flush();
  // List items start with a paragraph; every block container holds at least one block.
  if ((parent === 'listItem' || parent === 'taskItem') && out[0]?.type !== 'paragraph') out.unshift({ type: 'paragraph' });
  if (out.length === 0) out.push({ type: 'paragraph' });
  return out;
}

const containsLiveSection = (node: JSONContent): boolean =>
  node.type === 'liveSection' || (node.content ?? []).some(containsLiveSection);

const containsEmbed = (node: JSONContent): boolean => node.type === 'sectionEmbed' || (node.content ?? []).some(containsEmbed);

function parse(markdown: string): JSONContent {
  const src = markdown.replace(/^\uFEFF/, '').replace(/\r\n?/g, '\n');
  try {
    return md().parse(src);
  } catch (e) {
    // Pathological input (for example thousands of nested quotes) can exhaust the parser's stack.
    throw new InvalidMarkdownError(e instanceof Error ? e.message : String(e));
  }
}

function toNode(json: JSONContent): PMNode {
  try {
    const node = getArxticSchema().nodeFromJSON(json);
    node.check();
    return node;
  } catch (e) {
    throw new InvalidMarkdownError(e instanceof Error ? e.message : String(e));
  }
}

/**
 * Parses a whole document (import, templates, `POST /internal/documents`). Every block gets an ID. Throws
 * InvalidMarkdownError only if the result can't fit the schema, which the normalization above prevents for
 * ordinary Markdown.
 */
export function markdownToDoc(markdown: string): JSONContent {
  const json = parse(markdown);
  const doc = toNode({ type: 'doc', content: normalizeChildren(json.content ?? [], 'doc') });
  return assignBlockIds(doc).toJSON() as JSONContent;
}

/**
 * Parses a whole document from an archive (C48): as markdownToDoc, but relative images and links, and Obsidian
 * wikilinks (`[[Plan]]`, `[[Plan#Goals|the plan]]`, `![[chart.png]]`), become placeholders (`arxtic-import:<n>`: an
 * image's `fileId`, a link's `href`) listed in `refs` with their targets, for the caller to resolve. Every
 * placeholder must be replaced or removed before the document is stored.
 */
export function markdownToDocWithRefs(markdown: string): { doc: JSONContent; refs: ImportRef[] } {
  const { result, refs } = withImportRefs(() => {
    const json = parse(markdown);
    const doc = toNode({ type: 'doc', content: normalizeChildren(withWikiLinks(json.content ?? []), 'doc') });
    return assignBlockIds(doc).toJSON() as JSONContent;
  });
  return { doc: result, refs };
}

/** `[[target#heading|label]]` and `![[target]]`, inside one text run (no brackets or line breaks in the parts). */
const WIKI_LINK = /(!?)\[\[([^[\]|\n]{1,500}?)(\|[^[\]\n]{0,500})?\]\]/g;
const IMAGE_NAME = /\.(?:png|jpe?g|gif|webp)$/i;
/** Nodes whose text is code or a diagram's source: wikilinks there stay text. */
const VERBATIM = new Set(['codeBlock', 'mermaid', 'whiteboard']);

/**
 * Obsidian wikilinks in parsed text become placeholder links and images (the archive import resolves them by name).
 * Text that is code, or already a link, keeps them as written; so does a document past the reference cap.
 */
function withWikiLinks(nodes: JSONContent[]): JSONContent[] {
  const out: JSONContent[] = [];
  for (const node of joinText(nodes)) {
    if (node.type === 'text') out.push(...wikiText(node));
    else if (node.content && !VERBATIM.has(node.type ?? '')) out.push({ ...node, content: withWikiLinks(node.content) });
    else out.push(node);
  }
  return out;
}

/** Adjacent text with the same marks as one run, so a wikilink the lexer split across tokens is found whole. */
function joinText(nodes: JSONContent[]): JSONContent[] {
  return nodes.reduce<JSONContent[]>((acc, n) => {
    const last = acc[acc.length - 1];
    if (last?.type === 'text' && n.type === 'text' && JSON.stringify(last.marks ?? []) === JSON.stringify(n.marks ?? [])) {
      acc[acc.length - 1] = { ...last, text: (last.text ?? '') + (n.text ?? '') };
    } else acc.push(n);
    return acc;
  }, []);
}

function wikiText(node: JSONContent): JSONContent[] {
  const text = node.text ?? '';
  if (!text.includes('[[') || node.marks?.some((m) => m.type === 'code' || m.type === 'link')) return [node];
  const out: JSONContent[] = [];
  let at = 0;
  for (const m of text.matchAll(WIKI_LINK)) {
    const [whole, bang, rawTarget, rawLabel] = m;
    const target = rawTarget!.trim();
    const name = target.split('#')[0]!.trim();
    if (!name) continue;
    const label = rawLabel ? rawLabel.slice(1).trim() : '';
    const image = bang === '!' && IMAGE_NAME.test(name);
    const ref = importRef(image ? name : target, image ? 'image' : 'link', true);
    if (!ref) continue;
    if (m.index! > at) out.push({ ...node, text: text.slice(at, m.index) });
    if (image) out.push({ type: 'image', attrs: { fileId: ref, alt: label || null } });
    else out.push({ ...node, text: label || target, marks: [...(node.marks ?? []), { type: 'link', attrs: { href: ref } }] });
    at = m.index! + whole!.length;
  }
  if (at === 0) return [node];
  if (at < text.length) out.push({ ...node, text: text.slice(at) });
  return out;
}

/**
 * Parses patch Markdown into top-level blocks, each with a new ID. Throws InvalidMarkdownError for a live
 * section marker (sections can't nest), for an embed marker (C42.1: an embed is never inside a section, and people
 * add one in the editor), or for content that doesn't fit the schema. Empty Markdown gives `[]`.
 */
export function markdownToBlocks(markdown: string): JSONContent[] {
  const json = parse(markdown);
  if (containsLiveSection(json)) throw new InvalidMarkdownError('Live section markers are not allowed in patch Markdown');
  if (containsEmbed(json)) throw new InvalidMarkdownError('Embedded section markers are not allowed in patch Markdown');
  const content = normalizeChildren(json.content ?? [], 'doc').filter(
    (b) => !(b.type === 'paragraph' && !(b.content ?? []).length),
  );
  if (!content.length) return [];
  const doc = assignBlockIds(toNode({ type: 'doc', content }));
  const blocks: JSONContent[] = [];
  doc.forEach((b) => blocks.push(b.toJSON() as JSONContent));
  return blocks;
}

/**
 * Inline code that runs into linked code (or out of it) is one code span to @tiptap/markdown, which then writes
 * the link inside it (`` `foo [bar](x)` ``, read back as plain code). Numbering the code mark per link segment
 * makes the serializer close the span where the link changes, so each code span sits inside its link.
 */
function splitCodeAtLinks(node: JSONContent): JSONContent {
  if (!node.content) return node;
  let segment = 0;
  let previous: unknown;
  let inCode = false;
  const content = node.content.map((child) => {
    const code = child.type === 'text' ? child.marks?.find((m) => m.type === 'code') : undefined;
    if (!code) {
      inCode = false;
      return splitCodeAtLinks(child);
    }
    const href = child.marks!.find((m) => m.type === 'link')?.attrs?.['href'] ?? null;
    if (!inCode || href !== previous) segment++;
    inCode = true;
    previous = href;
    return { ...child, marks: child.marks!.map((m) => (m.type === 'code' ? { ...m, attrs: { ...m.attrs, segment } } : m)) };
  });
  return { ...node, content };
}

const LONG_GAP = /(\s{100,})/;

/**
 * For the spaces at the end of formatted text, the serializer reads every run of whitespace in it again from each of
 * its characters. A very long run goes out unformatted, which looks the same, so that its length can't matter.
 */
function splitLongGaps(node: JSONContent): JSONContent {
  if (!node.content) return node;
  const content = node.content.flatMap((child) => {
    if (child.type !== 'text' || !child.marks?.length || !LONG_GAP.test(child.text!)) return splitLongGaps(child);
    const parts = child.text!.split(LONG_GAP).filter((part) => part);
    return parts.map((part): JSONContent => (part.trim() ? { ...child, text: part } : { type: 'text', text: part }));
  });
  return { ...node, content };
}

/** Marks with delimiters of their own: `**`, `*`, `~~` and `==`. */
const DELIMITED = ['bold', 'italic', 'strike', 'highlight'];
/** Neither whitespace nor punctuation. */
const LETTER = /[^\s\p{P}\p{S}]/u;

/**
 * Gives formatted text its HTML tags (`<strong>`) where the delimiters could read as text: next to a letter outside,
 * unless a letter meets a letter and neither has another mark. In `Total:5` with a bold `Total:`, and in a word with a
 * part that is bold and underlined, `**` stands between a letter and punctuation, where it neither opens nor closes.
 * `==` can stand anywhere, but not around or beside an equals sign.
 */
function tagUnreadableMarks(node: JSONContent): JSONContent {
  if (!node.content) return node;
  const content = node.content.map(tagUnreadableMarks);
  const has = (n: JSONContent | undefined, type: string) => !!n?.marks?.some((m) => m.type === type);
  const unreadable = (type: string, inner: JSONContent, outer: JSONContent | undefined, side: 'before' | 'after'): boolean => {
    if (outer?.type !== 'text') return false;
    const first = (n: JSONContent) => [...n.text!][0]!;
    const last = (n: JSONContent) => [...n.text!].at(-1)!;
    const [inside, outside] = side === 'before' ? [first(inner), last(outer)] : [last(inner), first(outer)];
    if (type === 'highlight') return outside === '=';
    // The space at the edge of formatted text is written outside it. To marked, `~` is no punctuation.
    if (/\s/.test(inside) || !(LETTER.test(outside) || outside === '~' || has(outer, 'strike'))) return false;
    return !LETTER.test(inside) || [inner, outer].some((n) => n.marks?.some((m) => m.type !== type));
  };
  for (const type of DELIMITED) {
    for (let from = 0; from < content.length; from++) {
      if (content[from]!.type !== 'text' || !has(content[from], type)) continue;
      let to = from;
      while (content[to + 1]?.type === 'text' && has(content[to + 1], type)) to++;
      const run = content.slice(from, to + 1);
      if (
        unreadable(type, run[0]!, content[from - 1], 'before') ||
        unreadable(type, run.at(-1)!, content[to + 1], 'after') ||
        (type === 'highlight' && run.some((n) => n.text!.includes('=') || JSON.stringify(n.marks).includes('=')))
      ) {
        run.forEach((n, i) => (content[from + i] = { ...n, marks: n.marks!.map((m) => (m.type === type ? { ...m, type: tagOf(type)! } : m)) }));
      }
      from = to;
    }
  }
  return { ...node, content };
}

/** With `accepted: false` both sides of a suggestion are plain text, so their marks go too. */
const NOT_EXPORTED_MARKS: ReadonlySet<string> = new Set([...COMMENT_MARKS, ...SUGGESTION_MARK_TYPES]);

/**
 * Markdown of a ProseMirror document: its accepted view by default (no suggestions, no comments). Comment marks
 * (and, with `accepted: false`, suggestion marks) are removed before writing, so they never change the Markdown, or
 * a block's hash, by splitting a run of formatted text.
 */
export function docToMarkdown(doc: PMNode, opts: { accepted?: boolean; paths?: ExportPaths } = {}): string {
  const view = opts.accepted === false ? withoutMarks(doc, NOT_EXPORTED_MARKS) : withoutMarks(acceptedView(doc), COMMENT_MARKS);
  // An archive export (C48) writes images and links to other documents of the archive as their paths there.
  const out = withExportPaths(opts.paths, () => md().serialize(tagUnreadableMarks(splitLongGaps(splitCodeAtLinks(view.toJSON() as JSONContent))))).trimEnd();
  return out ? `${out}\n` : '';
}

/** Markdown of one block, without surrounding blank lines: its accepted view by default. */
export function blockToMarkdown(block: PMNode, opts: { accepted?: boolean } = {}): string {
  const doc = getArxticSchema().topNodeType.create(null, [block]);
  return docToMarkdown(doc, opts).trimEnd();
}
