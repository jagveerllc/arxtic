// Document size caps (C7 "Document size caps"). Every store and server change reads and projects the whole
// document on the event loop, and every Yjs struct is heap, so a document's size must stay bounded: at most
// MAX_DOCUMENT_BLOCKS blocks (counted as for conversions: top-level blocks, live sections' children, list items and
// table rows), MAX_DOCUMENT_NODES elements in all, MAX_DOCUMENT_STRUCTS Yjs structs, MAX_STATE_BYTES of encoded
// state, and types nested at most MAX_DOCUMENT_DEPTH deep.
//
// A client update that would take a document past one of them is refused before it is applied (admit, on what
// inspectUpdate found in it). A document can still be over them when it was stored that way (before these caps)
// or when a server change grew its state past the byte or struct cap: it is then read-only for every connection,
// and one loaded from storage that way is not projected again; only a restore changes it.
//
// Measuring exactly costs a pass over the document (and encoding its state), too much for every keystroke. So each
// update adds an upper bound to the last exact measure (its bytes, and as many new elements as its bytes could
// hold), and the document is measured exactly when that bound would pass a cap, at load and at every store.
import * as Y from 'yjs';
import { MAX_BLOCKS } from './convert/limits.js';
import { encodedState } from './encoding.js';
import { countStructs, MAX_DOCUMENT_DEPTH, type UpdateShape } from './updates.js';

export { MAX_DOCUMENT_DEPTH };
export const MAX_DOCUMENT_BLOCKS = MAX_BLOCKS;
/** Every element counts here (cells, list paragraphs, line breaks, mentions): only a crafted document gets near. */
export const MAX_DOCUMENT_NODES = 100_000;
/** Yjs structs (text Yjs can't merge is one per character, about 200 bytes of heap each). */
export const MAX_DOCUMENT_STRUCTS = 250_000;
export const MAX_STATE_BYTES = 8 * 1024 * 1024;
/** No element takes fewer bytes than this in an update, so an update of n bytes adds at most n / 4 of them. */
const MIN_BYTES_PER_NODE = 4;

const ITEMS = new Set(['listItem', 'taskItem', 'tableRow']);

export interface DocumentSize {
  bytes: number;
  blocks: number;
  nodes: number;
  structs: number;
  depth: number;
}

/** Which cap a size is over, or null. */
export function overCap(size: DocumentSize): string | null {
  if (size.depth > MAX_DOCUMENT_DEPTH) return `nested more than ${MAX_DOCUMENT_DEPTH} levels deep`;
  if (size.bytes > MAX_STATE_BYTES) return `more than ${MAX_STATE_BYTES} bytes of state`;
  if (size.structs > MAX_DOCUMENT_STRUCTS) return `more than ${MAX_DOCUMENT_STRUCTS} structs`;
  if (size.blocks > MAX_DOCUMENT_BLOCKS) return `more than ${MAX_DOCUMENT_BLOCKS} blocks`;
  if (size.nodes > MAX_DOCUMENT_NODES) return `more than ${MAX_DOCUMENT_NODES} elements`;
  return null;
}

/**
 * The blocks and elements in a Y.Doc's document, the way the caps count them, and how deep its types nest. It walks
 * the Y types without building the document and without recursion, however deep the nesting, and stops just past a
 * cap.
 */
