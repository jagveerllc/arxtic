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
// accepted text: a list item at the top, an unknown element, marked text in a code block. What their update leaves
// must also fit the schema as it is written, which all that the web app writes does.
//
// The service looks at an update's own items first: they are of the kinds an editor writes (`plain` in updates.ts),
// under a client ID that is nobody else's.
import { INLINE_SUGGESTION_TYPES, blockSuggestion, fitsYBlock, mergeWhiteboards, readYBlock } from '@arxtic/doc-core';
import type { Node as PMNode } from '@tiptap/pm/model';
import * as Y from 'yjs';
import { schema } from './content.js';
import { encodedState } from './encoding.js';
import { markName, SUGGESTION_ATTRIBUTE } from './updates.js';

/** Where the web app's editor (y-tiptap) records what its structural changes moved, for carets to stay on their text. */
const MOVES = '__tiptap_position_migrations:root:default';

/** How often one of these records may name the same character, how often all of them together, and how many they name. */
const MAX_NAMED = 8;
const MAX_NAMED_BY_ALL = 5000;
const MAX_NAMES = 2_000_000;

/** Whether a suggestion ID is the person's own. */
export type OwnSuggestion = (id: unknown) => boolean;

/** Text of one format, or a nested element. */
type Read = { text: string; marks: string } | { name: string; attributes: [string, unknown][]; content: Read[] };

/** The entries of a format or of an element's attributes that are set, in one order. */
const setEntries = (of: Record<string, unknown>) =>
  Object.entries(of)
    .filter(([, value]) => value !== null && value !== undefined)
    .sort((a, b) => (a[0] < b[0] ? -1 : 1));

/** Whether a value is an object of these keys at most. */
const hasOnly = (value: unknown, keys: string[]): boolean => typeof value === 'object' && value !== null && Object.keys(value).every((key) => keys.includes(key));

const field = (value: unknown, key: string): unknown => (typeof value === 'object' && value !== null ? (value as Record<string, unknown>)[key] : undefined);

const isCount = (value: unknown): value is number => Number.isSafeInteger(value) && (value as number) >= 0;

/** Sorts where stretches of characters start and end, each on its own. */
function sorted(stretches: { starts: number[]; ends: number[] }): { starts: number[]; ends: number[] } {
  stretches.starts.sort((a, b) => a - b);
  stretches.ends.sort((a, b) => a - b);
  return stretches;
}

/** Whether no character is in more than `limit` of the stretches, or none of those that are `within` others. */
function atMost(limit: number, { starts, ends }: { starts: number[]; ends: number[] }, within = { starts, ends }): boolean {
  let [ended, begunWithin, endedWithin] = [0, 0, 0];
  // The most are where one starts.
  return starts.every((at, i) => {
    while (ends[ended]! <= at) ended++;
    while (within.starts[begunWithin]! <= at) begunWithin++;
    while (within.ends[endedWithin]! <= at) endedWithin++;
    return begunWithin === endedWithin || i + 1 - ended <= limit;
  });
}

/** Adds text to what an element holds; text on both sides of what was left out reads as one run again. */
function addText(content: Read[], text: string, marks: string): void {
  const last = content.at(-1);
  if (last && 'text' in last && last.marks === marks) last.text += text;
  else content.push({ text, marks });
}

/**
 * An element as it reads with the person's suggestions rejected: what they added is gone (null for an element added as
 * a whole), what they marked for removal stays unmarked. Structure is kept as it is: an empty list item they typed in
 * is an empty list item. Only a whole block and an inline atom are suggested by attribute: `nested` for the rest.
 */
