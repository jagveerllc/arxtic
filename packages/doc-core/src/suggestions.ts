import type { Node as PMNode } from '@tiptap/pm/model';
import { str } from './text.js';
import { blockSuggestion, isUuid } from './types.js';

export interface SuggestionListing {
  id: string;
  /** IDs of the patchable blocks (direct children of doc or of a liveSection, or the liveSection) it touches. */
  blocks: string[];
}

const SUGGESTION_MARKS = new Set(['suggestionInsert', 'suggestionDelete']);

/** IDs of the suggestions inside `node`: its own block suggestion and the marks in its content. */
export function suggestionIdsIn(node: PMNode): string[] {
  const ids = new Set<string>();
  const own = blockSuggestion(node.attrs);
  if (own) ids.add(own.id);
  node.descendants((n) => {
    const s = blockSuggestion(n.attrs);
    if (s) ids.add(s.id);
    for (const m of n.marks) {
      if (SUGGESTION_MARKS.has(m.type.name) && isUuid(m.attrs['suggestionId'])) ids.add(m.attrs['suggestionId']);
    }
    return true;
  });
  return [...ids];
}

/** Calls `fn` for every patchable block: each direct child of doc or of a liveSection, with its position. */
export function forEachPatchableBlock(doc: PMNode, fn: (block: PMNode, pos: number, section: PMNode | null) => void): void {
  doc.forEach((child, offset) => {
    if (child.type.name === 'liveSection') child.forEach((c, o) => fn(c, offset + 1 + o, child));
    else fn(child, offset, null);
  });
}

/** Every pending suggestion, in document order, with the patchable blocks it touches. */
export function listSuggestions(doc: PMNode): SuggestionListing[] {
  const map = new Map<string, Set<string>>();
  const add = (sid: string, block: string) => {
    let blocks = map.get(sid);
    if (!blocks) map.set(sid, (blocks = new Set()));
    blocks.add(block);
  };
  const scan = (block: PMNode) => {
    for (const sid of suggestionIdsIn(block)) add(sid, str(block.attrs['id']));
  };
  doc.forEach((child) => {
    if (child.type.name !== 'liveSection') return scan(child);
    const s = blockSuggestion(child.attrs);
    if (s) add(s.id, str(child.attrs['id']));
    child.forEach(scan);
  });
  return Array.from(map, ([id, blocks]) => ({ id, blocks: [...blocks] }));
}
