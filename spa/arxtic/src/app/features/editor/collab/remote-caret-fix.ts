import { Extension } from '@tiptap/core';
import { Plugin, PluginKey, TextSelection } from '@tiptap/pm/state';
import {
  absolutePositionToRelativePosition,
  relativePositionToAbsolutePosition,
  ySyncPluginKey,
} from '@tiptap/y-tiptap';
import { getItem, type Doc, type RelativePosition, type Transaction as YTransaction } from 'yjs';

export interface RemoteCaretFixOptions {
  /** The Y.Doc the Collaboration extension edits. */
  document: Doc | null;
  /** The XML fragment's name, as Collaboration's `field`. */
  field: string;
}

interface SavedSelection {
  anchor: RelativePosition;
  head: RelativePosition;
}

export const remoteCaretFixKey = new PluginKey('remoteCaretFix');

/**
 * Keeps the local text selection on its characters when someone else's change lands in the same paragraph.
 *
 * `@tiptap/y-tiptap` 3.0.x (every version `@tiptap/extension-collaboration` 3.32 accepts) maps the selection
 * through a remote change correctly, then "recovers" it by its old offset whenever the paragraph's text changed
 * (`restoreRelativeSelection` → `isMisresolvedAfterStructuralChange`). So when someone types before your caret,
 * or a server patch rewrites words before it, the caret stays at the same offset while the text moves under it,
 * and the wrong position is broadcast to everyone through awareness.
 *
 * Before each remote Yjs transaction this records a text selection as Yjs relative positions, and after
 * y-tiptap has rendered the change it puts the selection back where those positions are. It leaves y-tiptap's
 * answer alone when the characters at either end were deleted (a block replaced as a whole, where y-tiptap's
 * structural recovery is the better guess) and for node and cell selections, which y-tiptap restores exactly.
 * An insertion exactly at the caret may still land on either side of it.
 *
 * Remove it once y-tiptap fixes the recovery; `remote-caret-fix.spec.ts` says when (its "upstream" case fails).
 */
export const RemoteCaretFix = Extension.create<RemoteCaretFixOptions>({
  name: 'remoteCaretFix',

  addOptions() {
    return { document: null, field: 'default' };
  },

  addProseMirrorPlugins() {
    const ydoc = this.options.document;
    if (!ydoc) {
      return [];
    }
    const fragment = ydoc.getXmlFragment(this.options.field);
    const editor = this.editor;
    let saved: SavedSelection | null = null;

    const onBefore = (tr: YTransaction) => {
      saved = null;
      if (tr.local || editor.isDestroyed) {
        return;
      }
      const selection = editor.state.selection;
      const binding = ySyncPluginKey.getState(editor.state)?.binding;
      if (!binding || !(selection instanceof TextSelection)) {
        return;
      }
      saved = {
        anchor: absolutePositionToRelativePosition(selection.anchor, fragment, binding.mapping),
        head: absolutePositionToRelativePosition(selection.head, fragment, binding.mapping),
      };
    };
    // After the observers (y-tiptap renders the change in one): anything still saved is stale.
    const onAfter = () => {
      saved = null;
    };

    return [
      new Plugin({
        key: remoteCaretFixKey,
        appendTransaction(transactions, _oldState, state) {
          const current = saved;
          if (!current || !transactions.some((t) => t.getMeta(ySyncPluginKey)?.isChangeOrigin)) {
            return null;
          }
          saved = null;
          const binding = ySyncPluginKey.getState(state)?.binding;
          if (!binding || isDeleted(ydoc, current.anchor) || isDeleted(ydoc, current.head)) {
            return null;
          }
          const anchor = relativePositionToAbsolutePosition(
            ydoc,
            fragment,
            current.anchor,
            binding.mapping
          );
          const head = relativePositionToAbsolutePosition(
            ydoc,
            fragment,
            current.head,
            binding.mapping
          );
          const size = state.doc.content.size;
          if (anchor === null || head === null || anchor > size || head > size) {
            return null;
          }
          if (anchor === state.selection.anchor && head === state.selection.head) {
            return null;
          }
          const selection = TextSelection.between(
            state.doc.resolve(anchor),
            state.doc.resolve(head)
          );
          return state.tr.setSelection(selection).setMeta('addToHistory', false);
        },
        // The listeners belong to the plugin view: ProseMirror destroys and re-creates every plugin view whenever
        // the plugin set changes (the menus register theirs after the editor starts), and the listeners have to
        // come back with the new view.
        view: () => {
          ydoc.on('beforeTransaction', onBefore);
          ydoc.on('afterTransaction', onAfter);
          return {
            destroy: () => {
              ydoc.off('beforeTransaction', onBefore);
              ydoc.off('afterTransaction', onAfter);
            },
          };
        },
      }),
    ];
  },
});

/** Whether the character (or the text node) a relative position points at has been deleted. */
function isDeleted(ydoc: Doc, position: RelativePosition): boolean {
  const id = position.item ?? position.type;
  if (!id) {
    return false;
  }
  try {
    return getItem(ydoc.store, id).deleted;
  } catch {
    // Not in this document's store (garbage-collected, or never seen): don't trust it.
    return true;
  }
}
