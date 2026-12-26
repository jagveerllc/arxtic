// Reader documents (CONTRACTS C18.3). View access never receives the full document, which holds pending
// suggestions and comment anchors: it syncs `view:<id>`, a Yjs document collab derives from `doc:<id>` with doc-core's
// readerView (the accepted view, without comments). Yjs updates reference earlier items, so the full document's
// stream can't be filtered per connection; a second document, written only by collab, can be.
//
// - Loading: a reader document holds a direct connection to its full document while it is loaded, so that stays
//   loaded too, and is written once from it (or, for a document over its size caps, from its stored accepted
//   Markdown, and never refreshed: those are read-only for everyone).
// - Refreshing: every change to the full document schedules a refresh, debounced (Collab:ReaderDebounceMs) and at
//   most Collab:ReaderMaxWaitMs after the first change waiting. A refresh reads the full document, takes its reader
//   view and reconciles the reader document with it in one transaction (y-tiptap's updateYFragment, with a binding
//   kept per reader document), so only what changed is written and broadcast.
// - Never stored, always read-only (service.ts): the reader document is collab's alone. Its Y.Doc garbage-collects,
//   so text the reader view drops isn't kept.
// - Rebuilding: a refresh that throws closes the reader document's connections with 4206 (`reader-rebuilt`) and
//   unloads it; the next connection builds a fresh one. Readers start a fresh Y.Doc on every connection (C18.4), so
//   a rebuilt document never merges with an old copy.
// - Presence: readers' `user` states are mirrored into the full document, and editors' into the reader document,
//   without carets, so each side sees the other. Nobody can announce or remove a mirrored client (awareness.ts).
import type { Node as PMNode } from '@tiptap/pm/model';
import { updateYFragment } from '@tiptap/y-tiptap';
import type { Connection, Document, Hocuspocus, LocalTransactionOrigin } from '@hocuspocus/server';
import { applyAwarenessUpdate, encodeAwarenessUpdate, modifyAwarenessUpdate, removeAwarenessStates, type Awareness } from 'y-protocols/awareness';
import { readerView, YFIELD, yDocToNode } from '@arxtic/doc-core';
import type { CollabContext } from './context.js';
import { errorFields, type Logger } from './log.js';
import { documentName, readerName } from './names.js';

/** Close code for a reader document that is rebuilt: the client reconnects at once, with a fresh Y.Doc. */
const RESUME_CODE = 4206;
export const READER_REBUILT = 'reader-rebuilt';

/** Writes to a reader document: from collab itself, never stored. */
const READER_ORIGIN = { source: 'local', skipStoreHooks: true } satisfies LocalTransactionOrigin;
/** The origin of mirrored presence, so a mirror never copies its own copies back. */
const MIRROR_ORIGIN = Symbol('presence-mirror');

/** Tests only: with the `reader-refresh` test fault on, a refresh fails while the full document's text holds this. */
export const TEST_FAULT_MARKER = 'fail-reader-refresh';

type BindingMetadata = Parameters<typeof updateYFragment>[3];
type MainConnection = Awaited<ReturnType<Hocuspocus<CollabContext>['openDirectConnection']>>;

export interface ReaderHost {
  hocuspocus: Hocuspocus<CollabContext>;
  log: Logger;
  debounceMs: number;
  maxWaitMs: number;
  /** Tests only: refreshes fail on TEST_FAULT_MARKER. */
  failOnMarker: boolean;
  /** Whether the full document was over its size caps when it was loaded. */
  loadedOver(id: string): boolean;
  /** The reader view of a document over its caps, from its stored accepted Markdown (off the event loop). */
  storedReaderContent(id: string): Promise<PMNode>;
  closeConnection(connection: Connection<CollabContext>, reason: string, code: number): void;
}

interface Reader {
  id: string;
  document: Document;
  /** Held while the reader document is loaded. */
  main: MainConnection;
  mainDocument: Document;
  binding: BindingMetadata;
  timer: NodeJS.Timeout | null;
  /** When the first change not refreshed yet happened. */
  pendingSince: number | null;
  /** Built from storage (the full document is over its caps): never refreshed. */
  frozen: boolean;
  /** A refresh failed: its connections are closed and it unloads; no new connection may join it. */
  broken: boolean;
  /** Full-document clients mirrored into the reader document, and reader clients mirrored into the full one. */
  intoReader: Set<number>;
  intoMain: Set<number>;
  detach: () => void;
}

