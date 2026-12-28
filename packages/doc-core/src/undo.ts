// Taking back an accept or a reject: the blocks it resolved, as they were before and after it.
import type { Node as PMNode } from '@tiptap/pm/model';
import type { EditorState, Transaction } from '@tiptap/pm/state';
import { isLiveSection } from './sections.js';

/** One block a resolve changed. */
export interface ResolvedBlock {
  id: string;
  /** The live section it is in, or null outside sections. */
  sectionId: string | null;
  /** The block before it then: where it goes back when the resolve removed it. */
  previous: string | null;
  before: PMNode;
  /** What stands there now: the block, or the empty paragraph that replaced the last one. Null when it went. */
  after: PMNode | null;
}

interface Container {
  sectionId: string | null;
  node: PMNode;
  /** The position of its first child. */
  start: number;
}

/** The document outside live sections, then each section. A section's node is a child of the first. */
function containers(doc: PMNode): Container[] {
  const list: Container[] = [{ sectionId: null, node: doc, start: 0 }];
  doc.forEach((child, offset) => {
    if (isLiveSection(child)) list.push({ sectionId: String(child.attrs['sectionId']), node: child, start: offset + 1 });
  });
  return list;
}

const idOf = (node: PMNode) => String(node.attrs['id'] ?? '');

function childById(container: Container, id: string): { node: PMNode; pos: number } | null {
  let found: { node: PMNode; pos: number } | null = null;
  container.node.forEach((node, offset) => {
    if (!found && idOf(node) === id) found = { node, pos: container.start + offset };
  });
  return found;
}

/** What {@link undoResolve} needs to take back a resolve of `blocks` that turned `before` into `after`. */
export function resolvedBlocks(before: PMNode, after: PMNode, blocks: readonly string[]): ResolvedBlock[] {
  const wanted = new Set(blocks);
  const now = containers(after);
  return containers(before).flatMap((container) => {
    const then = container.node.children;
    const counterpart = now.find((c) => c.sectionId === container.sectionId);
    if (!counterpart) return [];
    const known = new Set(then.map(idOf));
    // A resolve that removed every block left one empty paragraph, in the last one's place.
    const filler = counterpart.node.children.find((child) => !known.has(idOf(child))) ?? null;
    const last = then.map((block) => wanted.has(idOf(block))).lastIndexOf(true);
    return then.flatMap((block, index) =>
      wanted.has(idOf(block))
        ? [
            {
              id: idOf(block),
              sectionId: container.sectionId,
              previous: index > 0 ? idOf(then[index - 1]!) : null,
              before: block,
              after: childById(counterpart, idOf(block))?.node ?? (index === last ? filler : null),
            },
          ]
        : [],
    );
  });
}

/**
 * Puts resolved blocks back as they were, their suggestion pending again. Null, and nothing changed, when one of them
 * was edited, moved or deleted since, or the block it stood after is gone. Blocks that are back already are left alone.
 */
export function undoResolve(state: EditorState, blocks: readonly ResolvedBlock[]): Transaction | null {
  const tr = state.tr.setMeta('addToHistory', false);
  for (const block of blocks) {
    const container = containers(tr.doc).find((c) => c.sectionId === block.sectionId);
    if (!container) return null;
    const current = childById(container, block.after ? idOf(block.after) : block.id);
    if (childById(container, block.id)?.node.eq(block.before)) continue;
    if (block.after) {
      if (!current?.node.eq(block.after)) return null;
      tr.replaceWith(current.pos, current.pos + current.node.nodeSize, block.before);
      continue;
    }
    if (current) return null;
    const previous = block.previous === null ? null : childById(container, block.previous);
    if (block.previous !== null && !previous) return null;
    tr.insert(previous ? previous.pos + previous.node.nodeSize : container.start, block.before);
  }
  return tr;
}
