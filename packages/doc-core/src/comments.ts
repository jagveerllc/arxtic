// Comment anchors (C19.2): a thread's range as block IDs and inline-unit offsets, which the SPA and the collab
// service compute alike on their own copies, and the `comment` marks that carry it through concurrent edits. Only
// the collab service writes the marks (C19.3); a paste never copies them.
import type { Node as PMNode } from '@tiptap/pm/model';
import type { EditorState, Transaction } from '@tiptap/pm/state';
import { forEachPatchableBlock } from './suggestions.js';
import { str } from './text.js';
import { isUuid } from './types.js';

/**
 * A point inside a patchable block (a direct child of doc or of a liveSection). `offset` counts inline units in
 * document order: UTF-16 code units of text nodes, 1 per inline leaf (mention, hardBreak); block boundaries count 0.
 */
export interface TextPoint {
  block: string;
  offset: number;
}

/** A comment range covers at most this many patchable blocks (C19.2; the collab service answers 413 past it). */
export const MAX_COMMENT_BLOCKS = 50;
/** ...and at most this many inline units. */
export const MAX_COMMENT_UNITS = 10_000;
/** listCommentThreads' quotes are cut to this many UTF-16 code units. */
export const COMMENT_QUOTE_LIMIT = 1000;

interface Located {
  node: PMNode;
  pos: number;
}

const unitsOf = (n: PMNode) => (n.isText ? n.text!.length : 1);
const isHigh = (c: number) => c >= 0xd800 && c <= 0xdbff;
const isLow = (c: number) => c >= 0xdc00 && c <= 0xdfff;
/** Whether cutting `text` at `k` would split a surrogate pair. */
const splitsPair = (text: string, k: number) => k > 0 && k < text.length && isHigh(text.charCodeAt(k - 1)) && isLow(text.charCodeAt(k));

/** `s` with lone surrogates replaced by U+FFFD: PostgreSQL's jsonb refuses them, and so would a projection store. */
export function wellFormed(s: string): string {
  return s.replace(/[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]/g, '�');
}

function patchableBlocks(doc: PMNode): Located[] {
  const out: Located[] = [];
  forEachPatchableBlock(doc, (node, pos) => out.push({ node, pos }));
  return out;
}

/** The first patchable block with this ID; null for anything else (a liveSection, a nested block, nothing). */
function findPatchable(doc: PMNode, id: string): Located | null {
  let found: Located | null = null;
  forEachPatchableBlock(doc, (node, pos) => {
    if (!found && node.attrs['id'] === id) found = { node, pos };
  });
  return found;
}

/** The inline units of `block` (at `blockPos`) before document position `pos`. */
function unitsBefore(block: PMNode, blockPos: number, pos: number): number {
  let units = 0;
  let done = false;
  block.descendants((n, rel) => {
    const at = blockPos + 1 + rel;
    if (done || at >= pos) return !(done = true);
    if (!n.isInline) return true;
    units += n.isText ? Math.min(n.text!.length, pos - at) : 1;
    return false;
  });
  return units;
}

/**
 * A point at document position `pos`, as the start of a range (the first patchable block ending after it) or as its
 * end (the last one starting before it), so a position between two blocks belongs to the block the range covers.
 */
function pointAt(doc: PMNode, pos: number, side: 'start' | 'end'): TextPoint | null {
  const blocks = patchableBlocks(doc);
  let b: Located | undefined;
  if (side === 'start') b = blocks.find((x) => x.pos + x.node.nodeSize > pos);
  else for (let k = blocks.length - 1; k >= 0 && !b; k--) if (blocks[k]!.pos < pos) b = blocks[k];
  if (!b) return null;
  const at = side === 'start' ? Math.max(pos, b.pos) : Math.min(pos, b.pos + b.node.nodeSize);
  return { block: str(b.node.attrs['id']), offset: unitsBefore(b.node, b.pos, at) };
}

/**
 * The document position of a point: as a range's `start`, the position before the unit at `offset`; as its `end`,
 * the position after the unit before it. A position never splits a surrogate pair: a start moves back over it, an
 * end forward. Null when the block isn't a patchable block of the document, or `offset` isn't an integer from 0 to
 * the block's number of units.
 */
