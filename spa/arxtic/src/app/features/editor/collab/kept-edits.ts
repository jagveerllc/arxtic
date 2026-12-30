import { computed, signal, type Signal } from '@angular/core';
import type { DeviceDrafts } from '@jagveerllc/platform/auth';
import * as Y from 'yjs';
import { DraftEntries, type DraftEntry } from './draft-entries';

/** How long an edit waits for the server's word before it is kept on the device: with a connection, none is. */
export const KEEP_AFTER_MS = 1000;

/** A block as the person had it, and the runs of text they put into it. */
interface OwnText {
  text: string;
  runs: { client: number; clock: number; length: number }[];
}

interface Kept {
  /** In base64. */
  update: string;
  texts: OwnText[];
  /** The first snapshot when storage only had room for subsequent differences. */
  base?: string;
}

interface Recovery {
  entry: DraftEntry<Kept>;
  missing: OwnText[];
}

/**
 * The edits of one document that the server hasn't confirmed, kept on this device until it has. When the tab closes
 * without a connection, the document gets them the next time the person opens it here.
 *
 * Each tab writes its own snapshots. A confirmation or refusal retires only snapshots this tab submitted.
 *
 * Words typed into a block that somebody else moved or made something else meanwhile (Yjs writes a new block then)
 * have no place to go. Such a block is kept as the person had it, in {@link lost}, until they have seen it. So are the
 * blocks of edits that the server refused, or can't take because the person may only read by now.
 */
export class KeptEdits {
  /** What {@link Y.mergeUpdates} makes one update of. */
  private updates: Uint8Array[] = [];
  private timer: ReturnType<typeof setTimeout> | null = null;
  private readonly entries: DraftEntries;
  private written: DraftEntry<Kept>[] = [];
  private restored: DraftEntry<Kept>[] = [];
  private restoring = false;
  private withheld: DraftEntry<Kept>[] = [];
  private recovery: { document: Y.Doc; entries: Recovery[] } | null = null;
  private losses: DraftEntry<string[]>[] = [];
  private readonly name: string;
  private document: Y.Doc | null = null;
  private readonly _lost = signal<string[]>([]);
  private readonly _withheld = signal<string[]>([]);
  /** The text of blocks the person wrote in, whose words didn't reach the document. */
  readonly lost = computed(() => [...new Set([...this._lost(), ...this._withheld()])]);

  private readonly _onDevice = signal(false);
  /** The latest edits are on the device. Not when its storage is full or refused. */
  readonly onDevice = this._onDevice.asReadonly();

  constructor(
    private readonly drafts: DeviceDrafts,
    documentId: string,
    /** Signing out removes the person's drafts: none is written after that. */
    private readonly signingOut: Signal<boolean>,
    keys?: () => string[]
  ) {
    this.name = `document.${documentId}`;
    this.entries = new DraftEntries(drafts, keys);
    this.readLosses();
  }

  private get lostName(): string {
    return `${this.name}.lost`;
  }

  /** The document the edits are made in. */
  follow(document: Y.Doc): void {
    this.document = document;
  }

  /** An edit made here. */
  add(update: Uint8Array): void {
    // Re-saving another tab's restored update as ours would bring it back after that tab's refusal.
    if (this.restoring) return;
    this.updates.push(update);
    this.timer ??= setTimeout(() => this.keep(), KEEP_AFTER_MS);
  }

  /** Writes what waits now: the page may be about to close. */
  keep(): void {
    this.stop();
    if (!this.updates.length || this.signingOut()) return;
    const pending = Y.mergeUpdates(this.updates);
    // Coalesce this tab's changes, keeping the previous snapshot until its replacement is safe.
    // Keep the entire chain in memory until this writer hears from the server.
    // Another tab may dismiss a snapshot while we are still typing into it.
    const previous = this.written;
    const combined = previous.length ? Y.mergeUpdates([...previous.map(bytes), pending]) : pending;
    const saved = this.save(combined);
    if (saved) {
      this.remove(previous);
      this.written = [saved];
    } else if (previous.length) {
      // Near the quota there may only be room for the difference.
      const extra = this.save(pending, previous[0].name);
      if (!extra) return this.failedWrite(pending);
      this.written = [...previous, extra];
      if (!previous.every((entry) => this.drafts.read(entry.name))) {
        // A reader already freed some of our space. Retry now, even on the last
        // pagehide. Replacing the new difference in place needs no extra slot.
        const full = this.snapshot(combined);
        this.drafts.write(extra.name, full);
        if (this.drafts.read<Kept>(extra.name)?.value.update !== full.update)
          return this.failedWrite(pending);
        this.remove(previous);
        this.written = [{ name: extra.name, value: full }];
      }
    } else return this.failedWrite(pending);
    this.updates = [];
    this._onDevice.set(true);
  }

