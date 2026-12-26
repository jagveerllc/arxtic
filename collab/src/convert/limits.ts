// The structural cap on conversions (C7 "Conversion memory"): a document converts only if it has at most
// MAX_BLOCKS blocks, counting top-level blocks (in live sections too), list items and table rows. A 2 MiB list of
// tiny items would otherwise need far more memory than a worker has. Inputs are pre-scanned first, cheaply and
// generously (a clear excess is refused before any parsing), then the converted document is counted exactly.

export const MAX_BLOCKS = 20_000;
/** The pre-scan over-counts (blank lines in code, separators), so it refuses only well past the cap. */
const PRESCAN_LIMIT = MAX_BLOCKS * 2;

export class TooLargeToConvertError extends Error {
  constructor(blocks: number | string, message?: string) {
    super(message ?? `The document has more than ${MAX_BLOCKS} blocks (counting list items and table rows): ${blocks}.`);
    this.name = 'TooLargeToConvertError';
  }
}

const LIST_ITEM = /^[ \t]*(?:[-*+]|\d{1,9}[.)])(?:[ \t]|$)/;
const TABLE_ROW = /^[ \t]*\|/;

/** An upper estimate of a Markdown text's blocks: list item and table row lines, and paragraph starts. */
export function estimateMarkdownBlocks(markdown: string): number {
  let count = 0;
  let previousBlank = true;
  let start = 0;
  while (start <= markdown.length) {
    let end = markdown.indexOf('\n', start);
    if (end < 0) end = markdown.length;
    const line = markdown.slice(start, end);
    const blank = line.trim() === '';
    if (!blank && (previousBlank || LIST_ITEM.test(line) || TABLE_ROW.test(line))) count++;
    previousBlank = blank;
    start = end + 1;
    if (count > PRESCAN_LIMIT) break;
  }
  return count;
}

const HTML_BLOCK = /<(?:p|li|tr|h[1-6]|div|blockquote|pre|table|ul|ol|dl|dt|dd|section|article|aside|figure|hr|details)[\s>/]/gi;

/** An upper estimate of an HTML text's blocks: its block-level start tags. */
export function estimateHtmlBlocks(html: string): number {
  let count = 0;
  HTML_BLOCK.lastIndex = 0;
  while (HTML_BLOCK.exec(html)) {
    if (++count > PRESCAN_LIMIT) break;
  }
  return count;
}

/** Refuses an input whose estimate is clearly over the cap. */
export function checkEstimate(format: 'md' | 'html', content: string): void {
  const estimate = format === 'html' ? estimateHtmlBlocks(content) : estimateMarkdownBlocks(content);
  if (estimate > PRESCAN_LIMIT) throw new TooLargeToConvertError(`about ${estimate} or more`);
}

type Json = { type?: unknown; content?: unknown };

const ITEMS = new Set(['listItem', 'taskItem', 'tableRow']);

/** The exact count of a document's blocks in (untrusted) ProseMirror JSON; stops early past the cap. */
export function countBlocks(doc: unknown): number {
  let count = 0;
  const visit = (node: Json, topLevel: boolean, depth: number) => {
    if (count > MAX_BLOCKS || depth > 200 || typeof node !== 'object' || node === null) return;
    const type = node.type;
    if (topLevel || (typeof type === 'string' && ITEMS.has(type))) count++;
    if (!Array.isArray(node.content)) return;
    const children = node.content as Json[];
    // The children of a live section are top-level blocks too.
    const childrenTopLevel = type === 'doc' || type === 'liveSection';
    for (const child of children) {
      visit(child, childrenTopLevel && child?.type !== 'liveSection', depth + 1);
      if (count > MAX_BLOCKS) return;
    }
  };
  const root = doc as Json;
  if (typeof root !== 'object' || root === null || !Array.isArray(root.content)) return 0;
  for (const child of root.content as Json[]) {
    visit(child, child?.type !== 'liveSection', 1);
    if (count > MAX_BLOCKS) break;
  }
  return count;
}

/** Refuses a converted (or given) document over the cap. */
export function checkBlocks(doc: unknown): void {
  const blocks = countBlocks(doc);
  if (blocks > MAX_BLOCKS) throw new TooLargeToConvertError(`more than ${MAX_BLOCKS}`);
}
