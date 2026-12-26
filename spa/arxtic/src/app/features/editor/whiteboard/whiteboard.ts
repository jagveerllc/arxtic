import type { Editor } from '@tiptap/core';
import type { Node as PMNode } from '@tiptap/pm/model';
import { DOMSerializer } from '@tiptap/pm/model';
import {
  WHITEBOARD_FONT,
  WHITEBOARD_WIDTH,
  emptyWhiteboard,
  serializeWhiteboard,
  whiteboardItemSvg,
  whiteboardSvg,
  type WhiteboardItem,
  type WhiteboardScene,
} from '@arxtic/doc-core';

/** Where a whiteboard is in the document now, found by its block ID (positions move as people type). */
export function findWhiteboard(doc: PMNode, blockId: string): { node: PMNode; pos: number } | null {
  let found: { node: PMNode; pos: number } | null = null;
  doc.descendants((node, pos) => {
    if (found) return false;
    if (node.type.name === 'whiteboard' && node.attrs['id'] === blockId) {
      found = { node, pos };
      return false;
    }
    return !node.isAtom;
  });
  return found;
}

const editors = new WeakMap<Editor, (blockId: string) => void>();

/** The page registers its whiteboard editor here, so node views and the slash menu reach it through the editor. */
export function registerWhiteboardEditor(
  editor: Editor,
  open: (blockId: string) => void
): () => void {
  editors.set(editor, open);
  return () => {
    if (editors.get(editor) === open) editors.delete(editor);
  };
}

/** Opens the whiteboard editor on a block. False when the editor has no page to edit it in. */
export function openWhiteboard(editor: Editor, blockId: string): boolean {
  const open = editors.get(editor);
  if (!open || !editor.isEditable) return false;
  open(blockId);
  return true;
}

/** The block IDs of the document's whiteboards. */
function whiteboardIds(doc: PMNode): Set<string> {
  const ids = new Set<string>();
  doc.descendants((node) => {
    if (node.type.name === 'whiteboard' && typeof node.attrs['id'] === 'string')
      ids.add(node.attrs['id']);
    return !node.isAtom;
  });
  return ids;
}

/**
 * `/whiteboard`: an empty board at the caret, opened in the whiteboard editor once it has its ID (UniqueID gives it
 * one in the same dispatch).
 */
export function insertWhiteboard(editor: Editor, chain = editor.chain().focus()): void {
  const before = whiteboardIds(editor.state.doc);
  chain
    .insertContent({ type: 'whiteboard', attrs: { scene: serializeWhiteboard(emptyWhiteboard()) } })
    .run();
  const inserted = [...whiteboardIds(editor.state.doc)].find((id) => !before.has(id));
  if (inserted) openWhiteboard(editor, inserted);
}

/** The board as an SVG element, drawn from doc-core's spec (the only drawing code); markup is never parsed. */
export function renderWhiteboard(document: Document, scene: WhiteboardScene): SVGSVGElement {
  return DOMSerializer.renderSpec(document, whiteboardSvg(scene)).dom as unknown as SVGSVGElement;
}

/** One item as an SVG element (the editor's preview while drawing). */
export function renderWhiteboardItem(document: Document, item: WhiteboardItem): SVGElement {
  return DOMSerializer.renderSpec(document, whiteboardItemSvg(item), 'http://www.w3.org/2000/svg')
    .dom as unknown as SVGElement;
}

export interface Box {
  x: number;
  y: number;
  w: number;
  h: number;
}

/** An item's bounds in scene units (text measured roughly, as the drawing wraps it). */
export function itemBounds(item: WhiteboardItem): Box {
  switch (item.k) {
    case 'pen':
    case 'line':
    case 'arrow': {
      const xs = item.p.filter((_, i) => i % 2 === 0);
      const ys = item.p.filter((_, i) => i % 2 === 1);
      const x = Math.min(...xs);
      const y = Math.min(...ys);
      return { x, y, w: Math.max(...xs) - x, h: Math.max(...ys) - y };
    }
    case 'text': {
      const size = WHITEBOARD_FONT[item.z];
      const lines = item.t.split('\n');
      const longest = Math.max(1, ...lines.map((l) => Array.from(l).length));
      return {
        x: item.x,
        y: item.y,
        w: Math.round(longest * size * 0.58),
        h: Math.round(lines.length * size * 1.25),
      };
    }
    default:
      return { x: item.x, y: item.y, w: item.w, h: item.h };
  }
}

/** The item moved by `dx, dy` (doc-core keeps it on the board when it is applied). */
export function moveItem(item: WhiteboardItem, dx: number, dy: number): WhiteboardItem {
  switch (item.k) {
    case 'pen':
    case 'line':
    case 'arrow':
      return { ...item, p: item.p.map((v, i) => v + (i % 2 === 0 ? dx : dy)) };
    default:
      return { ...item, x: item.x + dx, y: item.y + dy };
  }
}

/** The board's width; its height is the scene's. */
export const BOARD_WIDTH = WHITEBOARD_WIDTH;
