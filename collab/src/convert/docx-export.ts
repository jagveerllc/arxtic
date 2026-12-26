// DOCX export (C24.2), run in a conversion worker: the accepted view (no suggestions, no comments) as a Word file,
// built with `docx`. The API sends the images the document shows; any it couldn't send, and formats Word files
// don't hold (WebP), become a placeholder line. Headings, lists (ordered with their start, task items with a box),
// quotes, code, callouts, details, tables with merged cells, images scaled to the 6.5 in text width, Mermaid as its
// source, whiteboards as their words, mentions as text, and links (http, https and mailto only) are mapped; live sections export their content, and
// embedded sections the content the API sent for them, or a placeholder (C42.3).
// The `Code`, `Code Block` and `Quote` styles are what the DOCX import maps back. The file's creator is "Arxtic" and
// its title the document's; nothing else about people goes in.
import * as Y from 'yjs';
import type { Mark, Node as PMNode } from '@tiptap/pm/model';
import {
  AlignmentType,
  BorderStyle,
  Document,
  ExternalHyperlink,
  HeadingLevel,
  ImageRun,
  LevelFormat,
  Packer,
  Paragraph,
  ShadingType,
  Table,
  TableCell,
  TableRow,
  TextRun,
  WidthType,
  type ILevelsOptions,
  type IParagraphOptions,
  type IRunOptions,
  type ParagraphChild,
} from 'docx';
import { isAllowedHref, mentionText, parseWhiteboard, whiteboardText, yDocToNode } from '@arxtic/doc-core';
import { imageType } from './docx-import.js';
import { withEmbeds, type ExportEmbeds } from './embeds.js';
import { TooLargeToConvertError } from './limits.js';

/** The largest file an export may produce (C24.2). */
export const MAX_DOCX_BYTES = 64 * 1024 * 1024;
export const DOCX_CONTENT_TYPE = 'application/vnd.openxmlformats-officedocument.wordprocessingml.document';

/** The text width of a Letter or A4 page with 1 in margins, in pixels at 96 dpi: 6.5 in; and a page's height, 9 in. */
const MAX_IMAGE_WIDTH_PX = 624;
const MAX_IMAGE_HEIGHT_PX = 864;
/** 6.5 in in twentieths of a point, for table column widths. */
const TEXT_WIDTH_TWIPS = 9360;
const INDENT = 720;
const HANGING = 360;
/** Word lists have nine levels. */
const MAX_LEVEL = 8;
const MONOSPACE = 'Consolas';
const SHADE = 'F2F2F2';
const HIGHLIGHT = 'yellow';
const TONE_LABELS: Record<string, string> = { info: 'Note', warning: 'Warning', success: 'Tip', danger: 'Caution' };

/** An image the API loaded for the export: its type, and its bytes in base64. */
export interface ExportImage {
  contentType: string;
  data: string;
}

export interface DocxExportOptions {
  title?: string;
  images?: Record<string, ExportImage>;
  /** The content of the document's embedded sections, by section ID (C42.3); any other embed is a placeholder. */
  embeds?: ExportEmbeds;
  /** The size cap; MAX_DOCX_BYTES unless a test lowers it. */
  maxBytes?: number;
}

/** Characters XML 1.0 can't hold (C0 controls but tab and line breaks, U+FFFE, U+FFFF, lone surrogates) are removed. */
// eslint-disable-next-line no-control-regex
const NOT_XML = /[\u0000-\u0008\u000B\u000C\u000E-\u001F￾￿]|[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]/g;
const clean = (s: unknown): string => String(s ?? '').replace(NOT_XML, '');

/** A link Word may follow: http, https and mailto (C2's `#fragment` and `arxtic-*:` links mean nothing outside). */
const exportedHref = (href: unknown): string | null =>
  isAllowedHref(href) && /^(?:https?:|mailto:)/i.test(href) ? href : null;

