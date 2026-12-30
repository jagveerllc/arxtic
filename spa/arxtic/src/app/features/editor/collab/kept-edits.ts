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
 * Tabs with the same document share one draft. Each adds what it finds there, and removes only what it has seen.
 *
 * Words typed into a block that somebody else moved or made something else meanwhile (Yjs writes a new block then)
 * have no place to go. Such a block is kept as the person had it, in {@link lost}, until they have seen it. So are the
 * blocks of edits that the server refused, or can't take because the person may only read by now.
 */
export class KeptEdits {
  /** What {@link Y.mergeUpdates} makes one update of. */
  private updates: Uint8Array[] = [];
  private timer: ReturnType<typeof setTimeout> | null = null;
  /** The draft as this tab last wrote or read it. */
  private seen: string | null = null;
  /** A draft merged for storage only, never applied to this tab's document. */
  private other: Kept | null = null;
  private withheldUpdate: string | null = null;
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
    this._lost.set(drafts.read<string[]>(this.lostName)?.value ?? []);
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
    this.updates.push(update);
    this.timer ??= setTimeout(() => this.keep(), KEEP_AFTER_MS);
  }

  /** Writes what waits now: the page may be about to close. */
  keep(): void {
    this.stop();
    if (!this.updates.length || this.signingOut()) return;
    const stored = this.read();
    if (stored?.update !== this.seen) this.other = stored;
    const own = Y.mergeUpdates(this.updates);
    const merged = stored ? Y.mergeUpdates([fromBase64(stored.update), own]) : own;
    const texts = this.document ? ownTexts(this.document, merged) : [];
    // What another tab wrote isn't in this one's document.
    const others = stored?.texts.filter(({ runs }) => !runs.every((run) => this.has(run))) ?? [];
    this.updates = [own];
    this.seen = toBase64(merged);
    this.drafts.write(this.name, { update: this.seen, texts: [...others, ...texts] });
    this._onDevice.set(this.read()?.update === this.seen);
  }

  /** Adds the kept edits to the document, which holds the server's copy by now. True when that changed it. */
  restore(document: Y.Doc): boolean {
    const kept = this.read();
    this.seen = kept?.update ?? null;
    this.other = null;
    this.withheldUpdate = null;
    this._withheld.set([]);
    if (!kept) return false;
    let changed = false;
    const note = () => (changed = true);
    document.on('update', note);
    try {
      Y.applyUpdate(document, fromBase64(kept.update), this);
      const lost = kept.texts.filter(({ runs }) => runs.some((run) => !alive(document, run)));
      this.lose(lost);
    } catch {
      this.forget();
    }
    document.off('update', note);
    return changed;
  }

  /** The person may only read now: they see what they wrote, and it stays on the device in case they may write again. */
  withhold(): void {
    const kept = this.read();
    this.withheldUpdate = kept?.update ?? null;
    this._withheld.set(kept?.texts.map(({ text }) => text) ?? []);
  }

  /** The server refused the edits, and would again. */
  refused(): void {
    if (this.document && this.updates.length)
      this.lose(ownTexts(this.document, Y.mergeUpdates(this.updates)));
    this.forget();
  }

  /** The person has seen what was lost. */
  dismissLost(): void {
    if (this.withheldUpdate && this.read()?.update === this.withheldUpdate)
      this.drafts.remove(this.name);
    this.withheldUpdate = null;
    this._withheld.set([]);
    this.setLost([]);
  }

  private lose(texts: OwnText[]): void {
    if (texts.length) this.setLost([...new Set([...this._lost(), ...texts.map((t) => t.text)])]);
  }

  private setLost(texts: string[]): void {
    this._lost.set(texts);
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
    if (this.seen && this.read()?.update === this.seen) {
      if (this.other && !this.signingOut()) this.drafts.write(this.name, this.other);
      else this.drafts.remove(this.name);
    }
    this.other = null;
    this.seen = null;
    this._onDevice.set(false);
  }

  private stop(): void {
    if (this.timer) clearTimeout(this.timer);
    this.timer = null;
  }

  private has({ client, clock }: OwnText['runs'][number]): boolean {
    return !!this.document && Y.getState(this.document.store, client) > clock;
  }

  private read(): Kept | null {
    const value = this.drafts.read<Kept>(this.name)?.value;
    return typeof value?.update === 'string' ? value : null;
  }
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

/** Nothing in the run was deleted. */
function alive(document: Y.Doc, run: OwnText['runs'][number]): boolean {
  return items(document, run).every((item) => !item.deleted);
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