export function countElements(ydoc: Y.Doc, field = 'default'): { blocks: number; nodes: number; depth: number } {
  let blocks = 0;
  let nodes = 0;
  let depth = 0;
  const stack: { parent: Y.XmlFragment; depth: number; section: boolean }[] = [{ parent: ydoc.getXmlFragment(field), depth: 0, section: false }];
  while (stack.length) {
    const { parent, depth: at, section } = stack.pop()!;
    for (const child of parent.toArray()) {
      const childDepth = at + 1;
      depth = Math.max(depth, childDepth);
      if (depth > MAX_DOCUMENT_DEPTH) return { blocks, nodes, depth };
      if (!(child instanceof Y.XmlElement)) continue;
      nodes++;
      const topLevel = at === 0 || (at === 1 && section);
      if ((topLevel && child.nodeName !== 'liveSection') || ITEMS.has(child.nodeName)) blocks++;
      if (blocks > MAX_DOCUMENT_BLOCKS || nodes > MAX_DOCUMENT_NODES) return { blocks, nodes, depth };
      stack.push({ parent: child, depth: childDepth, section: at === 0 && child.nodeName === 'liveSection' });
    }
  }
  return { blocks, nodes, depth };
}

/**
 * Deletes everything nested deeper than `maxDepth`, deepest first, a few hundred levels per transaction: deleting a
 * deep subtree at once overflows Yjs's stack (its delete and garbage collection recurse), and one level per
 * transaction is quadratic. Only for a document stored before the depth cap, ahead of a restore. Returns how many
 * types it deleted.
 */
export function deleteDeepSubtrees(ydoc: Y.Doc, maxDepth: number, origin: unknown, field = 'default'): number {
  const levels: (Y.XmlElement | Y.XmlText | Y.XmlHook)[][] = [];
  const stack: { parent: Y.XmlFragment; depth: number }[] = [{ parent: ydoc.getXmlFragment(field), depth: 0 }];
  while (stack.length) {
    const { parent, depth } = stack.pop()!;
    for (const child of parent.toArray()) {
      if (depth + 1 > maxDepth) (levels[depth + 1] ??= []).push(child);
      if (child instanceof Y.XmlElement) stack.push({ parent: child, depth: depth + 1 });
    }
  }
  const LEVELS_PER_TRANSACTION = 250;
  let deleted = 0;
  for (let top = levels.length - 1; top > maxDepth; top -= LEVELS_PER_TRANSACTION) {
    ydoc.transact(() => {
      for (let d = top; d > Math.max(maxDepth, top - LEVELS_PER_TRANSACTION); d--) {
        for (const type of levels[d] ?? []) {
          const parent = type.parent as Y.XmlFragment;
          const index = parent.toArray().indexOf(type);
          if (index >= 0) parent.delete(index, 1);
          deleted++;
        }
      }
    }, origin);
  }
  return deleted;
}

interface Tracked extends DocumentSize {
  /** Bytes of updates since the bytes were measured. */
  addedBytes: number;
  /** Bytes of updates since the elements were counted. */
  addedNodeBytes: number;
  /** The cap the document is over, or null. */
  over: string | null;
  /** It was over a cap when it was loaded: it isn't projected again, and only a restore changes it. */
  loadedOver: boolean;
}

/** A document that went over a cap (`over` names it) or back under them (`over` null); null for no change. */
export type SizeChange = { over: string | null; size: DocumentSize } | null;

const sizeOf = (t: Tracked): DocumentSize => ({ bytes: t.bytes, blocks: t.blocks, nodes: t.nodes, structs: t.structs, depth: t.depth });

/** The size of every loaded document, and whether it is over a cap. */
export class DocumentSizes {
  private readonly docs = new Map<string, Tracked>();

  /** Whether the document is over a cap (read-only), and which. */
  overCap(id: string): string | null {
    return this.docs.get(id)?.over ?? null;
  }

  /** Whether the document was over a cap when it was loaded (and still is). */
  loadedOver(id: string): boolean {
    return this.docs.get(id)?.loadedOver === true;
  }

  /** How deep its types nest, as last measured. */
  depth(id: string): number {
    return this.docs.get(id)?.depth ?? 0;
  }

