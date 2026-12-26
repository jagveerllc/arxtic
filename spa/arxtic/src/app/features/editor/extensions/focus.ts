import {
  Extension,
  isAndroid,
  isSafari,
  isTextSelection,
  isiOS,
  resolveFocusPosition,
  type FocusPosition,
} from '@tiptap/core';

/**
 * Tiptap's `focus` command, except that the editor takes the focus at once rather than in the next animation frame.
 *
 * Tiptap moves the DOM focus in `requestAnimationFrame`, so whatever is typed between the command and that frame
 * goes to the page and is lost (neither ProseMirror nor the Y.Doc sees it). Right after the document opens a frame
 * can take 40–80 ms (the first render, Angular's change detection), which is when a person (or a test) clicks a
 * control that focuses the editor and starts typing. Here the focus moves in a microtask: after the command's
 * transaction is applied (so the DOM selection is the new one), before any further input event can run. Scrolling
 * the selection into view still waits for the frame, as in Tiptap.
 *
 * Registered with the lowest priority so it replaces the core command (later extensions' commands win).
 */
export const ImmediateFocus = Extension.create({
  name: 'immediateFocus',
  priority: 1,

  addCommands() {
    return {
      focus:
        (position: FocusPosition = null, options: { scrollIntoView?: boolean } = {}) =>
        ({ editor, view, tr, dispatch }) => {
          const scrollIntoView = options?.scrollIntoView ?? true;
          const focusNow = () => {
            // As Tiptap: these browsers want the element focused within the user's gesture.
            if (isiOS() || isAndroid()) view.dom.focus();
            if (isSafari() && !isiOS() && !isAndroid()) view.dom.focus({ preventScroll: true });
            queueMicrotask(() => {
              if (!editor.isDestroyed) view.focus();
            });
            if (scrollIntoView) {
              requestAnimationFrame(() => {
                if (!editor.isDestroyed) editor.commands.scrollIntoView();
              });
            }
          };
          try {
            if ((view.hasFocus() && position === null) || position === false) return true;
          } catch {
            return false;
          }
          if (dispatch && position === null && !isTextSelection(editor.state.selection)) {
            focusNow();
            return true;
          }
          const selection = resolveFocusPosition(tr.doc, position) || editor.state.selection;
          const isSameSelection = editor.state.selection.eq(selection);
          if (dispatch) {
            if (!isSameSelection) tr.setSelection(selection);
            if (isSameSelection && tr.storedMarks) tr.setStoredMarks(tr.storedMarks);
            focusNow();
          }
          return true;
        },
    };
  },
});
