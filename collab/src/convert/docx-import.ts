// DOCX import (C24.1), run in a conversion worker: the ZIP is checked and opened by docx-zip.ts, mammoth turns the
// document into HTML, and the existing HTML import turns that into the document schema, so a Word file gets exactly
// the rules every other import gets (C2's link schemes, the 20,000-block cap). Images are taken out on the way:
// only PNG, JPEG, GIF and WebP (by their bytes), at most MAX_IMAGES and MAX_IMAGE_BYTES in all, each referenced in
// the document as `arxtic-import:<n>` for the API to store and replace with a file ID. Comments are left out,
// tracked changes read as their current text, footnotes and endnotes are appended as a list, merged table cells are
// flattened (Markdown tables have no spans), and a table without a header row gets its first row as the header.
import { createHash } from 'node:crypto';
import mammoth from 'mammoth';
import type { JSONContent } from '@tiptap/core';
import { markdownToDoc } from '@arxtic/doc-core';
import { markNumbers, readNumbers } from './docx-numbers.js';
import { openDocx, type DocxPackage } from './docx-zip.js';
import { htmlToMarkdown } from './html-import.js';
import { checkBlocks, checkEstimate, MAX_BLOCKS, TooLargeToConvertError } from './limits.js';

export const MAX_IMAGES = 50;
export const MAX_IMAGE_BYTES = 20 * 1024 * 1024;
export const MAX_WARNINGS = 20;
export const MAX_WARNING_CHARS = 200;
/** How an imported image is referenced in the returned document, until the API stores it. */
export const IMAGE_REF_PREFIX = 'arxtic-import:';
/** A merged cell spans at most this many columns once flattened; a larger span is a crafted table. */
const MAX_SPAN = 100;

/** An image the document uses, for the API to store as a file of the new document. */
export interface ImportedImage {
  ref: string;
  contentType: string;
  /** Base64. */
  data: string;
}

export interface DocxImport {
  json: JSONContent;
  images: ImportedImage[];
  warnings: string[];
}

/**
 * Word styles beyond mammoth's defaults (headings 1 to 6, lists, bold, italic, strikethrough). Underline is kept
 * (mammoth leaves it out by default); headings 4 to 6 become level 3 in the schema. The `Code`, `Code Block` and
 * `Quote` styles are what the DOCX export writes, so they come back as code, code blocks and quotes.
 */
const STYLE_MAP = [
  'u => u',
  'highlight => mark',
  "p[style-name='Title'] => h1:fresh",
  "p[style-name='Subtitle'] => p:fresh",
  "r[style-name='Code'] => code",
  "p[style-name='Code Block'] => pre > code:separator('\\n')",
  "p[style-name='Quote'] => blockquote > p:fresh",
  "p[style-name='Intense Quote'] => blockquote > p:fresh",
];

/** Image formats by their first bytes: the ones imported, and names for the ones that aren't. */
export function imageType(data: Uint8Array): string | null {
  const at = (offset: number, bytes: number[]) => bytes.every((b, i) => data[offset + i] === b);
  const ascii = (offset: number, s: string) => at(offset, [...s].map((c) => c.charCodeAt(0)));
  if (at(0, [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a])) return 'image/png';
  if (at(0, [0xff, 0xd8, 0xff])) return 'image/jpeg';
  if (ascii(0, 'GIF87a') || ascii(0, 'GIF89a')) return 'image/gif';
  if (ascii(0, 'RIFF') && ascii(8, 'WEBP')) return 'image/webp';
  return null;
}

function formatName(data: Uint8Array): string {
  const at = (offset: number, bytes: number[]) => bytes.every((b, i) => data[offset + i] === b);
  const text = new TextDecoder('latin1').decode(data.subarray(0, 256)).toLowerCase();
  if (at(0, [0x01, 0x00, 0x00, 0x00]) && text.slice(40, 44) === ' emf') return 'EMF';
  if (at(0, [0xd7, 0xcd, 0xc6, 0x9a]) || at(0, [0x01, 0x00, 0x09, 0x00]) || at(0, [0x02, 0x00, 0x09, 0x00])) return 'WMF';
  if (text.includes('<svg')) return 'SVG';
  if (at(0, [0x49, 0x49, 0x2a, 0x00]) || at(0, [0x4d, 0x4d, 0x00, 0x2a])) return 'TIFF';
  if (at(0, [0x42, 0x4d])) return 'BMP';
  return 'an unknown format';
}

class Warnings {
  private readonly list: string[] = [];

  add(message: string): void {
    const text = message.replace(/\s+/g, ' ').trim();
    const cut = text.length > MAX_WARNING_CHARS ? `${text.slice(0, MAX_WARNING_CHARS - 1)}…` : text;
    if (cut && this.list.length < MAX_WARNINGS && !this.list.includes(cut)) this.list.push(cut);
  }

  get all(): string[] {
    return this.list;
  }
}

export type MammothElement = {
  type?: string;
  children?: MammothElement[];
  colSpan?: number;
  rowSpan?: number;
  isHeader?: boolean;
  styleName?: string | null;
  value?: string;
};

