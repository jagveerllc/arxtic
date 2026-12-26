// The client-update mark policy (CONTRACTS C20.3). Suggestion marks, comment marks and `suggestion` attributes carry
// IDs that mean something to the API (whose suggestion this is, which thread), so a client may write one only when
// collab sanctioned that ID. `document_applied_changes` is the registry: a Patch collab applied, a PersonSuggestion
// registered for a user, a CommentThread collab anchored. It is loaded with the document and added to with each
// change.
//
// - `suggestionInsert` or `suggestionDelete` formatting, or a `suggestion` attribute (blocks, mentions, line
//   breaks): allowed when the ID is a Patch that is still pending, or this connection's user's PersonSuggestion, or
//   another user's pending PersonSuggestion already present in the same patchable block (a re-insertion during
//   reconciliation, or an undo), as long as no other block has that block's ID once the update is applied. A Patch is
//   pending once applied in suggest mode until collab resolves all of it (accept, reject, supersede); after a reload,
//   while its marks are in the document. A PersonSuggestion is pending once registered until collab resolves all of
//   it; its author may still write it after that (the web app moves what they typed under it to their next
//   suggestion, and stripping it would make their typing a direct edit), nobody else may. That resolution is stored
//   (a `PersonSuggestionResolved` row, with the state that resolves it), so it holds after a reload.
// - `comment` formatting (`comment--<hash>`): allowed when the thread is a CommentThread.
// - Setting any of them to null, or removing one: always. Editing or deleting marked text is ordinary editing.
//
// The update is read before it is applied (updates.ts decodes it for the size caps anyway). What the policy
// disallows isn't refused: the update applies (a refused one would come back on every reconnect), and a repair right
// after it deletes exactly the disallowed formatting items and attributes, so the text and blocks stay, as plain
// content. A connection that needs more than MAX_REPAIRS_PER_MINUTE repairs is closed.
import * as Y from 'yjs';
import type { LocalTransactionOrigin } from '@hocuspocus/server';
import { isUuid } from './names.js';
import { GUARDED_MARKS, markName, SUGGESTION_ATTRIBUTE, type GuardedSet } from './updates.js';

/** Repairs one connection may need in a minute; one more closes it with 4429 `forged-marks`. */
export const MAX_REPAIRS_PER_MINUTE = 10;

export type RegisteredKind = 'Patch' | 'PersonSuggestion' | 'CommentThread';

/**
 * A `document_applied_changes` row the registry loads (C20.3), with a patch's mode. `PersonSuggestionResolved` marks
 * the person suggestion with that ID resolved.
 */
export interface RegisteredRow {
  id: string;
  kind: RegisteredKind | 'PersonSuggestionResolved';
  userId: string | null;
  mode: 'suggest' | 'direct' | null;
}

/** The IDs a document's clients may write (C20.3): loaded from `document_applied_changes`, and added to since. */
export class Registry {
  /** Patches, and whether each is still pending: only a pending one's ID may be written. */
  private readonly patches = new Map<string, boolean>();
  /** Person suggestions, with the user each belongs to. */
  private readonly persons = new Map<string, string>();
  /** Person suggestions collab resolved all of: only their author may write them now. */
  private readonly resolvedPersons = new Set<string>();
  private readonly threads = new Set<string>();

  /**
   * The registry of a document just loaded with `doc`'s content. A patch applied in suggest mode is pending while its
   * marks are in the document: once people accepted, rejected or deleted all of it, it isn't. A person suggestion
   * can't be told apart that way (a new one has no marks yet, and its author may write it once resolved), so collab
   * stores its resolution: it is pending unless that row is there.
   */
  static load(rows: RegisteredRow[], doc: Y.Doc): Registry {
    const registry = new Registry();
    let present: Set<string> | null = null;
    const resolved: string[] = [];
    for (const r of rows) {
      if (r.kind === 'PersonSuggestionResolved') resolved.push(r.id);
      else if (r.kind !== 'Patch') registry.add(r.kind, r.id, r.userId);
      else {
        present ??= suggestionIdsIn(doc);
        registry.add('Patch', r.id, null, r.mode !== 'direct' && present.has(r.id));
      }
    }
    for (const id of resolved) registry.resolve(id);
    return registry;
  }

