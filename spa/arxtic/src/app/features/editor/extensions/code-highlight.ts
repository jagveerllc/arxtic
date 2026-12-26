import { Extension } from '@tiptap/core';
import type { Node as PMNode } from '@tiptap/pm/model';
import { Plugin, PluginKey, type Transaction } from '@tiptap/pm/state';
import { Decoration, DecorationSet } from '@tiptap/pm/view';

/** The part of lowlight this uses. */
export interface Highlighter {
  registered(language: string): boolean;
  highlight(language: string, value: string): HastRoot;
}

/** The part of a hast tree (lowlight's output) this reads. */
interface HastChild {
  type: string;
  value?: string;
  properties?: { className?: unknown };
  children?: HastChild[];
}
interface HastRoot {
  children: HastChild[];
}

/** Languages offered in the code block's language picker (all are in highlight.js's common set). */
export const CODE_LANGUAGES = [
  'bash',
  'c',
  'cpp',
  'csharp',
  'css',
  'diff',
  'go',
  'graphql',
  'ini',
  'java',
  'javascript',
  'json',
  'kotlin',
  'markdown',
  'php',
  'python',
  'ruby',
  'rust',
  'shell',
  'sql',
  'swift',
  'typescript',
  'xml',
  'yaml',
] as const;

/** Common names people write after a fence, mapped to highlight.js's. */
const ALIASES: Record<string, string> = {
  js: 'javascript',
  ts: 'typescript',
  py: 'python',
  rb: 'ruby',
  sh: 'bash',
  zsh: 'bash',
  yml: 'yaml',
  html: 'xml',
  'c#': 'csharp',
  cs: 'csharp',
  'c++': 'cpp',
  md: 'markdown',
  kt: 'kotlin',
  rs: 'rust',
};

/** At most this much code per block is highlighted; past it the block stays plain. */
const MAX_CODE_LENGTH = 50_000;

export const codeHighlightKey = new PluginKey<DecorationSet>('codeHighlight');

let loading: Promise<Highlighter> | null = null;
let loaded: Highlighter | null = null;

function loadHighlighter(): Promise<Highlighter> {
  loading ??= import('./lowlight-loader').then(
    ({ lowlight }) => (loaded = lowlight as Highlighter)
  );
  return loading;
}

export function languageOf(node: PMNode, highlighter: Highlighter): string | null {
  const raw =
    typeof node.attrs['language'] === 'string'
      ? (node.attrs['language'] as string).trim().toLowerCase()
      : '';
  const language = ALIASES[raw] ?? raw;
  return language && highlighter.registered(language) ? language : null;
}

/** Inline decorations for one code block whose content starts at `start`. */
export function codeDecorations(
  node: PMNode,
  start: number,
  highlighter: Highlighter
): Decoration[] {
  const language = languageOf(node, highlighter);
  const code = node.textContent;
  if (!language || !code || code.length > MAX_CODE_LENGTH) return [];
  const decorations: Decoration[] = [];
  let offset = 0;
  const walk = (children: HastChild[], classes: string[]) => {
    for (const child of children) {
      if (child.type === 'text') {
        const value = child.value ?? '';
        if (classes.length > 0 && value.length > 0) {
          decorations.push(
            Decoration.inline(start + offset, start + offset + value.length, {
              class: classes.join(' '),
            })
          );
        }
        offset += value.length;
      } else if (child.type === 'element') {
        const names = child.properties?.className;
        const own = Array.isArray(names)
          ? names.filter((n): n is string => typeof n === 'string')
          : [];
        walk(child.children ?? [], [...classes, ...own]);
      } else if (child.children) {
        walk(child.children, classes);
      }
    }
  };
  try {
    walk(highlighter.highlight(language, code).children, []);
  } catch {
    return [];
  }
  return decorations;
}

function decorateAll(doc: PMNode, highlighter: Highlighter): DecorationSet {
  const decorations: Decoration[] = [];
  doc.descendants((node, pos) => {
    if (node.type.name === 'codeBlock') {
      decorations.push(...codeDecorations(node, pos + 1, highlighter));
      return false;
    }
    return true;
  });
  return DecorationSet.create(doc, decorations);
}

/** Re-highlights only the code blocks a transaction touched. */
function redecorate(set: DecorationSet, tr: Transaction, highlighter: Highlighter): DecorationSet {
  let next = set.map(tr.mapping, tr.doc);
  const touched = new Map<number, PMNode>();
  tr.mapping.maps.forEach((map, i) => {
    map.forEach((_a, _b, from, to) => {
      const rest = tr.mapping.slice(i + 1);
      const start = rest.map(from, -1);
      const end = Math.min(rest.map(to, 1), tr.doc.content.size);
      tr.doc.nodesBetween(Math.max(0, start - 1), end, (node, pos) => {
        if (node.type.name === 'codeBlock') {
          touched.set(pos, node);
          return false;
        }
        return true;
      });
    });
  });
  for (const [pos, node] of touched) {
    const from = pos + 1;
    const to = pos + node.nodeSize - 1;
    next = next.remove(next.find(from, to)).add(tr.doc, codeDecorations(node, from, highlighter));
  }
  return next;
}

/**
 * Syntax highlighting for code blocks with a known language, as decorations: the document keeps plain text.
 * highlight.js (through lowlight) loads the first time a document has a code block.
 */
export const CodeHighlight = Extension.create({
  name: 'codeHighlight',

  addProseMirrorPlugins() {
    return [
      new Plugin<DecorationSet>({
        key: codeHighlightKey,
        state: {
          init: (_config, state) => (loaded ? decorateAll(state.doc, loaded) : DecorationSet.empty),
          apply(tr, set, _old, state) {
            if (tr.getMeta(codeHighlightKey) === 'loaded' && loaded)
              return decorateAll(state.doc, loaded);
            if (!tr.docChanged) return set;
            return loaded ? redecorate(set, tr, loaded) : set.map(tr.mapping, tr.doc);
          },
        },
        props: {
          decorations: (state) => codeHighlightKey.getState(state),
        },
        view: (view) => {
          let destroyed = false;
          const check = () => {
            if (loaded || destroyed) return;
            let hasCode = false;
            view.state.doc.descendants((node) => {
              if (hasCode) return false;
              if (node.type.name === 'codeBlock') hasCode = true;
              return !hasCode;
            });
            if (hasCode) {
              void loadHighlighter().then(() => {
                if (!destroyed) view.dispatch(view.state.tr.setMeta(codeHighlightKey, 'loaded'));
              });
            }
          };
          check();
          return {
            update: (_view, previous) => {
              if (previous.doc !== view.state.doc) check();
            },
            destroy: () => {
              destroyed = true;
            },
          };
        },
      }),
    ];
  },
});
