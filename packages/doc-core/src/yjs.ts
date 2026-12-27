// The Yjs bridge, in the field Tiptap's Collaboration extension uses ("default").
import type { Node as PMNode } from '@tiptap/pm/model';
import type { Transaction } from '@tiptap/pm/state';
import {
  AddMarkStep,
  AddNodeMarkStep,
  AttrStep,
  DocAttrStep,
  RemoveMarkStep,
  RemoveNodeMarkStep,
  type Step,
} from '@tiptap/pm/transform';
import { updateYFragment } from '@tiptap/y-tiptap';
import { ContentAny, Item, XmlElement, getItem, isDeleted } from 'yjs';
import type * as Y from 'yjs';
import { hasBlockId, isValidBlockId, newId } from './ids.js';
import { readYFragment } from './repair.js';
import { getArxticSchema } from './schema.js';
import { blockSuggestion } from './types.js';
import { applyWhiteboardOps, parseWhiteboard, serializeWhiteboard } from './whiteboard.js';

/** The Y.Doc field holding the document, as Tiptap's Collaboration extension names it. */
export const YFIELD = 'default';

type BindingMetadata = Parameters<typeof updateYFragment>[3];
const emptyMeta = (): BindingMetadata => ({ mapping: new Map(), isOMark: new Map() });

/**
 * Reads the document from a Y.Doc, without changing it, and never throws. Any client can write anything into
 * the Y.Doc, so what it holds is repaired into a valid document (repairDoc): unknown nodes and marks, stray text,
 * nested sections and malformed attributes don't survive. An empty Y.Doc reads as one empty paragraph. A server
 * transaction built on the result writes the repairs back, along with its own changes.
 */
export function yDocToNode(ydoc: Y.Doc): PMNode {
  return readYFragment(ydoc.getXmlFragment(YFIELD), getArxticSchema());
}

/**
 * Makes the Y.Doc hold `node`, through y-tiptap's updateYFragment (the reconciliation the editor runs for local
 * edits). Only for creating a document and for restoring a version: on an existing document, a single pass
 * re-creates every character between the first and last change of each paragraph. Edits go through
 * writeTransactionToYDoc.
 */
export function writeNodeToYDoc(ydoc: Y.Doc, node: PMNode): void {
  ydoc.transact(() => updateYFragment(ydoc, ydoc.getXmlFragment(YFIELD), node, emptyMeta()));
}

export interface AssignYBlockIdsOptions {
  /** The most elements to give a new ID; the rest keep what they have until a later call. */
  limit?: number;
  generate?: () => string;
}

/**
 * Repairs block IDs in the Y.Doc itself: every element of a block type gets an `id` attribute, and a missing,
 * malformed or duplicate one a new one, by setting that attribute and nothing else. Of blocks with the same ID the
 * first keeps it, and one that a pending suggestion adds keeps it only when no accepted block has it. Unlike writing a repaired document back, it never rewrites structure, so it is safe on any content a client
 * wrote, however deep. One pass in document order, without recursion. Returns how many IDs it set; call it inside a
 * Yjs transaction. Blocks that only exist in the repaired document (yDocToNode wraps stray text in a paragraph, for
 * example) have no element to carry an ID: a server transaction writes them, with their IDs.
 */
export function assignYBlockIds(ydoc: Y.Doc, opts: AssignYBlockIdsOptions = {}): number {
  const generate = opts.generate ?? newId;
  let left = opts.limit ?? Infinity;
  const seen = new Set<string>();
  const repairs: XmlElement[] = [];
  const check = (element: XmlElement) => {
    if (!hasBlockId(element.nodeName)) return;
    const id: unknown = element.getAttribute('id');
    if (isValidBlockId(id) && !seen.has(id)) seen.add(id);
    else if (left-- > 0) repairs.push(element);
  };
  /** The blocks pending suggestions add, and all they hold. */
  const pending = new Set<unknown>();
  for (const node of ydoc.getXmlFragment(YFIELD).createTreeWalker((t) => t instanceof XmlElement)) {
    const element = node as XmlElement;
    const suggestion: unknown = element.getAttribute('suggestion');
    if (pending.has(element.parent) || (suggestion && blockSuggestion({ suggestion })?.op === 'insert')) pending.add(element);
    else check(element);
  }
  for (const element of pending) check(element as XmlElement);
  for (const element of repairs) {
    let fresh = generate();
    while (seen.has(fresh)) fresh = generate();
    seen.add(fresh);
    element.setAttribute('id', fresh);
  }
  return repairs.length;
}

