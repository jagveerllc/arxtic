import type { Node as PMNode } from '@tiptap/pm/model';
import { blockSuggestion, isUuid } from '@arxtic/doc-core';

/** The patchable block (a direct child of the document or of a live section) with this ID. */
export function findPatchableBlock(doc: PMNode, id: string): { node: PMNode; pos: number } | null {
  let found: { node: PMNode; pos: number } | null = null;
  doc.forEach((child, offset) => {
    if (found) return;
    if (child.attrs['id'] === id) {
      found = { node: child, pos: offset };
    } else if (child.type.name === 'liveSection') {
      child.forEach((inner, innerOffset) => {
        if (!found && inner.attrs['id'] === id)
          found = { node: inner, pos: offset + 1 + innerOffset };
      });
    }
  });
  return found;
}

/** IDs of every patchable block. */
export function patchableIds(doc: PMNode): Set<string> {
  const ids = new Set<string>();
  doc.forEach((child) => {
    if (typeof child.attrs['id'] === 'string') ids.add(child.attrs['id']);
    if (child.type.name === 'liveSection') {
      child.forEach((inner) => {
        if (typeof inner.attrs['id'] === 'string') ids.add(inner.attrs['id']);
      });
    }
  });
  return ids;
}

/** The suggestion at a place in a block: its own block suggestion, else a suggestion mark there. */
export function suggestionIn(block: PMNode): string | null {
  const own = blockSuggestion(block.attrs);
  if (own) return own.id;
  let id: string | null = null;
  block.descendants((node) => {
    if (id) return false;
    for (const mark of node.marks) {
      if (
        (mark.type.name === 'suggestionInsert' || mark.type.name === 'suggestionDelete') &&
        isUuid(mark.attrs['suggestionId'])
      ) {
        id = mark.attrs['suggestionId'];
        return false;
      }
    }
    return true;
  });
  return id;
}
