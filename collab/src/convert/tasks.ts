// The conversions that run off the event loop, in the worker pool (CONTRACTS C7): Markdown and HTML import,
// creating documents from Markdown or untrusted JSON, export (with embeds, C42.3), renders (C21, C42.2), and for a large document
// (OFF_THREAD_STATE_BYTES) its projection, Markdown and version snapshot. Each one is a pure
// function of its input. What goes back to the event loop as a big structure goes as JSON text: a string crosses
// threads far faster than the object would.
import * as Y from 'yjs';
import type { JSONContent } from '@tiptap/core';
import {
  InvalidMarkdownError,
  assignBlockIds,
  docHash,
  docToMarkdown,
  documentRender,
  getArxticSchema,
  markdownToBlocks,
  markdownToDoc,
  markdownToDocWithRefs,
  repairDoc,
  sectionRender,
  writeNodeToYDoc,
  yDocToNode,
  type ExportPaths,
  type ImportRef,
  type RenderView,
} from '@arxtic/doc-core';
import { countDocument, storeParts, type StoreParts } from '../content.js';
import { MAX_DOCUMENT_NODES } from '../size.js';
import { exportDocx } from './docx-export.js';
import { importDocxText } from './docx-import.js';
import { withEmbeds, type ExportEmbeds } from './embeds.js';
import { docToHtmlDocument } from './html-export.js';
import { htmlToMarkdown } from './html-import.js';
import { checkBlocks, checkEstimate, MAX_BLOCKS, TooLargeToConvertError } from './limits.js';

export type ImportFormat = 'md' | 'html';
export type ExportFormat = 'md' | 'html';

export interface ExportOptions {
  title?: string;
  fileUrl?: string | null;
  /** The content of the document's embedded sections, by section ID (C42.3); any other embed is a placeholder. */
  embeds?: ExportEmbeds;
  /** Markdown only: paths an archive export writes for files and other documents (C48), instead of their IDs. */
  paths?: ExportPaths;
}

/**
 * Markdown (or HTML) as a whole document's JSON, every block with a new ID. Throws TooLargeToConvertError past
 * the structural cap (limits.ts).
 */
export function importContent(format: ImportFormat, content: string): JSONContent {
  checkEstimate(format, content);
  const markdown = format === 'html' ? htmlToMarkdown(content) : content;
  if (format === 'html') checkEstimate('md', markdown);
  const doc = markdownToDoc(markdown);
  checkBlocks(doc);
  return doc;
}

/**
 * An archive's Markdown (or HTML) as a whole document's JSON (C48): as importContent, but relative images and links,
 * and Obsidian wikilinks, come back as `arxtic-import:<n>` placeholders listed in `refs`, for the API to resolve.
 */
export function importContentWithRefs(format: ImportFormat, content: string): { json: JSONContent; refs: ImportRef[] } {
  checkEstimate(format, content);
  const markdown = format === 'html' ? htmlToMarkdown(content) : content;
  if (format === 'html') checkEstimate('md', markdown);
  const { doc, refs } = markdownToDocWithRefs(markdown);
  checkBlocks(doc);
  return { json: doc, refs };
}

/** Patch-style Markdown as top-level blocks; throws InvalidMarkdownError (C3), or TooLargeToConvertError. */
export function parseBlocks(markdown: string): JSONContent[] {
  checkEstimate('md', markdown);
  const blocks = markdownToBlocks(markdown);
  checkBlocks({ type: 'doc', content: blocks });
  return blocks;
}

/** The longest that reading a patch's Markdown may take. */
const MAX_PATCH_READ_MS = 2000;

/**
 * Reads a patch's Markdown once here, because the patch then reads it on the event loop, where everyone waits for it.
 * Text made to be slow (thousands of unclosed links, say) is refused; ordinary Markdown of the largest size takes less
 * than half a second. Markdown that isn't valid passes: the patch reports it as that edit's conflict.
 */
export function checkPatchMarkdown(edits: string[]): void {
  const started = performance.now();
  for (const markdown of edits) {
    try {
      markdownToBlocks(markdown);
    } catch (e) {
      if (!(e instanceof InvalidMarkdownError)) throw e;
    }
    if (performance.now() - started > MAX_PATCH_READ_MS) throw new TooLargeToConvertError('', "The patch's Markdown takes too long to read.");
  }
}

/**
 * Untrusted document JSON fitted to the schema, with every block given a unique ID (C3). Throws
 * TooLargeToConvertError past the structural cap; a stored version is counted too, since restoring it converts
 * it.
 */
export function repairJson(json: unknown): JSONContent {
  checkBlocks(json);
  return assignBlockIds(repairDoc(json, getArxticSchema())).toJSON() as JSONContent;
}

