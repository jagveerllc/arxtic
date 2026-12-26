// Human suggesting mode (C20.2): a person's local transaction rewritten so that its changes become their
// suggestion's marks and attributes, on C2's own suggestion model. Typing, deleting and pasting text inside one
// textblock are rewritten step by step (so a keystroke marks just its characters); anything else (Enter, a join, pasted
// blocks, a formatting or attribute change, table structure) becomes C3's structural replace of the patchable blocks
// it changed. The work is bounded to those blocks. prosemirror-suggest-changes' `withSuggestChanges` (rewriting local
// transactions) is the reference; see C20.1 for why it isn't used.
import { Fragment, Mark, Slice, type Node as PMNode, type ResolvedPos } from '@tiptap/pm/model';
import { AllSelection, NodeSelection, Selection, TextSelection, type EditorState, type Transaction } from '@tiptap/pm/state';
import { ReplaceStep } from '@tiptap/pm/transform';
import { diffArrays } from 'diff';
import { ITEM_TYPES, SUGGESTION_MARK_TYPES, everyInline } from './accepted.js';
import { hasBlockId, newId } from './ids.js';
import { suggestionIdsIn } from './suggestions.js';
import { blockSuggestion, isUuid, type BlockSuggestion } from './types.js';

/** Why a transaction can't be a suggestion: the editor refuses the keystroke and says so. */
export type SuggestRefusal = 'inside-other-suggestion' | 'live-section-structure' | 'unsupported';

export type SuggestResult = { tr: Transaction } | { refused: SuggestRefusal };

class Refused extends Error {
  constructor(readonly reason: SuggestRefusal) {
    super(reason);
  }
}

interface Located {
  node: PMNode;
  pos: number;
}

/** What a transaction's positions map to in the rewritten one. */
type PosMap = (pos: number, assoc: number) => number;

/**
 * A local transaction rewritten so its changes become suggestion `suggestionId`'s marks and attributes (C20.2), or
 * why it can't be:
 *
 * - Text typed is kept with `suggestionInsert`; inline atoms get `suggestion {id, op: insert}`. Typing at the edge of
 *   the person's own pending insertion extends it (the mark is added explicitly: `inclusive` is false).
 * - Accepted text deleted is kept with `suggestionDelete`; this suggestion's own pending insertion deleted is really
 *   deleted; text it already deletes stays as it is (the cursor moves over it).
 * - Text inside another suggestion's pending insertion or deletion, or in a block another suggestion adds or removes:
 *   refused (`inside-other-suggestion`).
 * - A new block (Enter at the end of a block, pasted blocks) gets `suggestion {id, op: insert}`; a whole block deleted,
 *   `op: delete`. Inside a block this suggestion inserts, everything is ordinary editing.
 * - A split or join mid-text, a formatting change, a node-attribute change, table structure, code, the first text of an
 *   empty list item or row and the last of a row (marks on all of an item's text add or remove the item): C3's structural
 *   replace of the affected patchable blocks (the old ones keep their IDs with `op: delete`, the new ones get fresh IDs
 *   with `op: insert`). One that holds another suggestion is refused (`inside-other-suggestion`).
 * - Creating, unwrapping or moving a `liveSection`, or a change across a section's edge: refused
 *   (`live-section-structure`).
 *
 * Transactions that change nothing, remote (`y-sync$`) ones and server ones (`addToHistory: false`) come back as they
 * are: never call it on those, but it is safe if you do. The rewritten transaction keeps the original's metadata,
 * stored marks and scrolling, and its selection where the person's would be. Throws a TypeError when `suggestionId`
 * isn't a lower-case UUID or `tr` wasn't built on `state`.
 */
export function suggestTransaction(state: EditorState, tr: Transaction, opts: { suggestionId: string }): SuggestResult {
  const id = opts.suggestionId;
  if (!isUuid(id)) throw new TypeError('suggestionId must be a lower-case UUID');
  if (!tr.docChanged || tr.getMeta('y-sync$') !== undefined || tr.getMeta('addToHistory') === false) return { tr };
  if (tr.before !== state.doc && !tr.before.eq(state.doc)) throw new TypeError('The transaction was not built on this state');
  try {
    const out = rewriteInline(state, tr, id) ?? rewriteBlocks(state, tr, id);
    return { tr: out };
  } catch (e) {
    if (e instanceof Refused) return { refused: e.reason };
    throw e;
  }
}