/** An image's size in pixels from its header (PNG, GIF, JPEG); null when it can't be read. */
export function imageSize(data: Uint8Array): { width: number; height: number } | null {
  const buf = Buffer.from(data.buffer, data.byteOffset, data.byteLength);
  const type = imageType(data);
  try {
    if (type === 'image/png' && buf.length >= 24) return positive(buf.readUInt32BE(16), buf.readUInt32BE(20));
    if (type === 'image/gif' && buf.length >= 10) return positive(buf.readUInt16LE(6), buf.readUInt16LE(8));
    if (type === 'image/jpeg') {
      let i = 2;
      while (i + 9 < buf.length) {
        if (buf[i] !== 0xff) return null;
        const marker = buf[i + 1]!;
        if (marker === 0xff) {
          i++;
          continue;
        }
        // Start of frame (baseline, progressive and the rest), but not DHT, JPG or DAC.
        if (marker >= 0xc0 && marker <= 0xcf && marker !== 0xc4 && marker !== 0xc8 && marker !== 0xcc) {
          return positive(buf.readUInt16BE(i + 7), buf.readUInt16BE(i + 5));
        }
        if (marker === 0x01 || (marker >= 0xd0 && marker <= 0xd9)) {
          i += 2;
          continue;
        }
        i += 2 + buf.readUInt16BE(i + 2);
      }
    }
  } catch {
    return null;
  }
  return null;
}

const positive = (width: number, height: number) => (width > 0 && height > 0 ? { width, height } : null);

/** Where a block is: indented by quotes, lists and callouts, shaded in callouts and code. */
interface Context {
  indent: number;
  quote: boolean;
  shading: string | null;
}

const TOP: Context = { indent: 0, quote: false, shading: null };

/** One export: the numbering definitions its lists need, and the images it has. */
class DocxWriter {
  private readonly references = new Map<string, ILevelsOptions[]>();
  private instance = 0;

  constructor(private readonly images: Record<string, ExportImage>) {}

  numbering() {
    return { config: [...this.references].map(([reference, levels]) => ({ reference, levels })) };
  }

  blocks(node: PMNode, ctx: Context): (Paragraph | Table)[] {
    const out: (Paragraph | Table)[] = [];
    let previous: string | null = null;
    node.forEach((child) => {
      // Consecutive `Code Block` paragraphs read back as one code block: an empty line keeps two apart.
      if (previous === 'codeBlock' && (child.type.name === 'codeBlock' || child.type.name === 'mermaid')) out.push(this.paragraph({ ...ctx, quote: false }));
      out.push(...this.block(child, ctx));
      previous = child.type.name;
    });
    return out;
  }

  private paragraph(ctx: Context, opts: IParagraphOptions = {}): Paragraph {
    return new Paragraph({
      ...(ctx.quote && !opts.style ? { style: 'Quote' } : {}),
      ...(ctx.indent && !opts.indent ? { indent: { left: ctx.indent } } : {}),
      ...(ctx.shading ? { shading: { type: ShadingType.CLEAR, color: 'auto', fill: ctx.shading } } : {}),
      ...opts,
    });
  }

