// The Arxtic document schema (CONTRACTS C2) as Tiptap extensions without UI. The SPA adds node views with
// `.extend({ addNodeView })`, plus Collaboration and the editor-only plugins; the collab service uses
// getArxticSchema() and the Markdown functions. Markdown syntax lives with each node, so `editor.getMarkdown()`
// in the browser and docToMarkdown() on the server write the same dialect.
import { Extension, Mark, Node, getSchema, mergeAttributes, type AnyExtension } from '@tiptap/core';
import { Code } from '@tiptap/extension-code';
import { CodeBlock } from '@tiptap/extension-code-block';
import { Details, DetailsContent, DetailsSummary } from '@tiptap/extension-details';
import { Highlight } from '@tiptap/extension-highlight';
import { HardBreak } from '@tiptap/extension-hard-break';
import { Heading } from '@tiptap/extension-heading';
import { Link } from '@tiptap/extension-link';
import { ListItem, OrderedList, TaskItem, TaskList } from '@tiptap/extension-list';
import { Paragraph } from '@tiptap/extension-paragraph';
import { Underline } from '@tiptap/extension-underline';
import { Table, TableCell, TableHeader, TableRow } from '@tiptap/extension-table';
import { UniqueID } from '@tiptap/extension-unique-id';
import type { Schema } from '@tiptap/pm/model';
import { StarterKit } from '@tiptap/starter-kit';
import { newId } from './ids.js';
import {
  BlockHtml,
  BlockText,
  InlineHtml,
  TABLE_FIRST_LINE,
  TASK_FIRST_LINE,
  bareTasks,
  gfmTable,
  guardTokenizer,
  inlineStart,
  itemHelpers,
  tableExtent,
  tableMarkdown,
  taskListExtent,
  calloutMarkdown,
  codeFence,
  detailsMarkdown,
  imageMarkdown,
  liveSectionMarkdown,
  mentionMarkdown,
  sectionEmbedMarkdown,
  mermaidMarkdown,
  whiteboardMarkdown,
  renderLinkMarkdown,
  escapeParagraphStart,
} from './markdown-syntax.js';
import { canonicalWhiteboard, emptyWhiteboard, parseWhiteboard, serializeWhiteboard, whiteboardSvg } from './whiteboard.js';
import { PasteRule } from './paste.js';
import { importRef } from './refs.js';
import { isAllowedHref, str } from './text.js';
import { BLOCK_ID_TYPES, CALLOUT_TONES, INLINE_SUGGESTION_TYPES, MENTION_KINDS, TOP_LEVEL_TYPES, blockSuggestion, type CalloutTone } from './types.js';
import { mentionText } from './values.js';

/** `doc`: `(block | liveSection | sectionEmbed)+` (C2, C42.1). */
export const ArxticDocument = Node.create({
  name: 'doc',
  topNode: true,
  content: '(block | liveSection | sectionEmbed)+',
  renderMarkdown(node, h) {
    return h.renderChildren(node.content ?? [], '\n\n');
  },
});

/**
 * `liveSection {sectionId}`: a container of normal blocks whose settings live in Postgres. It isn't in the
 * `block` group, so it can only be a direct child of `doc`, and the schema itself prevents nesting.
 */
export const LiveSection = Node.create({
  name: 'liveSection',
  content: 'block+',
  defining: true,
  isolating: true,
  draggable: true,
  addAttributes() {
    return {
      sectionId: {
        default: null,
        parseHTML: (el) => el.getAttribute('data-section-id'),
        renderHTML: (attrs) => (attrs['sectionId'] ? { 'data-section-id': attrs['sectionId'] as string } : {}),
      },
    };
  },
  parseHTML() {
    return [{ tag: 'section[data-live-section]' }];
  },
  renderHTML({ HTMLAttributes }) {
    return ['section', mergeAttributes(HTMLAttributes, { 'data-live-section': '' }), 0];
  },
  ...liveSectionMarkdown,
});

/**
 * `sectionEmbed {sectionId}` (C42.1): another document's live section shown here, read-only. The node holds only the
 * reference; readers fetch the content through the API, with their own access to the other document. It isn't in the
 * `block` group, so like `liveSection` it is only ever a direct child of `doc`: never inside a section, a list, a
 * table, a details block or a callout, so a section's content can't hold one and embeds can't chain. An atom with no
 * content and no text (search and the AI see nothing of the other document through it).
 */