// ---- Shared ----------------------------------------------------------------------------------------------------

const insertOf = (id: string): BlockSuggestion => ({ id, op: 'insert' });
const deleteOf = (id: string): BlockSuggestion => ({ id, op: 'delete' });

/** The suggestion marks and atom attribute of one inline node, as `insert:<id>` / `delete:<id>` keys. */
function inlineSuggestions(n: PMNode): string[] {
  const out: string[] = [];
  for (const m of n.marks) {
    if (m.type.name === 'suggestionInsert') out.push(`insert:${String(m.attrs['suggestionId'])}`);
    else if (m.type.name === 'suggestionDelete') out.push(`delete:${String(m.attrs['suggestionId'])}`);
  }
  const s = blockSuggestion(n.attrs);
  if (s && !n.isText) out.push(`${s.op}:${s.id}`);
  return out;
}

const isOther = (key: string, id: string) => !key.endsWith(`:${id}`);

/** Marks without any suggestion mark. */
const plainMarks = (marks: readonly Mark[]) =>
  marks.some((m) => SUGGESTION_MARK_TYPES.has(m.type.name)) ? marks.filter((m) => !SUGGESTION_MARK_TYPES.has(m.type.name)) : marks;

/**
 * `node` without the marks and attributes of suggestions other than `id` (a paste has none; this makes sure). Marks
 * with an ID that isn't a UUID are left as they are: acceptedView reads them as pending, so must this.
 */
function withoutOthers(node: PMNode, id: string): PMNode {
  const other = (m: Mark) => SUGGESTION_MARK_TYPES.has(m.type.name) && m.attrs['suggestionId'] !== id && isUuid(m.attrs['suggestionId']);
  const marks = node.marks.filter((m) => !other(m));
  const s = blockSuggestion(node.attrs);
  const attrs = s && s.id !== id ? { ...node.attrs, suggestion: null } : node.attrs;
  if (node.isText) return marks.length === node.marks.length ? node : node.mark(marks);
  const kids: PMNode[] = [];
  node.forEach((c) => kids.push(withoutOthers(c, id)));
  return node.type.create(attrs, kids.length ? Fragment.from(kids) : node.content, marks);
}

/** The patchable block (a direct child of doc or of a liveSection) around a position, and the section it is in. */
function patchableAround($pos: ResolvedPos): { block: Located | null; section: Located | null } {
  if ($pos.depth < 1) return { block: null, section: null };
  if ($pos.node(1).type.name === 'liveSection') {
    const section = { node: $pos.node(1), pos: $pos.before(1) };
    return { block: $pos.depth >= 2 ? { node: $pos.node(2), pos: $pos.before(2) } : null, section };
  }
  return { block: { node: $pos.node(1), pos: $pos.before(1) }, section: null };
}

/**
 * Whether the person is inside their own pending insertion of a whole block or section (where editing is ordinary
 * editing); refused when the block or its section belongs to another suggestion.
 */
function ownInsertedContainer(block: Located | null, section: Located | null, id: string): boolean {
  let own = false;
  for (const c of [section, block]) {
    const s = c ? blockSuggestion(c.node.attrs) : null;
    if (!s) continue;
    if (s.id !== id) throw new Refused('inside-other-suggestion');
    if (s.op === 'insert') own = true;
  }
  return own;
}