const NONE: ReadonlySet<number> = new Set();

export class ReaderDocuments {
  private readonly readers = new Map<string, Reader>();

  constructor(private readonly host: ReaderHost) {}

  /** Whether a reader document is loaded for the document. */
  has(id: string): boolean {
    return this.readers.has(id);
  }

  /** Whether the document's reader document failed and is being rebuilt (connections to it are closed). */
  isBroken(id: string): boolean {
    return this.readers.get(id)?.broken === true;
  }

  /** The clients mirrored into `name`'s awareness from the other document, which nobody there may speak for. */
  mirroredInto(kind: 'doc' | 'view', id: string): ReadonlySet<number> {
    const reader = this.readers.get(id);
    if (!reader) return NONE;
    return kind === 'view' ? reader.intoReader : reader.intoMain;
  }

  /**
   * Builds the reader document `document` (`view:<id>`, empty, being loaded by Hocuspocus) from its full document,
   * which a direct connection keeps loaded until the reader document goes.
   */
  async load(document: Document, id: string): Promise<void> {
    const main = await this.openMain(id);
    try {
      const mainDocument = main.document!;
      const frozen = this.host.loadedOver(id);
      const node = frozen ? await this.host.storedReaderContent(id) : readerView(yDocToNode(mainDocument));
      const reader: Reader = {
        id,
        document,
        main,
        mainDocument,
        binding: { mapping: new Map(), isOMark: new Map() },
        timer: null,
        pendingSince: null,
        frozen,
        broken: false,
        intoReader: new Set(),
        intoMain: new Set(),
        detach: () => undefined,
      };
      write(reader, node);

      const onMainUpdate = () => this.changed(reader);
      const fromMain = (change: AwarenessChange, origin: unknown) => {
        if (origin !== MIRROR_ORIGIN) mirror(mainDocument.awareness, document.awareness, changedClients(change), reader.intoReader, reader.intoMain);
      };
      const fromReader = (change: AwarenessChange, origin: unknown) => {
        if (origin !== MIRROR_ORIGIN) mirror(document.awareness, mainDocument.awareness, changedClients(change), reader.intoMain, reader.intoReader);
      };
      const onDestroy = () => this.release(reader);
      mainDocument.on('update', onMainUpdate);
      mainDocument.awareness.on('update', fromMain);
      document.awareness.on('update', fromReader);
      document.on('destroy', onDestroy);
      reader.detach = () => {
        mainDocument.off('update', onMainUpdate);
        mainDocument.awareness.off('update', fromMain);
        document.awareness.off('update', fromReader);
        document.off('destroy', onDestroy);
      };
      // Who is in the full document already.
      mirror(mainDocument.awareness, document.awareness, [...mainDocument.awareness.getStates().keys()], reader.intoReader, reader.intoMain);
      this.readers.set(id, reader);
      this.host.log.debug('loaded a reader document', { documentId: id, frozen });
    } catch (e) {
      await main.disconnect().catch(() => undefined);
      throw e;
    }
  }

  /**
   * Closes the reader document's connections and unloads it (the document was deleted). Its full document is
   * released when it has unloaded.
   */
  close(id: string): void {
    const reader = this.readers.get(id);
    if (!reader) return;
    reader.broken = true;
    void this.host.hocuspocus.unloadDocument(reader.document);
  }

  /**
   * Opens a direct connection to the full document. One that Hocuspocus is unloading at that very moment is let go,
   * and the document opened again.
   */
  private async openMain(id: string): Promise<MainConnection> {
    const name = documentName(id);
    for (let attempt = 0; ; attempt++) {
      const connection = await this.host.hocuspocus.openDirectConnection(name, { server: true });
      const doc = connection.document;
      if (doc && !doc.isDestroyed && this.host.hocuspocus.documents.get(name) === doc) return connection;
      await connection.disconnect().catch(() => undefined);
      if (attempt >= 2) throw new Error('the document was unloaded while its reader document loaded');
    }
  }

