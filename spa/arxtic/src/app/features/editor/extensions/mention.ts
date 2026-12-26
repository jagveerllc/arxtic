import { Node, type AnyExtension } from '@tiptap/core';
import { PluginKey } from '@tiptap/pm/state';
import { take, type Observable } from 'rxjs';
import { Suggestion, type SuggestionOptions } from '@tiptap/suggestion';
import type { MentionKind } from '@arxtic/doc-core';
import type { MenuItem } from '../menus/suggestion-menu';

/** A person or a document to mention. */
export interface MentionItem extends MenuItem {
  kind: MentionKind;
  id: string;
}

export const mentionSuggestionKey = new PluginKey('mentionSuggestion');

export const MENTION_DEBOUNCE_MS = 150;

/**
 * The first value of `source` as a promise that `signal` can cancel: an abort unsubscribes (which cancels an HTTP
 * request) and rejects with an `AbortError`.
 */
export function abortable<T>(source: Observable<T>, signal?: AbortSignal): Promise<T> {
  return new Promise<T>((resolve, reject) => {
    if (signal?.aborted) {
      reject(new DOMException('Aborted', 'AbortError'));
      return;
    }
    const subscription = source.pipe(take(1)).subscribe({ next: resolve, error: reject });
    signal?.addEventListener(
      'abort',
      () => {
        subscription.unsubscribe();
        reject(new DOMException('Aborted', 'AbortError'));
      },
      { once: true }
    );
  });
}

export interface MentionSuggestionOptions {
  /**
   * People and documents matching what follows the `@`. `signal` aborts when the query moves on, so a lookup that
   * is no longer wanted can stop.
   */
  items: (query: string, signal?: AbortSignal) => MentionItem[] | Promise<MentionItem[]>;
  render: SuggestionOptions<MentionItem, MentionItem>['render'];
}

/**
 * doc-core's `mention {kind, id, label}` node with the `@` suggestion: people of the workspace and its documents.
 * The node itself (schema, HTML, Markdown) stays doc-core's.
 */
export function withMentionSuggestion(
  mention: AnyExtension,
  options: MentionSuggestionOptions
): AnyExtension {
  return (mention as Node).extend({
    addProseMirrorPlugins() {
      return [
        ...(this.parent?.() ?? []),
        Suggestion<MentionItem, MentionItem>({
          editor: this.editor,
          pluginKey: mentionSuggestionKey,
          char: '@',
          allowSpaces: false,
          // One lookup per pause in typing, not per keystroke.
          debounce: MENTION_DEBOUNCE_MS,
          items: ({ query, signal }) => options.items(query, signal),
          allow: ({ state, range, editor }) =>
            editor.isEditable && !state.doc.resolve(range.from).parent.type.spec.code,
          command: ({ editor, range, props }) => {
            editor
              .chain()
              .focus()
              .insertContentAt(range, [
                { type: 'mention', attrs: { kind: props.kind, id: props.id, label: props.label } },
                { type: 'text', text: ' ' },
              ])
              .run();
          },
          render: options.render,
        }),
      ];
    },
  });
}

/** Up to `limit` items whose label (or hint) contains every word of `query`, prefix matches first. */
export function matchItems<T extends MenuItem>(items: T[], query: string, limit: number): T[] {
  const words = query.trim().toLowerCase().split(/\s+/).filter(Boolean);
  const matches = items.filter((item) => {
    const text = `${item.label} ${item.hint ?? ''}`.toLowerCase();
    return words.every((w) => text.includes(w));
  });
  const q = words.join(' ');
  matches.sort(
    (a, b) =>
      Number(!a.label.toLowerCase().startsWith(q)) - Number(!b.label.toLowerCase().startsWith(q))
  );
  return matches.slice(0, limit);
}
