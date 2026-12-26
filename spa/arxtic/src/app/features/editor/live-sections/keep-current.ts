import type { Editor } from '@tiptap/core';
import { Fragment, NodeRange, type Node as PMNode } from '@tiptap/pm/model';
import { TextSelection, type EditorState } from '@tiptap/pm/state';
import { isUuid } from '@arxtic/doc-core';
import { MAX_SECTION_TITLE_LENGTH } from '@/api/sections';

/**
 * Where a new live section goes. The API creates the section with `placement: {clientInserted: true}` and this
 * page inserts the node once it has the ID (CONTRACTS C12, "Keep this current"). Blocks are found again by their
 * IDs then, so typing in the meantime (here or by someone else) doesn't put the section in the wrong place.
 */
export type SectionTarget =
  /** Around the top-level blocks of a selection. */
  | { kind: 'wrap'; blockIds: string[] }
  /** A new, empty section after a top-level block (or in its place, when it's an empty paragraph); at the end without one. */
  | { kind: 'insert'; anchorId: string | null; replace: boolean };

/** What "Keep this current" starts from: where the section goes, and a title to suggest. */
export interface SectionDraft {
  target: SectionTarget;
  title: string;
}

/** A title from the first heading among `nodes`, else the start of their text. */
export function titleFrom(nodes: PMNode[]): string {
  const heading = nodes.find((n) => n.type.name === 'heading' && n.textContent.trim());
  const text =
    (heading ?? nodes.find((n) => n.textContent.trim()))?.textContent.replace(/\s+/g, ' ').trim() ??
    '';
  if (!text) return '';
  const limit = heading ? MAX_SECTION_TITLE_LENGTH : 60;
  return text.length <= limit ? text : `${text.slice(0, limit - 1).trimEnd()}…`;
}

/**
 * The top-level blocks a selection touches, to wrap in a live section; null when they can't be: an empty
 * selection, one that reaches into a live section (sections never nest), or blocks without IDs.
 */
export function selectionDraft(state: EditorState): SectionDraft | null {
  const { selection, doc } = state;
  if (selection.empty) return null;
  const first = selection.$from.index(0);
  let last = Math.min(selection.$to.index(0), doc.childCount - 1);
  // A selection that ends at the very start of a block (dragging down to the next line) doesn't take that block.
  const { $to } = selection;
  if (
    last > first &&
    $to.depth >= 1 &&
    $to.parentOffset === 0 &&
    $to.start() - $to.before(1) === $to.depth
  )
    last--;
  const nodes: PMNode[] = [];
  for (let i = first; i <= last; i++) nodes.push(doc.child(i));
  if (nodes.length === 0) return null;
  if (nodes.some((n) => n.type.name === 'liveSection')) return null;
  const blockIds = nodes.map((n) => n.attrs['id'] as unknown);
  if (!blockIds.every((id): id is string => typeof id === 'string' && id.length > 0)) return null;
  return { target: { kind: 'wrap', blockIds }, title: titleFrom(nodes) };
}

/**
 * A new section at the caret (`/live`): after the caret's top-level block, or in place of it when it's an empty
 * paragraph. Inside a live section, after that section.
 */
export function caretDraft(state: EditorState): SectionDraft {
  const { $from } = state.selection;
  const top = $from.depth >= 1 ? $from.node(1) : null;
  const id = top?.attrs['id'];
  const anchorId = typeof id === 'string' && id ? id : null;
  const replace = !!top && top.type.name === 'paragraph' && top.content.size === 0;
  return { target: { kind: 'insert', anchorId, replace }, title: '' };
}

/** The top-level block with this ID, with its position. */
function topLevel(doc: PMNode, id: string): { node: PMNode; pos: number; index: number } | null {
  let found: { node: PMNode; pos: number; index: number } | null = null;
  doc.forEach((node, pos, index) => {
    if (!found && node.attrs['id'] === id) found = { node, pos, index };
  });
  return found;
}

/**
 * A snapshot of the full blocks a user authorizes, in document order. A blank new
 * section has no existing blocks. Missing, split or nested targets cannot be authorized.
 */
export function sectionScope(
  doc: PMNode | undefined,
  target: SectionTarget | string
): Fragment | null {
  if (!doc) return null;
  if (typeof target === 'string') {
    return (
      doc.content.content.find(
        (node) => node.type.name === 'liveSection' && node.attrs['sectionId'] === target
      )?.content ?? null
    );
  }
  if (target.kind === 'insert') return Fragment.empty;
  const start = doc.content.content.findIndex((node) => node.attrs['id'] === target.blockIds[0]);
  if (start === -1) return null;
  const blocks = doc.content.content.slice(start, start + target.blockIds.length);
  if (
    blocks.length !== target.blockIds.length ||
    blocks.some(
      (node, i) => node.type.name === 'liveSection' || node.attrs['id'] !== target.blockIds[i]
    )
  )
    return null;
  return Fragment.fromArray(blocks);
}

