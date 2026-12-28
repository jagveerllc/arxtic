// What a client's update would add to a document, read before it is applied (C7 "Document size caps"). Yjs only
// reports an update after applying it, and some can't be applied safely: a nest thousands of levels deep overflows
// Yjs's stack when it is later deleted (its delete and garbage collection recurse), and every struct costs heap,
// about 200 bytes for text Yjs can't merge. So each client update is decoded first (Y.decodeUpdate, about as costly
// as applying it): how many structs, elements and blocks it brings, and how deep its types nest, found by walking
// parent chains iteratively through the update and the document's store. The same pass finds the suggestion and
// comment marks it sets, for the mark policy (marks.ts, C20.3).
import * as Y from 'yjs';
import { MAX_DEPTH } from '@arxtic/doc-core';
import { isJson, malformedText } from './storage-text.js';

/** Types nest at most this deep (the top level is 1), as doc-core reads them. */
export const MAX_DOCUMENT_DEPTH = MAX_DEPTH;

const ITEMS = new Set(['listItem', 'taskItem', 'tableRow']);

/** Marks the mark policy guards, by the name doc-core reads (C20.3). */
export const GUARDED_MARKS: ReadonlySet<string> = new Set(['suggestionInsert', 'suggestionDelete', 'comment']);
/** The block and inline-atom attribute that carries a suggestion (C2). */
export const SUGGESTION_ATTRIBUTE = 'suggestion';

/** y-prosemirror names a mark that may overlap itself `<name>--<hash>`; doc-core reads it as `<name>`. */
export const markName = (key: string): string => /^(.*)--[a-zA-Z0-9+/=]{8}$/.exec(key)?.[1] ?? key;

/**
 * A suggestion or comment mark (or `suggestion` attribute) an update sets to something other than null: the
 * formatting item or the attribute item, and the ID it carries (null when there is none, or it isn't a string).
 */
export interface GuardedSet {
  /** The item that sets it. */
  item: Y.ID;
  kind: 'format' | 'attribute';
  /** `suggestionInsert`, `suggestionDelete`, `comment`, or `suggestion` for the attribute. */
  mark: string;
  id: string | null;
  /** The `id` of the patchable block it is in (a direct child of the document or of a live section), or null. */
  block(): string | null;
}

export interface UpdateShape {
  /** Structs it brings (items and garbage-collected ranges): an upper bound, some may be in the document already. */
  structs: number;
  /** New XML elements. */
  elements: number;
  /** New blocks, counted as for the caps: top level, live sections' children, list items and table rows. */
  blocks: number;
  /** The deepest type it creates (1 is the top level); stops counting just past MAX_DOCUMENT_DEPTH. */
  depth: number;
  /** The suggestion and comment marks it sets (C20.3); empty for ordinary typing. */
  guarded: GuardedSet[];
  /** Text or a value that PostgreSQL would refuse, failing every store of the document, or a `__proto__` key. */
  malformedText: boolean;
  /** The update itself writes only what an editor does: text and its formats, elements, and attributes that are JSON. */
  plain: boolean;
  /** The Yjs client IDs the update itself writes under. */
  clients: Set<number>;
}

/** A type's place: its depth (0 for a root type) and its element name. */
interface TypeInfo {
  depth: number;
  name: string | null;
}

const ROOT: TypeInfo = { depth: 0, name: null };

type Struct = Y.Item | Y.GC;

interface WithItem {
  _item: Y.Item | null;
}

const nameOf = (type: unknown): string | null => (type instanceof Y.XmlElement ? type.nodeName : null);

/** A document type's depth and name, walking up its parents (just past the cap at most). */
function storeInfo(type: Y.AbstractType<unknown>): TypeInfo {
  let depth = 0;
  let t: unknown = type;
  while (depth <= MAX_DOCUMENT_DEPTH) {
    const item = (t as WithItem)._item;
    if (!item) break;
    depth++;
    t = item.parent;
  }
  return { depth, name: nameOf(type) };
}

/** The number of structs a document holds (the cap counts them; Yjs merges neighbours where it can). */
export function countStructs(doc: Y.Doc): number {
  let n = 0;
  for (const structs of doc.store.clients.values()) n += structs.length;
  return n;
}

