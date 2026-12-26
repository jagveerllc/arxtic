// Version diffs (C3): two documents aligned by block ID, with word-level changes inside edited blocks.
import type { JSONContent } from '@tiptap/core';
import type { Node as PMNode } from '@tiptap/pm/model';
import { diffArrays } from 'diff';
import { acceptedView } from './accepted.js';
import { blockToMarkdown } from './markdown.js';
import { repairDoc } from './repair.js';
import { getArxticSchema } from './schema.js';
import { normalizeText } from './text.js';
import { MAX_EDIT_LENGTH, wordTokens } from './tokens.js';

export interface WordChange {
  op: 'equal' | 'insert' | 'delete';
  text: string;
}

export interface DocDiffBlock {
  /** The block's ID (the same in both versions, except for added and removed blocks). */
  id: string;
  type: string;
  status: 'unchanged' | 'added' | 'removed' | 'edited';
  /** It changed place relative to the blocks both versions share, or moved into or out of a live section. */
  moved: boolean;
  /** The live section it is in (in `b`; in `a` for a removed block). */
  sectionId: string | null;
  /** Accepted Markdown in `a` (not for added blocks). */
  before?: string;
  /** Accepted Markdown in `b` (not for removed blocks). */
  after?: string;
  /** For edited blocks: the word-level changes from `before` to `after`. */
  words?: WordChange[];
}

export interface DocDiff {
  /** Every block of both versions: `b`'s order, each removed block after the unmoved block it followed in `a`. */
  blocks: DocDiffBlock[];
  added: number;
  removed: number;
  edited: number;
  moved: number;
}

interface Entry {
  id: string;
  node: PMNode;
  sectionId: string | null;
  markdown: string;
}

/** The patchable blocks of a document's accepted view, keyed by ID (a repeated ID counts once). */
function entries(json: JSONContent, side: 'a' | 'b'): Entry[] {
  // Versions are stored JSON: repaired rather than trusted, so an unknown node never throws.
  const doc = acceptedView(repairDoc(json, getArxticSchema()));
  const out: Entry[] = [];
  const seen = new Set<string>();
  const add = (node: PMNode, sectionId: string | null) => {
    const raw = node.attrs['id'];
    // A block without an ID, or a repeated one, can't be aligned: it gets a key of its own.
    const id = typeof raw === 'string' && raw && !seen.has(raw) ? raw : `\u0000${side}${out.length}`;
    seen.add(id);
    out.push({ id, node, sectionId, markdown: blockToMarkdown(node) });
  };
  doc.forEach((child) => {
    if (child.type.name === 'liveSection') child.forEach((c) => add(c, String(child.attrs['sectionId'] ?? '')));
    else add(child, null);
  });
  return out;
}

const same = (a: Entry, b: Entry) => a.node.type === b.node.type && normalizeText(a.markdown) === normalizeText(b.markdown);

/**
 * Where two versions of a document differ, on their accepted views: the headings above what was added, edited or
 * removed, each once, in the document's order. Empty text is what comes before the first heading.
 */
export function changedHeadings(a: JSONContent, b: JSONContent): string[] {
  const before = entries(a, 'a');
  const after = entries(b, 'b');
  const old = new Map(before.map((e) => [e.id, e]));
  const kept = new Set(after.map((e) => e.id));
  const found = new Set<string>();
  const walk = (list: Entry[], changed: (e: Entry) => boolean) => {
    let heading = '';
    for (const e of list) {
      if (e.node.type.name === 'heading') heading = e.node.textContent.trim();
      if (changed(e)) found.add(heading);
    }
  };
  walk(after, (e) => !old.has(e.id) || !same(old.get(e.id)!, e));
  walk(before, (e) => !kept.has(e.id));
  return [...found];
}

/**
 * Word-level changes between two texts. Whitespace between two changes joins them, so "b" to "x y" reads as one
 * change rather than three, and the changes in a run come as one deletion and then one insertion.
 */
