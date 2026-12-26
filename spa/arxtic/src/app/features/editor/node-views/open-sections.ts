import type { EditorView } from '@tiptap/pm/view';

/** Tells a collapsible section's view to open. */
export const OPEN_SECTION = 'opensection';

/** Opens the collapsed sections around a position, so that what the page leads to there can be seen. */
export function openSectionsAround(view: EditorView, pos: number): void {
  const $pos = view.state.doc.resolve(pos);
  for (let depth = $pos.depth; depth > 0; depth--) {
    if ($pos.node(depth).type.name === 'details')
      view.nodeDOM($pos.before(depth))?.dispatchEvent(new CustomEvent(OPEN_SECTION));
  }
}