  /** Registers an ID; a patch is pending unless `pending` says otherwise (a direct patch never is). */
  add(kind: RegisteredKind, id: string, userId?: string | null, pending = true): void {
    if (kind === 'Patch') this.patches.set(id, pending);
    else if (kind === 'CommentThread') this.threads.add(id);
    else if (userId) this.persons.set(id, userId);
  }

  /**
   * Collab resolved all of a suggestion (accepted, rejected or superseded it): a patch's ID may no longer be written,
   * a person's only by its author.
   */
  resolve(id: string): void {
    if (this.patches.has(id)) this.patches.set(id, false);
    if (this.persons.has(id)) this.resolvedPersons.add(id);
  }

  /** An accept or reject was taken back: the suggestion waits again. */
  reopen(id: string): void {
    if (this.patches.has(id)) this.patches.set(id, true);
    this.resolvedPersons.delete(id);
  }

  isPendingPatch(id: string): boolean {
    return this.patches.get(id) === true;
  }

  isThread(id: string): boolean {
    return this.threads.has(id);
  }

  /** The user a person suggestion belongs to, if the ID is one. */
  personOf(id: string): string | undefined {
    return this.persons.get(id);
  }

  isResolvedPerson(id: string): boolean {
    return this.resolvedPersons.has(id);
  }

  isPerson(id: string): boolean {
    return this.persons.has(id);
  }
}

/** A mark or attribute an update set that the policy doesn't allow: what the repair removes. */
export interface Forged {
  item: Y.ID;
  kind: GuardedSet['kind'];
  mark: string;
  id: string | null;
  /**
   * Set when it is allowed as another person's suggestion already in this block (by the block's ID): then it is removed
   * only if, once the update is applied, another patchable block has the same ID, so a block that copies another's ID
   * can't borrow its suggestions. A block reconciliation re-creates (the old one deleted in the same update) keeps them.
   */
  unlessUniqueBlock?: string;
}

const SUGGESTION_MARKS = new Set(['suggestionInsert', 'suggestionDelete']);

/**
 * The marks of an update (`guarded`, from inspectUpdate) that `userId` may not write into `doc`, judged against the
 * registry and the document as it is before the update applies.
 */
export function forgedMarks(doc: Y.Doc, guarded: GuardedSet[], registry: Registry, userId: string | undefined): Forged[] {
  let present: Map<string, Set<string>> | null = null;
  const forged: Forged[] = [];
  for (const set of guarded) {
    const { id } = set;
    let allowed = false;
    let sameBlock: string | undefined;
    if (id !== null && isUuid(id)) {
      if (set.mark === 'comment') allowed = registry.isThread(id);
      else if (registry.isPendingPatch(id)) allowed = true;
      else {
        const owner = registry.personOf(id);
        if (owner !== undefined && owner === userId) allowed = true;
        else if (owner !== undefined && !registry.isResolvedPerson(id)) {
          // Another person's pending suggestion: only where it already is, in a block no other block shares an ID with.
          const block = set.block();
          present ??= suggestionsByBlock(doc);
          if (block !== null && present.get(block)?.has(id) === true) sameBlock = block;
        }
      }
    }
    if (sameBlock !== undefined) forged.push({ item: set.item, kind: set.kind, mark: set.mark, id, unlessUniqueBlock: sameBlock });
    else if (!allowed) forged.push({ item: set.item, kind: set.kind, mark: set.mark, id });
  }
  return forged;
}

/** The patchable blocks: the document's children, and a live section's instead of the section itself. */
function patchableBlocks(doc: Y.Doc): Y.XmlElement[] {
  const patchable: Y.XmlElement[] = [];
  for (const top of doc.getXmlFragment('default').toArray()) {
    if (!(top instanceof Y.XmlElement)) continue;
    if (top.nodeName !== 'liveSection') patchable.push(top);
    else for (const child of top.toArray()) if (child instanceof Y.XmlElement) patchable.push(child);
  }
  return patchable;
}