  /** A change to the full document: refresh after the debounce, and at most maxWaitMs after the first change waiting. */
  private changed(reader: Reader): void {
    if (reader.frozen || reader.broken) return;
    const now = Date.now();
    reader.pendingSince ??= now;
    if (reader.timer) clearTimeout(reader.timer);
    const wait = Math.max(0, Math.min(this.host.debounceMs, reader.pendingSince + this.host.maxWaitMs - now));
    reader.timer = setTimeout(() => this.refresh(reader), wait);
    reader.timer.unref();
  }

  private refresh(reader: Reader): void {
    reader.timer = null;
    reader.pendingSince = null;
    if (this.readers.get(reader.id) !== reader || reader.broken) return;
    const started = performance.now();
    try {
      const full = yDocToNode(reader.mainDocument);
      if (this.host.failOnMarker && full.textContent.includes(TEST_FAULT_MARKER)) throw new Error('test fault: the reader refresh fails');
      write(reader, readerView(full));
      this.host.log.debug('refreshed a reader document', { documentId: reader.id, ms: Math.round(performance.now() - started) });
    } catch (e) {
      this.host.log.warn('refreshing a reader document failed; its readers reconnect to a fresh one', { documentId: reader.id, ...errorFields(e) });
      reader.broken = true;
      for (const connection of reader.document.getConnections() as Connection<CollabContext>[]) {
        this.host.closeConnection(connection, READER_REBUILT, RESUME_CODE);
      }
      // Closing took them off the document, so Hocuspocus unloads it; this covers one that had none.
      void this.host.hocuspocus.unloadDocument(reader.document);
    }
  }

  /** The reader document is gone (unloaded, or destroyed by a failed load): its full document is let go. */
  private release(reader: Reader): void {
    if (this.readers.get(reader.id) === reader) this.readers.delete(reader.id);
    if (reader.timer) clearTimeout(reader.timer);
    reader.timer = null;
    reader.detach();
    // Readers leave the full document's presence with it.
    const left = [...reader.intoMain].filter((c) => reader.mainDocument.awareness.getStates().has(c));
    if (left.length) removeAwarenessStates(reader.mainDocument.awareness, left, MIRROR_ORIGIN);
    reader.intoMain.clear();
    reader.intoReader.clear();
    void reader.main.disconnect().catch((e: unknown) => this.host.log.warn('releasing a reader document\'s full document failed', { documentId: reader.id, ...errorFields(e) }));
    this.host.log.debug('unloaded a reader document', { documentId: reader.id, name: readerName(reader.id) });
  }
}

/** Reconciles the reader document with `node` in one transaction: unchanged blocks are skipped. */
function write(reader: Reader, node: PMNode): void {
  const doc = reader.document;
  doc.transact(() => updateYFragment(doc, doc.getXmlFragment(YFIELD), node, reader.binding), READER_ORIGIN);
}

interface AwarenessChange {
  added: number[];
  updated: number[];
  removed: number[];
}

const changedClients = ({ added, updated, removed }: AwarenessChange) => [...added, ...updated, ...removed];

/**
 * Copies the `user` state of `clients` (as `from` has them now: a removal included) from one awareness into the
 * other, without carets or anything else. The other side's own clients, and its copies, are never copied back.
 */
function mirror(from: Awareness, to: Awareness, clients: number[], copies: Set<number>, theirCopies: ReadonlySet<number>): void {
  const own = clients.filter((c) => c !== from.clientID && c !== to.clientID && !theirCopies.has(c));
  if (!own.length) return;
  const update = modifyAwarenessUpdate(encodeAwarenessUpdate(from, own), (state: unknown) =>
    state && typeof state === 'object' && 'user' in state ? { user: (state as { user: unknown }).user } : null,
  );
  applyAwarenessUpdate(to, update, MIRROR_ORIGIN);
  for (const c of own) {
    if (to.getStates().has(c)) copies.add(c);
    else copies.delete(c);
  }
}