/**
 * Keeps both drawings when two people write the same whiteboard at once, or one of them did so offline. A board is one
 * attribute, and of two values set without knowing of each other Yjs keeps one. Called in `afterTransaction`, while the
 * values that lost can still be read: their items that the kept scene lacks are added to it. An item both changed stays
 * as the kept scene has it, and one that only one of them erased can come back. Returns how many boards it wrote.
 */
export function mergeWhiteboards(transaction: Y.Transaction, origin: unknown): number {
  const { doc } = transaction;
  /** The value an attribute's value was written over. */
  const before = ({ origin: id }: Item): Item | null => {
    const item = id && getItem(doc.store, id);
    return item instanceof Item ? item : null;
  };
  const merged = new Map<XmlElement, string>();
  for (const [type, keys] of transaction.changed) {
    if (!(type instanceof XmlElement) || type.nodeName !== 'whiteboard' || !keys.has('scene')) continue;
    const kept = type._map.get('scene');
    if (!kept || kept.deleted) continue;
    // The kept value, and those this transaction dropped. One that another was written over is no loss.
    const values = [kept];
    for (let item = kept.left; item; item = item.left) {
      if (item.content instanceof ContentAny && isDeleted(transaction.deleteSet, item.id)) values.push(item);
    }
    if (values.length === 1) continue;
    const replaced = new Set<Item>();
    for (const value of values) {
      for (let item = before(value); item && !replaced.has(item); item = before(item)) replaced.add(item);
    }
    const lost = values.slice(1).filter((value) => !replaced.has(value));
    const source: unknown = type.getAttribute('scene');
    let scene = parseWhiteboard(source);
    for (const value of lost) {
      const ids = new Set(scene.items.map((i) => i.id));
      const missing = parseWhiteboard(value.content.getContent()[0]).items.filter((i) => !ids.has(i.id));
      if (missing.length) scene = applyWhiteboardOps(scene, [{ op: 'add', items: missing }]);
    }
    const both = serializeWhiteboard(scene);
    if (both !== source) merged.set(type, both);
  }
  if (merged.size) {
    doc.transact(() => {
      for (const [board, scene] of merged) board.setAttribute('scene', scene);
    }, origin);
  }
  return merged.size;
}

/** Steps that change only marks or attributes, never text or structure. */
const marksOrAttrsOnly = (step: Step): boolean =>
  step instanceof AddMarkStep ||
  step instanceof RemoveMarkStep ||
  step instanceof AttrStep ||
  step instanceof DocAttrStep ||
  step instanceof AddNodeMarkStep ||
  step instanceof RemoveNodeMarkStep;

/**
 * The server's write path: replays `tr` step by step (each of `tr.docs` after the first, then `tr.doc`).
 * updateYFragment diffs each text node once, by common prefix and suffix, so one pass per step keeps each pass
 * to that step's range: untouched words keep their Yjs items, and only the changed characters are created.
 * A run of steps that change only marks or attributes is written in one pass, after its last step: they change
 * no text, so nothing is re-created, and a pass costs the whole document, so one per step would make a long run
 * (thousands of attribute changes) quadratic.
 *
 * Call it inside the caller's Yjs transaction (Hocuspocus `DirectConnection.transact`), with a transaction
 * built on the document yDocToNode read in that same callback, so no other update lands in between.
 */
export function writeTransactionToYDoc(ydoc: Y.Doc, tr: Transaction): void {
  if (!tr.steps.length) return;
  const fragment = ydoc.getXmlFragment(YFIELD);
  // One binding mapping across the steps, as the editor keeps one: unchanged nodes are then skipped by identity.
  const meta = emptyMeta();
  ydoc.transact(() => {
    for (let i = 1; i <= tr.steps.length; i++) {
      if (i < tr.steps.length && marksOrAttrsOnly(tr.steps[i - 1]!) && marksOrAttrsOnly(tr.steps[i]!)) continue;
      updateYFragment(ydoc, fragment, i < tr.docs.length ? tr.docs[i]! : tr.doc, meta);
    }
  });
}
