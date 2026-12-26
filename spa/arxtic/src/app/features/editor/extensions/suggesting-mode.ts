import { Extension } from '@tiptap/core';
import { isChangeOrigin } from '@tiptap/extension-collaboration';
import type { Node as PMNode } from '@tiptap/pm/model';
import type { EditorState, Transaction } from '@tiptap/pm/state';
import { blockSuggestion, suggestTransaction, type SuggestRefusal } from '@arxtic/doc-core';
import { plainTypingKey } from './guards';

export interface SuggestingModeOptions {
  /** The person's suggestion while they're suggesting (C20.4); null while they edit. */
  suggestionId: () => string | null;
  /** A change that can't be made as a suggestion: it wasn't made, and this says why. */
  refused: (reason: SuggestRefusal) => void;
}

/** Set on the transactions suggesting mode rewrote. */
export const SUGGESTED_META = 'arxticSuggested';

/**
 * Suggesting mode (C20): the person's own changes become their suggestion's marks and attributes, as doc-core's
 * `suggestTransaction` rewrites each local transaction on its way to the editor. A change it refuses (inside another
 * suggestion, a live section's structure, or one it can't express) isn't made: the document stays as it was and
 * `refused` says why. Remote (`y-sync$`) and server (`addToHistory: false`) transactions pass as they are, and so do
 * transactions plugins append afterwards (UniqueID's block IDs); doc-core documents that limit.
 */
export const SuggestingMode = Extension.create<SuggestingModeOptions>({
  name: 'suggestingMode',

  addOptions() {
    return { suggestionId: () => null, refused: () => undefined };
  },

  dispatchTransaction({ transaction, next }) {
    const local =
      transaction.docChanged &&
      !isChangeOrigin(transaction) &&
      transaction.getMeta('addToHistory') !== false;
    const suggestionId = this.options.suggestionId();
    if (!suggestionId || !local) {
      next(transaction);
      return;
    }
    const result = suggestTransaction(this.editor.state, transaction, { suggestionId });
    if ('tr' in result) {
      // Its marks are the suggestion: PlainTyping, which keeps ordinary typing plain, leaves them alone.
      next(result.tr.setMeta(plainTypingKey, true).setMeta(SUGGESTED_META, suggestionId));
      return;
    }
    this.options.refused(result.refused);
  },
});

/**
 * Moves what the document holds under suggestion `from` to suggestion `to`: the person kept suggesting under `from`
 * after it was resolved (between someone's accept and the page learning of it), and those changes belong to their new
 * suggestion. Marks, block and inline-atom `suggestion` attributes alike. Null when nothing is under `from`. A server
 * change in the history's sense (`addToHistory: false`): undo doesn't bring the old ID back.
 */
export function moveSuggestion(state: EditorState, from: string, to: string): Transaction | null {
  const tr = state.tr;
  const types = [
    state.schema.marks['suggestionInsert'],
    state.schema.marks['suggestionDelete'],
  ].filter((t) => !!t);
  state.doc.descendants((node, pos) => {
    const suggestion = blockSuggestion(node.attrs);
    if (suggestion?.id === from)
      tr.setNodeMarkup(pos, undefined, { ...node.attrs, suggestion: { ...suggestion, id: to } });
    if (node.isText) {
      for (const mark of node.marks) {
        if (types.includes(mark.type) && mark.attrs['suggestionId'] === from) {
          tr.removeMark(pos, pos + node.nodeSize, mark);
          tr.addMark(pos, pos + node.nodeSize, mark.type.create({ suggestionId: to }));
        }
      }
    }
    return true;
  });
  return tr.docChanged ? tr.setMeta('addToHistory', false).setMeta(plainTypingKey, true) : null;
}

/** How much of the document is under suggestion `id`: marked characters, and blocks and inline atoms. */
export function suggestionSize(doc: PMNode, id: string): number {
  let size = 0;
  doc.descendants((node) => {
    if (blockSuggestion(node.attrs)?.id === id) size += node.nodeSize;
    else if (node.isText && node.marks.some((m) => m.attrs['suggestionId'] === id))
      size += node.nodeSize;
    return true;
  });
  return size;
}