/**
 * What `update` would add to `doc`, or null when it can't be decoded. Updates the
 * document holds back for a missing dependency are counted in: they may apply together with this one.
 */
export function inspectUpdate(doc: Y.Doc, update: Uint8Array): UpdateShape | null {
  const structs: Struct[] = [];
  /** How many of them the update itself brings; those held back come after them. */
  let sent: number;
  // What the document holds already (a client can send something twice, as a reply to a SyncStep1 the server sent
  // before the update arrived) adds nothing: it isn't counted, nor checked again. Its children still find it, in the
  // document's store.
  const held = (s: Struct) => s.id.clock + s.length <= Y.getState(doc.store, s.id.client);
  try {
    for (const s of Y.decodeUpdate(update).structs) if (!(s instanceof Y.Skip) && !held(s)) structs.push(s);
    sent = structs.length;
    const pending = doc.store.pendingStructs;
    if (pending) for (const s of Y.decodeUpdateV2(pending.update).structs) if (!(s instanceof Y.Skip)) structs.push(s);
  } catch {
    return null;
  }

  const byClient = new Map<number, Struct[]>();
  for (const s of structs) {
    let list = byClient.get(s.id.client);
    if (!list) byClient.set(s.id.client, (list = []));
    list.push(s);
  }
  for (const list of byClient.values()) list.sort((a, b) => a.id.clock - b.id.clock);

  const inUpdate = (id: Y.ID): Y.Item | undefined => {
    const list = byClient.get(id.client);
    if (!list) return undefined;
    let lo = 0;
    let hi = list.length - 1;
    while (lo <= hi) {
      const mid = (lo + hi) >> 1;
      const s = list[mid]!;
      if (id.clock < s.id.clock) hi = mid - 1;
      else if (id.clock >= s.id.clock + s.length) lo = mid + 1;
      else return s instanceof Y.Item ? s : undefined;
    }
    return undefined;
  };
  const inStore = (id: Y.ID): Y.Item | undefined => {
    if (id.clock >= Y.getState(doc.store, id.client)) return undefined;
    try {
      const s = Y.getItem(doc.store, id);
      return s instanceof Y.Item ? s : undefined;
    } catch {
      return undefined;
    }
  };

  // The parent type of each item: from its explicit parent (a root key, or the item holding the parent type), or
  // shared with its left or right neighbour. Memoized, and resolved with an explicit chain: a paste of 100,000
  // paragraphs is a chain of 100,000 neighbours, and a crafted nest a chain of parents.
  const parents = new Map<Y.Item, TypeInfo | null>();
  type Step = { info: TypeInfo | null } | { parent: Y.Item } | { sibling: Y.Item };
  const step = (item: Y.Item): Step => {
    const parent = item.parent as unknown;
    if (typeof parent === 'string') return { info: ROOT };
    if (parent instanceof Y.ID) {
      const known = inStore(parent);
      if (known) return { info: known.content instanceof Y.ContentType ? storeInfo(known.content.type) : null };
      const fresh = inUpdate(parent);
      return fresh && fresh.content instanceof Y.ContentType ? { parent: fresh } : { info: null };
    }
    for (const id of [item.origin, item.rightOrigin]) {
      if (!id) continue;
      const known = inStore(id);
      if (known) return { info: known.parent instanceof Y.AbstractType ? storeInfo(known.parent) : null };
      const fresh = inUpdate(id);
      if (fresh) return { sibling: fresh };
    }
    return { info: null };
  };
  const parentOf = (start: Y.Item): TypeInfo | null => {
    const chain: { item: Y.Item; viaParent: boolean }[] = [];
    let at = start;
    let info: TypeInfo | null;
    for (;;) {
      const memo = parents.get(at);
      if (memo !== undefined) {
        info = memo;
        break;
      }
      // A chain longer than the update is a cycle: malformed, so Yjs can't place it either.
      if (chain.length > structs.length) {
        info = null;
        break;
      }
      const s = step(at);
      if ('info' in s) {
        info = s.info;
        parents.set(at, info);
        break;
      }
      chain.push({ item: at, viaParent: 'parent' in s });
      at = 'parent' in s ? s.parent : s.sibling;
    }
    for (let i = chain.length - 1; i >= 0; i--) {
      const link = chain[i]!;
      if (info && link.viaParent) {
        info = { depth: Math.min(info.depth + 1, MAX_DOCUMENT_DEPTH + 1), name: nameOf((at.content as Y.ContentType).type) };
      }
      parents.set(link.item, info);
      at = link.item;
    }
    return info;
  };

  // The attribute an item sets: an update names it only for the first value, a later one has it from its neighbour.
  const attributes = new Map<Y.Item, string | null>();
  const attributeOf = (start: Y.Item): string | null => {
    const chain: Y.Item[] = [];
    let at: Y.Item | undefined = start;
    let key: string | null = null;
    while (at && chain.length <= structs.length) {
      const memo = attributes.get(at);
      if (memo !== undefined) {
        key = memo;
        break;
      }
      chain.push(at);
      if (at.parent !== null) {
        key = at.parentSub;
        break;
      }
      const neighbours: Y.ID[] = [at.origin, at.rightOrigin].filter((id) => id !== null);
      const known = neighbours.map((id) => inStore(id) ?? inUpdate(id)).find((item) => item !== undefined);
      if (known && known.parent instanceof Y.AbstractType) {
        key = known.parentSub;
        break;
      }
      at = known;
    }
    for (const item of chain) attributes.set(item, key);
    return key;
  };

  const shape: UpdateShape = { structs: structs.length, elements: 0, blocks: 0, depth: 0, guarded: [], malformedText: false, plain: true, clients: new Set() };
  for (const s of structs.slice(0, sent)) {
    shape.clients.add(s.id.client);
    if (s instanceof Y.Item && !isPlain(s, attributeOf(s))) shape.plain = false;
  }
  for (const s of structs) {
    if (!(s instanceof Y.Item) || !(s.content instanceof Y.ContentType)) continue;
    const type = s.content.type;
    if (type instanceof Y.XmlElement) shape.elements++;
    // Unknown: what it builds on is missing, so Yjs holds it back; it is counted when that arrives.
    const parent = parentOf(s);
    if (!parent) continue;
    shape.depth = Math.max(shape.depth, parent.depth + 1);
    if (!(type instanceof Y.XmlElement)) continue;
    const topLevel = parent.depth === 0 || (parent.depth === 1 && parent.name === 'liveSection');
    if ((topLevel && type.nodeName !== 'liveSection') || ITEMS.has(type.nodeName)) shape.blocks++;
  }

  // The guarded marks it sets. Typing creates no formatting items where formatting doesn't change, so ordinary
  // typing, inside a comment or a suggestion too, finds none here.
  let blocks: BlockFinder | null = null;
  for (const s of structs) {
    if (!(s instanceof Y.Item)) continue;
    if (!shape.malformedText && holdsMalformedText(s)) shape.malformedText = true;
    let set: Omit<GuardedSet, 'block'> | null = null;
    if (s.content instanceof Y.ContentFormat) {
      const mark = markName(s.content.key);
      const value: unknown = s.content.value;
      if (GUARDED_MARKS.has(mark) && value !== null && value !== undefined) {
        set = { item: s.id, kind: 'format', mark, id: idIn(value, mark === 'comment' ? 'threadId' : 'suggestionId') };
      }
    } else if (s.parentSub === SUGGESTION_ATTRIBUTE) {
      const values = s.content.getContent();
      const value: unknown = values[values.length - 1];
      if (value !== null && value !== undefined) set = { item: s.id, kind: 'attribute', mark: SUGGESTION_ATTRIBUTE, id: idIn(value, 'id') };
    }
    if (!set) continue;
    const item = s;
    blocks ??= blockFinder(structs, inUpdate, inStore);
    const finder = blocks;
    shape.guarded.push({ ...set, block: () => finder(item) });
  }
  return shape;
}

