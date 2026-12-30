import { computed, signal, type Signal } from '@angular/core';
import type { DeviceDrafts } from '@jagveerllc/platform/auth';
import * as Y from 'yjs';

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
}

/**
 * The edits of one document that the server hasn't confirmed, kept on this device until it has. When the tab closes
 * without a connection, the document gets them the next time the person opens it here.
 *
 * Tabs with the same document share one draft. Keep their updates separate until restore so a refusal can
 * remove just the changes sent to the server, including updates that contain only deletions.
 *
 * Words typed into a block that somebody else moved or made something else meanwhile (Yjs writes a new block then)
 * have no place to go. Such a block is kept as the person had it, in {@link lost}, until they have seen it. So are the
 * blocks of edits that the server refused, or can't take because the person may only read by now.
 */
export class KeptEdits {
  /** What {@link Y.mergeUpdates} makes one update of. */
  private updates: Uint8Array[] = [];
  private timer: ReturnType<typeof setTimeout> | null = null;
  private written: string | null = null;
  private restored: Kept[] = [];
  private restoring = false;
  private withheld: Kept[] = [];
  /** What can still be synced from a draft after its recovery text has been dismissed. */
  private readonly afterDismissal = new Map<string, Kept | null>();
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
    private readonly signingOut: Signal<boolean>
  ) {
    this.name = `document.${documentId}`;
    this._lost.set(this.storedLosses());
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
    const others = this.read().filter((part) => part.update !== this.written);
    const own = Y.mergeUpdates(this.updates);
    const texts = this.document ? ownTexts(this.document, own) : [];
    this.updates = [own];
    this.written = toBase64(own);
    const draft = [...others, { update: this.written, texts }];
    this.write(draft);
    this._onDevice.set(sameDraft(this.read(), draft));
  }

  /** Adds the kept edits to the document, which holds the server's copy by now. True when that changed it. */
  restore(document: Y.Doc): boolean {
    const kept = this.read();
    this.restored = kept;
    this.afterDismissal.clear();
    this.withheld = [];
    this._withheld.set([]);
    if (!kept.length) return false;
    let changed = false;
    const note = () => (changed = true);
    document.on('update', note);
    this.restoring = true;
    try {
      Y.applyUpdate(document, Y.mergeUpdates(kept.map((part) => fromBase64(part.update))), this);
      const lost: OwnText[] = [];
      for (const part of kept) {
        const missing = part.texts.filter(({ runs }) => runs.some((run) => !alive(document, run)));
        if (!missing.length) continue;
        lost.push(...missing);
        this.afterDismissal.set(part.update, remainingEdits(document, part));
      }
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
    this.withheld = this.read();
    this._withheld.set(this.withheld.flatMap((part) => part.texts.map(({ text }) => text)));
  }

  /** The server refused the edits, and would again. */
  refused(): void {
    const refused = [...this.updates, ...this.restored.map((part) => fromBase64(part.update))];
    if (this.document && refused.length)
      this.lose(ownTexts(this.document, Y.mergeUpdates(refused)));
    this.forget();
  }

  /** The person has seen what was lost. */
  dismissLost(): void {
    for (const part of this.withheld) {
      if (part.texts.length) this.afterDismissal.set(part.update, null);
    }
    this.replace(this.afterDismissal);
    this.afterDismissal.clear();
    this.withheld = [];
    this._withheld.set([]);
    // Only dismiss the refused text this tab actually showed. Another tab may
    // have added its only remaining copy since then.
    const shown = new Set(this._lost());
    if (shown.size) this.setLost(this.storedLosses().filter((text) => !shown.has(text)));
  }

  private lose(texts: OwnText[]): void {
    if (texts.length)
      this.setLost([...new Set([...this.storedLosses(), ...texts.map((t) => t.text)])]);
  }

  private storedLosses(): string[] {
    return this.drafts.read<string[]>(this.lostName)?.value ?? [];
  }

  private setLost(texts: string[]): void {
    this._lost.set(texts);
    if (this.signingOut()) return;
    if (texts.length) this.drafts.write(this.lostName, texts);
    else this.drafts.remove(this.lostName);
  }

  /** The server has everything this tab holds. */
  confirmed(): void {
    this.forget();
  }

  private forget(): void {
    this.stop();
    this.updates = [];
    const sent = new Map<string, null>();
    for (const part of this.restored) sent.set(part.update, null);
    if (this.written) sent.set(this.written, null);
    this.replace(sent);
    this.written = null;
    this.restored = [];
    this._onDevice.set(false);
  }

  /** Another tab can add or replace an entry at any time. Change only the exact updates we handled. */
  private replace(changes: ReadonlyMap<string, Kept | null>): void {
    if (!changes.size) return;
    const current = this.read();
    if (current.some((part) => changes.has(part.update)))
      this.write(
        current.flatMap((part) =>
          changes.has(part.update) ? (changes.get(part.update) ?? []) : part
        )
      );
  }

  private stop(): void {
    if (this.timer) clearTimeout(this.timer);
    this.timer = null;
  }

  private write(parts: Kept[]): void {
    if (this.signingOut()) return;
    if (!parts.length) this.drafts.remove(this.name);
    else this.drafts.write(this.name, parts.length === 1 ? parts[0] : parts);
  }

  private read(): Kept[] {
    // Single-writer drafts, including drafts from earlier versions, are one Kept object.
    const value = this.drafts.read<Kept | Kept[]>(this.name)?.value;
    return (Array.isArray(value) ? value : [value]).filter(
      (part): part is Kept => typeof part?.update === 'string' && Array.isArray(part.texts)
    );
  }
}

function sameDraft(left: Kept[], right: Kept[]): boolean {
  return left.length === right.length && left.every((part, i) => part.update === right[i].update);
}

/** An update waiting entirely on a refused dependency can go. A partially applied update may also
 * contain valid insertions or deletions that still need confirmation. Keep those edits without
 * offering the same recovery text next time. */
function remainingEdits(document: Y.Doc, part: Kept): Kept | null {
  const { structs, ds } = Y.decodeUpdate(fromBase64(part.update));
  const applied = (client: number, clock: number) => Y.getState(document.store, client) > clock;
  const inserted = structs.some(({ id }) => applied(id.client, id.clock));
  const deleted = [...ds.clients].some(([client, ranges]) =>
    ranges.some(({ clock }) => applied(client, clock))
  );
  if (!inserted && !deleted) return null;
  const texts = part.texts
    .map(({ text, runs }) => ({ text, runs: runs.filter((run) => alive(document, run)) }))
    .filter(({ runs }) => runs.length);
  return { update: part.update, texts };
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