  private save(update: Uint8Array, base?: string): DraftEntry<Kept> | null {
    return this.entries.append(this.name, this.snapshot(update, base));
  }

  private snapshot(update: Uint8Array, base?: string): Kept {
    return {
      update: toBase64(update),
      texts: this.document ? ownTexts(this.document, update) : [],
      base,
    };
  }

  private failedWrite(pending: Uint8Array): void {
    this.updates = [pending];
    this._onDevice.set(false);
  }

  /** Adds the kept edits to the document, which holds the server's copy by now. True when that changed it. */
  restore(document: Y.Doc): boolean {
    const kept = this.read();
    this.document = document;
    this.restored = kept;
    this.recovery = null;
    this.withheld = [];
    this._withheld.set([]);
    if (!kept.length) return false;
    let changed = false;
    const note = () => (changed = true);
    document.on('update', note);
    this.restoring = true;
    try {
      Y.applyUpdate(document, Y.mergeUpdates(kept.map(bytes)), this);
      const lost: OwnText[] = [];
      const entries: Recovery[] = [];
      for (const entry of kept) {
        const missing = this.missing(document, entry);
        // A deletion against a refused insertion has no text runs of its own.
        if (missing.length || (!entry.value.texts.length && document.store.pendingDs))
          entries.push({ entry, missing });
        lost.push(...missing);
      }
      if (entries.length) this.recovery = { document, entries };
      this.lose(lost);
      if (changed && !this.updates.length) this._onDevice.set(true);
    } catch {
      this.forget();
    } finally {
      this.restoring = false;
      document.off('update', note);
    }
    return changed;
  }

  /** The person may only read now: they see what they wrote, and it stays on the device in case they may write again. */
  withhold(): void {
    this.withheld = this.read().filter((entry) => this.visibleTexts(entry).length);
    this._withheld.set(
      this.withheld.flatMap((entry) => this.visibleTexts(entry).map(({ text }) => text))
    );
  }

  /** The server refused the edits, and would again. */
  refused(): void {
    const refused = [...this.updates, ...this.written.map(bytes), ...this.restored.map(bytes)];
    const lost =
      this.document && refused.length ? ownTexts(this.document, Y.mergeUpdates(refused)) : [];
    this.forget(true);
    this.lose(lost);
  }

  /** The person has seen what was lost. */
  dismissLost(): void {
    this.remove(this.losses);
    if (this.recovery && !this.signingOut()) {
      const { document, entries } = this.recovery;
      for (const { entry, missing } of entries) {
        // Dependencies may have arrived in the meantime. Never drop a now-applicable edit.
        if (!hasAppliedEdits(document, entry)) {
          this.remove([entry]);
          this.restored = this.restored.filter((part) => part !== entry);
          this.written = this.written.filter((part) => part.name !== entry.name);
        } else this.dismissMissing(entry, document, missing);
      }
    }
    this.recovery = null;
    this.removeWithheld();
    this.withheld = [];
    this._withheld.set([]);
    this.readLosses();
  }

  /** A separate marker keeps a partially applied update intact until confirmation, without
   * re-creating it if another tab confirms it while the person dismisses recovery text. */
  private dismissMissing(entry: DraftEntry<Kept>, document: Y.Doc, shown: OwnText[]): void {
    const missing = this.missing(document, entry).filter((text) => shown.includes(text));
    if (!missing.length) return;
    const ignored = this.ignored(entry);
    for (const text of missing) ignored.add(entry.value.texts.indexOf(text));
    const marker = entry.name + '.ignored';
    this.drafts.write(marker, [...ignored]);
    if (!this.drafts.read(entry.name)) this.drafts.remove(marker);
  }

