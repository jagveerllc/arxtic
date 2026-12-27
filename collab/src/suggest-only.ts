// What a person who can only suggest may change (CONTRACTS C20.3, "Can suggest"): their own pending suggestions, and
// nothing else. The web app writes suggestions as marks and attributes on ordinary Yjs changes, so their connection has
// to accept updates, and every one is checked: the document must read the same before and after it once that person's
// suggestions are rejected. Text they add under their suggestion, blocks they add as one, marking text or a block for
// removal and taking any of that back all pass; changing a word, someone else's suggestion or a comment's anchor
// doesn't.
//
// Yjs can't try an update out, so it is applied to a copy of the document first. The copy follows the document's own
// updates, and only the blocks a change touched are read again.
//
// A block is read twice: as the Y.Doc holds it, and as the document everybody reads, which doc-core repairs into its
// schema. What the schema doesn't know or doesn't allow in a place loses its suggestion there and would read as
// accepted text: a list item at the top, an unknown element, marked text in a code block.
import { blockSuggestion, readYBlock } from '@arxtic/doc-core';
import type { Node as PMNode } from '@tiptap/pm/model';
import * as Y from 'yjs';
import { schema } from './content.js';
import { encodedState } from './encoding.js';
import { markName, SUGGESTION_ATTRIBUTE } from './updates.js';

/** Whether a suggestion ID is the person's own. */
export type OwnSuggestion = (id: unknown) => boolean;

/** Text of one format, or a nested element. */
type Read = { text: string; marks: string } | { name: string; attributes: [string, unknown][]; content: Read[] };

/** The entries of a format or of an element's attributes that are set, in one order. */
const setEntries = (of: Record<string, unknown>) =>
  Object.entries(of)
    .filter(([, value]) => value !== null && value !== undefined)
    .sort((a, b) => (a[0] < b[0] ? -1 : 1));

const field = (value: unknown, key: string): unknown => (typeof value === 'object' && value !== null ? (value as Record<string, unknown>)[key] : undefined);

/** Adds text to what an element holds; text on both sides of what was left out reads as one run again. */
function addText(content: Read[], text: string, marks: string): void {
  const last = content.at(-1);
  if (last && 'text' in last && last.marks === marks) last.text += text;
  else content.push({ text, marks });
}

/**
 * An element as it reads with the person's suggestions rejected: what they added is gone (null for an element added as
 * a whole), what they marked for removal stays unmarked. Structure is kept as it is: an empty list item they typed in
 * is an empty list item.
 */
function withoutOwn(element: Y.XmlElement, isOwn: OwnSuggestion): Read | null {
  const attributes = setEntries(element.getAttributes() as Record<string, unknown>);
  const suggestion = attributes.findIndex(([key, value]) => key === SUGGESTION_ATTRIBUTE && isOwn(field(value, 'id')));
  if (suggestion >= 0) {
    if (field(attributes[suggestion]![1], 'op') === 'insert') return null;
    attributes.splice(suggestion, 1);
  }
  const content: Read[] = [];
  for (const child of element.toArray()) {
    if (child instanceof Y.XmlElement) {
      const read = withoutOwn(child, isOwn);
      if (read) content.push(read);
    } else if (child instanceof Y.XmlText) {
      for (const run of child.toDelta() as { insert: unknown; attributes?: Record<string, unknown> }[]) {
        const format = setEntries(run.attributes ?? {});
        const own = (mark: string) => ([key, value]: [string, unknown]) => markName(key) === mark && isOwn(field(value, 'suggestionId'));
        if (format.some(own('suggestionInsert'))) continue;
        const ownDelete = own('suggestionDelete');
        const marks = JSON.stringify(format.filter((mark) => !ownDelete(mark)));
        addText(content, typeof run.insert === 'string' ? run.insert : JSON.stringify(run.insert), marks);
      }
    } else content.push({ text: JSON.stringify(child), marks: '' });
  }
  return { name: element.nodeName, attributes, content };
}