  private block(node: PMNode, ctx: Context): (Paragraph | Table)[] {
    switch (node.type.name) {
      case 'paragraph':
        return [this.paragraph(ctx, { children: this.inline(node) })];
      case 'heading': {
        const level = Math.min(3, Math.max(1, Number(node.attrs['level']) || 1));
        const heading = [HeadingLevel.HEADING_1, HeadingLevel.HEADING_2, HeadingLevel.HEADING_3][level - 1];
        return [this.paragraph(ctx, { heading, children: this.inline(node), keepNext: true })];
      }
      case 'blockquote':
        return this.blocks(node, { ...ctx, quote: true, indent: ctx.indent + INDENT });
      case 'bulletList':
      case 'orderedList':
      case 'taskList':
        return this.list(node, ctx, 0);
      case 'codeBlock':
        return this.code(node.textContent, ctx);
      case 'mermaid':
        return [
          ...this.code(String(node.attrs['source'] ?? ''), ctx),
          this.paragraph(ctx, { children: [new TextRun({ text: 'Mermaid diagram', italics: true })] }),
        ];
      case 'whiteboard': {
        // Word files get the whiteboard's words; the drawing stays in Arxtic (and in HTML exports).
        const words = whiteboardText(parseWhiteboard(node.attrs['scene']));
        return [this.paragraph(ctx, { children: [new TextRun({ text: words ? `Whiteboard: ${words}` : 'Whiteboard', italics: true })] })];
      }
      case 'callout': {
        const label = TONE_LABELS[String(node.attrs['tone'])] ?? 'Note';
        const inner = { ...ctx, shading: SHADE };
        return [this.paragraph(inner, { children: [new TextRun({ text: label, bold: true })], keepNext: true }), ...this.blocks(node, inner)];
      }
      case 'details': {
        const out: (Paragraph | Table)[] = [];
        node.forEach((part) => {
          if (part.type.name === 'detailsSummary') {
            out.push(this.paragraph(ctx, { children: [new TextRun({ text: clean(part.textContent), bold: true })], keepNext: true }));
          } else {
            out.push(...this.blocks(part, ctx));
          }
        });
        return out;
      }
      case 'table':
        return [this.table(node)];
      case 'image':
        return [this.image(node, ctx)];
      case 'horizontalRule':
        return [this.paragraph(ctx, { thematicBreak: true })];
      case 'liveSection':
        return this.blocks(node, ctx);
      default:
        // Anything else that holds blocks keeps its content.
        return node.isTextblock ? [this.paragraph(ctx, { children: this.inline(node) })] : this.blocks(node, ctx);
    }
  }

  /** One `Code Block` paragraph per line, which the import joins back into one code block. */
  private code(text: string, ctx: Context): Paragraph[] {
    return clean(text)
      .split('\n')
      .map((line) => this.paragraph({ ...ctx, quote: false }, { style: 'CodeBlock', children: [new TextRun({ text: line })] }));
  }

  private list(node: PMNode, ctx: Context, depth: number): (Paragraph | Table)[] {
    const level = Math.min(depth, MAX_LEVEL);
    const kind = node.type.name;
    let reference: string | null = null;
    if (kind === 'bulletList') reference = this.reference('bullet', LevelFormat.BULLET, 1);
    if (kind === 'orderedList') {
      const start = Math.max(0, Math.trunc(Number(node.attrs['start'] ?? 1)) || 0) || 1;
      reference = this.reference(`ordered-${start}`, LevelFormat.DECIMAL, start);
    }
    // Every list numbers on its own: a new instance restarts it.
    const instance = ++this.instance;
    const indent = { left: ctx.indent + INDENT * (level + 1), hanging: HANGING };
    const out: (Paragraph | Table)[] = [];
    node.forEach((item) => {
      let first = true;
      item.forEach((child) => {
        const name = child.type.name;
        if (name === 'bulletList' || name === 'orderedList' || name === 'taskList') {
          out.push(...this.list(child, ctx, depth + 1));
        } else if (first && child.type.name === 'paragraph') {
          const box = kind === 'taskList' ? [new TextRun({ text: item.attrs['checked'] ? '☑ ' : '☐ ' })] : [];
          out.push(
            this.paragraph(ctx, {
              ...(reference ? { numbering: { reference, level, instance } } : {}),
              indent,
              children: [...box, ...this.inline(child)],
            }),
          );
        } else {
          out.push(...this.block(child, { ...ctx, indent: indent.left }));
        }
        first = false;
      });
    });
    return out;
  }

  private reference(name: string, format: (typeof LevelFormat)[keyof typeof LevelFormat], start: number): string {
    if (!this.references.has(name)) {
      const bullets = ['•', '◦', '▪'];
      this.references.set(
        name,
        Array.from({ length: MAX_LEVEL + 1 }, (_, level) => ({
          level,
          format,
          text: format === LevelFormat.BULLET ? bullets[level % 3]! : `%${level + 1}.`,
          start,
          alignment: AlignmentType.LEFT,
          style: { paragraph: { indent: { left: INDENT * (level + 1), hanging: HANGING } } },
        })),
      );
    }
    return name;
  }

