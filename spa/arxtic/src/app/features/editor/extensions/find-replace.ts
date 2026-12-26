import { Extension, type CommandProps } from '@tiptap/core';
import type { Node as PMNode } from '@tiptap/pm/model';
import { insertedInline, insertedNode } from '../accepted-view';
import { openSectionsAround } from '../node-views/open-sections';
import { Plugin, PluginKey, TextSelection, type EditorState } from '@tiptap/pm/state';
import { Decoration, DecorationSet } from '@tiptap/pm/view';

export interface FindMatch {
  from: number;
  to: number;
}

export interface FindState {
  query: string;
  caseSensitive: boolean;
  matches: FindMatch[];
  /** The current match, or -1 when there is none. */
  index: number;
  decorations: DecorationSet;
}

type FindMeta = { query: string; caseSensitive: boolean } | { index: number };

export const findReplaceKey = new PluginKey<FindState>('findReplace');

export interface FindReplaceOptions {
  /** The reader sees the accepted view (Viewers): what pending suggestions insert is hidden, so Find skips it. */
  acceptedView: () => boolean;
}

/** At most this many matches are highlighted and counted, so a one-letter search in a long document stays quick. */
export const MAX_MATCHES = 1000;

declare module '@tiptap/core' {
  interface Commands<ReturnType> {
    findReplace: {
      /** Searches for `query` (plain text, not a pattern) and selects the first match after the selection. */
      setFindQuery: (query: string, caseSensitive?: boolean) => ReturnType;
      findNext: () => ReturnType;
      findPrevious: () => ReturnType;
      /** Replaces the current match and moves to the next one. */
      replaceMatch: (replacement: string) => ReturnType;
      replaceAllMatches: (replacement: string) => ReturnType;
      clearFind: () => ReturnType;
    };
  }
}

/**
 * A text block's text in runs, each starting at its document position, with one character per position: inline
 * atoms (mentions, line breaks) become an object replacement character. In the accepted view, inserted text and
 * atoms are left out, and split the runs, so a match never covers or spans them.
 */
function textRuns(
  block: PMNode,
  start: number,
  acceptedView: boolean
): { from: number; text: string }[] {
  const runs: { from: number; text: string }[] = [];
  let run: { from: number; text: string } | null = null;
  block.forEach((child, offset) => {
    if (acceptedView && insertedInline(child)) {
      run = null;
      return;
    }
    if (!run) {
      run = { from: start + offset, text: '' };
      runs.push(run);
    }
    run.text += child.isText ? (child.text ?? '') : '\uFFFC';
  });
  return runs;
}

/**
 * Every match of `query` in the document's text blocks. A match never spans two blocks. In the accepted view (a
 * Viewer's), what pending suggestions insert is hidden from the reader, so it is never matched: blocks a suggestion
 * inserts, and inserted text inside a block.
 */
export function findMatches(
  doc: PMNode,
  query: string,
  caseSensitive: boolean,
  acceptedView = false
): FindMatch[] {
  if (!query) {
    return [];
  }
  const pattern = new RegExp(
    query.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'),
    caseSensitive ? 'gu' : 'giu'
  );
  const matches: FindMatch[] = [];
  doc.descendants((node, pos) => {
    if (matches.length >= MAX_MATCHES) {
      return false;
    }
    if (acceptedView && insertedNode(node)) {
      return false;
    }
    if (!node.isTextblock) {
      return true;
    }
    for (const run of textRuns(node, pos + 1, acceptedView)) {
      for (const match of run.text.matchAll(pattern)) {
        if (match[0].length === 0 || matches.length >= MAX_MATCHES) break;
        const from = run.from + match.index;
        matches.push({ from, to: from + match[0].length });
      }
    }
    return false;
  });
  return matches;
}

function decorate(doc: PMNode, matches: FindMatch[], index: number): DecorationSet {
  return DecorationSet.create(
    doc,
    matches.map((m, i) =>
      Decoration.inline(m.from, m.to, {
        class: i === index ? 'find-match find-match-current' : 'find-match',
      })
    )
  );
}

/** The first match at or after `pos`, wrapping around. */
function indexFrom(matches: FindMatch[], pos: number): number {
  if (matches.length === 0) return -1;
  const after = matches.findIndex((m) => m.from >= pos);
  return after === -1 ? 0 : after;
}

export function findState(state: EditorState): FindState | undefined {
  return findReplaceKey.getState(state);
}

/**
 * Find and replace: highlights the matches of a plain-text query, steps through them (selecting each one) and
 * replaces one or all of them. The find bar drives it with its commands; the matches follow every change. In the
 * accepted view it finds only what the reader sees.
 */