/** The same for a block of the document as everybody reads it. */
function blockWithoutOwn(node: PMNode, isOwn: OwnSuggestion): Read | null {
  const suggestion = blockSuggestion(node.attrs);
  const own = suggestion && isOwn(suggestion.id);
  if (own && suggestion.op === 'insert') return null;
  const content: Read[] = [];
  node.forEach((child) => {
    if (child.isText) {
      const own = child.marks.filter((mark) => isOwn(mark.attrs['suggestionId'])).map((mark) => mark.type.name);
      if (own.includes('suggestionInsert')) return;
      const marks = child.marks.filter((mark) => !(own.includes(mark.type.name) && mark.type.name === 'suggestionDelete'));
      addText(content, child.text ?? '', JSON.stringify(marks));
    } else {
      const read = blockWithoutOwn(child, isOwn);
      if (read) content.push(read);
    }
  });
  return { name: node.type.name, attributes: Object.entries(own ? { ...node.attrs, suggestion: null } : node.attrs), content };
}

/** Checks the updates of a document's connections that can only suggest. */
export class SuggestOnly {
  private readonly copy = new Y.Doc();
  private readonly fragment = this.copy.getXmlFragment('default');
  /** Each person's reading of the blocks (JSON; `null` for one they added), until a block changes. */
  private readonly readings = new Map<string, WeakMap<object, string>>();
  /** The last update changed something outside the document's content. */
  private elsewhere = false;

  constructor(document: Y.Doc) {
    Y.applyUpdate(this.copy, encodedState(document));
    // What the document holds back for a missing dependency isn't in it yet.
    this.copy.store.pendingStructs = null;
    this.copy.store.pendingDs = null;
    this.copy.on('afterTransaction', (transaction: Y.Transaction) => {
      for (const changed of transaction.changed.keys()) {
        let type = changed as Y.AbstractType<unknown>;
        while (type._item) {
          for (const known of this.readings.values()) known.delete(type);
          type = type._item.parent as Y.AbstractType<unknown>;
        }
        if (type !== this.fragment) this.elsewhere = true;
      }
    });
  }

  /** The document took an update (anyone's). */
  follow(update: Uint8Array): void {
    Y.applyUpdate(this.copy, update);
  }

  /**
   * Whether an update of `userId`'s, not applied to the document yet, changes only their own suggestions. After a
   * false, the copy holds what the document doesn't: it is of no more use.
   */
  allows(update: Uint8Array, userId: string, isOwn: OwnSuggestion): boolean {
    const before = this.read(userId, isOwn);
    this.elsewhere = false;
    Y.applyUpdate(this.copy, update);
    if (this.elsewhere || this.copy.store.pendingStructs || this.copy.store.pendingDs) return false;
    const after = this.read(userId, isOwn);
    return before.length === after.length && before.every((block, i) => block === after[i]);
  }

  private read(userId: string, isOwn: OwnSuggestion): string[] {
    let known = this.readings.get(userId);
    if (!known) this.readings.set(userId, (known = new WeakMap()));
    return this.blocks(this.fragment, known, isOwn);
  }

  /** The blocks of the document or of a live section, without those the person added. */
  private blocks(parent: Y.XmlFragment, known: WeakMap<object, string>, isOwn: OwnSuggestion): string[] {
    const blocks: string[] = [];
    for (const child of parent.toArray()) {
      let block = known.get(child);
      if (block === undefined) {
        if (!(child instanceof Y.XmlElement)) block = JSON.stringify(child);
        else if (child.nodeName === 'liveSection') block = this.section(child, known, isOwn);
        else {
          const stored = withoutOwn(child, isOwn);
          const read = readYBlock(child, schema).flatMap((node) => blockWithoutOwn(node, isOwn) ?? []);
          block = stored || read.length ? JSON.stringify([stored, read]) : 'null';
        }
        known.set(child, block);
      }
      if (block !== 'null') blocks.push(block);
    }
    return blocks;
  }

  /** A live section. Nobody suggests a new one, and runs find theirs by its ID, so it never counts as added. */
  private section(element: Y.XmlElement, known: WeakMap<object, string>, isOwn: OwnSuggestion): string {
    const attributes = setEntries(element.getAttributes() as Record<string, unknown>).filter(
      ([key, value]) => !(key === SUGGESTION_ATTRIBUTE && isOwn(field(value, 'id')) && field(value, 'op') === 'delete'),
    );
    return `[${[JSON.stringify(attributes), ...this.blocks(element, known, isOwn)].join()}]`;
  }

  destroy(): void {
    this.copy.destroy();
  }
}
