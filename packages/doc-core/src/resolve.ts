// Accepting and rejecting a suggestion (C3). The collab service is the only place that runs this on stored
// documents; the API decides who may.
import type { MarkType, Node as PMNode } from '@tiptap/pm/model';
import type { EditorState, Transaction } from '@tiptap/pm/state';
import { ITEM_TYPES, everyInline } from './accepted.js';
import { newId } from './ids.js';
import { listSuggestions } from './suggestions.js';
import { blockSuggestion } from './types.js';

export interface ResolveResult {
  tr: Transaction;
  /** Patchable blocks that still hold this suggestion (empty when it is fully resolved). */
  remainingBlocks: string[];
  /** Patchable blocks whose marks of this suggestion this call accepted or rejected (C3). */
  resolvedBlocks: string[];
}

type Op = { pos: number; run: (tr: Transaction) => void };

/**
 * Accepts or rejects one suggestion, in the whole document or only in the given patchable blocks (partial
 * acceptance; a section-level suggestion is addressed by the liveSection's ID).
 *
 * - **Accept:** inserted text and blocks stay, without their marks and attributes; deleted text and blocks go.
 * - **Reject:** the reverse.
 *
 * A list item or table row whose whole text goes is removed with it (as long as its list or table keeps one),
 * and a section or document never ends up empty. The transaction has `addToHistory: false`.
 */
export function resolveSuggestion(
  state: EditorState,
  suggestionId: string,
  action: 'accept' | 'reject',
  blocks?: string[],
): ResolveResult {
  if (action !== 'accept' && action !== 'reject') throw new TypeError(`Unknown action "${String(action)}"`);
  const { doc, schema } = state;
  const tr = state.tr.setMeta('addToHistory', false);
  const ins = schema.marks['suggestionInsert']!;
  const del = schema.marks['suggestionDelete']!;
  const only = blocks ? new Set(blocks) : null;
  const inScope = (node: PMNode) => !only || only.has(String(node.attrs['id'] ?? ''));

  // What goes (its text deleted) and what stays (its mark removed). Inline atoms carry the suggestion as an
  // attribute instead of a mark (C2).
  const [goes, stays] = action === 'accept' ? [del, ins] : [ins, del];
  const opOf = (type: MarkType) => (type === ins ? 'insert' : 'delete');
  const ours = (n: PMNode, type: MarkType) => {
    if (n.isText) return n.marks.some((m) => m.type === type && m.attrs['suggestionId'] === suggestionId);
    const s = blockSuggestion(n.attrs);
    return s?.id === suggestionId && s.op === opOf(type);
  };
  const removesNode = (node: PMNode) => {
    const s = blockSuggestion(node.attrs);
    return s?.id === suggestionId && (s.op === 'insert') === (action === 'reject');
  };

  const ops: Op[] = [];

  /** Text and nested items inside one patchable block. */
  const scanInline = (block: PMNode, blockPos: number) => {
    // Items and rows to remove whole: all of their text goes, and their list or table keeps one.
    const whole = new Set<number>();
    const planItems = (n: PMNode, abs: number) => {
      const kids: { node: PMNode; pos: number }[] = [];
      n.forEach((c, offset) => {
        if (ITEM_TYPES.has(c.type.name)) kids.push({ node: c, pos: abs + 1 + offset });
      });
      const removable = kids.filter((k) => everyInline(k.node, (leaf) => ours(leaf, goes)));
      if (removable.length && removable.length === n.childCount) removable.pop();
      for (const k of removable) whole.add(k.pos);
    };
    planItems(block, blockPos);
    block.descendants((n, rel) => {
      const abs = blockPos + 1 + rel;
      if (whole.has(abs)) {
        ops.push({ pos: abs, run: (t) => t.delete(abs, abs + n.nodeSize) });
        return false;
      }
      planItems(n, abs);
      if (n.isInline) {
        const to = abs + n.nodeSize;
        if (ours(n, goes)) ops.push({ pos: abs, run: (t) => t.delete(abs, to) });
        else if (ours(n, stays)) {
          ops.push({
            pos: abs,
            run: (t) => (n.isText ? t.removeMark(abs, to, stays) : t.setNodeAttribute(abs, 'suggestion', null)),
          });
        }
      }
      return true;
    });
  };

  /** Block-level changes among the children of `parent` (the document or a section). */
  const scanBlocks = (parent: PMNode, parentPos: number, inside: (child: PMNode, pos: number) => void) => {
    const removed: { node: PMNode; pos: number }[] = [];
    parent.forEach((child, offset) => {
      const pos = parentPos + offset;
      if (!inScope(child) && child.type.name !== 'liveSection') return;
      if (inScope(child) && removesNode(child)) {
        removed.push({ node: child, pos });
        return;
      }
      if (inScope(child) && blockSuggestion(child.attrs)?.id === suggestionId) {
        ops.push({ pos, run: (t) => t.setNodeAttribute(pos, 'suggestion', null) });
      }
      inside(child, pos);
    });
    removed.forEach(({ node, pos }, k) => {
      // The last block of a document or section becomes an empty paragraph instead.
      const emptied = k === removed.length - 1 && removed.length === parent.childCount;
      ops.push({
        pos,
        run: (t) =>
          emptied
            ? t.replaceWith(pos, pos + node.nodeSize, schema.nodes['paragraph']!.create({ id: newId() }))
            : t.delete(pos, pos + node.nodeSize),
      });
    });
  };

  scanBlocks(doc, 0, (child, pos) => {
    if (child.type.name === 'liveSection') {
      scanBlocks(child, pos + 1, (block, blockPos) => {
        if (inScope(block)) scanInline(block, blockPos);
      });
    } else if (inScope(child)) {
      scanInline(child, pos);
    }
  });

  // From the end of the document; at one position, the inner change first.
  ops
    .map((op, order) => ({ op, order }))
    .sort((x, y) => y.op.pos - x.op.pos || y.order - x.order)
    .forEach(({ op }) => op.run(tr));

  const remainingBlocks = listSuggestions(tr.doc).find((s) => s.id === suggestionId)?.blocks ?? [];
  const held = listSuggestions(doc).find((s) => s.id === suggestionId)?.blocks ?? [];
  const resolvedBlocks = held.filter((b) => !remainingBlocks.includes(b));
  return { tr, remainingBlocks, resolvedBlocks };
}
