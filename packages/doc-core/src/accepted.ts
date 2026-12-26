import { Fragment, type Node as PMNode, type Schema } from '@tiptap/pm/model';
import { blockSuggestion, isUuid } from './types.js';

/** Nested nodes a suggestion can add or remove as a whole, through the marks on all of their text. */
export const ITEM_TYPES: ReadonlySet<string> = new Set(['listItem', 'taskItem', 'tableRow']);

/**
 * Whether `pred` holds for all that `node` contains: every inline node (text and inline atoms). False if it has none,
 * or if it holds a picture, a diagram, a whiteboard or a rule, which no suggestion mark can cover.
 */
export function everyInline(node: PMNode, pred: (inline: PMNode) => boolean): boolean {
  let count = 0;
  let all = true;
  node.descendants((n) => {
    if (!all) return false;
    if (n.isInline) {
      count++;
      if (!pred(n)) all = false;
    } else if (n.isLeaf) all = false;
    return true;
  });
  return all && count > 0;
}

/** Inline content a pending suggestion inserts: text with a `suggestionInsert` mark, or an atom with `op: "insert"`. */
export function isPendingInsertInline(node: PMNode): boolean {
  return node.isText ? node.marks.some((m) => m.type.name === 'suggestionInsert') : blockSuggestion(node.attrs)?.op === 'insert';
}

/** A list item or table row that is wholly a pending insertion: it isn't part of the accepted content. */
export function isPendingInsertedItem(node: PMNode): boolean {
  return ITEM_TYPES.has(node.type.name) && everyInline(node, isPendingInsertInline);
}

/**
 * The accepted view of a fragment (C3): text inside pending insertions, inline atoms (mentions, line breaks) and
 * blocks with `suggestion.op = "insert"`, and list items and table rows that are wholly a pending insertion, are
 * dropped; text inside pending deletions is kept without its mark, and `op = "delete"` blocks and atoms are kept
 * with `suggestion: null`. A container left empty is filled with its default content so the result stays valid.
 * Returns the same fragment when it holds no suggestions.
 */
export function acceptedFragment(fragment: Fragment, schema: Schema): Fragment {
  const ins = schema.marks['suggestionInsert'];
  const del = schema.marks['suggestionDelete'];
  let changed = false;
  const out: PMNode[] = [];
  fragment.forEach((node) => {
    const next = acceptedNode(node);
    if (next !== node) changed = true;
    if (next) out.push(next);
  });
  return changed ? Fragment.from(out) : fragment;

  function acceptedNode(n: PMNode): PMNode | null {
    if (n.isText) {
      if (ins?.isInSet(n.marks)) return null;
      return del?.isInSet(n.marks) ? n.mark(del.removeFromSet(n.marks)) : n;
    }
    const s = blockSuggestion(n.attrs);
    if (s?.op === 'insert' || isPendingInsertedItem(n)) return null;
    const content = acceptedFragment(n.content, schema);
    if (!s && content === n.content) return n;
    const attrs = s ? { ...n.attrs, suggestion: null } : n.attrs;
    // A container left without content (all of it was a pending insertion) gets its default content.
    if (content.size === 0 && !n.isTextblock && !n.isLeaf) return n.type.createAndFill(attrs, null, n.marks);
    return n.type.create(attrs, content, n.marks);
  }
}

/**
 * The document as it reads with every pending suggestion rejected: what exports, the projection, search, block
 * hashes and the AI see (C3).
 */
export function acceptedView(doc: PMNode): PMNode {
  let content = acceptedFragment(doc.content, doc.type.schema);
  // A section whose ID isn't a UUID isn't a section (repairDoc unwraps it too): its blocks are plain blocks. An embed
  // whose ID isn't one refers to nothing (repairDoc drops it too).
  const malformed = (c: PMNode) => (c.type.name === 'liveSection' || c.type.name === 'sectionEmbed') && !isUuid(c.attrs['sectionId']);
  if (content.content.some(malformed)) {
    const out: PMNode[] = [];
    content.forEach((c) => {
      if (!malformed(c)) out.push(c);
      else if (c.type.name === 'liveSection') c.forEach((b) => out.push(b));
    });
    content = Fragment.from(out);
  }
  if (content === doc.content) return doc;
  return content.size ? doc.copy(content) : doc.type.createAndFill()!;
}

/** The marks that anchor comment threads (C19) and those of suggestions. */
export const COMMENT_MARKS: ReadonlySet<string> = new Set(['comment']);
export const SUGGESTION_MARK_TYPES: ReadonlySet<string> = new Set(['suggestionInsert', 'suggestionDelete']);

/**
 * `node` without the marks whose type is in `names`, on text and on inline atoms. Text the removal leaves with the
 * same marks as its neighbour is joined to it (Fragment.from), so the result reads as if the marks had never been
 * there: Markdown serializes a mark run per text node, and `**b**<strong>old</strong>` is what a comment boundary
 * inside a bold word made. Returns the same node when it holds none of them.
 */
export function withoutMarks(node: PMNode, names: ReadonlySet<string>): PMNode {
  const strip = (n: PMNode): PMNode => {
    const marks = n.marks.some((m) => names.has(m.type.name)) ? n.marks.filter((m) => !names.has(m.type.name)) : n.marks;
    if (n.isLeaf) return marks === n.marks ? n : n.mark(marks);
    let changed = marks !== n.marks;
    const kids: PMNode[] = [];
    n.forEach((c) => {
      const k = strip(c);
      if (k !== c) changed = true;
      kids.push(k);
    });
    return changed ? n.type.create(n.attrs, Fragment.from(kids), marks) : n;
  };
  return strip(node);
}
