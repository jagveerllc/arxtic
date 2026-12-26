import { Extension, type Editor, type Range } from '@tiptap/core';
import { PluginKey } from '@tiptap/pm/state';
import { Suggestion, type SuggestionOptions } from '@tiptap/suggestion';
import type { CalloutTone } from '@arxtic/doc-core';
import { pickEmbed } from '../embeds/embeds.store';
import { keepCaretCurrent } from '../live-sections/keep-current';
import { insertWhiteboard } from '../whiteboard/whiteboard';
import type { MenuItem } from '../menus/suggestion-menu';

/** What a slash item gets when it runs. `range` covers the typed `/query`, which the item replaces. */
export interface SlashContext {
  editor: Editor;
  range: Range;
  /** Opens the image file picker (the page owns the file input). */
  pickImage: () => void;
}

export interface SlashItem extends MenuItem {
  /** More words the item is found by. */
  keywords: string[];
  run: (context: SlashContext) => void;
}

export const slashCommandKey = new PluginKey('slashCommand');

export const DEFAULT_MERMAID_SOURCE = 'flowchart LR\n  A[Start] --> B[Finish]';

const block = (context: SlashContext) => context.editor.chain().focus().deleteRange(context.range);

const callout = (tone: CalloutTone, label: string, hint: string): SlashItem => ({
  key: `callout-${tone}`,
  label,
  hint,
  glyph: '!',
  group: $localize`Blocks`,
  keywords: ['callout', 'alert', 'note', tone, label.toLowerCase()],
  run: (c) =>
    block(c)
      .insertContent({ type: 'callout', attrs: { tone }, content: [{ type: 'paragraph' }] })
      .run(),
});

/**
 * The slash menu's items, in menu order. Other parts of the editor add their own (live sections add `/live`)
 * by passing a longer list to {@link SlashCommand}.
 */
export const SLASH_ITEMS: SlashItem[] = [
  {
    // `/live`: a new live section here, set up in "Keep this current" (live-sections/keep-current.ts).
    key: 'live',
    label: $localize`Live section`,
    hint: '/live',
    glyph: '◉',
    group: $localize`Live`,
    keywords: ['live', 'keep current', 'auto', 'sync', 'source', 'watch', 'track'],
    run: (c) => {
      block(c).run();
      keepCaretCurrent(c.editor);
    },
  },
  {
    // `/embed`: another document's live section, shown here read-only (embeds/embed-picker.ts, CONTRACTS C42.7).
    key: 'embed',
    label: $localize`Embed a live section`,
    hint: '/embed',
    glyph: '⧉',
    group: $localize`Live`,
    keywords: ['embed', 'transclude', 'mirror', 'live section', 'another document', 'show'],
    run: (c) => {
      block(c).run();
      pickEmbed(c.editor, 'embed');
    },
  },
  {
    // `/value`: what a live section says, inside a sentence or a table (values/live-values.ts, CONTRACTS C42.8).
    key: 'value',
    label: $localize`Live value`,
    hint: '/value',
    glyph: '#',
    group: $localize`Live`,
    keywords: ['value', 'price', 'date', 'number', 'count', 'variable', 'reuse', 'everywhere'],
    run: (c) => {
      block(c).run();
      pickEmbed(c.editor, 'value');
    },
  },
  {
    key: 'text',
    label: $localize`Text`,
    glyph: '¶',
    group: $localize`Basic`,
    keywords: ['paragraph', 'plain'],
    run: (c) => block(c).setParagraph().run(),
  },
  ...([1, 2, 3] as const).map((level): SlashItem => ({
    key: `heading-${level}`,
    label: $localize`Heading ${level}:level:`,
    hint: '#'.repeat(level),
    glyph: `H${level}`,
    group: $localize`Basic`,
    keywords: ['heading', 'title', `h${level}`],
    run: (c) => block(c).setHeading({ level }).run(),
  })),
  {
    key: 'bullet-list',
    label: $localize`Bulleted list`,
    hint: '-',
    glyph: '•',
    group: $localize`Basic`,
    keywords: ['unordered', 'list', 'ul'],
    run: (c) => block(c).toggleBulletList().run(),
  },
  {
    key: 'ordered-list',
    label: $localize`Numbered list`,
    hint: '1.',
    glyph: '1.',
    group: $localize`Basic`,
    keywords: ['ordered', 'list', 'ol'],
    run: (c) => block(c).toggleOrderedList().run(),
  },
  {
    key: 'task-list',
    label: $localize`Checklist`,
    hint: '[ ]',
    glyph: '☐',
    group: $localize`Basic`,
    keywords: ['todo', 'task', 'checkbox'],
    run: (c) => block(c).toggleTaskList().run(),
  },
  {
    key: 'quote',
    label: $localize`Quote`,
    hint: '>',
    glyph: '“',
    group: $localize`Basic`,
    keywords: ['blockquote', 'citation'],
    run: (c) => block(c).toggleBlockquote().run(),
  },
  {
    key: 'divider',
    label: $localize`Divider`,
    hint: '---',
    glyph: '—',
    group: $localize`Basic`,
    keywords: ['horizontal', 'rule', 'separator', 'hr'],
    run: (c) => block(c).setHorizontalRule().run(),
  },
  {
    key: 'code',
    label: $localize`Code block`,
    hint: '```',
    glyph: '{}',
    group: $localize`Blocks`,
    keywords: ['code', 'snippet', 'pre'],
    run: (c) => block(c).setCodeBlock().run(),
  },
  callout('info', $localize`Note`, $localize`Callout`),
  callout('warning', $localize`Warning`, $localize`Callout`),
  callout('success', $localize`Tip`, $localize`Callout`),
  callout('danger', $localize`Caution`, $localize`Callout`),
  {
    key: 'details',
    label: $localize`Collapsible section`,
    glyph: '▸',
    group: $localize`Blocks`,
    keywords: ['details', 'toggle', 'collapse', 'accordion', 'summary'],
    run: (c) => block(c).setDetails().run(),
  },
  {
    key: 'table',
    label: $localize`Table`,
    glyph: '▦',
    group: $localize`Blocks`,
    keywords: ['grid', 'rows', 'columns'],
    run: (c) => block(c).insertTable({ rows: 3, cols: 3, withHeaderRow: true }).run(),
  },
  {
    key: 'image',
    label: $localize`Image`,
    hint: $localize`Upload`,
    glyph: '▣',
    group: $localize`Media`,
    keywords: ['picture', 'photo', 'upload', 'screenshot'],
    run: (c) => {
      block(c).run();
      c.pickImage();
    },
  },
  {
    key: 'diagram',
    label: $localize`Diagram`,
    hint: 'Mermaid',
    glyph: '◇',
    group: $localize`Media`,
    keywords: ['mermaid', 'flowchart', 'chart', 'sequence', 'graph'],
    run: (c) =>
      block(c)
        .insertContent({ type: 'mermaid', attrs: { source: DEFAULT_MERMAID_SOURCE } })
        .run(),
  },
  {
    // `/whiteboard`: an empty board, opened in the page's whiteboard editor (whiteboard/whiteboard-editor.ts).
    key: 'whiteboard',
    label: $localize`Whiteboard`,
    hint: $localize`Draw`,
    glyph: '✎',
    group: $localize`Media`,
    keywords: ['draw', 'drawing', 'sketch', 'canvas', 'board', 'excalidraw', 'sticky', 'shapes'],
    run: (c) => insertWhiteboard(c.editor, block(c)),
  },
];

