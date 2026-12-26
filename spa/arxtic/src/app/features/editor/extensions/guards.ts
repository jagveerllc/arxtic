import { Extension } from '@tiptap/core';
import { isChangeOrigin } from '@tiptap/extension-collaboration';
import { Plugin, PluginKey, type Transaction } from '@tiptap/pm/state';

const SUGGESTION_MARKS = ['suggestionInsert', 'suggestionDelete'] as const;

export const plainTypingKey = new PluginKey('plainTyping');
export const readOnlyGuardKey = new PluginKey('readOnlyGuard');

/** Paste and drop have rules of their own (doc-core's paste rule): pasted text is the accepted view, a moved one keeps everything. */
function isPasteOrDrop(tr: Transaction): boolean {
  const event = tr.getMeta('uiEvent') as string | undefined;
  return event === 'paste' || event === 'drop';
}

/**
 * Text people type is ordinary text. ProseMirror gives typed text the marks around it, so typing inside
 * a pending suggestion would join the suggestion. This takes the suggestion marks off whatever a local change
 * inserted. Only the collab service writes suggestion marks, and they arrive as remote changes, which are left
 * alone, as are paste and drop.
 */
export const PlainTyping = Extension.create({
  name: 'plainTyping',

  addProseMirrorPlugins() {
    return [
      new Plugin({
        key: plainTypingKey,
        appendTransaction(transactions, _oldState, state) {
          const markTypes = SUGGESTION_MARKS.map((name) => state.schema.marks[name]).filter(
            (m) => !!m
          );
          const ranges: [number, number][] = [];
          for (const [index, tr] of transactions.entries()) {
            if (
              !tr.docChanged ||
              isChangeOrigin(tr) ||
              isPasteOrDrop(tr) ||
              tr.getMeta(plainTypingKey)
            ) {
              continue;
            }
            // The ranges each step inserted, mapped to the final document.
            tr.mapping.maps.forEach((map, stepIndex) => {
              map.forEach((_oldStart, _oldEnd, newStart, newEnd) => {
                if (newEnd <= newStart) return;
                let from = newStart;
                let to = newEnd;
                const rest = tr.mapping.slice(stepIndex + 1);
                from = rest.map(from, 1);
                to = rest.map(to, -1);
                for (const later of transactions.slice(index + 1)) {
                  from = later.mapping.map(from, 1);
                  to = later.mapping.map(to, -1);
                }
                if (to > from) ranges.push([from, to]);
              });
            });
          }
          if (ranges.length === 0) {
            return null;
          }
          const tr = state.tr;
          for (const [from, to] of ranges) {
            for (const type of markTypes) {
              if (state.doc.rangeHasMark(from, to, type)) {
                tr.removeMark(from, to, type);
              }
            }
          }
          return tr.docChanged ? tr.setMeta(plainTypingKey, true) : null;
        },
      }),
    ];
  },
});

/**
 * A read-only editor (View and Comment access) never changes its document itself: only changes from the server
 * get through. Without this, plugins that fill in content (block IDs) would write into the local copy, and the
 * server would refuse those writes and leave the page "saving" for ever.
 */
export const ReadOnlyGuard = Extension.create({
  name: 'readOnlyGuard',

  addProseMirrorPlugins() {
    const editor = this.editor;
    return [
      new Plugin({
        key: readOnlyGuardKey,
        filterTransaction: (tr) => editor.isEditable || !tr.docChanged || isChangeOrigin(tr),
      }),
    ];
  },
});