  private ignored(entry: DraftEntry<Kept>): Set<number> {
    const indices = this.drafts.read<number[]>(entry.name + '.ignored')?.value;
    return new Set(Array.isArray(indices) ? indices.filter(Number.isSafeInteger) : []);
  }

  private missing(document: Y.Doc, entry: DraftEntry<Kept>): OwnText[] {
    return this.visibleTexts(entry).filter(({ runs }) => runs.some((run) => !alive(document, run)));
  }

  private visibleTexts(entry: DraftEntry<Kept>): OwnText[] {
    const ignored = this.ignored(entry);
    return entry.value.texts.filter((_, i) => !ignored.has(i));
  }

  private lose(texts: OwnText[]): void {
    if (!texts.length) return;
    const previous = this._lost();
    this.readLosses();
    const known = new Set([...previous, ...this._lost()]);
    const added = [...new Set(texts.map((t) => t.text))].filter((text) => !known.has(text));
    if (!added.length) return;
    const saved = !this.signingOut() && this.entries.append(this.lostName, added);
    if (saved) this.losses.push(saved);
    this._lost.set([...known, ...added]);
  }

  private readLosses(): void {
    this.losses = this.entries
      .list<string[]>(this.lostName)
      .filter(({ value }) => Array.isArray(value));
    this._lost.set(
      this.losses.flatMap(({ value }) => value.filter((text) => typeof text === 'string'))
    );
  }

  /** The server has everything this tab could submit. */
  confirmed(): void {
    this.forget();
  }

  private forget(refused = false): void {
    this.stop();
    this.updates = [];
    const doc = this.document;
    const waiting = new Set<string>();
    if (this.restored.length && doc && (doc.store.pendingStructs || doc.store.pendingDs)) {
      // Confirmation covers only integrated edits. Keep any entry with an outstanding dependency.
      // A refusal must never be replayed, so keep only wholly blocked entries. For a mixed one,
      // restore() offers the blocked text and refused() offers the text that was submitted.
      const state = refused ? null : Y.snapshot(doc);
      for (const entry of this.restored) {
        const retain = state
          ? !Y.snapshotContainsUpdate(state, bytes(entry))
          : !hasAppliedEdits(doc, entry);
        if (retain) waiting.add(entry.name);
      }
    }
    this.remove([...this.restored, ...this.written].filter(({ name }) => !waiting.has(name)));
    this.written = [];
    this.restored = this.restored.filter(({ name }) => waiting.has(name));
    if (this.recovery) {
      this.recovery.entries = this.recovery.entries.filter(({ entry }) => waiting.has(entry.name));
      if (!this.recovery.entries.length) this.recovery = null;
    }
    this._onDevice.set(false);
  }

  private remove(entries: DraftEntry<unknown>[]): void {
    if (this.signingOut()) return;
    for (const { name } of entries) {
      this.drafts.remove(name);
      this.drafts.remove(name + '.ignored');
    }
  }

  private stop(): void {
    if (this.timer) clearTimeout(this.timer);
    this.timer = null;
  }

  /** Dismissing a reader's copy must not break a newer difference stored by the writer. */
  private removeWithheld(): void {
    if (!this.withheld.length || this.signingOut()) return;
    const shown = new Set(this.withheld.map(({ name }) => name));
    const neededByNewer = (entries: DraftEntry<Kept>[]) =>
      new Set(entries.filter(({ name }) => !shown.has(name)).map(({ value }) => value.base));
    const current = this.read();
    const needed = neededByNewer(current);
    const removed = current.filter(
      ({ name, value }) => shown.has(name) && !needed.has(value.base ?? name)
    );
    if (!removed.length) return;
    this.remove(removed);
    // A writer may have verified a new difference between our scan and the
    // removal. Restore only the snapshots that newly written difference needs.
    const raced = neededByNewer(this.read());
    for (const { name, value } of removed) {
      if (raced.has(value.base ?? name)) this.drafts.write(name, value);
    }
  }