  /**
   * Measures a document exactly (`stateBytes` when its encoded state is at hand); `atLoad` when it was just loaded.
   * Returns the change of state when it crossed a cap, in either direction, else null.
   */
  measure(id: string, ydoc: Y.Doc, opts: { stateBytes?: number; atLoad?: boolean } = {}): SizeChange {
    const t: Tracked = this.docs.get(id) ?? { bytes: 0, blocks: 0, nodes: 0, structs: 0, depth: 0, addedBytes: 0, addedNodeBytes: 0, over: null, loadedOver: false };
    Object.assign(t, { bytes: opts.stateBytes ?? encodedState(ydoc).byteLength, addedBytes: 0, structs: countStructs(ydoc) });
    Object.assign(t, { ...countElements(ydoc), addedNodeBytes: 0 });
    this.docs.set(id, t);
    const change = this.settle(t);
    if (opts.atLoad) t.loadedOver = t.over !== null;
    else if (!t.over) t.loadedOver = false;
    return change;
  }

  /**
   * Why an update of this shape would take the document past a cap, or null. Measures exactly what the bounds say
   * may be past one. (Depth is the caller's: it has its own refusal.)
   */
  admit(id: string, ydoc: Y.Doc, shape: UpdateShape, updateBytes: number): string | null {
    let t = this.docs.get(id);
    if (!t) {
      this.measure(id, ydoc);
      t = this.docs.get(id)!;
    }
    if (t.over) return t.over;
    const structs = countStructs(ydoc) + shape.structs;
    if (structs > MAX_DOCUMENT_STRUCTS) return `more than ${MAX_DOCUMENT_STRUCTS} structs`;
    if (t.bytes + t.addedBytes + updateBytes > MAX_STATE_BYTES) {
      Object.assign(t, { bytes: encodedState(ydoc).byteLength, addedBytes: 0 });
      if (t.bytes + updateBytes > MAX_STATE_BYTES) return `more than ${MAX_STATE_BYTES} bytes of state`;
    }
    const bound = Math.ceil(t.addedNodeBytes / MIN_BYTES_PER_NODE);
    if (t.blocks + bound + shape.blocks > MAX_DOCUMENT_BLOCKS || t.nodes + bound + shape.elements > MAX_DOCUMENT_NODES) {
      Object.assign(t, { ...countElements(ydoc), addedNodeBytes: 0 });
      if (t.blocks + shape.blocks > MAX_DOCUMENT_BLOCKS) return `more than ${MAX_DOCUMENT_BLOCKS} blocks`;
      if (t.nodes + shape.elements > MAX_DOCUMENT_NODES) return `more than ${MAX_DOCUMENT_NODES} elements`;
    }
    return null;
  }

  /**
   * Accounts for an update the document just applied (a client's, already admitted, or a server change's).
   * Measures what may be over a cap exactly; returns the change of state if that put the document over one.
   */
  noteUpdate(id: string, ydoc: Y.Doc, updateBytes: number): SizeChange {
    const t = this.docs.get(id);
    if (!t) return this.measure(id, ydoc);
    t.addedBytes += updateBytes;
    t.addedNodeBytes += updateBytes;
    // Already read-only: the next store measures it again.
    if (t.over) return null;
    t.structs = countStructs(ydoc);
    const newNodes = Math.ceil(t.addedNodeBytes / MIN_BYTES_PER_NODE);
    if (t.bytes + t.addedBytes > MAX_STATE_BYTES) Object.assign(t, { bytes: encodedState(ydoc).byteLength, addedBytes: 0 });
    if (t.blocks + newNodes > MAX_DOCUMENT_BLOCKS || t.nodes + newNodes > MAX_DOCUMENT_NODES) {
      Object.assign(t, { ...countElements(ydoc), addedNodeBytes: 0 });
    }
    // What wasn't measured again is still within its cap, bound included.
    return this.settle(t);
  }

  forget(id: string): void {
    this.docs.delete(id);
  }

  private settle(t: Tracked): SizeChange {
    const before = t.over;
    const size = sizeOf(t);
    t.over = overCap(size);
    if (t.over && !before) return { over: t.over, size };
    if (!t.over && before) return { over: null, size };
    return null;
  }
}