/** Check an item's text, key and nested values before the update can change the shared document. */
function holdsMalformedText(item: Y.Item): boolean {
  const c = item.content;
  if (item.parentSub === '__proto__' || (c instanceof Y.ContentFormat && c.key === '__proto__')) return true;
  if (item.parentSub !== null && malformedText(item.parentSub)) return true;
  if (c instanceof Y.ContentString) return malformedText(c.str);
  if (c instanceof Y.ContentFormat) return malformedText(c.key) || malformedText(c.value);
  if (c instanceof Y.ContentAny || c instanceof Y.ContentJSON || c instanceof Y.ContentEmbed) return malformedText(c.getContent());
  return false;
}

/** Whether an item, in the content or as the value of an attribute, is one that an editor writes. Yjs can hold more. */
function isPlain(item: Y.Item, attribute: string | null): boolean {
  const c = item.content;
  if (c instanceof Y.ContentDeleted) return true;
  if (attribute !== null) return c instanceof Y.ContentAny && item.length === 1 && isJson(c.getContent());
  if (c instanceof Y.ContentType) return c.type.constructor === Y.XmlElement || c.type.constructor === Y.XmlText;
  return c instanceof Y.ContentString || (c instanceof Y.ContentFormat && isJson(c.value));
}

const idIn = (value: unknown, key: string): string | null => {
  const id = typeof value === 'object' && value !== null ? (value as Record<string, unknown>)[key] : null;
  return typeof id === 'string' ? id : null;
};