/** For someone who can only suggest: what makes a live section, reads one, or uploads a file is for people who edit. */
export const SUGGESTER_SLASH_ITEMS = SLASH_ITEMS.filter(
  (item) => !['live', 'embed', 'value', 'image'].includes(item.key)
);

/** The items matching `query` (by label, key or keyword), best first: label prefixes, then any match. */
export function filterSlashItems(items: SlashItem[], query: string): SlashItem[] {
  const q = query.trim().toLowerCase();
  if (!q) return items;
  const words = (item: SlashItem) => [item.label.toLowerCase(), item.key, ...item.keywords];
  const prefix = items.filter((item) => item.label.toLowerCase().startsWith(q));
  const rest = items.filter(
    (item) => !prefix.includes(item) && words(item).some((w) => w.includes(q))
  );
  return [...prefix, ...rest];
}

export interface SlashCommandOptions {
  /** Read each time the menu opens or the query changes. */
  items: () => SlashItem[];
  pickImage: () => void;
  render: SuggestionOptions<SlashItem, SlashItem>['render'];
}

/** `/` at the start of a word opens the menu of blocks to insert. Not inside code. */
export const SlashCommand = Extension.create<SlashCommandOptions>({
  name: 'slashCommand',

  addOptions() {
    return { items: () => SLASH_ITEMS, pickImage: () => undefined, render: undefined };
  },

  addProseMirrorPlugins() {
    const options = this.options;
    return [
      Suggestion<SlashItem, SlashItem>({
        editor: this.editor,
        pluginKey: slashCommandKey,
        char: '/',
        allowSpaces: false,
        items: ({ query }) => filterSlashItems(options.items(), query),
        allow: ({ state, range, editor }) => {
          const $from = state.doc.resolve(range.from);
          return editor.isEditable && !$from.parent.type.spec.code;
        },
        command: ({ editor, range, props }) =>
          props.run({ editor, range, pickImage: options.pickImage }),
        render: options.render,
      }),
    ];
  },
});
