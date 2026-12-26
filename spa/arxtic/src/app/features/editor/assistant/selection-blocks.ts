import type { Node as PMNode } from '@tiptap/pm/model';

/**
 * The patchable blocks (C5: the document's own blocks and the blocks of its live sections) that the range from
 * `from` to `to` touches, in document order; with an empty range, the block holding the caret. Blocks without an ID
 * (none should have one) are left out.
 */
export function blocksInRange(doc: PMNode, from: number, to: number): string[] {
  const end = Math.max(to, from + 1);
  const ids: string[] = [];
  const take = (node: PMNode) => {
    const id = node.attrs['id'];
    if (typeof id === 'string' && id) ids.push(id);
  };
  doc.forEach((child, offset) => {
    const childEnd = offset + child.nodeSize;
    if (childEnd <= from || offset >= end) return;
    if (child.type.name !== 'liveSection') {
      take(child);
      return;
    }
    child.forEach((inner, innerOffset) => {
      const start = offset + 1 + innerOffset;
      if (start + inner.nodeSize > from && start < end) take(inner);
    });
  });
  return ids;
}