type BlockFinder = (item: Y.Item) => string | null;

/** A type an item belongs to: one already in the document, or one the update creates (its item). */
type TypeRef = { store: Y.AbstractType<unknown> } | { fresh: Y.Item };

/**
 * Finds the patchable block an item of the update is in, and its `id` attribute: walking up through the update and
 * the document, without recursion. A block the update creates has the `id` the update gives it.
 */
function blockFinder(
  structs: Struct[],
  inUpdate: (id: Y.ID) => Y.Item | undefined,
  inStore: (id: Y.ID) => Y.Item | undefined,
): BlockFinder {
  // The `id` attributes the update sets on the elements it creates.
  const freshIds = new Map<string, unknown>();
  for (const s of structs) {
    if (s instanceof Y.Item && s.parentSub === 'id' && s.parent instanceof Y.ID) {
      const values = s.content.getContent();
      freshIds.set(`${s.parent.client}:${s.parent.clock}`, values[values.length - 1]);
    }
  }
  const limit = structs.length + MAX_DOCUMENT_DEPTH + 2;
  const ofStore = (type: unknown): TypeRef | 'root' | null =>
    type instanceof Y.AbstractType ? (type._item ? { store: type } : 'root') : null;
  // The type an item is in: its explicit parent, or its left or right neighbour's.
  const parentOf = (start: Y.Item): TypeRef | 'root' | null => {
    let at = start;
    for (let n = 0; n < limit; n++) {
      const parent = at.parent as unknown;
      if (typeof parent === 'string') return 'root';
      if (parent instanceof Y.ID) {
        const known = inStore(parent);
        if (known) return known.content instanceof Y.ContentType ? ofStore(known.content.type) : null;
        const fresh = inUpdate(parent);
        return fresh && fresh.content instanceof Y.ContentType ? { fresh } : null;
      }
      let next: Y.Item | undefined;
      for (const id of [at.origin, at.rightOrigin]) {
        if (!id) continue;
        const known = inStore(id);
        if (known) return ofStore(known.parent);
        next = inUpdate(id);
        if (next) break;
      }
      if (!next) return null;
      at = next;
    }
    return null;
  };
  const up = (ref: TypeRef): TypeRef | 'root' | null => ('store' in ref ? ofStore(ref.store._item!.parent) : parentOf(ref.fresh));
  const nameOfRef = (ref: TypeRef): string | null =>
    nameOf('store' in ref ? ref.store : (ref.fresh.content as Y.ContentType).type);
  const idOf = (ref: TypeRef): string | null => {
    const value: unknown =
      'store' in ref
        ? ref.store instanceof Y.XmlElement
          ? ref.store.getAttribute('id')
          : null
        : freshIds.get(`${ref.fresh.id.client}:${ref.fresh.id.clock}`);
    return typeof value === 'string' ? value : null;
  };
  return (item) => {
    // From the item's type up to the top level: [its type, ..., the top-level element].
    const chain: TypeRef[] = [];
    let ref = parentOf(item);
    while (ref !== 'root') {
      if (!ref || chain.length > MAX_DOCUMENT_DEPTH) return null;
      chain.push(ref);
      ref = up(ref);
    }
    const top = chain[chain.length - 1];
    if (!top) return null;
    const block = nameOfRef(top) === 'liveSection' ? chain[chain.length - 2] : top;
    return block ? idOf(block) : null;
  };
}