/** Adds the suggestion IDs a block holds, in marks and attributes, to `ids`. Walks without recursion. */
function addSuggestionIds(block: Y.XmlElement, ids: Set<string>): void {
  const stack: (Y.XmlElement | Y.XmlText)[] = [block];
  while (stack.length) {
    const node = stack.pop()!;
    if (node instanceof Y.XmlText) {
      for (const d of node.toDelta() as { attributes?: Record<string, unknown> }[]) {
        for (const [key, value] of Object.entries(d.attributes ?? {})) {
          const id = SUGGESTION_MARKS.has(markName(key)) && value && typeof value === 'object' ? (value as Record<string, unknown>)['suggestionId'] : null;
          if (typeof id === 'string') ids.add(id);
        }
      }
      continue;
    }
    const attribute: unknown = node.getAttribute(SUGGESTION_ATTRIBUTE);
    const id = attribute && typeof attribute === 'object' ? (attribute as Record<string, unknown>)['id'] : null;
    if (typeof id === 'string') ids.add(id);
    for (const child of node.toArray()) if (child instanceof Y.XmlElement || child instanceof Y.XmlText) stack.push(child);
  }
}

/** The suggestion IDs each patchable block holds (by its `id`), in marks and attributes. */
function suggestionsByBlock(doc: Y.Doc): Map<string, Set<string>> {
  const out = new Map<string, Set<string>>();
  for (const block of patchableBlocks(doc)) {
    const blockId: unknown = block.getAttribute('id');
    if (typeof blockId !== 'string') continue;
    const ids = out.get(blockId) ?? new Set<string>();
    out.set(blockId, ids);
    addSuggestionIds(block, ids);
  }
  return out;
}

/** Every suggestion ID the document holds, in marks and attributes. */
export function suggestionIdsIn(doc: Y.Doc): Set<string> {
  const ids = new Set<string>();
  for (const block of patchableBlocks(doc)) addSuggestionIds(block, ids);
  return ids;
}

/** The block IDs more than one patchable block has (clients duplicated them; collab's next change repairs them). */
function duplicateBlockIds(doc: Y.Doc): Set<string> {
  const seen = new Set<string>();
  const twice = new Set<string>();
  for (const block of patchableBlocks(doc)) {
    const id: unknown = block.getAttribute('id');
    if (typeof id !== 'string') continue;
    if (seen.has(id)) twice.add(id);
    seen.add(id);
  }
  return twice;
}

/** The repair's origin: collab's own change, stored like any other. */
const REPAIR_ORIGIN = { source: 'local', context: { repair: true } } satisfies LocalTransactionOrigin;

/**
 * Removes what `forged` set, now that its update is applied, in one transaction: a formatting item is deleted (the
 * text it formatted keeps whatever formatting it had before), an attribute is removed when it is still the current
 * value. Anything since overwritten or deleted is left alone, and so is a same-block allowance whose block ID is still
 * unique. Returns how many it removed.
 */
export function repairForged(doc: Y.Doc, forged: Forged[]): number {
  let removed = 0;
  let duplicated: Set<string> | null = null;
  doc.transact((tr) => {
    for (const f of forged) {
      if (f.unlessUniqueBlock !== undefined) {
        duplicated ??= duplicateBlockIds(doc);
        if (!duplicated.has(f.unlessUniqueBlock)) continue;
      }
      let struct: Y.AbstractStruct;
      try {
        struct = Y.getItem(doc.store, f.item);
      } catch {
        continue; // never applied (it waits for a missing dependency): checked again when it can apply
      }
      if (!(struct instanceof Y.Item) || struct.deleted || struct.id.clock !== f.item.clock) continue;
      if (f.kind === 'format') {
        if (!(struct.content instanceof Y.ContentFormat) || !GUARDED_MARKS.has(markName(struct.content.key))) continue;
      } else {
        const parent = struct.parent as Y.AbstractType<unknown> | null;
        if (struct.parentSub !== SUGGESTION_ATTRIBUTE || !parent || parent._map.get(SUGGESTION_ATTRIBUTE) !== struct) continue;
      }
      struct.delete(tr);
      removed++;
    }
  }, REPAIR_ORIGIN);
  return removed;
}

/** Repairs a connection needed in the last minute, to close one that keeps writing forged marks. */
export class RepairCount {
  private readonly at: number[] = [];

  constructor(private readonly now: () => number = Date.now) {}

  /** Counts one; whether that took it past MAX_REPAIRS_PER_MINUTE. */
  note(): boolean {
    const t = this.now();
    while (this.at.length && t - this.at[0]! >= 60_000) this.at.shift();
    this.at.push(t);
    return this.at.length > MAX_REPAIRS_PER_MINUTE;
  }
}