/**
 * A stored Yjs state as an exported file: the accepted view, without suggestions or comments, its embedded sections
 * replaced by the content in `opts.embeds` or a placeholder (C42.3).
 */
export function exportState(state: Uint8Array, format: ExportFormat, opts: ExportOptions = {}): string {
  const ydoc = new Y.Doc();
  try {
    Y.applyUpdate(ydoc, state);
    const doc = yDocToNode(ydoc);
    if (format === 'html') return docToHtmlDocument(doc, opts);
    const markdown = docToMarkdown(withEmbeds(doc, opts.embeds), { paths: opts.paths });
    return markdown.endsWith('\n') ? markdown : `${markdown}\n`;
  } finally {
    ydoc.destroy();
  }
}

/** A render as the worker hands it back: its hash, and its content as JSON text. */
export interface RenderResult {
  stateHash: string;
  renderHash: string;
  content: string;
}

/**
 * A stored or encoded state's render (C21, C42.2), off the event loop: the whole document's reader or public view, or
 * with `sectionId` that view cut down to one live section's children; null when the view has no attached node for the
 * section. The content goes as JSON text (a string crosses back to the event loop far faster than the object would).
 * The collab service renders a document already in memory the same way.
 */
export function render(state: Uint8Array, view: RenderView, sectionId: string | null): RenderResult | null {
  const ydoc = new Y.Doc();
  try {
    Y.applyUpdate(ydoc, state);
    const doc = yDocToNode(ydoc);
    const r = sectionId === null ? documentRender(doc, view) : sectionRender(doc, sectionId, view);
    return r && { stateHash: docHash(doc), renderHash: r.renderHash, content: JSON.stringify(r.content) };
  } finally {
    ydoc.destroy();
  }
}

/** A stored or encoded state's store columns: its projection (as JSON text), Markdown and the rest. */
export function projectState(state: Uint8Array): StoreParts {
  const ydoc = new Y.Doc();
  try {
    Y.applyUpdate(ydoc, state);
    return storeParts(yDocToNode(ydoc));
  } finally {
    ydoc.destroy();
  }
}

/** A state as a version snapshot stores it (its JSON as text, and its accepted Markdown), with its docHash. */
export function snapshotState(state: Uint8Array): { content: string; markdown: string; hash: string } {
  const ydoc = new Y.Doc();
  try {
    Y.applyUpdate(ydoc, state);
    const doc = yDocToNode(ydoc);
    return { content: JSON.stringify(doc.toJSON()), markdown: docToMarkdown(doc), hash: docHash(doc) };
  } finally {
    ydoc.destroy();
  }
}

/** A new document, whole: its Yjs state, its version 1's content (JSON text), and its store columns. */
export interface CreatedState extends StoreParts {
  state: Uint8Array;
  content: string;
}

/** importContent's document as JSON text, for createState (a string crosses threads cheaply). */
export function importText(format: ImportFormat, content: string): string {
  return JSON.stringify(importContent(format, content));
}

/**
 * A new document (POST /internal/documents), built here end to end, so a document of any size is created without the
 * event loop doing more than storing it: from importText's output (`imported`, Markdown imported by a task of its
 * own, so each step has the whole time limit), from untrusted JSON, or empty. The caps are those of a server change:
 * at most MAX_BLOCKS blocks and MAX_DOCUMENT_NODES elements (TooLargeToConvertError, 413).
 */
export function createState(source: { imported: string } | { json: unknown } | null): CreatedState {
  const json = !source
    ? repairJson({ type: 'doc', content: [{ type: 'paragraph' }] })
    : 'imported' in source
      ? (JSON.parse(source.imported) as JSONContent)
      : repairJson(source.json);
  const node = getArxticSchema().nodeFromJSON(json);
  node.check();
  const { blocks, nodes } = countDocument(node);
  if (blocks > MAX_BLOCKS) throw new TooLargeToConvertError(blocks);
  if (nodes > MAX_DOCUMENT_NODES) throw new TooLargeToConvertError(blocks, `The document has more than ${MAX_DOCUMENT_NODES} elements: ${nodes}.`);
  const ydoc = new Y.Doc();
  try {
    writeNodeToYDoc(ydoc, node);
    const state = Y.encodeStateAsUpdate(ydoc);
    return { ...storeParts(yDocToNode(ydoc)), state, content: JSON.stringify(node.toJSON()) };
  } finally {
    ydoc.destroy();
  }
}

export const TASKS = {
  importContent,
  importContentWithRefs,
  importText,
  parseBlocks,
  checkPatchMarkdown,
  repairJson,
  exportState,
  render,
  projectState,
  snapshotState,
  createState,
  // DOCX (C24): both return a promise, which the worker awaits.
  importDocx: importDocxText,
  exportDocx,
} as const;
export type TaskName = keyof typeof TASKS;