  private read(): DraftEntry<Kept>[] {
    const entries: DraftEntry<Kept>[] = [];
    for (const { name, value } of this.entries.list<Kept | Kept[]>(this.name)) {
      // Earlier versions wrote either one update or a list in a single storage entry.
      const parts: Kept[] = [];
      const updates: Uint8Array[] = [];
      for (const part of Array.isArray(value) ? value : [value]) {
        if (typeof part?.update !== 'string') continue;
        try {
          const update = fromBase64(part.update);
          Y.decodeUpdate(update);
          parts.push({ ...part, texts: validTexts(part.texts) });
          updates.push(update);
        } catch {
          // One damaged update must not cost another tab its edits.
        }
      }
      if (!parts.length) {
        if (!this.signingOut()) this.drafts.remove(name);
        continue;
      }
      entries.push({
        name,
        value:
          parts.length === 1
            ? parts[0]
            : {
                update: toBase64(Y.mergeUpdates(updates)),
                texts: parts.flatMap((part) => part.texts),
              },
      });
    }
    return entries;
  }
}

/** Damage to optional recovery text must not invalidate an otherwise usable update. */
function validTexts(texts: OwnText[]): OwnText[] {
  if (!Array.isArray(texts)) return [];
  return texts.filter(
    (t) =>
      typeof t?.text === 'string' &&
      Array.isArray(t.runs) &&
      t.runs.every(
        (run) =>
          Number.isSafeInteger(run?.client) &&
          run.client >= 0 &&
          Number.isSafeInteger(run.clock) &&
          run.clock >= 0 &&
          Number.isSafeInteger(run.length) &&
          run.length > 0
      )
  );
}

function bytes(entry: DraftEntry<Kept>): Uint8Array {
  return fromBase64(entry.value.update);
}

function hasAppliedEdits(document: Y.Doc, entry: DraftEntry<Kept>): boolean {
  const { structs, ds } = Y.decodeUpdate(bytes(entry));
  const applied = (client: number, clock: number) => Y.getState(document.store, client) > clock;
  return (
    structs.some(({ id }) => applied(id.client, id.clock)) ||
    [...ds.clients].some(([client, ranges]) => ranges.some(({ clock }) => applied(client, clock)))
  );
}

/** The blocks `update` put text into, with all their text. */
function ownTexts(document: Y.Doc, update: Uint8Array): OwnText[] {
  const blocks = new Map<Y.Text | Y.XmlElement, OwnText>();
  for (const { id, length } of Y.decodeUpdate(update).structs) {
    for (const item of items(document, { client: id.client, clock: id.clock, length })) {
      if (!(item instanceof Y.Item) || item.deleted || !(item.content instanceof Y.ContentString))
        continue;
      const text = item.parent as Y.Text;
      const block = text.parent instanceof Y.XmlElement ? text.parent : text;
      if (!item.content.str.trim()) continue;
      let own = blocks.get(block);
      if (!own) blocks.set(block, (own = { text: textOf(block), runs: [] }));
      own.runs.push({ client: item.id.client, clock: item.id.clock, length: item.length });
    }
  }
  return [...blocks.values()];
}

function textOf(block: Y.Text | Y.XmlElement): string {
  if (block instanceof Y.XmlElement)
    return block
      .toArray()
      .map((child) => (child instanceof Y.XmlText ? textOf(child) : ' '))
      .join('');
  return (block.toDelta() as { insert: unknown }[])
    .map(({ insert }) => (typeof insert === 'string' ? insert : ' '))
    .join('');
}

/** An edit waiting for a refused dependency hasn't been applied, even if nothing was deleted. */
function alive(document: Y.Doc, run: OwnText['runs'][number]): boolean {
  return (
    Y.getState(document.store, run.client) >= run.clock + run.length &&
    items(document, run).every((item) => !item.deleted)
  );
}

/** What the document has of a run of clocks. */
function items(document: Y.Doc, { client, clock, length }: OwnText['runs'][number]) {
  const found: ReturnType<typeof Y.getItem>[] = [];
  const end = Math.min(clock + length, Y.getState(document.store, client));
  while (clock < end) {
    const item = Y.getItem(document.store, Y.createID(client, clock));
    found.push(item);
    clock = item.id.clock + item.length;
  }
  return found;
}

function toBase64(bytes: Uint8Array): string {
  let text = '';
  for (const byte of bytes) text += String.fromCharCode(byte);
  return btoa(text);
}

function fromBase64(text: string): Uint8Array {
  return Uint8Array.from(atob(text), (c) => c.charCodeAt(0));
}
