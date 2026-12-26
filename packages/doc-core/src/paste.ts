// The paste rule (C2): a pasted liveSection is unwrapped into its content, so a section ID never appears twice.
// Pasted content also loses its suggestion marks and attributes (it is pasted as its accepted view), so a paste
// can't carry, or forge, another suggestion's marks, and its comment marks, so a pasted copy never duplicates a
// thread's anchor (C19.1). A pasted sectionEmbed stays at the top level, and is dropped when the paste lands inside a
// live section, where it can't go (C42.1). A drag that moves content within the document keeps all of them.
import { Extension, combineTransactionSteps, getChangedRanges } from '@tiptap/core';
import { Fragment, Slice, type Node as PMNode, type Schema } from '@tiptap/pm/model';
import { Plugin, PluginKey, type EditorState, type Transaction } from '@tiptap/pm/state';
import { COMMENT_MARKS, acceptedFragment, withoutMarks } from './accepted.js';
import { hasBlockId, newId } from './ids.js';
import { blockSuggestion } from './types.js';

export const pasteRuleKey = new PluginKey('arxticPasteRule');

/** A fragment without comment marks; the same fragment when it has none. */
function withoutComments(fragment: Fragment): Fragment {
  let changed = false;
  const out: PMNode[] = [];
  fragment.forEach((child) => {
    const next = withoutMarks(child, COMMENT_MARKS);
    if (next !== child) changed = true;
    out.push(next);
  });
  return changed ? Fragment.from(out) : fragment;
}

export interface PasteOptions {
  /** The paste lands inside a live section: embedded sections are dropped (C42.1). */
  inSection?: boolean;
}

/**
 * Returns `slice` with its live sections unwrapped, its suggestions resolved to the accepted view and its comment
 * marks removed, and with `inSection` its embedded sections dropped. Live sections and embeds can only be top-level
 * children of the slice; unwrapping an open section lowers the slice's open depth on that side (an embed is an atom,
 * so it is never open).
 */
export function sanitizePastedSlice(slice: Slice, schema: Schema, opts: PasteOptions = {}): Slice {
  let { openStart, openEnd } = slice;
  const pendingInsert = (n: PMNode | null) => blockSuggestion(n?.attrs ?? {})?.op === 'insert';
  const top: PMNode[] = [];
  let rebuilt = false;
  const count = slice.content.childCount;
  slice.content.forEach((child, _offset, index) => {
    if (opts.inSection && child.type.name === 'sectionEmbed') {
      rebuilt = true;
      return;
    }
    if (child.type.name !== 'liveSection' || pendingInsert(child)) {
      top.push(child);
      return;
    }
    rebuilt = true;
    if (index === 0 && openStart > 0) openStart--;
    if (index === count - 1 && openEnd > 0) openEnd--;
    child.content.forEach((c) => top.push(c));
  });
  const unwrapped = rebuilt ? Fragment.from(top) : slice.content;
  const accepted = withoutComments(acceptedFragment(unwrapped, schema));
  if (accepted === slice.content) return slice;
  // A pending inserted block (or section) at an open edge is dropped, which closes that edge.
  if (pendingInsert(unwrapped.firstChild)) openStart = 0;
  if (pendingInsert(unwrapped.lastChild)) openEnd = 0;
  return fitSlice(accepted, openStart, openEnd);
}

/** A slice whose open depths don't exceed the depth its content actually reaches on each side. */
function fitSlice(content: Fragment, openStart: number, openEnd: number): Slice {
  const depth = (node: PMNode | null, side: 'firstChild' | 'lastChild'): number => {
    let d = 0;
    for (let n = node; n && !n.isLeaf && !n.isText; n = n[side]) d++;
    return d;
  };
  return new Slice(content, Math.min(openStart, depth(content.firstChild, 'firstChild')), Math.min(openEnd, depth(content.lastChild, 'lastChild')));
}

/**
 * After a drop that copied content within the editor (a drag that began as a move), the copy gets the paste
 * treatment, and its blocks get new IDs where the original keeps them. `transactions` are the drop and those
 * appended after it; the drop's ranges are mapped through the later ones. Returns null when nothing changes.
 */
export function sanitizeDroppedCopy(transactions: readonly Transaction[], state: EditorState): Transaction | null {
  const index = transactions.findIndex((tr) => tr.getMeta('uiEvent') === 'drop');
  const drop = transactions[index];
  if (!drop) return null;
  const later = transactions.slice(index + 1);
  const ranges = getChangedRanges(combineTransactionSteps(drop.before, [drop]))
    .map(({ newRange }) => {
      let { from, to } = newRange;
      for (const tr of later) {
        from = tr.mapping.map(from, 1);
        to = tr.mapping.map(to, -1);
      }
      return { from, to };
    })
    .filter((r) => r.to > r.from)
    .sort((a, b) => b.from - a.from);
  if (!ranges.length) return null;
  const out = state.tr;
  // Ranges run from the end of the document, so earlier positions stay valid.
  for (const { from, to } of ranges) {
    renewCopiedIds(out, from, to);
    stripRange(out, from, to);
  }
  return out.docChanged ? out : null;
}