const emptyCell = (): MammothElement => ({ type: 'tableCell', children: [], colSpan: 1, rowSpan: 1 });

/**
 * A table's rows with every merged cell flattened: the cell keeps its content where it starts, and the places it
 * covered (to its right, and below) get empty cells, so every row has the same columns.
 */
function flattenRows(rows: MammothElement[]): MammothElement[] {
  const covered = new Map<number, number>();
  const out = rows.map((row) => {
    if (row.type !== 'tableRow') return row;
    const cells = row.children ?? [];
    const result: MammothElement[] = [];
    let col = 0;
    let next = 0;
    const coveredFrom = (c: number) => [...covered].some(([k, n]) => k >= c && n > 0);
    while (next < cells.length || coveredFrom(col)) {
      const left = covered.get(col) ?? 0;
      if (left > 0) {
        result.push(emptyCell());
        covered.set(col, left - 1);
        col++;
        continue;
      }
      if (next >= cells.length) {
        col++;
        result.push(emptyCell());
        continue;
      }
      const cell = cells[next++]!;
      const span = Math.min(MAX_SPAN, Math.max(1, Math.trunc(cell.colSpan ?? 1) || 1));
      const down = Math.min(rows.length, Math.max(1, Math.trunc(cell.rowSpan ?? 1) || 1));
      result.push({ ...cell, colSpan: 1, rowSpan: 1 });
      for (let k = 0; k < span; k++) {
        if (k > 0) result.push(emptyCell());
        if (down > 1) covered.set(col + k, down - 1);
      }
      col += span;
    }
    return { ...row, children: result };
  });
  const width = Math.max(0, ...out.map((r) => (r.type === 'tableRow' ? (r.children?.length ?? 0) : 0)));
  return out.map((r) => {
    if (r.type !== 'tableRow' || (r.children?.length ?? 0) >= width) return r;
    return { ...r, children: [...(r.children ?? []), ...Array.from({ length: width - (r.children?.length ?? 0) }, emptyCell)] };
  });
}

/**
 * mammoth's document with every table flattened (flattenRows), nested tables included. A table without a header row
 * gets its first row as the header: Markdown tables have one, and an empty one would be added otherwise.
 */
function flattenTables(element: MammothElement): MammothElement {
  if (!Array.isArray(element.children)) return element;
  const children = element.children.map(flattenTables);
  if (element.type !== 'table') return { ...element, children };
  const rows = flattenRows(children);
  const first = rows.findIndex((r) => r.type === 'tableRow');
  if (first >= 0 && !rows.some((r) => r.type === 'tableRow' && r.isHeader)) rows[first] = { ...rows[first]!, isHeader: true };
  return { ...element, children: rows };
}

/** Paragraph styles whose consecutive paragraphs become one block (STYLE_MAP): never counted on their own. */
const MERGING_STYLES = new Set(['Code Block', 'Quote', 'Intense Quote']);

/** Whether an element holds text that isn't only whitespace (iteratively: a paragraph nests runs and links). */
function hasText(element: MammothElement): boolean {
  const stack = [element];
  while (stack.length) {
    const e = stack.pop()!;
    if (e.type === 'text' && typeof e.value === 'string' && e.value.trim()) return true;
    if (Array.isArray(e.children)) stack.push(...e.children);
  }
  return false;
}

/**
 * Refuses a document that will have more than MAX_BLOCKS blocks before it is converted (TooLargeToConvertError), so
 * a file far past the cap stops here rather than after the HTML, Markdown and parse. It counts what surely becomes a
 * block of its own: a top-level paragraph with text (not in a style whose paragraphs merge), and a table row. The
 * exact count after the parse still applies.
 */
export function checkBlocksEarly(document: MammothElement): void {
  let blocks = 0;
  for (const child of document.children ?? []) {
    if (child.type === 'table') blocks += (child.children ?? []).filter((r) => r.type === 'tableRow').length;
    else if (child.type === 'paragraph' && !MERGING_STYLES.has(child.styleName ?? '') && hasText(child)) blocks++;
    if (blocks > MAX_BLOCKS) throw new TooLargeToConvertError(`more than ${MAX_BLOCKS}`);
  }
}

/**
 * mammoth's HTML, tidied where its fixed markup would come out wrong: a note's back link (`↑`) and its reference's
 * link go (the numbers stay), and table sections go (Markdown tables have one header row, then rows). mammoth escapes
 * all text, so its own markup is all these patterns can match.
 */
function tidyHtml(html: string): string {
  return readNumbers(html)
    .replace(/ ?<a href="#(?:footnote|endnote)-ref-[^"]*">↑<\/a>/g, '')
    .replace(/<a href="#(?:footnote|endnote)-[^"]*" id="(?:footnote|endnote)-ref-[^"]*">(\[\d+\])<\/a>/g, '$1')
    .replace(/<\/?(?:thead|tbody|tfoot)>/g, '');
}

const IMAGE_ID = /^arxtic-import-(\d+)$/;

