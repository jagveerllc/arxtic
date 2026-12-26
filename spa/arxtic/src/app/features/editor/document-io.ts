import type { JSONContent } from '@tiptap/core';
import type { Node as PMNode } from '@tiptap/pm/model';
import { acceptedView, docToMarkdown, markdownToDoc } from '@arxtic/doc-core';
import { insertedInline, insertedNode } from './accepted-view';

/**
 * The largest Markdown file the editor imports. The file becomes one change, and the collab service takes a change
 * of at most 2 MiB (CONTRACTS C7); a 2 MiB file makes a larger one, IDs and structure included.
 */
export const MAX_IMPORT_BYTES = 1024 * 1024;

/** The largest change the collab service takes in one message (CONTRACTS C7), less some room. */
const MAX_CHANGE_BYTES = 2 * 1024 * 1024 - 64 * 1024;
/** What one block adds to a change besides its text, as the editor writes it (an element and its ID): about 92. */
const BYTES_PER_BLOCK = 110;

/**
 * Whether inserting these blocks (from `markdownBytes` of Markdown) would make a change larger than the collab
 * service takes, which would refuse it and stop editing. Many short blocks get there well before the file cap.
 */
export function importTooLarge(markdownBytes: number, blocks: JSONContent[]): boolean {
  let count = 0;
  const stack = [...blocks];
  while (stack.length) {
    const node = stack.pop()!;
    if (node.type !== 'text') count++;
    if (node.content) stack.push(...node.content);
  }
  return markdownBytes + count * BYTES_PER_BLOCK > MAX_CHANGE_BYTES;
}

/** The C2 whitespace class (never `\s`). */
const WHITESPACE =
  /[\t\n\v\f\r \u0085\u00A0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000\uFEFF]+/;

/** The document as Markdown: the accepted view, in the C2 dialect (doc-core, never `editor.getMarkdown()`). */
export function exportMarkdown(doc: PMNode): string {
  return docToMarkdown(doc);
}

/**
 * Blocks to insert from a Markdown file, parsed by doc-core (never `editor.markdown.parse`, which hands HTML to
 * the browser's parser). Live-section markers are unwrapped: an imported section ID would belong to nothing, or to
 * a section that's already in a document.
 */
export function importMarkdown(markdown: string): JSONContent[] {
  const doc = markdownToDoc(markdown);
  return (doc.content ?? []).flatMap((block) =>
    block.type === 'liveSection' ? (block.content ?? []) : [block]
  );
}

/** A file name for the document: its title without characters file systems refuse, or "Untitled". */
export function fileName(title: string, extension: string): string {
  const base = [...title]
    .map((c) => (c.charCodeAt(0) < 0x20 || c === '\u007f' || '<>:"/\\|?*'.includes(c) ? ' ' : c))
    .join('')
    .replace(/\s+/g, ' ')
    .trim()
    .replace(/^\.+/, '')
    .slice(0, 100)
    .trim();
  return `${base || $localize`Untitled`}.${extension}`;
}

export interface OutlineEntry {
  /** The heading's block ID (its element has `data-id`). */
  id: string | null;
  level: number;
  text: string;
  pos: number;
}

/**
 * The document's headings, in order, for the table of contents. In the accepted view (a Viewer's), what pending
 * suggestions insert is left out, as the reader sees it: headings a suggestion inserts, and inserted words.
 */
export function outlineOf(doc: PMNode, accepted = false): OutlineEntry[] {
  const entries: OutlineEntry[] = [];
  doc.descendants((node, pos) => {
    if (accepted && insertedNode(node)) return false;
    if (node.type.name === 'heading') {
      let text = node.textContent.trim();
      if (accepted) {
        text = '';
        node.forEach((child) => {
          if (child.isText && !insertedInline(child)) text += child.text ?? '';
        });
        text = text.trim();
      }
      if (text) {
        const level = Number(node.attrs['level']) || 1;
        entries.push({
          id: (node.attrs['id'] as string | null) ?? null,
          level: Math.min(3, Math.max(1, level)),
          text,
          pos,
        });
      }
      return false;
    }
    // Headings live in blocks and containers, never inside text.
    return !node.isTextblock;
  });
  return entries;
}

/** Words in the accepted view (what the document says without its pending suggestions). */
export function countWords(doc: PMNode): number {
  const accepted = acceptedView(doc);
  const text = accepted.textBetween(0, accepted.content.size, ' ', ' ');
  return text.split(WHITESPACE).filter((word) => /[\p{L}\p{N}]/u.test(word)).length;
}
