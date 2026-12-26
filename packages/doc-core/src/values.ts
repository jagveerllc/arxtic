// Live values (C42.8): a price, date or count kept by a live section and shown inside a sentence or a table cell. In a
// document it is a `mention` of kind `value`: `id` names the section, `label` is what it says. The text is the
// document's own, so everything that reads a document reads the value; the API writes a new one into every document
// that shows it once the section says something else.
import { Fragment, type Mark, type Node as PMNode } from '@tiptap/pm/model';
import type { Transform } from '@tiptap/pm/transform';
import { str } from './text.js';
import { isUuid } from './types.js';

/** What a mention reads as: a value is what it says, anyone or anything else is `@name`. */
export function mentionText(attrs: Readonly<Record<string, unknown>> | null | undefined): string {
  const label = str(attrs?.['label']);
  return attrs?.['kind'] === 'value' ? label : `@${label}`;
}

/** A mention as the text it shows, with these marks. */
export function mentionAsText(node: PMNode, marks: readonly Mark[] = node.marks): PMNode {
  // Text can't be empty: a value that says nothing yet is a space.
  return node.type.schema.text(mentionText(node.attrs) || ' ', marks);
}

/** Whether a node is a live value of some section. */
export const isValue = (node: PMNode): boolean => node.type.name === 'mention' && node.attrs['kind'] === 'value' && isUuid(node.attrs['id']);

/** A document with its live values as plain text, for a file that leaves Arxtic. */
export function valuesAsText(node: PMNode): PMNode {
  if (node.type.name === 'mention') return node.attrs['kind'] === 'value' ? mentionAsText(node) : node;
  if (node.isLeaf) return node;
  let changed = false;
  const children: PMNode[] = [];
  node.forEach((child) => {
    const next = valuesAsText(child);
    if (next !== child) changed = true;
    children.push(next);
  });
  return changed ? node.copy(Fragment.from(children)) : node;
}

/**
 * Makes each live value say what `values` gives for its section, and returns how many changed. One inside a live
 * section is left alone: what a section says is up to its own updates, and a section that showed its own value would
 * never settle.
 */
export function setValues(tr: Transform, values: Readonly<Record<string, string>>): number {
  let changed = 0;
  tr.doc.descendants((node, pos) => {
    if (node.type.name === 'liveSection') return false;
    if (!isValue(node)) return true;
    const id = node.attrs['id'] as string;
    const text = Object.prototype.hasOwnProperty.call(values, id) ? values[id] : undefined;
    if (text !== undefined && text !== node.attrs['label']) {
      tr.setNodeAttribute(pos, 'label', text);
      changed++;
    }
    return false;
  });
  return changed;
}
