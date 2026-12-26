// What pending suggestions change, as people read it: the text that goes and comes, with a little of what is around it.
// The Changes tab and the review page show it, the page from the projection (C5).
import type { Node as PMNode } from '@tiptap/pm/model';
import { blockText } from './block-text.js';
import type { WordChange } from './diff.js';
import { forEachPatchableBlock, suggestionIdsIn } from './suggestions.js';
import { str } from './text.js';
import { blockSuggestion, type BlockSuggestion } from './types.js';

/** What a pending suggestion does to one patchable block. */
export interface SuggestionChange {
  suggestionId: string;
  block: string;
  /** The block's type: an image or a diagram may have no text to show. */
  type: string;
  /** The whole block is new, or goes; or something inside it changes. */
  op: 'insert' | 'delete' | 'change';
  /**
   * Its text, one line per paragraph, list item or table row: all of a block that is new or goes, and the changed
   * lines of any other, with long unchanged stretches cut.
   */
  words: WordChange[];
}

/** Unchanged characters kept next to a change, and the most of one changed stretch. */
const CONTEXT = 80;
const MAX_CHANGED = 600;

function inlineSuggestion(node: PMNode): BlockSuggestion | null {
  if (!node.isText) return blockSuggestion(node.attrs);
  const mark = node.marks.find((m) => m.type.name === 'suggestionInsert' || m.type.name === 'suggestionDelete');
  return mark ? { id: str(mark.attrs['suggestionId']), op: mark.type.name === 'suggestionInsert' ? 'insert' : 'delete' } : null;
}

/** Adds `text` to the last stretch when it has the same op. */
function push(words: WordChange[], op: WordChange['op'], text: string): void {
  const last = words[words.length - 1];
  if (last?.op === op) last.text += text;
  else if (text) words.push({ op, text });
}

/** The lines of a block, each as stretches of text. `op` says what the suggestion does to an inline node; null leaves it out. */
function linesOf(block: PMNode, op: (inline: PMNode) => WordChange['op'] | null): WordChange[][] {
  const lines: WordChange[][] = [];
  const textOf = (node: PMNode, line: WordChange[]) => {
    node.descendants((n) => {
      const kind = n.isInline ? op(n) : null;
      if (kind) push(line, kind, n.isText ? n.text! : n.type.name === 'hardBreak' ? ' ' : blockText(n));
      return true;
    });
  };
  const visit = (node: PMNode) => {
    if (node.isTextblock || node.type.name === 'tableRow') {
      const line: WordChange[] = [];
      if (node.isTextblock) textOf(node, line);
      else
        node.forEach((cell, _, index) => {
          if (index > 0) push(line, 'equal', ' | ');
          textOf(cell, line);
        });
      lines.push(line);
    } else node.forEach(visit);
  };
  visit(block);
  return lines;
}

function cut(words: WordChange[]): WordChange[] {
  return words.map(({ op, text }, k) => {
    const first = k === 0;
    const last = k === words.length - 1;
    if (op !== 'equal') return { op, text: text.length > MAX_CHANGED ? `${text.slice(0, MAX_CHANGED).trimEnd()}…` : text };
    if (text.length <= CONTEXT * (first || last ? 1 : 2)) return { op, text };
    // At word boundaries, where there are any.
    const before = first ? '' : text.slice(0, CONTEXT).replace(/\s+\S*$/, '');
    const after = last ? '' : text.slice(-CONTEXT).replace(/^\S*\s+/, '');
    return { op, text: `${before}${before && after ? ' … ' : '…'}${after}` };
  });
}

function changeOf(block: PMNode, suggestionId: string): SuggestionChange {
  const own = blockSuggestion(block.attrs);
  const whole = own?.id === suggestionId ? own.op : null;
  const lines = linesOf(block, (inline) => {
    if (whole) return whole;
    const s = inlineSuggestion(inline);
    if (s?.id === suggestionId) return s.op;
    // Someone else's pending text isn't part of what this one changes.
    return s?.op === 'insert' ? null : 'equal';
  });
  if (whole && block.isLeaf) lines.push([{ op: whole, text: blockText(block) }]);
  const words: WordChange[] = [];
  for (const line of lines) {
    if (!line.some((w) => w.op !== 'equal' && w.text)) continue;
    if (words.length) push(words, whole ?? 'equal', '\n');
    for (const w of line) push(words, whole && w.text === ' | ' ? whole : w.op, w.text);
  }
  return { suggestionId, block: str(block.attrs['id']), type: block.type.name, op: whole ?? 'change', words: cut(words) };
}

/** What every pending suggestion changes, block by block in document order. */
export function suggestionChanges(doc: PMNode): SuggestionChange[] {
  const changes: SuggestionChange[] = [];
  forEachPatchableBlock(doc, (block) => {
    if (str(block.attrs['id'])) for (const id of suggestionIdsIn(block)) changes.push(changeOf(block, id));
  });
  return changes;
}