export const SectionEmbed = Node.create({
  name: 'sectionEmbed',
  atom: true,
  selectable: true,
  draggable: true,
  addAttributes() {
    return {
      sectionId: {
        default: null,
        parseHTML: (el) => el.getAttribute('data-section-id'),
        renderHTML: (attrs) => (attrs['sectionId'] ? { 'data-section-id': attrs['sectionId'] as string } : {}),
      },
    };
  },
  parseHTML() {
    return [{ tag: 'div[data-section-embed]' }];
  },
  renderHTML({ HTMLAttributes }) {
    return ['div', mergeAttributes(HTMLAttributes, { 'data-section-embed': '' })];
  },
  ...sectionEmbedMarkdown,
});

/** `mermaid {source}`: a diagram, as an atom whose source the SPA edits and renders in a node view. */
export const Mermaid = Node.create({
  name: 'mermaid',
  group: 'block',
  atom: true,
  selectable: true,
  draggable: true,
  addAttributes() {
    return {
      source: {
        default: '',
        parseHTML: (el) => el.textContent ?? '',
        renderHTML: () => ({}),
      },
    };
  },
  parseHTML() {
    return [{ tag: 'pre[data-mermaid]', preserveWhitespace: 'full' }];
  },
  renderHTML({ node }) {
    return ['pre', { 'data-mermaid': '' }, str(node.attrs['source'])];
  },
  ...mermaidMarkdown,
});

/**
 * `whiteboard {scene}`: a drawing, its scene as JSON (shapes, strokes, text and notes; `whiteboard.ts`). An atom the
 * SPA draws and edits in a node view; as HTML it is a figure with the scene in `data-whiteboard` and the drawing as
 * SVG, so copying, pasting and exporting keep it.
 */
export const Whiteboard = Node.create({
  name: 'whiteboard',
  group: 'block',
  atom: true,
  selectable: true,
  draggable: true,
  addAttributes() {
    return {
      scene: {
        default: serializeWhiteboard(emptyWhiteboard()),
        parseHTML: (el) => canonicalWhiteboard(el.getAttribute('data-whiteboard')),
        renderHTML: () => ({}),
      },
    };
  },
  parseHTML() {
    return [{ tag: 'figure[data-whiteboard]' }];
  },
  renderHTML({ node }) {
    const scene = parseWhiteboard(node.attrs['scene']);
    return ['figure', { 'data-whiteboard': serializeWhiteboard(scene), class: 'whiteboard' }, whiteboardSvg(scene)];
  },
  ...whiteboardMarkdown,
});

/**
 * `image {fileId, alt, width}`: a block image that references an uploaded file. The SPA's node view turns the
 * file ID into a URL through the files API; nothing here loads anything.
 */
export const Image = Node.create({
  name: 'image',
  group: 'block',
  atom: true,
  selectable: true,
  draggable: true,
  addAttributes() {
    return {
      fileId: {
        default: null,
        parseHTML: (el) => el.getAttribute('data-file-id'),
        renderHTML: (attrs) => (attrs['fileId'] ? { 'data-file-id': attrs['fileId'] as string } : {}),
      },
      alt: {
        default: null,
        parseHTML: (el) => el.getAttribute('alt'),
        renderHTML: (attrs) => (attrs['alt'] ? { alt: attrs['alt'] as string } : {}),
      },
      width: {
        default: null,
        parseHTML: (el) => {
          const w = Number.parseInt(el.getAttribute('width') ?? '', 10);
          return Number.isFinite(w) && w > 0 ? w : null;
        },
        renderHTML: (attrs) => (typeof attrs['width'] === 'number' ? { width: String(attrs['width']) } : {}),
      },
    };
  },
  parseHTML() {
    return [{ tag: 'img[data-file-id]' }];
  },
  renderHTML({ HTMLAttributes }) {
    return ['img', HTMLAttributes];
  },
  ...imageMarkdown,
});

/** `callout {tone}`: a GitHub alert (`> [!NOTE]` and friends). */
export const Callout = Node.create({
  name: 'callout',
  group: 'block',
  content: 'block+',
  defining: true,
  addAttributes() {
    return {
      tone: {
        default: 'info',
        parseHTML: (el) => {
          const tone = el.getAttribute('data-tone');
          return CALLOUT_TONES.includes(tone as CalloutTone) ? tone : 'info';
        },
        renderHTML: (attrs) => ({ 'data-tone': attrs['tone'] as string }),
      },
    };
  },
  parseHTML() {
    return [{ tag: 'aside[data-callout]' }];
  },
  renderHTML({ HTMLAttributes }) {
    return ['aside', mergeAttributes(HTMLAttributes, { 'data-callout': '' }), 0];
  },
  ...calloutMarkdown,
});