export const FindReplace = Extension.create<FindReplaceOptions>({
  name: 'findReplace',

  addOptions() {
    return { acceptedView: () => false };
  },

  addProseMirrorPlugins() {
    const acceptedView = () => this.options.acceptedView();
    return [
      new Plugin<FindState>({
        key: findReplaceKey,
        state: {
          init: () => ({
            query: '',
            caseSensitive: false,
            matches: [],
            index: -1,
            decorations: DecorationSet.empty,
          }),
          apply(tr, value, _old, state) {
            const meta = tr.getMeta(findReplaceKey) as FindMeta | undefined;
            if (meta && 'query' in meta) {
              const matches = findMatches(
                state.doc,
                meta.query,
                meta.caseSensitive,
                acceptedView()
              );
              const index = indexFrom(matches, state.selection.from);
              return { ...meta, matches, index, decorations: decorate(state.doc, matches, index) };
            }
            if (meta && 'index' in meta) {
              return {
                ...value,
                index: meta.index,
                decorations: decorate(state.doc, value.matches, meta.index),
              };
            }
            if (!tr.docChanged || !value.query) {
              return value;
            }
            const matches = findMatches(
              state.doc,
              value.query,
              value.caseSensitive,
              acceptedView()
            );
            const index = Math.min(value.index, matches.length - 1);
            return { ...value, matches, index, decorations: decorate(state.doc, matches, index) };
          },
        },
        props: {
          decorations: (state) => findReplaceKey.getState(state)?.decorations,
        },
        view: () => ({
          // Before ProseMirror scrolls to the match.
          update: (view, before) => {
            const found = findReplaceKey.getState(view.state);
            const last = findReplaceKey.getState(before);
            const match = found?.matches[found.index];
            if (match && (found.index !== last?.index || found.query !== last.query))
              openSectionsAround(view, match.from);
          },
        }),
      }),
    ];
  },

  addCommands() {
    const acceptedView = () => this.options.acceptedView();
    const select =
      (index: number) =>
      ({ state, tr, dispatch }: CommandProps) => {
        const found = findReplaceKey.getState(state);
        const match = found?.matches[index];
        if (!match) return false;
        if (dispatch) {
          tr.setMeta(findReplaceKey, { index } satisfies FindMeta)
            .setSelection(TextSelection.create(tr.doc, match.from, match.to))
            .scrollIntoView();
        }
        return true;
      };

    return {
      setFindQuery:
        (query, caseSensitive = false) =>
        ({ state, tr, dispatch }) => {
          if (dispatch) {
            tr.setMeta(findReplaceKey, { query, caseSensitive } satisfies FindMeta);
            const matches = findMatches(state.doc, query, caseSensitive, acceptedView());
            const match = matches[indexFrom(matches, state.selection.from)];
            if (match) {
              tr.setSelection(TextSelection.create(tr.doc, match.from, match.to)).scrollIntoView();
            }
          }
          return true;
        },
      findNext: () => (props) => {
        const found = findReplaceKey.getState(props.state);
        if (!found || found.matches.length === 0) return false;
        return select((found.index + 1) % found.matches.length)(props);
      },
      findPrevious: () => (props) => {
        const found = findReplaceKey.getState(props.state);
        if (!found || found.matches.length === 0) return false;
        return select((found.index - 1 + found.matches.length) % found.matches.length)(props);
      },
      replaceMatch:
        (replacement) =>
        ({ state, tr, dispatch, editor }) => {
          const found = findReplaceKey.getState(state);
          const match = found?.matches[found.index];
          if (!found || !match || !editor.isEditable) return false;
          if (dispatch) {
            tr.insertText(replacement, match.from, match.to);
            // The next match after the replaced text (the plugin recomputes the matches from the new document).
            const next = findMatches(tr.doc, found.query, found.caseSensitive, acceptedView());
            const index = indexFrom(next, match.from + replacement.length);
            tr.setMeta(findReplaceKey, {
              query: found.query,
              caseSensitive: found.caseSensitive,
            } satisfies FindMeta);
            const nextMatch = next[index];
            if (nextMatch) {
              tr.setSelection(
                TextSelection.create(tr.doc, nextMatch.from, nextMatch.to)
              ).scrollIntoView();
            }
          }
          return true;
        },
      replaceAllMatches:
        (replacement) =>
        ({ state, tr, dispatch, editor }) => {
          const found = findReplaceKey.getState(state);
          if (!found || found.matches.length === 0 || !editor.isEditable) return false;
          if (dispatch) {
            for (const match of [...found.matches].reverse()) {
              tr.insertText(replacement, match.from, match.to);
            }
            tr.setMeta(findReplaceKey, {
              query: found.query,
              caseSensitive: found.caseSensitive,
            } satisfies FindMeta);
          }
          return true;
        },
      clearFind:
        () =>
        ({ tr, dispatch }) => {
          if (dispatch) {
            tr.setMeta(findReplaceKey, { query: '', caseSensitive: false } satisfies FindMeta);
          }
          return true;
        },
    };
  },
});