export function diffWords(before: string, after: string): WordChange[] {
  const a = wordTokens(before);
  const b = wordTokens(after);
  // A wholesale rewrite (past MAX_EDIT_LENGTH changes) is one deletion and one insertion.
  const diff = diffArrays(a, b, { maxEditLength: MAX_EDIT_LENGTH }) ?? [
    { value: a, count: a.length, removed: true, added: false },
    { value: b, count: b.length, removed: false, added: true },
  ];
  const parts: WordChange[] = diff.map((part) => ({
    op: part.added ? 'insert' : part.removed ? 'delete' : 'equal',
    text: part.value.join(''),
  }));
  const out: WordChange[] = [];
  let del = '';
  let ins = '';
  const flush = () => {
    // Whitespace both sides end with stays outside the change.
    const shared = del.slice(del.trimEnd().length);
    const trail = shared && ins.endsWith(shared) ? shared : '';
    if (del.length > trail.length) out.push({ op: 'delete', text: del.slice(0, del.length - trail.length) });
    if (ins.length > trail.length) out.push({ op: 'insert', text: ins.slice(0, ins.length - trail.length) });
    if (trail) out.push({ op: 'equal', text: trail });
    del = ins = '';
  };
  parts.forEach((part, k) => {
    const between = k > 0 && k < parts.length - 1 && parts[k - 1]!.op !== 'equal' && parts[k + 1]!.op !== 'equal';
    if (part.op === 'delete') del += part.text;
    else if (part.op === 'insert') ins += part.text;
    else if (between && !part.text.trim()) {
      del += part.text;
      ins += part.text;
    } else {
      flush();
      out.push({ op: 'equal', text: part.text });
    }
  });
  flush();
  // Adjacent equal pieces (from moved whitespace) join.
  return out.reduce<WordChange[]>((acc, c) => {
    const last = acc[acc.length - 1];
    if (last && last.op === c.op) last.text += c.text;
    else if (c.text) acc.push({ ...c });
    return acc;
  }, []);
}

/**
 * Compares two versions of a document (ProseMirror JSON, repaired as untrusted input), aligned by block ID, on
 * their accepted views. A block
 * whose Markdown is the same (up to whitespace) is unchanged; one whose text or formatting changed is edited,
 * with its word-level changes.
 */
export function diffDocs(a: JSONContent, b: JSONContent): DocDiff {
  const before = entries(a, 'a');
  const after = entries(b, 'b');
  const inA = new Map(before.map((e) => [e.id, e]));
  const inB = new Set(after.map((e) => e.id));

  // Shared blocks out of their relative order moved; the longest common subsequence stayed put.
  const sharedA = before.filter((e) => inB.has(e.id)).map((e) => e.id);
  const sharedB = after.filter((e) => inA.has(e.id)).map((e) => e.id);
  const stayed = new Set<string>();
  // Past MAX_EDIT_LENGTH moves (a document reordered wholesale), no block counts as moved.
  const order = diffArrays(sharedA, sharedB, { maxEditLength: MAX_EDIT_LENGTH });
  if (order) {
    for (const part of order) if (!part.added && !part.removed) part.value.forEach((id) => stayed.add(id));
  } else {
    sharedB.forEach((id) => stayed.add(id));
  }

  // Removed blocks follow the block before them in `a` that `b` still has in place (or lead, if there is none).
  const removedAfter = new Map<string | null, Entry[]>();
  let anchor: string | null = null;
  for (const e of before) {
    if (stayed.has(e.id)) anchor = e.id;
    else if (!inB.has(e.id)) removedAfter.set(anchor, [...(removedAfter.get(anchor) ?? []), e]);
  }

  const diff: DocDiff = { blocks: [], added: 0, removed: 0, edited: 0, moved: 0 };
  const strip = (id: string) => (id.startsWith('\u0000') ? '' : id);
  const pushRemoved = (key: string | null) => {
    for (const e of removedAfter.get(key) ?? []) {
      diff.removed++;
      diff.blocks.push({ id: strip(e.id), type: e.node.type.name, status: 'removed', moved: false, sectionId: e.sectionId, before: e.markdown });
    }
  };
  pushRemoved(null);
  for (const e of after) {
    const old = inA.get(e.id);
    if (!old) {
      diff.added++;
      diff.blocks.push({ id: strip(e.id), type: e.node.type.name, status: 'added', moved: false, sectionId: e.sectionId, after: e.markdown });
      continue;
    }
    const moved = !stayed.has(e.id) || old.sectionId !== e.sectionId;
    if (moved) diff.moved++;
    const unchanged = same(old, e);
    const block: DocDiffBlock = {
      id: e.id,
      type: e.node.type.name,
      status: unchanged ? 'unchanged' : 'edited',
      moved,
      sectionId: e.sectionId,
      before: old.markdown,
      after: e.markdown,
    };
    if (!unchanged) {
      diff.edited++;
      block.words = diffWords(old.markdown, e.markdown);
    }
    diff.blocks.push(block);
    pushRemoved(e.id);
  }
  return diff;
}