export function sameScope(a: Fragment | null, b: Fragment | null): boolean {
  return a === b || (!!a && !!b && a.eq(b));
}

/**
 * Puts the `liveSection {sectionId}` node in the document. Wrapping takes the target's blocks that are still
 * there, if they are still next to each other; inserting falls back to the end of the document. Returns false
 * when nothing could be placed (every wrapped block is gone, or they were split up), so the caller can remove
 * the section again.
 */
export function placeSection(editor: Editor, sectionId: string, target: SectionTarget): boolean {
  if (!isUuid(sectionId)) return false;
  const { state } = editor;
  const type = state.schema.nodes['liveSection'];
  const paragraph = state.schema.nodes['paragraph'];
  if (!type || !paragraph) return false;
  const tr = state.tr;

  if (target.kind === 'wrap') {
    const found = target.blockIds
      .map((id) => topLevel(state.doc, id))
      .filter((b): b is NonNullable<typeof b> => !!b)
      .sort((a, b) => a.index - b.index);
    if (found.length === 0) return false;
    if (found.some((b, i) => i > 0 && b.index !== found[i - 1].index + 1)) return false;
    if (found.some((b) => b.node.type.name === 'liveSection')) return false;
    const from = found[0].pos;
    const to = found[found.length - 1].pos + found[found.length - 1].node.nodeSize;
    const content = Fragment.fromArray(found.map((b) => b.node));
    if (!type.validContent(content)) return false;
    const range = new NodeRange(tr.doc.resolve(from + 1), tr.doc.resolve(to - 1), 0);
    tr.wrap(range, [{ type, attrs: { sectionId } }]);
    editor.view.dispatch(tr.scrollIntoView());
    return true;
  }

  const node = type.create({ sectionId }, paragraph.create());
  const anchor = target.anchorId ? topLevel(state.doc, target.anchorId) : null;
  let at: number;
  if (
    anchor &&
    target.replace &&
    anchor.node.type.name === 'paragraph' &&
    anchor.node.content.size === 0
  ) {
    tr.replaceWith(anchor.pos, anchor.pos + anchor.node.nodeSize, node);
    at = anchor.pos;
  } else {
    at = anchor ? anchor.pos + anchor.node.nodeSize : state.doc.content.size;
    tr.insert(at, node);
  }
  // The caret goes into the new section's paragraph: write there, or leave it for the first fill.
  tr.setSelection(TextSelection.near(tr.doc.resolve(at + 2)));
  editor.view.dispatch(tr.scrollIntoView());
  return true;
}

/**
 * Unwraps a `liveSection` node the API has no section for (it came in through imported Markdown, a restored
 * version, or Undo after the section was stopped): its blocks stay where they are, as ordinary text. A local,
 * undoable edit. Returns false when the node isn't there.
 */
export function unwrapSection(editor: Editor, sectionId: string): boolean {
  let found: { node: PMNode; pos: number } | null = null;
  editor.state.doc.forEach((node, pos) => {
    if (!found && node.type.name === 'liveSection' && node.attrs['sectionId'] === sectionId)
      found = { node, pos };
  });
  if (!found) return false;
  const { node, pos } = found as { node: PMNode; pos: number };
  editor.view.dispatch(editor.state.tr.replaceWith(pos, pos + node.nodeSize, node.content));
  return true;
}

/** What starts "Keep this current" for an editor: the page's live section store registers itself. */
export interface KeepCurrentHandler {
  /** Whether a new section can be made now (editing, and a document whose sections the store knows). */
  available(): boolean;
  start(draft: SectionDraft): void;
}

const handlers = new WeakMap<Editor, KeepCurrentHandler>();

/** The page's store registers here, so `/live` and the selection menu reach it through the editor. */
export function registerKeepCurrent(editor: Editor, handler: KeepCurrentHandler): () => void {
  handlers.set(editor, handler);
  return () => {
    if (handlers.get(editor) === handler) handlers.delete(editor);
  };
}

/** Whether "Keep this current" can start in this editor at all: not for guests, for example. */
export function canKeepCurrent(editor: Editor): boolean {
  return handlers.get(editor)?.available() ?? false;
}

/** "Keep this current" for the selection, when it can be wrapped. */
export function canKeepSelectionCurrent(editor: Editor): boolean {
  return canKeepCurrent(editor) && selectionDraft(editor.state) !== null;
}

/** Opens "Keep this current" for the selection's blocks. Returns false when it can't. */
export function keepSelectionCurrent(editor: Editor): boolean {
  const handler = handlers.get(editor);
  const draft = selectionDraft(editor.state);
  if (!handler || !handler.available() || !draft) return false;
  handler.start(draft);
  return true;
}

/** Opens "Keep this current" for a new section at the caret (`/live`). Returns false when it can't. */
export function keepCaretCurrent(editor: Editor): boolean {
  const handler = handlers.get(editor);
  if (!handler || !handler.available()) return false;
  handler.start(caretDraft(editor.state));
  return true;
}
