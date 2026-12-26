import type { JSONContent } from '@tiptap/core';
import type { Node as PMNode } from '@tiptap/pm/model';
import { EditorState } from '@tiptap/pm/state';
import { assignBlockIds, getArxticSchema, markdownToDoc } from '../src/index.js';

export const schema = getArxticSchema();

export const SECTION = '7d1c0a52-5b0e-4a51-9a39-0c6f7c0f2a11';
export const SECTION_2 = '2f0e6a4c-1d55-4a0b-8f3e-5b9b2c7d1e22';
export const SUGGESTION = 'a6f0b9a6-1111-4c3a-8d7e-000000000001';

/** Deterministic block IDs: b1, b2, ... in document order. */
export function counter(prefix = 'b'): () => string {
  let n = 0;
  return () => `${prefix}${++n}`;
}

/** Drops every block ID. */
export function stripIds(json: JSONContent): JSONContent {
  const { attrs, content, ...rest } = json;
  const out: JSONContent = { ...rest };
  if (attrs) {
    const { id: _id, ...kept } = attrs;
    // Mentions have an `id` attribute of their own.
    out.attrs = json.type === 'mention' ? attrs : kept;
  }
  if (content) out.content = content.map(stripIds);
  return out;
}

/** A document from Markdown, with IDs b1, b2, ... */
export function doc(markdown: string): PMNode {
  const node = schema.nodeFromJSON(stripIds(markdownToDoc(markdown)));
  return assignBlockIds(node, counter());
}

/** Whether the node holds any suggestion mark or block suggestion. */
export function hasSuggestions(node: PMNode): boolean {
  return JSON.stringify(node.toJSON()).includes(SUGGESTION);
}

export const stateOf = (node: PMNode) => EditorState.create({ schema, doc: node });

/** Finds the first node matching `pred`, with its position. */
export function find(root: PMNode, pred: (n: PMNode) => boolean): { node: PMNode; pos: number } {
  let found: { node: PMNode; pos: number } | null = null;
  root.descendants((node, pos) => {
    if (found) return false;
    if (pred(node)) found = { node, pos };
    return !found;
  });
  if (!found) throw new Error('node not found');
  return found;
}

/** The position range of `text` inside the textblock with ID `blockId`. */
export function rangeOf(root: PMNode, blockId: string, text: string): { from: number; to: number } {
  const { node, pos } = find(root, (n) => n.attrs['id'] === blockId);
  let result: { from: number; to: number } | null = null;
  node.descendants((child, rel) => {
    if (result || !child.isText) return !result;
    const i = child.text!.indexOf(text);
    if (i >= 0) result = { from: pos + 1 + rel + i, to: pos + 1 + rel + i + text.length };
    return !result;
  });
  if (!result) throw new Error(`"${text}" not found in ${blockId}`);
  return result;
}

/** Text of every text node carrying a suggestion mark, as `insert:` / `delete:` entries. */
export function suggestionMarks(root: PMNode): string[] {
  const out: string[] = [];
  root.descendants((n) => {
    if (!n.isText) return true;
    for (const m of n.marks) {
      if (m.type.name === 'suggestionInsert') out.push(`insert:${n.text}`);
      if (m.type.name === 'suggestionDelete') out.push(`delete:${n.text}`);
    }
    return true;
  });
  return out;
}