/** Gives a new ID to every block inside [from, to) whose ID is also used outside it. */
function renewCopiedIds(tr: Transaction, from: number, to: number): void {
  const outside = new Set<string>();
  tr.doc.descendants((n, pos) => {
    if (pos >= from && pos < to) return true;
    if (typeof n.attrs['id'] === 'string' && hasBlockId(n.type.name)) outside.add(n.attrs['id']);
    return true;
  });
  tr.doc.nodesBetween(from, to, (n, pos) => {
    if (pos >= from && hasBlockId(n.type.name) && outside.has(n.attrs['id'] as string)) tr.setNodeAttribute(pos, 'id', newId());
    return true;
  });
}

/** Unwraps the live sections, resolves the suggestions to the accepted view and removes comment marks in [from, to). */
function stripRange(tr: Transaction, from: number, to: number): void {
  const { schema } = tr.doc.type;
  const ins = schema.marks['suggestionInsert']!;
  const del = schema.marks['suggestionDelete']!;
  const comment = schema.marks['comment']!;
  type Op = { pos: number; run: () => void };
  const ops: Op[] = [];
  tr.doc.nodesBetween(from, to, (node, pos) => {
    const s = blockSuggestion(node.attrs);
    const inside = pos >= from && pos + node.nodeSize <= to;
    if (inside && s?.op === 'insert') {
      ops.push({ pos, run: () => tr.delete(pos, pos + node.nodeSize) });
      return false;
    }
    if (inside && node.type.name === 'liveSection') {
      // Its own `suggestion` attribute goes with the wrapper.
      ops.push({
        pos,
        run: () => {
          // Read the section again: the changes inside it have run by now.
          const section = tr.doc.nodeAt(pos)!;
          tr.replaceWith(pos, pos + section.nodeSize, section.content);
        },
      });
      return true;
    }
    if (inside && s) ops.push({ pos, run: () => tr.setNodeAttribute(pos, 'suggestion', null) });
    if (node.isText) {
      const a = Math.max(from, pos);
      const b = Math.min(to, pos + node.nodeSize);
      if (ins.isInSet(node.marks)) ops.push({ pos: a, run: () => tr.delete(a, b) });
      else {
        if (del.isInSet(node.marks)) ops.push({ pos: a, run: () => tr.removeMark(a, b, del) });
        if (node.marks.some((m) => m.type === comment)) ops.push({ pos: a, run: () => tr.removeMark(a, b, comment) });
      }
    }
    return true;
  });
  // From the end, and inner changes before the container that holds them.
  ops.sort((x, y) => y.pos - x.pos);
  for (const op of ops) op.run();
}

/**
 * The ProseMirror plugin behind the paste rule.
 *
 * - **Paste, and a drop from elsewhere:** the slice is sanitized in `transformPasted`.
 * - **A drag within the editor that moves:** the slice is kept as it was dragged, block IDs included. (UniqueID
 *   strips the IDs of every dropped slice, because ProseMirror marks every drag `copyMove`; this plugin comes
 *   after it and restores them, so a moved block keeps its ID and patches by block ID still find it.)
 * - **A drag that copies** (ProseMirror decides at drop time, from the modifier key): sanitized in
 *   `transformPasted` when the drag began as a copy, else after the drop, in `appendTransaction`.
 */
export function arxticPastePlugin(): Plugin {
  // Set by handleDrop for the drop transaction that follows it: a drag that began as a move but copies.
  let copyDrop = false;
  return new Plugin({
    key: pasteRuleKey,
    props: {
      transformPasted(slice, view) {
        const dragging = view.dragging;
        if (dragging?.move) return dragging.slice;
        const { $from } = view.state.selection;
        const inSection = $from.depth >= 1 && $from.node(1).type.name === 'liveSection';
        return sanitizePastedSlice(slice, view.state.schema, { inSection });
      },
      handleDrop(view, _event, _slice, moved) {
        copyDrop = !!view.dragging?.move && !moved;
        return false;
      },
    },
    appendTransaction(transactions, _oldState, newState) {
      if (!copyDrop || !transactions.some((tr) => tr.getMeta('uiEvent') === 'drop')) return null;
      copyDrop = false;
      return sanitizeDroppedCopy(transactions, newState);
    },
  });
}

export const PasteRule = Extension.create({
  name: 'arxticPasteRule',
  addProseMirrorPlugins() {
    return [arxticPastePlugin()];
  },
});