/** Copies the original transaction's metadata, stored marks, scrolling and (mapped) selection onto the rewrite. */
function finish(out: Transaction, tr: Transaction, map: PosMap, headAssoc: number): Transaction {
  const meta = (tr as unknown as { meta: Record<string, unknown> }).meta;
  for (const key of Object.keys(meta)) out.setMeta(key, meta[key]);
  if (tr.storedMarksSet) out.setStoredMarks(tr.storedMarks);
  const sel = tr.selection;
  const doc = out.doc;
  const clamp = (p: number) => Math.max(0, Math.min(doc.content.size, p));
  let next: Selection;
  if (sel instanceof AllSelection) next = new AllSelection(doc);
  else if (sel instanceof NodeSelection) {
    const at = clamp(map(sel.from, 1));
    const node = doc.nodeAt(at);
    next = node && NodeSelection.isSelectable(node) && node.type === sel.node.type ? NodeSelection.create(doc, at) : Selection.near(doc.resolve(at));
  } else {
    const anchor = clamp(map(sel.anchor, sel.empty ? headAssoc : sel.anchor < sel.head ? -1 : 1));
    const head = clamp(map(sel.head, sel.empty ? headAssoc : sel.anchor < sel.head ? 1 : -1));
    const $anchor = doc.resolve(anchor);
    const $head = doc.resolve(head);
    next = $anchor.parent.inlineContent && $head.parent.inlineContent ? TextSelection.between($anchor, $head) : Selection.near($head);
  }
  out.setSelection(next);
  if (tr.scrolledIntoView) out.scrollIntoView();
  return out;
}

/** The innermost list item or table row around a position. */
function itemAround($pos: ResolvedPos): Located | null {
  for (let d = $pos.depth; d > 0; d--) {
    if (ITEM_TYPES.has($pos.node(d).type.name)) return { node: $pos.node(d), pos: $pos.before(d) };
  }
  return null;
}

/** Whether a node holds any text, inline atom or block atom. */
function hasContent(node: PMNode): boolean {
  let found = false;
  node.descendants((n) => {
    if (n.isAtom) found = true;
    return !found;
  });
  return found;
}

// ---- Text inside one textblock -----------------------------------------------------------------------------------

/** A slice's inline content, when it changes text inside one textblock (open the same depth on both sides). */
function inlineContent(slice: Slice): Fragment | null {
  if (slice.openStart !== slice.openEnd) return null;
  let content = slice.content;
  for (let d = 0; d < slice.openStart; d++) {
    if (content.childCount !== 1) return null;
    const only = content.firstChild!;
    if (d === slice.openStart - 1 && !only.isTextblock) return null;
    content = only.content;
  }
  let inline = true;
  content.forEach((n) => {
    if (!n.isInline) inline = false;
  });
  return inline ? content : null;
}

/**
 * Rewrites a transaction made only of text replacements, each inside one textblock, step by step; null when it has
 * any other change (the caller replaces blocks instead).
 */
function rewriteInline(state: EditorState, tr: Transaction, id: string): Transaction | null {
  const out = state.tr;
  const { schema } = state;
  const ins = schema.marks['suggestionInsert']!.create({ suggestionId: id });
  const del = schema.marks['suggestionDelete']!.create({ suggestionId: id });
  let toOut: PosMap = (p) => p;
  let headAssoc = 1;
  for (const step of tr.steps) {
    if (!(step instanceof ReplaceStep)) return null;
    const content = inlineContent(step.slice);
    if (!content) return null;
    const from = toOut(step.from, 1);
    const to = Math.max(from, toOut(step.to, -1));
    const $from = out.doc.resolve(from);
    const $to = out.doc.resolve(to);
    if (!$from.sameParent($to) || !$from.parent.isTextblock) return null;
    const { block, section } = patchableAround($from);
    if (!block) return null;
    const own = ownInsertedContainer(block, section, id);
    if (!own && !$from.parent.type.allowsMarkType(ins.type)) return null; // code: a structural replace instead

    const mapsBefore = out.mapping.maps.length;
    let insStart: number;
    if (own) {
      // Inside a block this suggestion inserts, editing is ordinary editing.
      out.replace(from, to, new Slice(Fragment.from(children(content).map((n) => withoutOthers(n, id))), 0, 0));
      insStart = from;
    } else {
      const item = itemAround($from);
      if (content.size && item && !hasContent(item.node)) return null;
      insStart = deleteAsSuggestion(out, $from, from, to, id, del);
      const row = item?.node.type.name === 'tableRow' ? out.doc.nodeAt(item.pos)! : null;
      if (row && everyInline(row, (n) => inlineSuggestions(n).includes(`delete:${id}`))) return null;
      if (content.size) {
        refuseInsideOther(out.doc.resolve(insStart), id);
        const nodes = children(content).map((n) =>
          n.isText ? n.mark(ins.addToSet(plainMarks(n.marks))) : n.type.create({ ...n.attrs, suggestion: insertOf(id) }, null, plainMarks(n.marks)),
        );
        out.insert(insStart, nodes);
      }
    }
    const sub = out.mapping.slice(mapsBefore);
    const prev = toOut;
    const size = content.size;
    const { from: f, to: t } = step;
    const keptStart = from;
    toOut = (p, assoc) => {
      if (p < f) return sub.map(prev(p, assoc), -1);
      if (p === f) return assoc < 0 ? keptStart : insStart;
      if (p <= f + size) return insStart + (p - f);
      return sub.map(prev(p - size + (t - f), 1), 1);
    };
    // Backspace (the cursor was after what it deleted) leaves the cursor before the text kept as deleted.
    headAssoc = tr.steps.length === 1 && !size && t > f && state.selection.head >= t ? -1 : 1;
  }
  return finish(out, tr, toOut, headAssoc);
}