/**
 * Image nodes' `fileId`s as references (`arxtic-import:<n>`). An image this import didn't make (none should exist)
 * becomes an empty paragraph rather than point at some file. Returns the references used.
 */
function rewriteImages(node: JSONContent, used: Set<string>): JSONContent {
  if (node.type === 'image') {
    const m = IMAGE_ID.exec(String(node.attrs?.['fileId'] ?? ''));
    if (!m) return { type: 'paragraph' };
    const ref = `${IMAGE_REF_PREFIX}${m[1]}`;
    used.add(ref);
    return { ...node, attrs: { ...node.attrs, fileId: ref } };
  }
  return node.content ? { ...node, content: node.content.map((c) => rewriteImages(c, used)) } : node;
}

const DOCUMENT_PART = 'word/document.xml';

/** mammoth's view of a checked package (its `file` input, which reads through docx-zip's checks), its lists numbered. */
function mammothFile(pkg: DocxPackage) {
  const part = (name: string) => (pkg.exists(name) ? pkg.text(name) : '');
  return {
    exists: (name: string) => pkg.exists(name),
    read: async (name: string, encoding?: string) => {
      if (encoding === 'base64') return Buffer.from(pkg.bytes(name)).toString('base64');
      if (encoding && name === DOCUMENT_PART) return markNumbers(pkg.text(name, encoding), part('word/numbering.xml'), part('word/styles.xml'));
      if (encoding) return pkg.text(name, encoding);
      return pkg.bytes(name);
    },
  };
}

/**
 * A DOCX file as a whole document's JSON (every block with a new ID), its images, and warnings for what was left out.
 * Throws TooLargeToConvertError past a cap (ZIP, images, blocks) and InvalidDocxError for a file that isn't a usable
 * Word document.
 */
export async function importDocx(input: Uint8Array): Promise<DocxImport> {
  const pkg = openDocx(input);
  const warnings = new Warnings();
  const images: ImportedImage[] = [];
  const seen = new Map<string, string>();
  let imageBytes = 0;
  // mammoth turns an image converter's error into a message, so a cap or a damaged part is remembered and thrown after.
  let failure: Error | null = null;

  const convertImage = mammoth.images.imgElement(async (image) => {
    let data: Uint8Array;
    try {
      data = await image.read();
    } catch (e) {
      failure ??= e as Error;
      return { src: '' };
    }
    const contentType = imageType(data);
    if (!contentType) {
      warnings.add(`An image in ${formatName(data)} was left out: only PNG, JPEG, GIF and WebP images are imported.`);
      return { src: '' };
    }
    const hash = createHash('sha256').update(data).digest('hex');
    let id = seen.get(hash);
    if (!id) {
      imageBytes += data.length;
      if (images.length >= MAX_IMAGES) {
        failure ??= new TooLargeToConvertError('?', `The file has more than ${MAX_IMAGES} images.`);
        return { src: '' };
      }
      if (imageBytes > MAX_IMAGE_BYTES) {
        failure ??= new TooLargeToConvertError('?', `The file's images add up to more than ${MAX_IMAGE_BYTES / (1024 * 1024)} MiB.`);
        return { src: '' };
      }
      id = `arxtic-import-${images.length}`;
      seen.set(hash, id);
      images.push({ ref: `${IMAGE_REF_PREFIX}${images.length}`, contentType, data: Buffer.from(data).toString('base64') });
    }
    return { src: '', 'data-file-id': id } as { src: string };
  });

  let result: { value: string; messages: { type: string; message: string }[] };
  try {
    // `file` is mammoth's input for an opened package (lib/unzip.js); its own ZIP reader never sees the file.
    result = await mammoth.convertToHtml({ file: mammothFile(pkg) } as unknown as { buffer: Buffer }, {
      styleMap: STYLE_MAP,
      includeEmbeddedStyleMap: false,
      externalFileAccess: false,
      // Empty paragraphs are kept, so a code block's blank lines are; the HTML import drops other empty ones.
      ignoreEmptyParagraphs: false,
      convertImage,
      transformDocument: (document: MammothElement) => {
        const flat = flattenTables(document);
        checkBlocksEarly(flat);
        return flat;
      },
    });
  } catch (e) {
    throw failure ?? e;
  }
  if (failure) throw failure;
  for (const m of result.messages) {
    // The image check above says what was left out, by the image's bytes rather than its declared type.
    if (!/^Image of type .* is unlikely to display in web browsers$/.test(m.message)) warnings.add(m.message);
  }

  const html = tidyHtml(result.value);
  checkEstimate('html', html);
  const markdown = htmlToMarkdown(html);
  checkEstimate('md', markdown);
  const doc = markdownToDoc(markdown);
  checkBlocks(doc);

  const used = new Set<string>();
  const json = rewriteImages(doc, used);
  return { json, images: images.filter((i) => used.has(i.ref)), warnings: warnings.all };
}

/** importDocx's answer as the route's JSON text, built here (a string crosses back to the event loop cheaply). */
export async function importDocxText(input: Uint8Array): Promise<string> {
  return JSON.stringify(await importDocx(input));
}