/** `mention {kind, id, label}`: an inline mention of a person or a document, or a live value (C42.8). */
export const Mention = Node.create({
  name: 'mention',
  group: 'inline',
  inline: true,
  atom: true,
  addAttributes() {
    return {
      kind: {
        default: 'user',
        parseHTML: (el) => MENTION_KINDS.find((kind) => kind === el.getAttribute('data-kind')) ?? 'user',
        renderHTML: (attrs) => ({ 'data-kind': attrs['kind'] as string }),
      },
      id: {
        default: null,
        parseHTML: (el) => el.getAttribute('data-mention-id'),
        renderHTML: (attrs) => (attrs['id'] ? { 'data-mention-id': attrs['id'] as string } : {}),
      },
      label: {
        default: '',
        parseHTML: (el) => el.getAttribute('data-label') ?? el.textContent ?? '',
        renderHTML: (attrs) => ({ 'data-label': attrs['label'] as string }),
      },
    };
  },
  parseHTML() {
    return [{ tag: 'span[data-mention-id]' }];
  },
  renderHTML({ node, HTMLAttributes }) {
    return ['span', mergeAttributes(HTMLAttributes, { 'data-mention': '' }), mentionText(node.attrs)];
  },
  renderText({ node }) {
    return mentionText(node.attrs);
  },
  ...mentionMarkdown,
});

const suggestionMark = (name: 'suggestionInsert' | 'suggestionDelete', tag: 'ins' | 'del') =>
  Mark.create({
    name,
    // Typing at the edge of a suggestion is ordinary text.
    inclusive: false,
    addAttributes() {
      return {
        suggestionId: {
          default: null,
          parseHTML: (el) => el.getAttribute('data-suggestion-id'),
          renderHTML: (attrs) => ({ 'data-suggestion-id': attrs['suggestionId'] as string }),
        },
      };
    },
    parseHTML() {
      return [{ tag: `${tag}[data-suggestion-id]` }];
    },
    renderHTML({ HTMLAttributes }) {
      return [tag, HTMLAttributes, 0];
    },
    // Exports use the accepted view, which has no suggestion marks; a non-accepted export writes plain text.
    renderMarkdown(node, h) {
      return h.renderChildren(node.content ?? []);
    },
  });

/** `suggestionInsert {suggestionId}`: text a pending suggestion adds. */
export const SuggestionInsert = suggestionMark('suggestionInsert', 'ins');
/** `suggestionDelete {suggestionId}`: text a pending suggestion removes. */
export const SuggestionDelete = suggestionMark('suggestionDelete', 'del');

/**
 * `comment {threadId}`: an anchor of a comment thread (C19), written only by the collab service. Overlapping comments
 * are allowed; exports, the reader view and pastes carry none.
 */
export const Comment = Mark.create({
  name: 'comment',
  inclusive: false,
  excludes: '',
  addAttributes() {
    return {
      threadId: {
        default: null,
        parseHTML: (el) => el.getAttribute('data-comment-thread'),
        renderHTML: (attrs) => ({ 'data-comment-thread': attrs['threadId'] as string }),
      },
    };
  },
  parseHTML() {
    return [{ tag: 'span[data-comment-thread]' }];
  },
  renderHTML({ HTMLAttributes }) {
    return ['span', HTMLAttributes, 0];
  },
  // Comments are never exported.
  renderMarkdown(node, h) {
    return h.renderChildren(node.content ?? []);
  },
});

/** `link {href}`: only `href` is stored; only allowed schemes survive parsing (C2). */
export const ArxticLink = Link.extend({
  addAttributes() {
    return {
      href: {
        default: null,
        parseHTML: (el) => el.getAttribute('href'),
      },
    };
  },
  parseMarkdown(token, h) {
    const content = h.parseInline(token.tokens ?? []);
    // An archive import (C48) keeps a relative href as a placeholder for the caller to resolve.
    const href = importRef(token['href'], 'link') ?? token['href'];
    // A disallowed href is dropped; the link text stays.
    return isAllowedHref(href) ? h.applyMark('link', content, { href }) : content;
  },
  renderMarkdown(node, h) {
    return renderLinkMarkdown(h.renderChildren(node), node.attrs?.['href']);
  },
}).configure({
  openOnClick: false,
  autolink: true,
  linkOnPaste: true,
  defaultProtocol: 'https',
  protocols: [],
  HTMLAttributes: { target: '_blank', rel: 'noopener noreferrer nofollow' },
  isAllowedUri: (url) => isAllowedHref(url),
});