const children = (f: Fragment): PMNode[] => {
  const out: PMNode[] = [];
  f.forEach((n) => out.push(n));
  return out;
};

/**
 * Deletes [from, to) of one textblock as a suggestion: accepted text and atoms are kept, marked deleted; this
 * suggestion's own insertions really go; what it already deletes stays. Returns where an insertion goes: after the
 * kept text.
 */
function deleteAsSuggestion(out: Transaction, $from: ResolvedPos, from: number, to: number, id: string, del: Mark): number {
  if (from === to) return from;
  const parent = $from.parent;
  const start = $from.start();
  const remove: [number, number][] = [];
  const marks: (() => void)[] = [];
  parent.forEach((child, offset) => {
    const a = start + offset;
    const b = a + child.nodeSize;
    if (b <= from || a >= to) return;
    const x = Math.max(a, from);
    const y = Math.min(b, to);
    const keys = inlineSuggestions(child);
    if (keys.some((k) => isOther(k, id))) throw new Refused('inside-other-suggestion');
    if (keys.includes(`insert:${id}`)) remove.push([x, y]);
    else if (keys.includes(`delete:${id}`)) return;
    else if (child.isText) marks.push(() => out.addMark(x, y, del));
    else marks.push(() => out.setNodeAttribute(a, 'suggestion', deleteOf(id)));
  });
  for (const m of marks) m();
  let removed = 0;
  for (const [x, y] of remove.reverse()) {
    out.delete(x, y);
    removed += y - x;
  }
  return to - removed;
}

/** Refuses an insertion strictly inside another suggestion's pending text (the same mark on both sides). */
function refuseInsideOther($pos: ResolvedPos, id: string): void {
  const before = $pos.nodeBefore;
  const after = $pos.nodeAfter;
  if (!before || !after) return;
  const left = new Set(inlineSuggestions(before).filter((k) => isOther(k, id)));
  if (inlineSuggestions(after).some((k) => left.has(k))) throw new Refused('inside-other-suggestion');
}

// ---- Blocks --------------------------------------------------------------------------------------------------------

/** Children of `parent` (whose content starts at `start`) overlapping [from, to]; for an empty range, the one around it. */
function overlapping(parent: PMNode, start: number, from: number, to: number): Located[] {
  const out: Located[] = [];
  parent.forEach((node, offset) => {
    const pos = start + offset;
    const end = pos + node.nodeSize;
    if (from < to ? pos < to && end > from : pos < from && end > from) out.push({ node, pos });
  });
  return out;
}

const endOf = (b: Located) => b.pos + b.node.nodeSize;
const sameSection = (a: PMNode, b: PMNode) =>
  a.attrs['sectionId'] === b.attrs['sectionId'] && a.attrs['id'] === b.attrs['id'] && JSON.stringify(a.attrs['suggestion']) === JSON.stringify(b.attrs['suggestion']);

/**
 * Whether two blocks are the same but for their IDs (a split copies the ID): what they hold and whether a suggestion
 * adds or removes them, so a block pending deletion never stands in for one pending insertion.
 */
function sameContent(a: PMNode, b: PMNode): boolean {
  if (a.type !== b.type || !a.content.eq(b.content) || !Mark.sameSet(a.marks, b.marks)) return false;
  for (const key of Object.keys(a.attrs)) {
    if (key === 'id') continue;
    if (JSON.stringify(a.attrs[key]) !== JSON.stringify(b.attrs[key])) return false;
  }
  return true;
}

