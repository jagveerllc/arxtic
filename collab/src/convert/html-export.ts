// HTML export without a DOM: each node and mark renders through its schema `toDOM` spec (the same `renderHTML`
// the editor uses), serialized to a string with every text and attribute value escaped. Exports are the
// accepted view with no comments (C2), embedded sections replaced by their content or a placeholder (C42.3); hrefs
// outside the allowed schemes are dropped, block IDs are left out, and image file IDs (embedded content's included)
// become URLs when the caller gives a file URL template.
import type { DOMOutputSpec, Mark, Node as PMNode } from '@tiptap/pm/model';
import { isAllowedHref } from '@arxtic/doc-core';
import { withEmbeds, type ExportEmbeds } from './embeds.js';

export interface HtmlExportOptions {
  title?: string;
  /** A URL template for images, `{id}` replaced by the file ID, e.g. `/api/workspaces/acme/files/{id}`. */
  fileUrl?: string | null;
  /** The content of the document's embedded sections, by section ID (C42.3); any other embed is a placeholder. */
  embeds?: ExportEmbeds;
}

const VOID = new Set(['area', 'base', 'br', 'col', 'embed', 'hr', 'img', 'input', 'link', 'meta', 'source', 'track', 'wbr']);
const HOLE = '\u0000';
/** Marks that never reach an export (C2): comments, and suggestions (gone in the accepted view anyway). */
const SKIPPED_MARKS = new Set(['comment', 'suggestionInsert', 'suggestionDelete']);
/** Attributes for the editor only. */
const SKIPPED_ATTRS = new Set(['data-id', 'data-suggestion-id', 'data-suggestion-op', 'data-comment-thread', 'contenteditable']);
const ATTR_NAME = /^[a-zA-Z_:][a-zA-Z0-9_.:-]*$/;

const escapeText = (s: string) => s.replaceAll(HOLE, '�').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
const escapeAttr = (s: string) => escapeText(s).replace(/"/g, '&quot;');

function attributes(tag: string, attrs: Record<string, unknown>, opts: HtmlExportOptions): string {
  let out = '';
  const entries = Object.entries(attrs);
  if (tag === 'img') {
    const fileId = attrs['data-file-id'];
    if (typeof fileId === 'string' && opts.fileUrl) entries.push(['src', opts.fileUrl.replace(/\{id\}/g, encodeURIComponent(fileId))]);
  }
  for (const [name, value] of entries) {
    if (value === null || value === undefined || value === false) continue;
    const lower = name.toLowerCase();
    if (!ATTR_NAME.test(name) || lower.startsWith('on') || SKIPPED_ATTRS.has(lower)) continue;
    if (tag === 'a' && lower === 'href' && !isAllowedHref(value)) continue;
    out += value === true || value === '' ? ` ${name}` : ` ${name}="${escapeAttr(String(value))}"`;
  }
  return out;
}

/** A toDOM spec as HTML; the content hole (`0`) is left as HOLE for the caller to fill. */
function renderSpec(spec: DOMOutputSpec, opts: HtmlExportOptions): string {
  if (typeof spec === 'string') return escapeText(spec);
  if (!Array.isArray(spec)) {
    // A DOM node or {dom, contentDOM}: none of the schema's specs use these, and nothing here can render them.
    return '';
  }
  const [rawTag, ...rest] = spec as [string, ...unknown[]];
  const tag = rawTag.includes(' ') ? rawTag.slice(rawTag.indexOf(' ') + 1) : rawTag;
  let attrs: Record<string, unknown> = {};
  let children = rest;
  const first = rest[0];
  if (first !== null && typeof first === 'object' && !Array.isArray(first)) {
    attrs = first as Record<string, unknown>;
    children = rest.slice(1);
  }
  let inner = '';
  for (const child of children) {
    if (child === 0) inner += HOLE;
    else inner += renderSpec(child as DOMOutputSpec, opts);
  }
  const open = `<${tag}${attributes(tag, attrs, opts)}>`;
  return VOID.has(tag) ? open : `${open}${inner}</${tag}>`;
}

function fill(html: string, content: string): string {
  const at = html.indexOf(HOLE);
  return at < 0 ? html : html.slice(0, at) + content + html.slice(at + 1);
}

function renderMark(mark: Mark, opts: HtmlExportOptions): [string, string] {
  const toDOM = mark.type.spec.toDOM;
  if (!toDOM) return ['', ''];
  const html = renderSpec(toDOM(mark, true), opts);
  const at = html.indexOf(HOLE);
  return at < 0 ? [html, ''] : [html.slice(0, at), html.slice(at + 1)];
}

function renderInline(node: PMNode, opts: HtmlExportOptions): string {
  let out = '';
  const open: { mark: Mark; close: string }[] = [];
  node.forEach((child) => {
    const marks = child.marks.filter((m) => !SKIPPED_MARKS.has(m.type.name));
    let keep = 0;
    while (keep < open.length && keep < marks.length && marks[keep]!.eq(open[keep]!.mark)) keep++;
    while (open.length > keep) out += open.pop()!.close;
    for (const mark of marks.slice(keep)) {
      const [before, after] = renderMark(mark, opts);
      out += before;
      open.push({ mark, close: after });
    }
    out += renderNode(child, opts);
  });
  while (open.length) out += open.pop()!.close;
  return out;
}

function renderNode(node: PMNode, opts: HtmlExportOptions): string {
  if (node.isText) return escapeText(node.text ?? '');
  const toDOM = node.type.spec.toDOM;
  if (!toDOM) return '';
  const html = renderSpec(toDOM(node), opts);
  if (node.isLeaf) return html.replace(HOLE, '');
  if (node.inlineContent) return fill(html, renderInline(node, opts));
  let content = '';
  node.forEach((child) => (content += renderNode(child, opts)));
  return fill(html, content);
}

/** The accepted view of a document, its embeds substituted, as a standalone HTML file. */
export function docToHtmlDocument(doc: PMNode, opts: HtmlExportOptions = {}): string {
  const body = docToHtml(doc, opts);
  const title = opts.title ? `<title>${escapeText(opts.title)}</title>\n` : '';
  return `<!doctype html>\n<html>\n<head>\n<meta charset="utf-8">\n${title}</head>\n<body>\n${body}\n</body>\n</html>\n`;
}

/** Just the body content, for tests and callers that embed it. */
export function docToHtml(doc: PMNode, opts: HtmlExportOptions = {}): string {
  let out = '';
  withEmbeds(doc, opts.embeds).forEach((child) => (out += renderNode(child, opts)));
  return out;
}