  private table(node: PMNode): Table {
    let columns = 0;
    node.firstChild?.forEach((cell) => (columns += Math.max(1, Number(cell.attrs['colspan']) || 1)));
    columns = Math.max(1, columns);
    const rows: TableRow[] = [];
    let index = 0;
    node.forEach((row) => {
      const header = index++ === 0 && row.childCount > 0 && [...Array(row.childCount).keys()].every((i) => row.child(i).type.name === 'tableHeader');
      const cells: TableCell[] = [];
      row.forEach((cell) => {
        const children = this.blocks(cell, TOP);
        // A Word table cell must end with a paragraph.
        if (!(children[children.length - 1] instanceof Paragraph)) children.push(new Paragraph({}));
        cells.push(
          new TableCell({
            children,
            columnSpan: Math.max(1, Number(cell.attrs['colspan']) || 1),
            rowSpan: Math.max(1, Number(cell.attrs['rowspan']) || 1),
            ...(cell.type.name === 'tableHeader' ? { shading: { type: ShadingType.CLEAR, color: 'auto', fill: SHADE } } : {}),
          }),
        );
      });
      if (cells.length) rows.push(new TableRow({ children: cells, ...(header ? { tableHeader: true } : {}) }));
    });
    if (!rows.length) rows.push(new TableRow({ children: [new TableCell({ children: [new Paragraph({})] })] }));
    return new Table({
      rows,
      width: { size: 100, type: WidthType.PERCENTAGE },
      columnWidths: Array.from({ length: columns }, () => Math.floor(TEXT_WIDTH_TWIPS / columns)),
    });
  }

  private image(node: PMNode, ctx: Context): Paragraph {
    const alt = clean(node.attrs['alt']).slice(0, 1000);
    const placeholder = () =>
      this.paragraph(ctx, { children: [new TextRun({ text: `[Image not included${alt ? `: ${alt}` : ''}]`, italics: true })] });
    const fileId = node.attrs['fileId'];
    const image = typeof fileId === 'string' && Object.prototype.hasOwnProperty.call(this.images, fileId) ? this.images[fileId] : undefined;
    if (!image) return placeholder();
    const data = Buffer.from(image.data, 'base64');
    const type = { 'image/png': 'png', 'image/jpeg': 'jpg', 'image/gif': 'gif' }[imageType(data) ?? ''] as 'png' | 'jpg' | 'gif' | undefined;
    if (!type) return placeholder();
    const natural = imageSize(data) ?? { width: MAX_IMAGE_WIDTH_PX, height: Math.round(MAX_IMAGE_WIDTH_PX * 0.75) };
    const shown = Number(node.attrs['width']);
    const width = Number.isFinite(shown) && shown > 0 ? shown : natural.width;
    const height = (natural.height * width) / natural.width;
    const scale = Math.min(1, MAX_IMAGE_WIDTH_PX / width, MAX_IMAGE_HEIGHT_PX / height);
    return this.paragraph(ctx, {
      children: [
        new ImageRun({
          type,
          data,
          transformation: { width: Math.max(1, Math.round(width * scale)), height: Math.max(1, Math.round(height * scale)) },
          altText: { name: alt || 'Image', description: alt, title: alt },
        }),
      ],
    });
  }