export function resolveTextPoint(doc: PMNode, point: TextPoint, side: 'start' | 'end'): number | null {
  if (!point || typeof point.block !== 'string' || !Number.isInteger(point.offset) || point.offset < 0) return null;
  const located = findPatchable(doc, point.block);
  if (!located) return null;
  const { node: block, pos: blockPos } = located;
  const { offset } = point;
  let units = 0;
  let result: number | null = null;
  let first: number | null = null; // where the first inline node, or the first textblock's content, starts
  let last: number | null = null; // where the last inline node ends
  block.descendants((n, rel) => {
    if (result !== null) return false;
    const at = blockPos + 1 + rel;
    if (n.isTextblock && first === null && n.childCount === 0) first = at + 1;
    if (!n.isInline) return true;
    first ??= at;
    const len = unitsOf(n);
    const inside = side === 'start' ? offset >= units && offset < units + len : offset > units && offset <= units + len;
    if (inside) {
      let k = offset - units;
      if (n.isText && splitsPair(n.text!, k)) k += side === 'start' ? -1 : 1;
      result = n.isText ? at + k : side === 'start' ? at : at + 1;
    }
    units += len;
    last = at + n.nodeSize;
    return false;
  });
  if (result !== null) return result;
  if (offset !== units) return null; // past the block's end
  // At the end of the block (or anywhere in one without inline content).
  if (offset > 0) return last;
  if (first !== null) return first;
  return block.isLeaf ? (side === 'start' ? blockPos : blockPos + 1) : blockPos + 1;
}

/**
 * The document range a pair of points covers, or null when either point doesn't resolve (resolveTextPoint) or the
 * range is empty or runs backwards.
 */
export function resolveTextRange(doc: PMNode, start: TextPoint, end: TextPoint): { from: number; to: number } | null {
  const from = resolveTextPoint(doc, start, 'start');
  const to = resolveTextPoint(doc, end, 'end');
  if (from === null || to === null || from >= to) return null;
  return { from, to };
}

/** The text a range shows: mentions as `@label`, hard breaks and block boundaries as `\n`. */
export function textOfRange(doc: PMNode, from: number, to: number): string {
  const a = Math.max(0, Math.min(from, doc.content.size));
  const b = Math.max(a, Math.min(to, doc.content.size));
  const leaf = (n: PMNode) => (n.type.name === 'mention' ? `@${str(n.attrs['label'])}` : n.type.name === 'hardBreak' ? '\n' : '');
  return wellFormed(doc.textBetween(a, b, '\n', leaf));
}

/** Whether [from, to) holds text a `comment` mark can cover (not code blocks, not only mentions). */
function hasMarkableText(doc: PMNode, from: number, to: number): boolean {
  const type = doc.type.schema.marks['comment']!;
  let found = false;
  doc.nodesBetween(from, to, (n, _pos, parent) => {
    if (found) return false;
    if (n.isText && parent?.type.allowsMarkType(type)) found = true;
    return !found;
  });
  return found;
}

/**
 * The anchor for a selection from `from` to `to`: its start and end points and the text it covers (computed from the
 * points resolved again, as the collab service will, so both sides agree on the same document). Null when the
 * selection is empty, outside every patchable block, or holds no text a comment mark can cover; the caller offers a
 * document-level comment instead. It doesn't apply the caps: see rangeExtent.
 */
export function pointsFromSelection(doc: PMNode, from: number, to: number): { start: TextPoint; end: TextPoint; quote: string } | null {
  const a = Math.max(0, Math.min(from, to, doc.content.size));
  const b = Math.min(Math.max(from, to), doc.content.size);
  if (a >= b) return null;
  const start = pointAt(doc, a, 'start');
  const end = pointAt(doc, b, 'end');
  if (!start || !end) return null;
  const range = resolveTextRange(doc, start, end);
  if (!range || !hasMarkableText(doc, range.from, range.to)) return null;
  return { start, end, quote: textOfRange(doc, range.from, range.to) };
}

/** How many patchable blocks a range touches and how many inline units it covers (the C19.2 caps). */
export function rangeExtent(doc: PMNode, from: number, to: number): { blocks: number; units: number } {
  let blocks = 0;
  let units = 0;
  for (const { node, pos } of patchableBlocks(doc)) {
    const end = pos + node.nodeSize;
    if (end <= from || pos >= to) continue;
    blocks++;
    units += unitsBefore(node, pos, Math.min(to, end)) - unitsBefore(node, pos, Math.max(from, pos));
  }
  return { blocks, units };
}

/**
 * Adds thread `threadId`'s `comment` mark to the text in [from, to): text nodes only, never inline atoms (Yjs drops
 * marks on inline elements), and not in code blocks, whose text takes no marks. Changes nothing when there is no
 * such text (check `tr.docChanged`), or the text already has it. The transaction has `addToHistory: false`. Throws a
 * TypeError when `threadId` isn't a lower-case UUID (C2).
 */
