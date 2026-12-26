import { Extension } from '@tiptap/core';
import type { Node as PMNode } from '@tiptap/pm/model';
import { Plugin, PluginKey } from '@tiptap/pm/state';
import { Decoration, DecorationSet } from '@tiptap/pm/view';
import { isUuid } from '@arxtic/doc-core';

export interface CommentHighlightsOptions {
  /**
   * The threads whose text is highlighted: the open ones the list holds. A mark whose thread isn't listed (yet, or
   * any more, or never: a mark no thread was made for) gets none.
   */
  shown: () => ReadonlySet<string>;
  /** The current thread, marked more strongly. */
  active: () => string | null;
}

/** A transaction with this meta (any value) draws the highlights again: the list or the current thread changed. */
export const commentHighlightsKey = new PluginKey<DecorationSet>('commentHighlights');

/**
 * Highlights the text of open comment threads (C19). The marks themselves render as bare
 * `span[data-comment-thread]`; the highlight is a decoration (`data-comment-highlight`, which the page's click handler
 * reads), so a resolved thread's text, or a mark no listed thread has, looks like any other, and the current thread's
 * stands out.
 */
export const CommentHighlights = Extension.create<CommentHighlightsOptions>({
  name: 'commentHighlights',

  addOptions() {
    return { shown: () => new Set(), active: () => null };
  },

  addProseMirrorPlugins() {
    const options = this.options;
    const build = (doc: PMNode) => highlights(doc, options.shown(), options.active());
    return [
      new Plugin<DecorationSet>({
        key: commentHighlightsKey,
        state: {
          init: (_config, state) => build(state.doc),
          apply: (tr, previous, _old, state) =>
            tr.docChanged || tr.getMeta(commentHighlightsKey) !== undefined
              ? build(state.doc)
              : previous,
        },
        props: {
          decorations: (state) => commentHighlightsKey.getState(state),
        },
      }),
    ];
  },
});

/** One inline decoration per marked text run of each shown thread. */
export function highlights(
  doc: PMNode,
  shown: ReadonlySet<string>,
  active: string | null
): DecorationSet {
  const decorations: Decoration[] = [];
  doc.descendants((node, pos) => {
    if (!node.isText) return true;
    for (const mark of node.marks) {
      const id = mark.attrs['threadId'];
      if (mark.type.name !== 'comment' || !isUuid(id) || !shown.has(id)) continue;
      decorations.push(
        Decoration.inline(pos, pos + node.nodeSize, {
          class: id === active ? 'editor-comment is-active' : 'editor-comment',
          'data-comment-highlight': id,
        })
      );
    }
    return false;
  });
  return DecorationSet.create(doc, decorations);
}