  /** A textblock's text, marks, links, breaks and mentions as runs and hyperlinks. */
  private inline(node: PMNode): ParagraphChild[] {
    const out: ParagraphChild[] = [];
    let link: { href: string; runs: TextRun[] } | null = null;
    const flush = () => {
      if (link) out.push(new ExternalHyperlink({ link: link.href, children: link.runs }));
      link = null;
    };
    node.forEach((child) => {
      let run: TextRun | null = null;
      if (child.isText) run = new TextRun({ text: clean(child.text), ...runOptions(child.marks) });
      else if (child.type.name === 'hardBreak') run = new TextRun({ break: 1 });
      else if (child.type.name === 'mention') run = new TextRun({ text: clean(mentionText(child.attrs)), ...runOptions(child.marks) });
      else if (child.textContent) run = new TextRun({ text: clean(child.textContent) });
      if (!run) return;
      const href = exportedHref(child.marks.find((m) => m.type.name === 'link')?.attrs['href']);
      if (href !== (link?.href ?? null)) flush();
      if (href) {
        link ??= { href, runs: [] };
        link.runs.push(run);
      } else {
        out.push(run);
      }
    });
    flush();
    return out;
  }
}

function runOptions(marks: readonly Mark[]): IRunOptions {
  const has = (name: string) => marks.some((m) => m.type.name === name);
  const linked = marks.some((m) => m.type.name === 'link' && exportedHref(m.attrs['href']));
  return {
    ...(has('bold') ? { bold: true } : {}),
    ...(has('italic') ? { italics: true } : {}),
    ...(has('underline') ? { underline: {} } : {}),
    ...(has('strike') ? { strike: true } : {}),
    ...(has('highlight') ? { highlight: HIGHLIGHT } : {}),
    ...(has('code') ? { style: 'Code' } : linked ? { style: 'Hyperlink' } : {}),
  };
}

/**
 * A document (its accepted view, embeds substituted) as a DOCX file. Throws TooLargeToConvertError past MAX_DOCX_BYTES
 * or the structural cap, and InvalidEmbedError for embedded content that isn't blocks a live section can hold.
 */
export async function docToDocx(doc: PMNode, opts: DocxExportOptions = {}): Promise<Uint8Array> {
  const writer = new DocxWriter(opts.images ?? {});
  const children = writer.blocks(withEmbeds(doc, opts.embeds), TOP);
  const file = new Document({
    creator: 'Arxtic',
    lastModifiedBy: 'Arxtic',
    title: clean(opts.title ?? '').slice(0, 1000),
    description: '',
    styles: {
      paragraphStyles: [
        {
          id: 'CodeBlock',
          name: 'Code Block',
          basedOn: 'Normal',
          run: { font: MONOSPACE, size: 20 },
          paragraph: { spacing: { before: 0, after: 0 }, shading: { type: ShadingType.CLEAR, color: 'auto', fill: SHADE } },
        },
        {
          id: 'Quote',
          name: 'Quote',
          basedOn: 'Normal',
          paragraph: { border: { left: { style: BorderStyle.SINGLE, size: 12, color: 'BFBFBF', space: 8 } } },
        },
      ],
      characterStyles: [{ id: 'Code', name: 'Code', run: { font: MONOSPACE, shading: { type: ShadingType.CLEAR, color: 'auto', fill: SHADE } } }],
    },
    numbering: writer.numbering(),
    sections: [{ children: children.length ? children : [new Paragraph({})] }],
  });
  const bytes = await Packer.toBuffer(file);
  const max = Math.min(opts.maxBytes ?? MAX_DOCX_BYTES, MAX_DOCX_BYTES);
  if (bytes.length > max) {
    throw new TooLargeToConvertError('?', `The Word file would be larger than ${max >= 1024 * 1024 ? `${max / (1024 * 1024)} MiB` : `${max} bytes`}.`);
  }
  return new Uint8Array(bytes.buffer, bytes.byteOffset, bytes.byteLength);
}

/** A stored Yjs state as a DOCX file: the accepted view, without suggestions or comments (C24.2), embeds substituted (C42.3). */
export async function exportDocx(state: Uint8Array, opts: DocxExportOptions = {}): Promise<Uint8Array> {
  const ydoc = new Y.Doc();
  let doc: PMNode;
  try {
    Y.applyUpdate(ydoc, state);
    doc = yDocToNode(ydoc);
  } finally {
    ydoc.destroy();
  }
  return docToDocx(doc, opts);
}