/**
 * `orderedList {start}`: Tiptap's list without its HTML `type` attribute, read from Markdown by marked like the other
 * lists. Tiptap's own reader takes a step's code, table or picture for text, or shifts it by a space.
 */
const ArxticOrderedList = OrderedList.extend({
  markdownTokenizer: null as never,
  parseMarkdown(token, h) {
    if (token.type !== 'list' || !token['ordered']) return [];
    return h.createNode('orderedList', { start: Number(token['start']) }, h.parseChildren(token.items ?? []));
  },
  addAttributes() {
    return {
      start: {
        default: 1,
        parseHTML: (el) => {
          const start = Number.parseInt(el.getAttribute('start') ?? '', 10);
          return Number.isFinite(start) ? start : 1;
        },
        renderHTML: (attrs) => (attrs['start'] !== 1 ? { start: attrs['start'] as number } : {}),
      },
    };
  },
});

/** `heading {level: 1|2|3}`: deeper headings (Markdown `####`, HTML `<h4>`) become level 3. */
const ArxticHeading = Heading.extend({
  parseHTML() {
    return [1, 2, 3, 4, 5, 6].map((level) => ({ tag: `h${level}`, attrs: { level: Math.min(level, 3) } }));
  },
  parseMarkdown(token, h) {
    const level = Math.min(3, Math.max(1, Number(token.depth) || 1));
    return h.createNode('heading', { level }, h.parseInline(token.tokens ?? []));
  },
}).configure({ levels: [1, 2, 3] });

/**
 * A list item. One that starts with an empty paragraph is written as a bare marker, or as `- &nbsp;` where a bare one
 * would read as something else. The brackets of `1. [ ] x` stay text: only bulleted lists have tasks.
 */
const ArxticListItem = ListItem.extend({
  parseMarkdown(token, h) {
    const tokens = (token.tokens ?? []).map((t) => (t.type === 'text' ? { ...t, type: 'paragraph' } : t));
    const box = tokens[0]?.type === 'checkbox' ? tokens.shift()?.raw : undefined;
    if (box && tokens[0]) tokens[0] = { ...tokens[0], tokens: [{ type: 'text', raw: box, text: box }, ...(tokens[0].tokens ?? [])] };
    return this.parent?.({ ...token, tokens }, h) ?? [];
  },
  renderMarkdown(node, h, ctx) {
    return (this.parent?.(node, itemHelpers(node, h), ctx) ?? '').replace(/^(-|\d+\.) (?=\n\n)/, '$1 &nbsp;').replace(/^(-|\d+\.) (?:&nbsp;(?=\n(?!\n))|(?=\n|$))/, '$1');
  },
});

/**
 * A line break is written `<br>`: trailing spaces would end a heading, vanish at the start or end of a
 * paragraph, and make a blank line when two breaks meet. `<br>` reads back as a hard break anywhere.
 */
const ArxticHardBreak = HardBreak.extend({
  renderMarkdown: () => '<br>',
});

/** Paragraph text that would read as another block (`# x`, `- x`, `1. x`) is escaped in Markdown. */
const ArxticParagraph = Paragraph.extend({
  renderMarkdown(node, h, ctx) {
    return escapeParagraphStart(this.parent?.(node, h, ctx) ?? '');
  },
});

/**
 * Inline `code` excludes only the formatting marks (C2): Tiptap's excludes every mark, which would drop a link
 * from linked code, and suggestion marks and comments from code text.
 */
const ArxticCode = Code.extend({
  excludes: 'bold italic underline strike highlight',
});

/** Code fences grow longer than any backtick run in the code. */
const ArxticCodeBlock = CodeBlock.extend({
  renderMarkdown(node, h) {
    const code = node.content ? h.renderChildren(node.content) : '';
    return codeFence(str(node.attrs?.['language']), code);
  },
});

/** GFM tables, written by doc-core, with a tokenizer that stays linear. */
const ArxticTable = Table.extend({
  renderMarkdown: tableMarkdown,
  markdownTokenizer: guardTokenizer(gfmTable(Table.config.markdownTokenizer!), { firstLine: TABLE_FIRST_LINE, extent: tableExtent, startLines: 2 }),
}).configure({ resizable: false });

/** Task lists, with a tokenizer that reads only the list (Tiptap's splits the rest of the document every time). */
const ArxticTaskList = TaskList.extend({
  markdownTokenizer: guardTokenizer(bareTasks(TaskList.config.markdownTokenizer!), { firstLine: TASK_FIRST_LINE, extent: taskListExtent }),
});

