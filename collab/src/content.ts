// Shared document helpers on top of doc-core: block ID repair as a transaction step, snapshots for versions, and
// the projection's derived columns.
import * as Y from 'yjs';
import { Slice, type Node as PMNode } from '@tiptap/pm/model';
import type { Transaction } from '@tiptap/pm/state';
import { ReplaceStep } from '@tiptap/pm/transform';
import { assignBlockIds, buildProjection, docHash, docToMarkdown, getArxticSchema, newId, repairDoc, type Projection } from '@arxtic/doc-core';
import type { Snapshot } from './db.js';
import { encodedState } from './encoding.js';
import { isUuid } from './names.js';

export const schema = getArxticSchema();

/** Blocks one repair gives a new ID; any others get theirs on the next store or server change. */
export const MAX_ID_REPAIRS = 20_000;

/**
 * Adds a step to `tr` that gives every block an ID and replaces duplicate or malformed ones (doc-core's
 * assignBlockIds), at most MAX_ID_REPAIRS of them. Run on every server transaction (C1, C5). It is one step that
 * replaces the content with the same content, new IDs included, whatever the number of repairs: written to the
 * Y.Doc, that is one pass, which changes only the attributes (nothing is re-created for connected editors). A step
 * per repair would cost a pass over the whole document each, and keep a copy of the document per step.
 * Returns how many blocks were given a new ID.
 */
export function repairBlockIds(tr: Transaction): number {
  const doc = tr.doc;
  let repaired = 0;
  const fixed = assignBlockIds(doc, () => (repaired++, newId()), { limit: MAX_ID_REPAIRS });
  if (fixed === doc) return 0;
  tr.step(new ReplaceStep(0, doc.content.size, new Slice(fixed.content, 0, 0)));
  return repaired;
}

const ITEMS = new Set(['listItem', 'taskItem', 'tableRow']);

/**
 * A document's blocks, counted as for the caps (top-level blocks, live sections' children, list items and table
 * rows), and its nodes other than text: about the elements its Y.Doc holds.
 */
export function countDocument(doc: PMNode): { blocks: number; nodes: number } {
  let blocks = 0;
  let nodes = 0;
  doc.descendants((node, _pos, parent) => {
    if (node.isText) return false;
    nodes++;
    const topLevel = parent === doc || (parent?.type.name === 'liveSection' && node.type.name !== 'liveSection');
    if ((topLevel && node.type.name !== 'liveSection') || ITEMS.has(node.type.name)) blocks++;
    return true;
  });
  return { blocks, nodes };
}

/** A document as a version stores it: the full Yjs state, the full JSON and the accepted Markdown. */
export function snapshotOf(ydoc: Y.Doc, node: PMNode): Snapshot {
  return { state: encodedState(ydoc), content: node.toJSON(), markdown: docToMarkdown(node) };
}

/** The text search indexes (C5): the blocks' accepted text joined by newlines. */
export const plainTextOf = (projection: Projection) => projection.blocks.map((b) => b.text).join('\n');

/** Section IDs for the uuid[] column. Any client can write a section ID, so anything but a UUID is left out. */
export const sectionIdsOf = (projection: Projection) =>
  [...new Set(projection.sections.map((s) => s.sectionId))].filter((id): id is string => isUuid(id));

/**
 * A document's state at or above this size has its projection, Markdown and renders built off the event loop, in
 * the conversion pool (building them for a 1M-character document stalled every other document for seconds). About
 * 10,000 words.
 */
export const OFF_THREAD_STATE_BYTES = 128 * 1024;

/** What a store writes beside the state (C4, C5): the projection as JSON text, and its derived columns. */
export interface StoreParts {
  projection: string;
  stateHash: string;
  blocks: number;
  markdown: string;
  plainText: string;
  sectionIds: string[];
  wordCount: number;
}

/** The store's columns for a document, built on whichever thread calls it. */
export function storeParts(node: PMNode): StoreParts {
  const projection = buildProjection(node);
  return {
    projection: JSON.stringify(projection),
    stateHash: projection.stateHash,
    blocks: projection.blocks.length,
    markdown: docToMarkdown(node),
    plainText: plainTextOf(projection),
    sectionIds: sectionIdsOf(projection),
    wordCount: projection.wordCount,
  };
}

/** The hash of stored version JSON, comparable with docHash of a live document; null if it can't be read. */
export function contentHash(json: unknown): string | null {
  try {
    return docHash(repairDoc(json, schema));
  } catch {
    return null;
  }
}