function withoutOwn(element: Y.XmlElement, isOwn: OwnSuggestion, nested = false): Read | null {
  const attributes = setEntries(element.getAttributes() as Record<string, unknown>);
  const marked = !nested || (INLINE_SUGGESTION_TYPES as readonly string[]).includes(element.nodeName);
  const suggestion = marked ? attributes.findIndex(([key, value]) => key === SUGGESTION_ATTRIBUTE && isOwn(field(value, 'id'))) : -1;
  if (suggestion >= 0) {
    if (field(attributes[suggestion]![1], 'op') === 'insert') return null;
    attributes.splice(suggestion, 1);
  }
  const content: Read[] = [];
  for (const child of element.toArray()) {
    if (child instanceof Y.XmlElement) {
      const read = withoutOwn(child, isOwn, true);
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
  // Nobody suggests a new live section (SuggestOnly.section).
  if (own && suggestion.op === 'insert' && node.type.name !== 'liveSection') return null;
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

/** The characters that the records of MOVES name: where each stretch starts and ends, sorted, by client and boundary. */
class Named {
  private readonly stretches = new Map<string, { starts: number[]; ends: number[] }>();
  private characters = 0;

  /**
   * Counts more records, all of an update at once: the work is what the update brings and one pass over what is known.
   * Whether they stay few enough with these. To place a caret, an editor compares all that name its character with
   * each other, and an undo goes through every character they name. A structural change names one once or twice, an
   * undo those that earlier changes moved.
   */
  add(records: unknown[]): boolean {
    const fresh = new Map<string, { starts: number[]; ends: number[] }>();
    let sparing = true;
    for (const record of records) {
      const own = new Map<string, { starts: number[]; ends: number[] }>();
      const transfers = field(record, 'transfers');
      for (const transfer of Array.isArray(transfers) ? (transfers as unknown[]) : []) {
        const source = field(transfer, 'source');
        const [start, length] = [field(source, 'clock'), field(source, 'length')];
        if (!isCount(start) || !isCount(length)) continue;
        this.characters += length;
        const kind = `${String(field(source, 'client'))} ${String(field(source, 'boundary'))}`;
        for (const of of [own, fresh]) {
          let stretches = of.get(kind);
          if (!stretches) of.set(kind, (stretches = { starts: [], ends: [] }));
          stretches.starts.push(start);
          stretches.ends.push(start + length);
        }
      }
      for (const stretches of own.values()) sparing &&= atMost(MAX_NAMED, sorted(stretches));
    }
    for (const [kind, added] of fresh) {
      const known = this.stretches.get(kind);
      const all = sorted(known ? { starts: known.starts.concat(added.starts), ends: known.ends.concat(added.ends) } : { starts: [...added.starts], ends: [...added.ends] });
      this.stretches.set(kind, all);
      sparing &&= atMost(MAX_NAMED_BY_ALL, all, sorted(added));
    }
    return sparing && this.characters <= MAX_NAMES;
  }
}

/** Checks the updates of a document's connections that can only suggest. */
export class SuggestOnly {
  private readonly copy = new Y.Doc();
  private readonly fragment = this.copy.getXmlFragment('default');
  /** Each person's reading of the blocks (JSON; `null` for one they added), until a block changes. */
  private readonly readings = new Map<string, WeakMap<object, string>>();
  /** What a block is read as, and whether it fits where it stands as it is written, until it changes. */
  private readonly nodes = new WeakMap<object, readonly PMNode[]>();
  private readonly fitting = new WeakMap<object, boolean>();
  private readonly moves = this.copy.getMap(MOVES);
  /** What the records in `moves` name, once somebody who can only suggest adds one; null again when it has to be read anew. */
  private named: Named | null = null;
  /** An update is being tried, and changed something no suggestion does. */
  private trying = false;
  private elsewhere = false;

  constructor(document: Y.Doc) {
    Y.applyUpdate(this.copy, encodedState(document));
    // What the document holds back for a missing dependency isn't in it yet.
    this.copy.store.pendingStructs = null;
    this.copy.store.pendingDs = null;
    this.copy.on('afterTransaction', (transaction: Y.Transaction) => {
      for (const [changed, keys] of transaction.changed) {
        let type = changed as Y.AbstractType<unknown>;
        while (type._item) {
          for (const known of this.readings.values()) known.delete(type);
          this.nodes.delete(type);
          this.fitting.delete(type);
          type = type._item.parent as Y.AbstractType<unknown>;
        }
        if (!this.trying) {
          if (type === (this.moves as unknown)) this.followMoves(keys);
          continue;
        }
        if (type === (this.moves as unknown)) this.elsewhere ||= !this.addsMoves(keys);
        // Only elements have attributes.
        else if (type !== this.fragment || (!(changed instanceof Y.XmlElement) && [...keys].some((key) => key !== null))) this.elsewhere = true;
      }
      // As the service does after each update (service.ts).
      if (this.trying && mergeWhiteboards(transaction, null)) this.elsewhere = true;
    });
  }

  /** The document took an update (anyone's). */
  follow(update: Uint8Array): void {
    Y.applyUpdate(this.copy, update);
  }

  /**
   * Whether an update of `userId`'s, not applied to the document yet, changes only their own suggestions. After a
   * false or an error, the copy holds what the document doesn't: it is of no more use.
   */
  allows(update: Uint8Array, userId: string, isOwn: OwnSuggestion): boolean {
    const before = this.read(userId, isOwn);
    const unfit = this.unfit();
    this.trying = true;
    Y.applyUpdate(this.copy, update);
    this.trying = false;
    if (this.elsewhere || this.copy.store.pendingStructs || this.copy.store.pendingDs) return false;
    const after = this.read(userId, isOwn);
    if (before.length !== after.length || !before.every((block, i) => block === after[i])) return false;
    // Two changes made at once can leave a block that doesn't fit: that one isn't this person's.
    return [...this.unfit()].every((block) => unfit.has(block));
  }

  /** The blocks that don't fit the schema as they are written. */
  private unfit(parent: Y.XmlFragment = this.fragment, type = schema.topNodeType, found = new Set<Y.XmlElement>()): Set<Y.XmlElement> {
    for (const child of parent.toArray()) {
      if (!(child instanceof Y.XmlElement)) continue;
      if (child.nodeName === 'liveSection' && parent === this.fragment) {
        this.unfit(child, schema.nodes['liveSection'], found);
        continue;
      }
      let fits = this.fitting.get(child);
      if (fits === undefined) this.fitting.set(child, (fits = fitsYBlock(child, type, this.nodesOf(child))));
      if (!fits) found.add(child);
    }
    return found;
  }

  private nodesOf(block: Y.XmlElement): readonly PMNode[] {
    let nodes = this.nodes.get(block);
    if (!nodes) this.nodes.set(block, (nodes = readYBlock(block, schema)));
    return nodes;
  }

  /** Whether changed entries of MOVES are all new records, and all of them together stay few enough. */
  private addsMoves(keys: Set<string | null>): boolean {
    if (![...keys].every((key) => this.recordsMoves(key))) return false;
    if (!this.named) {
      this.named = new Named();
      this.named.add([...this.moves.entries()].flatMap(([key, record]) => (keys.has(key) ? [] : [record])));
    }
    return this.named.add([...keys].map((key) => this.moves.get(key!)));
  }

  /** The document took changed entries of MOVES (anyone's). */
  private followMoves(keys: Set<string | null>): void {
    const added = [...keys].every((key) => {
      const item = key === null ? undefined : this.moves._map.get(key);
      return item && !item.deleted && !item.left;
    });
    if (added) this.named?.add([...keys].map((key) => this.moves.get(key!)));
    else this.named = null;
  }

  /**
   * Whether a new entry of MOVES is a record as y-tiptap writes it, about what the document holds. Every editor reads
   * them all, and trusts what they say.
   */
  private recordsMoves(key: string | null): boolean {
    const item = key === null ? undefined : this.moves._map.get(key);
    // They are only ever added, each under the ID of its own item.
    if (!item || item.deleted || item.left || item.length !== 1 || key !== `${item.id.client}:${item.id.clock}`) return false;
    const record: unknown = item.content.getContent()[0];
    if (!hasOnly(record, ['version', 'client', 'clock', 'seen', 'transfers'])) return false;
    const { store } = this.copy;
    const holds = (id: unknown, length = 1): boolean => {
      const [client, clock] = [field(id, 'client'), field(id, 'clock')];
      return isCount(client) && isCount(clock) && clock + length <= Y.getState(store, client);
    };
    const end = (of: unknown) => [undefined, 'start', 'end'].includes(field(of, 'boundary') as string | undefined);
    const [seen, transfers] = [field(record, 'seen'), field(record, 'transfers')];
    if (field(record, 'version') !== 1 || field(record, 'client') !== item.id.client || field(record, 'clock') !== item.id.clock) return false;
    // What its writer had of each client's changes.
    if (!Array.isArray(seen) || new Set(seen.map((entry) => field(entry, '0'))).size !== seen.length) return false;
    const had = (entry: unknown) => {
      const [client, clock] = [field(entry, '0'), field(entry, '1')];
      return Array.isArray(entry) && entry.length === 2 && isCount(client) && isCount(clock) && clock <= Y.getState(store, client);
    };
    if (!seen.every(had)) return false;
    if (!Array.isArray(transfers)) return false;
    for (const transfer of transfers as unknown[]) {
      const [source, target] = [field(transfer, 'source'), field(transfer, 'target')];
      const length = field(source, 'length');
      if (!isCount(length) || !length || !holds(source, length) || !end(source)) return false;
      if (!hasOnly(transfer, ['source', 'target']) || !hasOnly(source, ['client', 'clock', 'length', 'boundary'])) return false;
      if (target === null) continue;
      const [type, root, assoc] = [field(target, 'type'), field(target, 'tname'), field(target, 'assoc')];
      if (!holds(target, length) || !end(target) || !(type === null || holds(type))) return false;
      if (!(root === undefined || root === 'default') || !(assoc === undefined || Number.isSafeInteger(assoc))) return false;
      if (!hasOnly(target, ['client', 'clock', 'type', 'tname', 'assoc', 'boundary'])) return false;
    }
    return true;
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
          const read = this.nodesOf(child).flatMap((node) => blockWithoutOwn(node, isOwn) ?? []);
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