export function addCommentMark(state: EditorState, threadId: string, from: number, to: number): Transaction {
  if (!isUuid(threadId)) throw new TypeError('threadId must be a lower-case UUID');
  const type = state.schema.marks['comment']!;
  const mark = type.create({ threadId });
  const tr = state.tr.setMeta('addToHistory', false);
  const runs: [number, number][] = [];
  let run: [number, number] | null = null;
  state.doc.nodesBetween(from, to, (n, pos, parent) => {
    if (n.isText && parent?.type.allowsMarkType(type)) {
      const a = Math.max(from, pos);
      const b = Math.min(to, pos + n.nodeSize);
      if (run && run[1] === a) run[1] = b;
      else runs.push((run = [a, b]));
    } else if (n.isInline) run = null; // an atom between two pieces of text
    return !n.isInline;
  });
  for (const [a, b] of runs) tr.addMark(a, b, mark);
  return tr;
}

/** Removes every `comment` mark of thread `threadId`. Idempotent; the transaction has `addToHistory: false`. */
export function removeCommentMarks(state: EditorState, threadId: string): Transaction {
  const tr = state.tr.setMeta('addToHistory', false);
  return tr.removeMark(0, state.doc.content.size, state.schema.marks['comment']!.create({ threadId }));
}

export interface CommentThreadListing {
  threadId: string;
  /** The patchable blocks holding its marks, in document order. */
  blocks: string[];
  /**
   * The text its marks cover, in document order: inline atoms between two of its marked pieces of text included
   * (`@label`, `\n` for a line break), pieces in different textblocks joined by `\n`, other gaps by a space. Cut to
   * COMMENT_QUOTE_LIMIT code units.
   */
  quote: string;
}

/** Every comment thread with marks in the document (the full document, suggestions included), in document order. */
export function listCommentThreads(doc: PMNode): CommentThreadListing[] {
  interface Acc {
    blocks: string[];
    quote: string;
    /** The textblock of its last piece of text. */
    textblock: PMNode | null;
  }
  const threads = new Map<string, Acc>();
  const append = (t: Acc, s: string) => {
    if (t.quote.length < COMMENT_QUOTE_LIMIT) t.quote += s;
  };
  forEachPatchableBlock(doc, (block) => {
    const blockId = str(block.attrs['id']);
    const visitTextblock = (tb: PMNode) => {
      // Threads whose last piece ended just before the current node, with the atoms seen since.
      const open = new Map<string, string>();
      tb.forEach((n) => {
        if (!n.isText) {
          const shown = n.type.name === 'mention' ? `@${str(n.attrs['label'])}` : n.type.name === 'hardBreak' ? '\n' : '';
          for (const [id, atoms] of open) open.set(id, atoms + shown);
          return;
        }
        const ids = new Set<string>();
        for (const m of n.marks) if (m.type.name === 'comment' && isUuid(m.attrs['threadId'])) ids.add(m.attrs['threadId']);
        for (const id of open.keys()) if (!ids.has(id)) open.delete(id); // unmarked text ends the piece
        for (const id of ids) {
          let t = threads.get(id);
          if (!t) threads.set(id, (t = { blocks: [], quote: '', textblock: null }));
          if (blockId && t.blocks[t.blocks.length - 1] !== blockId) t.blocks.push(blockId);
          const atoms = open.get(id);
          if (atoms !== undefined) append(t, atoms);
          else if (t.quote) append(t, t.textblock === tb ? ' ' : '\n');
          append(t, n.text!);
          t.textblock = tb;
          open.set(id, '');
        }
      });
    };
    if (block.isTextblock) visitTextblock(block);
    else {
      block.descendants((n) => {
        if (!n.isTextblock) return true;
        visitTextblock(n);
        return false;
      });
    }
  });
  return Array.from(threads, ([threadId, t]) => ({ threadId, blocks: t.blocks, quote: cutQuote(t.quote) }));
}

function cutQuote(quote: string): string {
  if (quote.length <= COMMENT_QUOTE_LIMIT) return wellFormed(quote);
  const k = splitsPair(quote, COMMENT_QUOTE_LIMIT) ? COMMENT_QUOTE_LIMIT - 1 : COMMENT_QUOTE_LIMIT;
  return wellFormed(quote.slice(0, k));
}
