// Finding a live section by its ID.
import type { Node as PMNode } from '@tiptap/pm/model';
import { blockSuggestion } from './types.js';

/** A child of the document, and where it starts. */
export interface LocatedNode {
  node: PMNode;
  pos: number;
}

/** Whether a node of the document is a live section that belongs to it: none is while it is itself a pending insertion. */
export const isLiveSection = (node: PMNode): boolean => node.type.name === 'liveSection' && blockSuggestion(node.attrs)?.op !== 'insert';

/** The document's live section with this ID; with the ID twice (clients can duplicate it), the first. */
export function findLiveSection(doc: PMNode, sectionId: string): LocatedNode | null {
  let found: LocatedNode | null = null;
  doc.forEach((node, pos) => {
    if (!found && isLiveSection(node) && node.attrs['sectionId'] === sectionId) found = { node, pos };
  });
  return found;
}