/** A copy of `node` with a fresh ID on it and on every block inside it. */
function withFreshIds(node: PMNode): PMNode {
  if (node.isText) return node;
  const kids: PMNode[] = [];
  node.forEach((c) => kids.push(withFreshIds(c)));
  const attrs = hasBlockId(node.type.name) ? { ...node.attrs, id: newId() } : node.attrs;
  return node.type.create(attrs, kids.length ? Fragment.from(kids) : node.content, node.marks);
}

interface Group {
  /** The old blocks replaced, and the new ones, after the blocks that read the same are kept. */
  olds: PMNode[];
  news: PMNode[];
  /** Where they are: in the old document, and in the person's new one. */
  start0: number;
  end0: number;
  start1: number;
  end1: number;
}

/**
 * The changed patchable blocks between the old document and the person's new one, as C3's structural replace: the
 * old blocks kept with `op: delete` (or really removed if this suggestion inserted them), the new ones inserted with
 * fresh IDs and `op: insert`. Blocks that come out the same are left alone.
 */
function rewriteBlocks(state: EditorState, tr: Transaction, id: string): Transaction {
  const d0 = state.doc;
  const d1 = tr.doc;
  const start = d0.content.findDiffStart(d1.content);
  if (start === null) return tr; // The content is the same (the steps cancel out).
  let { a: endA, b: endB } = d0.content.findDiffEnd(d1.content)!;
  const overlap = start - Math.min(endA, endB);
  if (overlap > 0) {
    endA += overlap;
    endB += overlap;
  }

  // The container: the document, or one live section the change stays inside.
  const top0 = overlapping(d0, 0, start, endA);
  const top1 = overlapping(d1, 0, start, endB);
  const sections = [...top0, ...top1].filter((b) => b.node.type.name === 'liveSection');
  let parent0: Located;
  let parent1: Located;
  if (!sections.length) {
    parent0 = { node: d0, pos: -1 };
    parent1 = { node: d1, pos: -1 };
  } else if (top0.length === 1 && top1.length === 1 && sections.length === 2 && sameSection(top0[0]!.node, top1[0]!.node)) {
    parent0 = top0[0]!;
    parent1 = top1[0]!;
    // The section's whole content changed hands, or its own markup did: not a change inside it.
    if (start <= parent0.pos || endA >= endOf(parent0) || endB >= endOf(parent1)) throw new Refused('live-section-structure');
  } else throw new Refused('live-section-structure');

  // The changed children of the container, widened until both sides cover the same prefix and suffix.
  let a0 = start;
  let b0 = endA;
  let b1 = endB;
  let olds: Located[];
  let news: Located[];
  for (let round = 0; ; round++) {
    olds = overlapping(parent0.node, parent0.pos + 1, a0, b0);
    news = overlapping(parent1.node, parent1.pos + 1, a0, b1);
    const s0 = olds.length ? olds[0]!.pos : a0;
    const s1 = news.length ? news[0]!.pos : a0;
    const e0 = olds.length ? endOf(olds[olds.length - 1]!) : b0;
    const e1 = news.length ? endOf(news[news.length - 1]!) : b1;
    const suffix = Math.min(d0.content.size - e0, d1.content.size - e1);
    if (s0 === s1 && d0.content.size - e0 === suffix && d1.content.size - e1 === suffix) {
      a0 = s0;
      break;
    }
    if (round > 3) throw new Refused('unsupported');
    a0 = Math.min(s0, s1);
    b0 = d0.content.size - suffix;
    b1 = d1.content.size - suffix;
  }
  const own = (() => {
    const s = blockSuggestion(parent0.node.attrs);
    if (s && s.id !== id) throw new Refused('inside-other-suggestion');
    return s?.op === 'insert';
  })();

  // Pair them: blocks equal on both sides are kept; each run between is a group.
  const groups: Group[] = [];
  let p0 = a0;
  let p1 = a0;
  let i = 0;
  let j = 0;
  const parts = diffArrays(olds, news, { comparator: (x, y) => x.node === y.node || x.node.eq(y.node) });
  for (let k = 0; k < parts.length; k++) {
    const part = parts[k]!;
    const n = part.count ?? part.value.length;
    if (!part.added && !part.removed) {
      for (let c = 0; c < n; c++) {
        p0 += olds[i++]!.node.nodeSize;
        p1 += news[j++]!.node.nodeSize;
      }
      continue;
    }
    // A removal and the addition right after it (or either alone) make one group.
    const removed = part.removed ? olds.slice(i, i + n).map((b) => b.node) : [];
    const nextPart = part.removed ? parts[k + 1] : undefined;
    const addedCount = part.added ? n : nextPart?.added ? (nextPart.count ?? nextPart.value.length) : 0;
    if (nextPart?.added && part.removed) k++;
    const added = news.slice(j, j + addedCount).map((b) => b.node);
    i += removed.length;
    j += added.length;
    const size = (ns: PMNode[]) => ns.reduce((s, b) => s + b.nodeSize, 0);
    const g: Group = { olds: removed, news: added, start0: p0, end0: p0 + size(removed), start1: p1, end1: p1 + size(added) };
    p0 = g.end0;
    p1 = g.end1;
    // Blocks at either end that read the same (an empty block added before or after one) stay as they are.
    while (g.olds.length && g.news.length && sameContent(g.olds[0]!, g.news[0]!)) {
      g.start0 += g.olds.shift()!.nodeSize;
      g.start1 += g.news.shift()!.nodeSize;
    }
    while (g.olds.length && g.news.length && sameContent(g.olds[g.olds.length - 1]!, g.news[g.news.length - 1]!)) {
      g.end0 -= g.olds.pop()!.nodeSize;
      g.end1 -= g.news.pop()!.nodeSize;
    }
    if (g.olds.length || g.news.length) groups.push(g);
  }

  // Replace each group, from the end so earlier positions hold; then map the person's positions onto the result.
  const out = state.tr;
  const placed: { start1: number; end1: number; outStart: number; outEnd: number; newStart: number }[] = [];
  let delta = 0;
  const built = groups.map((g) => {
    if (!own && g.olds.some((b) => suggestionIdsIn(b).some((s) => s !== id))) throw new Refused('inside-other-suggestion');
    // A block this suggestion already deletes can be deleted again (nothing changes), but not split, joined or
    // reformatted: its new parts would be pending deletions on accept and duplicates on reject. A split copies the
    // block's `suggestion` attribute to the new part, so a new block carrying one is a split of such a block, or of
    // another suggestion's.
    if (!own && g.news.length && g.olds.some((b) => blockSuggestion(b.attrs)?.op === 'delete')) throw new Refused('unsupported');
    for (const b of g.news) {
      const s = blockSuggestion(b.attrs);
      if (!own && s && s.id !== id) throw new Refused('inside-other-suggestion');
      if (!own && s?.op === 'delete') throw new Refused('unsupported');
    }
    const kept = own
      ? []
      : g.olds.filter((b) => blockSuggestion(b.attrs)?.op !== 'insert').map((b) => b.type.create({ ...b.attrs, suggestion: deleteOf(id) }, b.content, b.marks));
    const inserted = g.news.map((b) => {
      const fresh = withFreshIds(withoutOthers(b, id));
      return own ? fresh : fresh.type.create({ ...fresh.attrs, suggestion: insertOf(id) }, fresh.content, fresh.marks);
    });
    const keptSize = kept.reduce((s, b) => s + b.nodeSize, 0);
    const size = keptSize + inserted.reduce((s, b) => s + b.nodeSize, 0);
    const outStart = g.start0 + delta;
    placed.push({ start1: g.start1, end1: g.end1, outStart, outEnd: outStart + size, newStart: outStart + keptSize });
    delta += size - (g.end0 - g.start0);
    return { g, nodes: [...kept, ...inserted] };
  });
  for (let k = built.length - 1; k >= 0; k--) {
    const { g, nodes } = built[k]!;
    out.replaceWith(g.start0, g.end0, nodes);
  }
  const map: PosMap = (p) => {
    let last: (typeof placed)[number] | null = null;
    for (const s of placed) {
      if (p >= s.start1 && p <= s.end1) return s.newStart + (p - s.start1);
      if (s.end1 <= p) last = s;
    }
    return last ? last.outEnd + (p - last.end1) : p;
  };
  return finish(out, tr, map, 1);
}