const ArxticTaskItem = TaskItem.extend({
  renderMarkdown(node, h, ctx) {
    return this.parent?.(node, itemHelpers(node, h), ctx) ?? '';
  },
}).configure({ nested: true });

/** `==highlight==`, with a start that looks only a little ahead (Tiptap's searches the whole paragraph each time). */
const ArxticHighlight = Highlight.extend({
  markdownTokenizer: { ...Highlight.config.markdownTokenizer!, start: inlineStart((src) => src.indexOf('==')) },
}).configure({ multicolor: false });

/**
 * `<u>underline</u>`: read by the raw-HTML tokenizer, which runs first, so Underline's own tokenizer never needs
 * to start anything (its start lowercased the whole paragraph each time).
 */
const ArxticUnderline = Underline.extend({
  markdownTokenizer: { ...Underline.config.markdownTokenizer!, start: () => -1 },
});

/** `details`, `detailsSummary`, `detailsContent`, written as `<details><summary>...</summary>...</details>`. */
const ArxticDetails = Details.extend(detailsMarkdown.details).configure({ persist: false });
const ArxticDetailsSummary = DetailsSummary.extend(detailsMarkdown.summary);
const ArxticDetailsContent = DetailsContent.extend(detailsMarkdown.content);

/**
 * `suggestion: null | {id, op}` on liveSection, on every type that can be a direct child of doc or a section,
 * and on the inline atoms (`mention`, `hardBreak`), which can't keep suggestion marks through Yjs.
 */
export const BlockSuggestionAttribute = Extension.create({
  name: 'blockSuggestion',
  addGlobalAttributes() {
    return [
      {
        types: [...TOP_LEVEL_TYPES, ...INLINE_SUGGESTION_TYPES],
        attributes: {
          suggestion: {
            default: null,
            keepOnSplit: false,
            parseHTML: (el) =>
              blockSuggestion({
                suggestion: { id: el.getAttribute('data-suggestion-id'), op: el.getAttribute('data-suggestion-op') },
              }),
            renderHTML: (attrs) => {
              const s = blockSuggestion(attrs);
              return s ? { 'data-suggestion-id': s.id, 'data-suggestion-op': s.op } : {};
            },
          },
        },
      },
    ];
  },
});

export interface ArxticExtensionOptions {
  /**
   * `false` keeps the editor's own undo history, for an editor without Yjs. By default undo comes from the
   * Collaboration extension, so StarterKit's `undoRedo` is left out.
   */
  collaboration?: false;
  /** Generates block IDs (tests). Defaults to a UUID v4. */
  generateID?: () => string;
}

/**
 * The schema-defining extensions, without UI and without Collaboration. The SPA adds node views (with
 * `.extend({ addNodeView })`), Collaboration, CollaborationCaret, Dropcursor, Gapcursor and its menus.
 */
export function arxticExtensions(opts: ArxticExtensionOptions = {}): AnyExtension[] {
  const generate = opts.generateID ?? newId;
  return [
    StarterKit.configure({
      document: false,
      paragraph: false,
      codeBlock: false,
      orderedList: false,
      listItem: false,
      link: false,
      heading: false,
      underline: false,
      hardBreak: false,
      code: false,
      undoRedo: opts.collaboration === false ? {} : false,
      trailingNode: false,
      dropcursor: false,
      gapcursor: false,
    }),
    ArxticDocument,
    ArxticParagraph,
    ArxticHeading,
    ArxticHardBreak,
    ArxticCode,
    ArxticCodeBlock,
    ArxticOrderedList,
    ArxticListItem,
    ArxticLink,
    ArxticTaskList,
    ArxticTaskItem,
    ArxticTable,
    TableRow,
    TableHeader,
    TableCell,
    ArxticHighlight,
    ArxticUnderline,
    ArxticDetails,
    ArxticDetailsSummary,
    ArxticDetailsContent,
    Image,
    Mermaid,
    Whiteboard,
    Callout,
    Mention,
    LiveSection,
    SectionEmbed,
    SuggestionInsert,
    SuggestionDelete,
    Comment,
    BlockSuggestionAttribute,
    UniqueID.configure({ types: [...BLOCK_ID_TYPES], generateID: () => generate() }),
    InlineHtml,
    BlockHtml,
    BlockText,
    PasteRule,
  ];
}

let cachedSchema: Schema | null = null;

/** The ProseMirror schema of arxticExtensions(), built once. */
export function getArxticSchema(): Schema {
  cachedSchema ??= getSchema(arxticExtensions());
  return cachedSchema;
}
