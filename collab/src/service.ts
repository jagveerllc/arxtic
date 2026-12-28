// The collab service: Hocuspocus on /collab with C6 authentication, persistence of the Yjs state with its C5
// projection, last-edited tracking, automatic versions, reader documents (reader.ts, C18), and the helpers the
// internal API (internal.ts) uses for server-side changes.
import { createServer, type IncomingMessage, type Server as HttpServer, type ServerResponse } from 'node:http';
import type { Duplex } from 'node:stream';
import * as Y from 'yjs';
import * as decoding from 'lib0/decoding';
import * as encoding from 'lib0/encoding';
import * as syncProtocol from 'y-protocols/sync';
import {
  isTransactionOrigin,
  shouldSkipStoreHooks,
  Server,
  type Connection,
  type Document,
  type Extension,
  type Hocuspocus,
  type LocalTransactionOrigin,
  type WebSocketLike,
} from '@hocuspocus/server';
import { EditorState, type Transaction } from '@tiptap/pm/state';
import type { Node as PMNode } from '@tiptap/pm/model';
import type { JSONContent } from '@tiptap/core';
import {
  assignYBlockIds,
  buildProjection,
  docHash,
  documentRender,
  mergeWhiteboards,
  readerView,
  sectionRender,
  writeTransactionToYDoc,
  yDocToNode,
  type Projection,
  type RenderView,
} from '@arxtic/doc-core';
import { guardAwareness } from './awareness.js';
import { TokenRejected, verifyCollabToken } from './auth.js';
import {
  contentHash,
  countDocument,
  MAX_ID_REPAIRS,
  OFF_THREAD_STATE_BYTES,
  repairBlockIds,
  schema,
  snapshotOf,
  storeParts,
  type StoreParts,
} from './content.js';
import type { CollabContext } from './context.js';
import { ConversionError, type ConversionPool } from './convert/pool.js';
import type { CreatedState, RenderResult } from './convert/tasks.js';
import { randomUUID } from 'node:crypto';
import {
  isForeignKeyViolation,
  type AppliedChangeRecord,
  type Db,
  type DocumentRow,
  type PendingApplied,
  type PendingVersion,
  type Snapshot,
  type VersionRecord,
  type VersionRef,
} from './db.js';
import { EditLog } from './edits.js';
import { encodedState } from './encoding.js';
import {
  AWARENESS_UPDATES,
  BUFFER_CHECK_INTERVAL_MS,
  ConnectionCounts,
  HEAP_WINDOW_MS,
  HeapGauge,
  heapShare,
  KeyedBuckets,
  MAX_AWARENESS_MESSAGE_BYTES,
  MAX_BUFFERED_BYTES,
  MAX_CLIENT_MESSAGE_BYTES,
  MAX_PENDING_UPDATE_BYTES,
  MAX_UNAUTHENTICATED_QUEUE_BYTES,
  messageType,
  PRE_AUTH_DEADLINE_MS,
  SYNC_REQUESTS,
  TokenBucket,
  USER_AUTHENTICATIONS,
  USER_SYNC_REQUESTS,
} from './guards.js';
import { HttpError } from './http.js';
import { KeyedLock } from './locks.js';
import { forgedMarks, Registry, RepairCount, repairForged, type Forged, type RegisteredKind } from './marks.js';
import { errorFields, type Logger } from './log.js';
import { documentIdOf, documentName, kindOf, mainIdOf, readerName } from './names.js';
import { READER_REBUILT, ReaderDocuments } from './reader.js';
import { Revocations } from './revocations.js';
import type { Settings } from './settings.js';
import { CollabMetrics } from './telemetry.js';
import {
  deleteDeepSubtrees,
  DocumentSizes,
  MAX_DOCUMENT_BLOCKS,
  MAX_DOCUMENT_DEPTH,
  MAX_DOCUMENT_NODES,
  MAX_STATE_BYTES,
  type SizeChange,
} from './size.js';
import { SuggestOnly } from './suggest-only.js';
import { UndoMemory } from './undo.js';
import { inspectUpdate } from './updates.js';
import { VersionPolicy } from './versions.js';

/**
 * WebSocket close codes (C7). 4205 (Hocuspocus ResetConnection): access changed, so the token the client had may be
 * refused. 4206: the token expired, the connection reached its lifetime, or the document became editable again; the
 * client resumes without telling the person. 4429: too much traffic or a malformed update (asking for the document
 * too often, not reading what is sent, too many connections, updates that can't apply or nest too deep), or a direct
 * change by someone who can only suggest (`not-a-suggestion`: the client stops, and says so). 4413: an
 * update that would take the document past its size caps, refused unapplied: the client stops, and says so. 1013:
 * the service is short of memory; try again later.
 */
export const ACCESS_CHANGED_CODE = 4205;
export const RESUME_CODE = 4206;
export const LIMIT_CODE = 4429;
export const TOO_LARGE_CODE = 4413;
export const TRY_AGAIN_CODE = 1013;
/** A socket that hasn't finished closing this long after the server closed it is cut off. */
const CLOSE_GRACE_MS = 1000;
/** A document that can't be stored is a warning in the log until this long has passed, then an error. */
const UNSTORED_PATIENCE_MS = 10 * 60_000;

/** Of how many documents, open or not, the service remembers who writes under which Yjs client ID. */
const MAX_WRITERS_KEPT = 2000;
/**
 * The stateless message every connection to a document over a size cap gets (C7 "Document size caps"): the
 * document is read-only for everyone until it is under the caps again.
 */
export const TOO_LARGE_NOTICE = JSON.stringify({
  type: 'read-only',
  reason: 'too-large',
  maxBlocks: MAX_DOCUMENT_BLOCKS,
  maxBytes: MAX_STATE_BYTES,
});

/** A render larger than this is refused (C21, C42.2): 413. */
export const MAX_RENDER_BYTES = 8 * 1024 * 1024;

/** Hocuspocus message types this file looks at before Hocuspocus handles them. */
const MESSAGE_SYNC = 0;
const MESSAGE_AWARENESS = 1;
/** y-protocols' sync message types. */
const SYNC_STEP_1 = 0;
/** Hocuspocus answers a client's QueryAwareness with nothing: rewriting a message's type to it drops the message. */
const MESSAGE_QUERY_AWARENESS = 3;

const nextTurn = () => new Promise<void>((resolve) => setImmediate(resolve));

/**
 * The request header collab sets on each WebSocket upgrade (overwriting any a client sent), so authentication can tell
 * which socket a token came on: Hocuspocus hands authentication the upgrade request's headers, not its socket.
 */
const SOCKET_HEADER = 'x-arxtic-collab-socket';

export interface TransactionOptions {
  context?: CollabContext;
  /** The person the change is made for; set as the document's last editor when it changes something. */
  editedBy?: string;
  /** Snapshot the document before the change (for a version). */
  captureBefore?: boolean;
  /** Snapshot the document after the change, if it changed anything. */
  captureAfter?: boolean;
  /**
   * The change replaces the whole content (a restore): the only one a document over a size cap since it was
   * loaded accepts. Types nested past the depth cap are deleted first, bottom-up.
   */
  replacesContent?: boolean;
  /**
   * The versions that belong to the change (when it changed something), queued before the store so they are
   * written in the same SQL transaction as the state (C7 "Durable").
   */
  versions?: (outcome: TransactionOutcome<unknown>) => VersionRecord[];
  /** The change's `document_applied_changes` rows (when it changed something), stored with it like versions. */
  applied?: (outcome: TransactionOutcome<unknown>) => AppliedChangeRecord[];
}

export interface TransactionOutcome<T> {
  value: T;
  /** The document after the change (the projection is built from it, not re-read). */
  doc: PMNode;
  changed: boolean;
  /** False when the change is applied (and live) but storing it (and its versions) failed; it is retried. */
  stored: boolean;
  /** The change's versions; `ref` is set on those that are stored. */
  queued: PendingVersion[];
  /** The change's applied-change rows; `stored` is set once they are. */
  appliedRows: PendingApplied[];
  before?: Snapshot;
  after?: Snapshot;
}

/** A transform: gets the current document (block IDs repaired) and returns its change and a result. */
export type Transform<T> = (state: EditorState) => { tr?: Transaction; value: T };

export type HttpHandler = (svc: CollabService, req: IncomingMessage, res: ServerResponse) => Promise<void>;

/**
 * A change's result, remembered while its document is loaded: a fast path for a retry, which then gets the same
 * answer. Whether a change was applied is decided from storage (versions, the document's marks), so it holds
 * after an unload too; this only keeps details storage doesn't have (a patch's applied and conflict lists).
 */
export interface AppliedChange {
  /** The response body, without the projection (a retry gets the current one) and versions. */
  result: Record<string, unknown>;
  /** The change's versions, stored with it. */
  queued: PendingVersion[];
}

/** The stored versions of a change, once all are stored. */
export const storedRefs = (queued: PendingVersion[]): VersionRef[] | null =>
  queued.every((p) => p.ref) ? queued.map((p) => p.ref!) : null;

/** A render of a document already in memory (the worker's `render` task does the same for a state). */
function renderOf(doc: PMNode, view: RenderView, sectionId: string | null): RenderResult | null {
  const r = sectionId === null ? documentRender(doc, view) : sectionRender(doc, sectionId, view);
  return r && { stateHash: docHash(doc), renderHash: r.renderHash, content: JSON.stringify(r.content) };
}

export class CollabService {
  readonly server: Server<CollabContext>;
  readonly hocuspocus: Hocuspocus<CollabContext>;
  readonly edits = new EditLog();
  readonly policy: VersionPolicy;
  readonly locks = new KeyedLock();
  /** Accepts and rejects people can still take back (C7). */
  readonly undo = new UndoMemory();
  readonly revocations = new Revocations();
  readonly sizes = new DocumentSizes();
  /** The internal API's own listener (C7 "Separate internal port"). */
  readonly internalServer: HttpServer;
  /** The `view:<id>` documents View access syncs (C18). */
  readonly readers: ReaderDocuments;
  /** Renders (C21, C42.2) by document, view, section and render hash, least recently used first. */
  private readonly renders = new Map<string, string>();
  /** The IDs clients may write into each loaded document's marks (C20.3). */
  private readonly registries = new Map<string, Registry>();
  /** What a connection's update set that the mark policy disallows, removed once the update is applied. */
  private readonly forged = new WeakMap<Connection<CollabContext>, Forged[]>();
  /** Checks what people who can only suggest send, for each loaded document one of them has open (C20.3). */
  private readonly suggestOnly = new Map<string, SuggestOnly>();
  /** Who writes under which Yjs client ID, by document, the last unloaded last (MAX_WRITERS_KEPT). */
  private readonly writers = new Map<string, Map<number, string>>();
  private readonly repairs = new WeakMap<Connection<CollabContext>, RepairCount>();
  private readonly connections: ConnectionCounts;
  /** Authentications and SyncStep1, per user and document across connections. */
  private readonly userAuthentications = new KeyedBuckets(USER_AUTHENTICATIONS);
  private readonly userSyncRequests = new KeyedBuckets(USER_SYNC_REQUESTS);
  /** When the heap guard was last logged. */
  private heapLoggedAt = 0;
  private readonly heap = new HeapGauge();
  private heapSampler: NodeJS.Timeout | null = null;
  /** Raw sockets past the pre-authentication deadline for good: they authenticated a document. */
  private readonly authenticatedSockets = new WeakSet<object>();
  /** Raw sockets whose valid token collab is still checking, and how many: past the deadline while it does. */
  private readonly checkingSockets = new WeakMap<object, number>();
  /** Upgraded sockets, by the key their request got (SOCKET_HEADER), and when, until they close. */
  private readonly upgradedSockets = new Map<string, { socket: Duplex; openedAt: number }>();
  /** Per-connection rate limits. */
  private readonly rates = new WeakMap<Connection<CollabContext>, { sync: TokenBucket; awareness: TokenBucket; dropped: boolean }>();
  /** Connections told that their document is too large to edit. */
  private readonly toldTooLarge = new WeakSet<Connection<CollabContext>>();
  private bufferCheck: NodeJS.Timeout | null = null;

  /** Documents with changes not stored yet. */
  private readonly dirty = new Set<string>();
  /** Loaded documents being purged (or whose row is gone): discard pending stores until they unload. */
  private readonly deleted = new Set<string>();
  /** Since when a document can't be stored, and when that last failed. */
  private readonly storeFailures = new Map<string, { since: number; last: number }>();
  private readonly storeRetries = new Map<string, number>();
  /** Applied changes by document, then by a key such as `patch:<suggestionId>` (a fast path, see AppliedChange). */
  private readonly applied = new Map<string, Map<string, AppliedChange>>();
  /** Versions of changes not stored yet, by document, in order; the next store writes them with the state. */
  private readonly pendingVersions = new Map<string, PendingVersion[]>();
  /** Applied-change rows not stored yet, by document; written with the state like versions. */
  private readonly pendingApplied = new Map<string, PendingApplied[]>();
  private shuttingDown = false;
  private shutdownPromise: Promise<void> | null = null;

  constructor(
    readonly settings: Settings,
    readonly db: Db,
    readonly pool: ConversionPool,
    readonly log: Logger,
    private readonly http: HttpHandler,
    internalHttp: HttpHandler,
    /** The service's instruments (Telemetry:*); they record into a no-op meter unless telemetry was started first. */
    readonly metrics: CollabMetrics = new CollabMetrics(),
  ) {
    this.policy = new VersionPolicy(settings.versionIdleMs, settings.versionMaxIntervalMs, (id) => this.autoVersionDue(id));
    this.connections = new ConnectionCounts(settings.maxConnectionsPerUser, settings.maxConnectionsPerUserPerDocument);

    // Full documents load from `document_states` and are stored there; reader documents are built from their full
    // document and never stored (C18).
    const persistence: Extension = {
      onLoadDocument: async ({ document, documentName: name }) => {
        const id = documentIdOf(name);
        if (!id) throw new Error('not a document name');
        if (kindOf(name) === 'view') return this.readers.load(document, id);
        const [state, registered] = await Promise.all([this.db.getState(id), this.db.registeredIds(id)]);
        if (state) Y.applyUpdate(document, state);
        // After the state: a patch is pending while its marks are in it (C20.3).
        this.registries.set(id, Registry.load(registered, document));
      },
      onStoreDocument: async ({ document, documentName: name }) => {
        if (kindOf(name) === 'doc') await this.store(document, name);
      },
    };

    this.server = new Server<CollabContext>({
      name: 'arxtic-collab',
      port: settings.port,
      address: settings.host,
      quiet: true,
      stopOnSignals: false,
      debounce: settings.saveDebounceMs,
      maxDebounce: settings.saveMaxDebounceMs,
      websocketOptions: { maxPayload: MAX_CLIENT_MESSAGE_BYTES },
      maxUnauthenticatedQueueSize: MAX_UNAUTHENTICATED_QUEUE_BYTES,
      extensions: [persistence],

      onUpgrade: async ({ request, socket }) => {
        // WebSockets only on /collab (C7): Hocuspocus would accept any path.
        if (pathOf(request.url) === '/collab' && !this.shuttingDown) {
          this.preAuthDeadline(request, socket);
          return;
        }
        const status = this.shuttingDown ? '503 Service Unavailable' : '404 Not Found';
        socket.write(`HTTP/1.1 ${status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n`);
        socket.destroy();
        // A falsy rejection ends the upgrade without Hocuspocus logging or handling it.
        throw null;
      },

      onRequest: async ({ request, response }) => {
        await this.http(this, request, response);
        throw null;
      },

      onAuthenticate: async (data) => this.authenticate(data.token, data.documentName, data.connectionConfig, data.requestHeaders),

      connected: async ({ connection, context, documentName: name }) => {
        const documentId = documentIdOf(name);
        // A revocation recorded while this connection was authenticating didn't see it: check again.
        const revoked = this.revokedReason(context);
        if (revoked) {
          this.log.info('connection refused', { reason: revoked, documentId });
          this.closeConnection(connection, 'access-changed');
          return;
        }
        // A reader document whose refresh failed takes nobody new: it unloads, and the next connection builds a fresh one.
        if (kindOf(name) === 'view' && documentId && this.readers.isBroken(documentId)) {
          this.closeConnection(connection, READER_REBUILT, RESUME_CODE);
          return;
        }
        // Authentications that ran at the same time all passed the check in authenticate: count for real now.
        const tooMany = context.userId && documentId ? this.connections.refusal(context.userId, documentId) : null;
        if (tooMany) {
          this.log.warn('connection refused', { reason: tooMany, documentId, userId: context.userId });
          this.closeConnection(connection, 'too-many-connections', LIMIT_CODE);
          return;
        }
        if (context.userId && documentId) connection.onClose(this.connections.add(context.userId, documentId));
        const socket = (connection.webSocket as { _socket?: unknown })._socket;
        if (typeof socket === 'object' && socket) this.authenticatedSockets.add(socket);
        // C6: a connection lives until its token expires, and at most Collab:MaxConnectionMinutes; the client then
        // reconnects with a fresh token.
        const untilExpiry = context.expiresAt !== undefined ? context.expiresAt * 1000 - Date.now() : Infinity;
        const expires = untilExpiry <= settings.maxConnectionMs;
        const timer = setTimeout(
          () => {
            this.log.info(expires ? 'token expired; closing its connection' : 'connection lifetime reached; closing it', { documentId, userId: context.userId });
            this.closeConnection(connection, expires ? 'token-expired' : 'connection-lifetime', RESUME_CODE);
          },
          Math.max(0, Math.min(untilExpiry, settings.maxConnectionMs)),
        );
        timer.unref();
        connection.onClose(() => clearTimeout(timer));
        if (kindOf(name) === 'doc' && documentId && this.sizes.overCap(documentId)) this.holdTooLarge(connection);
        this.log.info('connected', {
          documentId,
          kind: kindOf(name),
          userId: context.userId,
          access: context.access,
          readOnly: connection.readOnly,
        });
      },

      beforeHandleMessage: async ({ connection, documentName: name, update: message }) => {
        if (this.notReading(connection)) {
          throw { code: LIMIT_CODE, reason: 'too-slow' };
        }
        // A document over a size cap takes nothing more from clients (C7); read-only before the message applies.
        const id = documentIdOf(name);
        const main = mainIdOf(name);
        if (main && this.sizes.overCap(main)) this.holdTooLarge(connection);
        const kind = messageType(message);
        if (kind?.type === MESSAGE_SYNC && this.answerFirstSync(connection, connection.document, message, kind.at)) return;
        // Presence past its rate, or larger than any real one, is dropped before it is decoded: the message becomes
        // a QueryAwareness, which Hocuspocus answers with nothing.
        if (kind?.type !== MESSAGE_AWARENESS) return;
        const rate = this.rateOf(connection);
        const tooLarge = message.byteLength > MAX_AWARENESS_MESSAGE_BYTES;
        if (!tooLarge && rate.awareness.take()) return;
        if (!rate.dropped) {
          this.log.info(tooLarge ? 'dropping a presence update that is too large' : 'dropping presence updates from a connection that sends too many', {
            documentId: id,
            userId: connection.context?.userId,
            bytes: message.byteLength,
          });
        }
        rate.dropped = true;
        message[kind.at] = MESSAGE_QUERY_AWARENESS;
      },

      afterHandleMessage: async ({ connection, document, documentName: name }) => {
        const forged = this.forged.get(connection);
        if (forged) {
          this.forged.delete(connection);
          this.repairMarks(connection, document, forged);
        }
        // Pending updates emit no `update`, so the size caps don't see them: bound them here.
        const store = document.store;
        const pending = (store.pendingStructs?.update.byteLength ?? 0) + (store.pendingDs?.byteLength ?? 0);
        if (pending <= MAX_PENDING_UPDATE_BYTES) return;
        this.log.warn('dropping updates that cannot be applied, and closing the connection that sent them', {
          documentId: documentIdOf(name),
          userId: connection.context?.userId,
          pending,
        });
        store.pendingStructs = null;
        store.pendingDs = null;
        this.closeConnection(connection, 'unapplied-updates', LIMIT_CODE);
      },

      beforeSync: async ({ connection, type, payload, document, documentName: name }) => {
        const id = documentIdOf(name);
        const userId = connection.context?.userId;
        // SyncStep1 makes the service send what the client lacks: the whole document, for a new client. It is
        // limited per connection and per user and document (a client reconnecting in a loop). A read-only
        // connection's SyncStep2 or update is refused, after a check against the whole document state.
        if (type === 0 || connection.readOnly) {
          const allowed = this.rateOf(connection).sync.take() && (type !== 0 || !userId || this.userSyncRequests.take(`${userId} ${id}`));
          if (allowed) return;
          this.log.warn('closing a connection that asks for the document too often', { documentId: id, userId });
          this.closeConnection(connection, 'rate-limited', LIMIT_CODE);
          throw { code: LIMIT_CODE, reason: 'rate-limited' };
        }
        // An update to apply: checked first, since some can't be undone once applied (C7 "Document size caps").
        // Closing makes the connection read-only first, so Hocuspocus then declines the update itself. (Reader
        // documents take no updates: their connections are all read-only.)
        const main = mainIdOf(name);
        if (!main) return;
        const { refusal, forged } = this.admitUpdate(document, main, payload, connection.context);
        if (forged.length) this.forged.set(connection, forged);
        if (!refusal) return;
        this.log.warn('refusing an update', { documentId: id, userId, reason: refusal.reason, detail: refusal.detail, bytes: payload.byteLength });
        this.closeConnection(connection, refusal.reason, refusal.code);
      },

      onDisconnect: async ({ document, documentName: name, context }) => {
        if (context?.server) return;
        const id = mainIdOf(name);
        if (id && !(document.getConnections() as Connection<CollabContext>[]).some((c) => c.context?.access === 'suggest')) this.forgetSuggestOnly(id);
        this.log.debug('disconnected', { documentId: documentIdOf(name), userId: context?.userId });
      },

      beforeHandleAwareness: async (payload) => {
        try {
          const id = documentIdOf(payload.documentName);
          const kind = kindOf(payload.documentName);
          guardAwareness(payload, id && kind ? this.readers.mirroredInto(kind, id) : undefined);
          // An ID the document has changes of belongs to whoever wrote them, not to who names it first.
          const fresh = [...payload.states.keys()].filter((client) => !Y.getState(payload.document.store, client));
          if (id && kind === 'doc' && payload.connection) this.noteWriter(id, fresh, payload.context?.userId);
        } catch (e) {
          this.log.error('an awareness update could not be checked; dropped', errorFields(e));
          payload.states.clear();
          payload.removedClients.clear();
        }
      },

      afterLoadDocument: async ({ document, documentName: name }) => {
        const id = mainIdOf(name);
        if (!id) return;
        const change = this.sizes.measure(id, document, { atLoad: true });
        if (change) this.sizeChanged(document, id, change);
        document.on('update', (update: Uint8Array, origin: unknown) => this.onUpdate(document, id, update, origin));
        document.on('afterTransaction', (transaction: Y.Transaction) => {
          if (!transaction.local) mergeWhiteboards(transaction, { source: 'local' } satisfies LocalTransactionOrigin);
        });
      },

      beforeUnloadDocument: async ({ documentName: name }) => {
        const id = mainIdOf(name);
        if (id && (this.dirty.has(id) || this.hasPendingWrites(id)) && !this.deleted.has(id)) {
          // Changes that couldn't be stored (the database is unreachable) stay in memory until a retry stores them.
          this.log.warn('a document with changes not stored yet stays loaded', { documentId: id });
          throw {};
        }
      },

      afterUnloadDocument: async ({ documentName: name }) => {
        // A reader document lets go of its full document when its Y.Doc is destroyed (reader.ts).
        const id = mainIdOf(name);
        if (!id) return;
        this.dirty.delete(id);
        const erased = this.deleted.delete(id);
        this.storeFailures.delete(id);
        this.storeRetries.delete(id);
        this.applied.delete(id);
        this.registries.delete(id);
        this.forgetSuggestOnly(id);
        this.keepWriters(id, erased);
        this.sizes.forget(id);
        this.log.debug('unloaded', { documentId: id });
      },
    });
    this.hocuspocus = this.server.hocuspocus;
    this.metrics.observe({
      documents: () => {
        const loaded = { doc: 0, view: 0 };
        for (const name of this.hocuspocus.documents.keys()) {
          const kind = kindOf(name);
          if (kind) loaded[kind]++;
        }
        return loaded;
      },
      connections: () => this.hocuspocus.getConnectionsCount(),
      unstored: () => this.storeFailures.size,
      heapUsed: heapShare,
    });
    this.readers = new ReaderDocuments({
      hocuspocus: this.hocuspocus,
      log,
      debounceMs: settings.readerDebounceMs,
      maxWaitMs: settings.readerMaxWaitMs,
      failOnMarker: settings.testFaults.has('reader-refresh'),
      loadedOver: (id) => this.sizes.loadedOver(id),
      storedReaderContent: (id) => this.storedReaderContent(id),
      closeConnection: (connection, reason, code) => this.closeConnection(connection, reason, code),
    });
    this.internalServer = createServer((req, res) => void internalHttp(this, req, res));
  }

  /** Starts both listeners; returns their ports. */
  async listen(): Promise<{ port: number; internalPort: number }> {
    await this.server.listen();
    // A client that stops reading fills its send buffer from other people's edits too, not only its own requests.
    this.bufferCheck = setInterval(() => {
      for (const doc of this.hocuspocus.documents.values()) {
        for (const connection of doc.getConnections() as Connection<CollabContext>[]) this.notReading(connection);
      }
    }, BUFFER_CHECK_INTERVAL_MS);
    this.bufferCheck.unref();
    this.heapSampler = setInterval(() => this.heap.take(), HEAP_WINDOW_MS / 8);
    this.heapSampler.unref();
    await new Promise<void>((resolve, reject) => {
      this.internalServer.once('error', reject);
      this.internalServer.listen(this.settings.internalPort, this.settings.host, () => resolve());
    });
    const address = this.internalServer.address();
    return { port: this.server.address.port, internalPort: typeof address === 'object' && address ? address.port : this.settings.internalPort };
  }

  get isShuttingDown(): boolean {
    return this.shuttingDown;
  }

  // ---- connections ----------------------------------------------------------------------------------------

  /**
   * C6, C17: verifies the token, the document name and the document. A `view` token opens the reader document
   * (`view:<id>`), the others the full one (`doc:<id>`), where `edit` may write and `suggest` may write its own
   * suggestions (C20.3). A document in the trash serves everyone its reader view (C18.3).
   */
  private async authenticate(
    token: string,
    name: string,
    connectionConfig: { readOnly: boolean },
    requestHeaders: Headers,
  ): Promise<CollabContext> {
    let checked: ((authenticated: boolean) => void) | null = null;
    let authenticated = false;
    try {
      if (this.shuttingDown) throw new TokenRejected('the service is shutting down');
      const claims = await verifyCollabToken(token, name, this.settings.tokenSecret);
      // The limits that need no database come first, so a client reconnecting in a loop costs no lookup.
      const tooMany = this.connections.refusal(claims.userId, claims.documentId);
      if (tooMany) throw new TokenRejected(tooMany, 'too-many-connections');
      if (!this.userAuthentications.take(`${claims.userId} ${claims.documentId}`)) throw new TokenRejected('authenticating too often', 'rate-limited');
      // The client has done its part; what follows (the database, loading the document) is collab's.
      checked = this.checkingPastPreAuthDeadline(requestHeaders);
      const doc = await this.db.getDocument(claims.documentId);
      if (!doc) throw new TokenRejected('the document does not exist');
      // `ws` isn't required (C6), but when present it must be the document's workspace.
      if (claims.workspaceId && claims.workspaceId !== doc.workspaceId) throw new TokenRejected('the token is for another workspace');
      const revoked = this.revocations.check({
        documentId: doc.id,
        workspaceId: doc.workspaceId,
        userId: claims.userId,
        issuedAt: claims.issuedAt,
        issuedAtMs: claims.issuedAtMs,
      });
      if (revoked) throw new TokenRejected(revoked);
      if (!doc.hasState && !this.loaded(doc.id)) throw new TokenRejected('the document has no content yet');
      const trashed = doc.deletedAt !== null;
      if (trashed && claims.kind === 'doc') throw new TokenRejected('the document is in the trash: only its reader view is served');
      // Short of memory: no more documents are loaded (the client tries again later).
      if (!this.hocuspocus.documents.has(name) && this.heapUnderPressure()) throw new TokenRejected('the heap is nearly full', 'unavailable');
      const readOnly = claims.access !== 'edit' && claims.access !== 'suggest';
      if (readOnly) connectionConfig.readOnly = true;
      authenticated = true;
      return {
        userId: claims.userId,
        documentId: claims.documentId,
        workspaceId: doc.workspaceId,
        issuedAt: claims.issuedAt,
        issuedAtMs: claims.issuedAtMs,
        expiresAt: claims.expiresAt,
        access: claims.access,
        kind: claims.kind,
        guest: claims.guest,
        readOnly,
        name: claims.name,
        color: claims.color,
      };
    } catch (e) {
      if (e instanceof TokenRejected) {
        this.log.info('connection refused', { reason: e.message, documentName: name.slice(0, 80) });
        this.metrics.closed(e.clientReason);
        // No message: Hocuspocus would log it again. The client sees only "permission-denied" (or the limit).
        throw { reason: e.clientReason };
      }
      this.log.error('authentication failed', { documentName: name.slice(0, 80), ...errorFields(e) });
      this.metrics.closed('unavailable');
      throw { reason: 'unavailable' };
    } finally {
      checked?.(authenticated);
    }
  }

  private revokedReason(context: CollabContext | undefined): string | null {
    if (!context?.userId || !context.documentId || !context.workspaceId || context.issuedAt === undefined) return null;
    return this.revocations.check({
      documentId: context.documentId,
      workspaceId: context.workspaceId,
      userId: context.userId,
      issuedAt: context.issuedAt,
      issuedAtMs: context.issuedAtMs,
    });
  }

  /**
   * Closes a connection so it can't write again (C7 "Closing really closes"): read-only first, so nothing still
   * queued or in flight is applied; then Hocuspocus's close, which takes it off the document and out of presence
   * at once; then the socket, cut off after a short grace if the client ignores the close (or can't read it). The
   * provider reconnects and authenticates with a fresh token.
   */
  private closeConnection(connection: Connection<CollabContext>, reason: string, code = ACCESS_CHANGED_CODE): void {
    this.metrics.closed(reason);
    connection.readOnly = true;
    try {
      connection.close({ code, reason });
    } catch (e) {
      this.log.warn('closing a connection failed', errorFields(e));
    }
    const socket = connection.webSocket as WebSocketLike & { terminate?: () => void };
    try {
      socket.close(code, reason);
    } catch {
      // Already closed.
    }
    setTimeout(() => {
      if (socket.readyState === 3) return;
      try {
        socket.terminate?.();
      } catch {
        // Already gone.
      }
    }, CLOSE_GRACE_MS).unref();
  }

  /**
   * Closes the connections matching `match` on one document (its full document and its reader document), or on
   * every loaded document.
   */
  private closeWhere(match: (context: CollabContext) => boolean, documentId?: string): number {
    const docs = documentId
      ? [this.hocuspocus.documents.get(documentName(documentId)), this.hocuspocus.documents.get(readerName(documentId))]
      : [...this.hocuspocus.documents.values()];
    let closed = 0;
    for (const doc of docs) {
      if (!doc) continue;
      for (const connection of doc.getConnections() as Connection<CollabContext>[]) {
        if (!match(connection.context ?? {})) continue;
        this.closeConnection(connection, 'access-changed');
        closed++;
      }
    }
    return closed;
  }

  /**
   * C7 disconnect: refuses the document's tokens (one user's, or everyone's) issued before `issuedBeforeMs` (the
   * API's time of the change; now without one) and closes the connections holding them. A connection opened with a
   * token issued after the change already has the new access, and stays (a late retry doesn't close it). Returns
   * how many were closed.
   */
  disconnectDocument(documentId: string, userId?: string, issuedBeforeMs?: number): number {
    this.revocations.revokeDocument(documentId, userId, issuedBeforeMs);
    return this.closeWhere((c) => (!userId || c.userId === userId) && this.revokedReason(c) !== null, documentId);
  }

  /** C7 disconnect for several users at once (a link revoked: everyone it let in, C16.7). */
  disconnectDocumentUsers(documentId: string, userIds: string[], issuedBeforeMs?: number): number {
    for (const userId of userIds) this.revocations.revokeDocument(documentId, userId, issuedBeforeMs);
    const users = new Set(userIds);
    return this.closeWhere((c) => c.userId !== undefined && users.has(c.userId) && this.revokedReason(c) !== null, documentId);
  }

  /**
   * C7 workspace disconnect: a user's tokens issued before `issuedBeforeMs` are refused, and the connections holding
   * them closed, on every document of the workspace.
   */
  disconnectWorkspaceUser(workspaceId: string, userId: string, issuedBeforeMs?: number): number {
    this.revocations.revokeWorkspaceUser(workspaceId, userId, issuedBeforeMs);
    return this.closeWhere((c) => c.workspaceId === workspaceId && c.userId === userId && this.revokedReason(c) !== null);
  }

  /** Closes every connection to a document (its row is gone); no revocation needed, auth refuses it anyway. */
  private closeConnections(documentId: string): void {
    this.closeWhere(() => true, documentId);
  }

  /**
   * A socket that hasn't shown a valid token within PRE_AUTH_DEADLINE_MS of its upgrade is cut off, however much it
   * sends (Hocuspocus's own deadline is its idle timeout, a minute). The deadline is the client's: the time collab
   * then takes to check the document and load it doesn't count, so a slow database delays a connection instead of
   * cutting it off, and its reconnects don't add to the load. The request gets a key in SOCKET_HEADER for that; the
   * headers Hocuspocus passes to authentication are read from this request after this hook (Hocuspocus 4, through
   * crossws; limits.test.ts's slow-database case fails if that changes).
   */
  private preAuthDeadline(request: IncomingMessage, socket: Duplex): void {
    const key = randomUUID();
    request.headers[SOCKET_HEADER] = key;
    this.upgradedSockets.set(key, { socket, openedAt: Date.now() });
    const timer = setTimeout(() => this.closeIfNotAuthenticated(socket), PRE_AUTH_DEADLINE_MS);
    timer.unref();
    socket.once('close', () => {
      clearTimeout(timer);
      this.upgradedSockets.delete(key);
    });
  }

  private closeIfNotAuthenticated(socket: Duplex): void {
    if (this.authenticatedSockets.has(socket) || (this.checkingSockets.get(socket) ?? 0) > 0 || socket.destroyed) return;
    this.log.info('closing a connection that did not authenticate in time');
    socket.destroy();
  }

  /**
   * The socket a verified token came on is past the pre-authentication deadline while collab checks the document.
   * Returns what to call once that is done: an authenticated socket stays past it (loading the document is collab's
   * time too); one whose token was then refused is back under the deadline, and is closed at once if the deadline has
   * passed.
   */
  private checkingPastPreAuthDeadline(requestHeaders: Headers): (authenticated: boolean) => void {
    const key = requestHeaders.get(SOCKET_HEADER);
    const upgraded = key ? this.upgradedSockets.get(key) : undefined;
    if (!upgraded) return () => {};
    const { socket, openedAt } = upgraded;
    this.checkingSockets.set(socket, (this.checkingSockets.get(socket) ?? 0) + 1);
    return (authenticated) => {
      if (authenticated) this.authenticatedSockets.add(socket);
      const left = (this.checkingSockets.get(socket) ?? 1) - 1;
      if (left > 0) this.checkingSockets.set(socket, left);
      else this.checkingSockets.delete(socket);
      if (Date.now() - openedAt >= PRE_AUTH_DEADLINE_MS) this.closeIfNotAuthenticated(socket);
    };
  }

  /** Whether a connection isn't reading what is sent to it (it is then closed). */
  private notReading(connection: Connection<CollabContext>): boolean {
    const buffered = (connection.webSocket as { bufferedAmount?: number }).bufferedAmount ?? 0;
    if (buffered <= MAX_BUFFERED_BYTES) return false;
    this.log.warn('closing a connection that does not read what is sent to it', {
      documentId: connection.context?.documentId,
      userId: connection.context?.userId,
      buffered,
    });
    this.closeConnection(connection, 'too-slow', LIMIT_CODE);
    return true;
  }

  /**
   * Above Collab:HeapGuardPercent of the heap, averaged over a short window, documents aren't loaded and don't grow
   * (C7). Halfway from there to the limit, at once.
   */
  heapUnderPressure(): boolean {
    const guard = this.settings.heapGuard;
    const { over, share } = this.heap.over(guard, guard + (1 - guard) / 2);
    if (!over) return false;
    if (Date.now() - this.heapLoggedAt > 60_000) {
      this.heapLoggedAt = Date.now();
      this.log.warn('the heap is nearly full: refusing to load documents or let them grow', { share: Math.round(share * 100) / 100 });
    }
    return true;
  }

  /**
   * Why a client's update must be refused before it is applied, with the close code, or null: it would nest types
   * past the depth cap, or take the document past a size cap, or grow it while the heap is nearly full, or change
   * more than the person's own suggestions when they can only suggest, or can't be read. In the same pass, the marks it sets that the
   * mark policy disallows (C20.3), which a repair removes once it is applied.
   */
  private admitUpdate(
    document: Document,
    id: string,
    update: Uint8Array,
    context: CollabContext | undefined,
  ): { refusal: { code: number; reason: string; detail?: string } | null; forged: Forged[] } {
    const shape = inspectUpdate(document, update);
    // Never left to Yjs: an update is taken whole or not at all.
    if (!shape) return { refusal: { code: LIMIT_CODE, reason: 'malformed-text', detail: 'an update that ends early or is damaged' }, forged: [] };
    if (shape.depth > MAX_DOCUMENT_DEPTH) return { refusal: { code: LIMIT_CODE, reason: 'too-deep', detail: `more than ${MAX_DOCUMENT_DEPTH} levels` }, forged: [] };
    if (shape.malformedText) return { refusal: { code: LIMIT_CODE, reason: 'malformed-text', detail: 'NUL, a lone UTF-16 surrogate or a __proto__ key' }, forged: [] };
    const cap = this.sizes.admit(id, document, shape, update.byteLength);
    if (cap) return { refusal: { code: TOO_LARGE_CODE, reason: 'too-large', detail: cap }, forged: [] };
    if (shape.structs > 0 && this.heapUnderPressure()) return { refusal: { code: TRY_AGAIN_CODE, reason: 'try-again' }, forged: [] };
    const registry = this.registries.get(id) ?? new Registry();
    const userId = context?.userId;
    if (context?.access === 'suggest' && !(shape.plain && this.writesAs(id, shape.clients, userId) && this.onlySuggests(document, id, update, userId ?? '', registry))) {
      return { refusal: { code: LIMIT_CODE, reason: 'not-a-suggestion' }, forged: [] };
    }
    this.noteWriter(id, shape.clients, userId);
    // The fast path: no suggestion or comment mark set (ordinary typing).
    if (!shape.guarded.length) return { refusal: null, forged: [] };
    return { refusal: null, forged: forgedMarks(document, shape.guarded, registry, userId) };
  }

  /** Whether an update changes only the person's own suggestions (C20.3, suggest-only.ts). */
  private onlySuggests(document: Document, id: string, update: Uint8Array, userId: string, registry: Registry): boolean {
    let check = this.suggestOnly.get(id);
    if (!check) this.suggestOnly.set(id, (check = new SuggestOnly(document)));
    let allowed = false;
    try {
      allowed = check.allows(update, userId, (suggestion) => typeof suggestion === 'string' && registry.personOf(suggestion) === userId);
    } catch (e) {
      this.log.warn('an update could not be checked; refused', { documentId: id, userId, ...errorFields(e) });
    }
    // The check's copy has the update now, and the document won't.
    if (!allowed) this.forgetSuggestOnly(id);
    return allowed;
  }

  /**
   * Whether none of the Yjs client IDs is somebody else's: a client ID numbers one client's changes, also those it
   * hasn't sent yet.
   */
  private writesAs(documentId: string, clients: Iterable<number>, userId: string | undefined): boolean {
    const writers = this.writers.get(documentId);
    return !writers || [...clients].every((client) => (writers.get(client) ?? userId) === userId);
  }

  /** Remembers who writes under a Yjs client ID, from the first time they announce it or write with it. */
  private noteWriter(documentId: string, clients: Iterable<number>, userId: string | undefined): void {
    let writers = this.writers.get(documentId);
    if (!writers) this.writers.set(documentId, (writers = new Map()));
    for (const client of clients) if (userId && !writers.has(client)) writers.set(client, userId);
  }

  /** Somebody can still be away with changes to send when the document unloads: the last ones' writers are kept. */
  private keepWriters(documentId: string, erased: boolean): void {
    const writers = this.writers.get(documentId);
    this.writers.delete(documentId);
    if (writers && !erased) this.writers.set(documentId, writers);
    if (this.writers.size <= MAX_WRITERS_KEPT) return;
    const unloaded = [...this.writers.keys()].find((id) => !this.hocuspocus.documents.has(documentName(id)));
    if (unloaded) this.writers.delete(unloaded);
  }

  private forgetSuggestOnly(id: string): void {
    this.suggestOnly.get(id)?.destroy();
    this.suggestOnly.delete(id);
  }

  /**
   * Removes the marks a connection's just-applied update set that the policy disallows (C20.3), and closes a
   * connection that needs more than MAX_REPAIRS_PER_MINUTE repairs with 4429 `forged-marks`.
   */
  private repairMarks(connection: Connection<CollabContext>, document: Document, forged: Forged[]): void {
    const removed = repairForged(document, forged);
    if (!removed) return;
    const documentId = mainIdOf(document.name);
    const userId = connection.context?.userId;
    this.log.warn('removed suggestion or comment marks a client wrote without the right', {
      documentId,
      userId,
      removed,
      marks: [...new Set(forged.map((f) => f.mark))],
    });
    let count = this.repairs.get(connection);
    if (!count) this.repairs.set(connection, (count = new RepairCount()));
    if (!count.note()) return;
    this.log.warn('closing a connection that keeps writing marks it may not', { documentId, userId });
    this.closeConnection(connection, 'forged-marks', LIMIT_CODE);
  }

  /**
   * Adds an ID clients may write into a loaded document's marks (C20.3), once its change is applied. A patch's is
   * written only while it is pending: `pending` false for a direct patch.
   */
  registerId(documentId: string, kind: RegisteredKind, id: string, userId?: string, pending = true): void {
    this.registries.get(documentId)?.add(kind, id, userId, pending);
  }

  /** Suggestions collab resolved all of (accepted, rejected, superseded): clients may no longer write their IDs (C20.3). */
  resolveIds(documentId: string, ids: Iterable<string>): void {
    const registry = this.registries.get(documentId);
    if (registry) for (const id of ids) registry.resolve(id);
  }

  /** A suggestion whose accept or reject is taken back: clients may write its ID again (C20.3). */
  reopenId(documentId: string, id: string): void {
    this.registries.get(documentId)?.reopen(id);
  }

  /** Whether an ID is a person's suggestion registered on a loaded document (C20.3). */
  isPersonSuggestion(documentId: string, id: string): boolean {
    return this.registries.get(documentId)?.isPerson(id) === true;
  }

  /**
   * A new client's SyncStep1 (an empty state vector: it holds nothing) asks for the whole document. It is answered
   * here, as Hocuspocus would (the server's SyncStep1, then SyncStep2), with the encoding cached since the document
   * last changed (encoding.ts), and the message becomes a QueryAwareness, which Hocuspocus answers with nothing. The
   * same rate limits apply as in beforeSync. Returns whether it answered.
   */
  private answerFirstSync(connection: Connection<CollabContext>, document: Document, message: Uint8Array, at: number): boolean {
    const decoder = decoding.createDecoder(message.subarray(at));
    try {
      decoding.readVarUint(decoder); // Sync
      if (decoding.readVarUint(decoder) !== SYNC_STEP_1) return false;
      const vector = decoding.readVarUint8Array(decoder);
      if (vector.length !== 1 || vector[0] !== 0) return false;
    } catch {
      return false;
    }
    const id = documentIdOf(document.name);
    const userId = connection.context?.userId;
    if (!(this.rateOf(connection).sync.take() && (!userId || this.userSyncRequests.take(`${userId} ${id}`)))) {
      this.log.warn('closing a connection that asks for the document too often', { documentId: id, userId });
      this.closeConnection(connection, 'rate-limited', LIMIT_CODE);
      throw { code: LIMIT_CODE, reason: 'rate-limited' };
    }
    const reply = (write: (e: encoding.Encoder) => void) => {
      const e = encoding.createEncoder();
      encoding.writeVarString(e, connection.messageAddress);
      encoding.writeVarUint(e, MESSAGE_SYNC);
      write(e);
      connection.send(encoding.toUint8Array(e));
    };
    // In Hocuspocus's order on a connection: the server's own SyncStep1 first, then SyncStep2 with the whole state
    // (what y-protocols' readSyncStep1 writes for an empty state vector). A client counts itself synced on the
    // SyncStep2, so it has answered the SyncStep1 by then, and doesn't send its first edits twice.
    reply((e) => syncProtocol.writeSyncStep1(e, document));
    reply((e) => {
      encoding.writeVarUint(e, syncProtocol.messageYjsSyncStep2);
      encoding.writeVarUint8Array(e, encodedState(document));
    });
    message[at] = MESSAGE_QUERY_AWARENESS;
    return true;
  }

  private rateOf(connection: Connection<CollabContext>): { sync: TokenBucket; awareness: TokenBucket; dropped: boolean } {
    let rate = this.rates.get(connection);
    if (!rate) this.rates.set(connection, (rate = { sync: new TokenBucket(SYNC_REQUESTS), awareness: new TokenBucket(AWARENESS_UPDATES), dropped: false }));
    return rate;
  }

  /** Makes a connection to a document over a size cap read-only, and tells it why (once). */
  private holdTooLarge(connection: Connection<CollabContext>): void {
    connection.readOnly = true;
    if (this.toldTooLarge.has(connection)) return;
    this.toldTooLarge.add(connection);
    connection.sendStateless(TOO_LARGE_NOTICE);
  }

  /**
   * A document went over a size cap: every connection becomes read-only and is told why. Or it is under the caps
   * again: its connections are closed so they reconnect, editors with their own access back, and send what was
   * refused meanwhile.
   */
  private sizeChanged(document: Document, id: string, change: NonNullable<SizeChange>): void {
    const connections = document.getConnections() as Connection<CollabContext>[];
    if (change.over) {
      this.log.warn('a document is too large: read-only for everyone until it is smaller', { documentId: id, cap: change.over, ...change.size });
      for (const connection of connections) this.holdTooLarge(connection);
      return;
    }
    this.log.info('a document is within its size caps again: editable', { documentId: id, ...change.size });
    for (const connection of connections) this.closeConnection(connection, 'document-editable', RESUME_CODE);
  }

  // ---- persistence ----------------------------------------------------------------------------------------

  private onUpdate(document: Document, id: string, update: Uint8Array, origin: unknown): void {
    this.suggestOnly.get(id)?.follow(update);
    const change = this.sizes.noteUpdate(id, document, update.byteLength);
    if (change) this.sizeChanged(document, id, change);
    if (shouldSkipStoreHooks(origin)) return;
    this.dirty.add(id);
    if (isTransactionOrigin(origin) && origin.source === 'connection') {
      const userId = (origin.connection.context as CollabContext | undefined)?.userId;
      if (userId) {
        this.edits.record(id, userId);
        this.policy.noteEdit(id, userId);
      }
    }
  }

  /**
   * The Database extension's store: the state, the projection (built after repairing block IDs, which are
   * written back to the document first) and the last edit, in one SQL transaction. The document is measured
   * against the size caps too.
   */
  private async store(document: Document, name: string): Promise<void> {
    const id = mainIdOf(name);
    if (!id) return;
    if (this.deleted.has(id)) {
      this.dirty.delete(id);
      return;
    }
    const versions = [...(this.pendingVersions.get(id) ?? [])];
    const applied = [...(this.pendingApplied.get(id) ?? [])];
    if (!this.dirty.has(id) && !versions.length && !applied.length) return;
    this.dirty.delete(id);
    const edit = this.edits.take(id);
    const started = performance.now();
    try {
      // Encoded only when there is something to store.
      const encoded = encodedState(document);
      const size = this.sizes.measure(id, document, { stateBytes: encoded.byteLength });
      if (size) this.sizeChanged(document, id, size);
      // A document over a size cap since it was loaded isn't read or projected again (it may be far past one, or
      // nested deeper than doc-core reads); only a restore changes it, and that store projects the restored content.
      if (this.sizes.loadedOver(id) && !versions.length && !applied.length) {
        this.log.info('a document over its size caps is not projected again; only a restore changes it', { documentId: id });
        return;
      }
      // Block IDs a client left missing or duplicated get one on their elements, in one go with the read, so nothing
      // changes the Y.Doc in between. Only attributes are written: never a repaired structure (writing doc-core's
      // repair back could delete a subtree too deep for Yjs to delete).
      let repaired = 0;
      document.transact(() => {
        repaired = assignYBlockIds(document, { limit: MAX_ID_REPAIRS });
      }, { source: 'local', skipStoreHooks: true } satisfies LocalTransactionOrigin);
      // Stored with this state, so the repair needs no store of its own.
      const state = repaired ? encodedState(document) : encoded;
      if (repaired) {
        this.log.info('repaired block IDs a client wrote', { documentId: id, blocks: repaired });
        // Capped: the rest are repaired by another store.
        if (repaired >= MAX_ID_REPAIRS) this.scheduleRepair(document, id);
      }
      // The rest works on that snapshot of the state. A large document is projected in the conversion pool; a small
      // one here, with a turn for other documents' messages before it.
      const parts = await this.partsOf(id, state, () => yDocToNode(document));
      const refs = await this.db.store({
        documentId: id,
        state,
        projectionJson: parts.projection,
        stateHash: parts.stateHash,
        markdown: parts.markdown,
        plainText: parts.plainText,
        sectionIds: parts.sectionIds,
        wordCount: parts.wordCount,
        lastEdit: edit,
      }, versions, applied.map((a) => a.record));
      versions.forEach((v, i) => (v.ref = refs[i]));
      applied.forEach((a) => (a.stored = true));
      this.dropPending(id, versions, applied);
      this.storeFailures.delete(id);
      this.storeRetries.delete(id);
      this.metrics.stored('stored', (performance.now() - started) / 1000);
      this.log.debug('stored', { documentId: id, bytes: state.byteLength, blocks: parts.blocks, ms: Math.round(performance.now() - started) });
    } catch (e) {
      this.dirty.add(id);
      if (edit) this.edits.restore(id, edit);
      if (isForeignKeyViolation(e)) {
        // The documents row is gone (deleted permanently): nothing can be stored for it.
        this.metrics.stored('deleted', (performance.now() - started) / 1000);
        this.log.info('the document was deleted; its changes are dropped', { documentId: id });
        this.forgetDocument(id);
        this.closeConnections(id);
        return;
      }
      const now = Date.now();
      const since = this.storeFailures.get(id)?.since ?? now;
      this.storeFailures.set(id, { since, last: now });
      this.metrics.stored('failed', (performance.now() - started) / 1000);
      const level = now - since < UNSTORED_PATIENCE_MS ? 'warn' : 'error';
      this.log[level]('storing a document failed; it stays in memory and is retried', { documentId: id, ...errorFields(e) });
      this.scheduleStoreRetry(document, id);
    }
  }

  /**
   * The store's columns for a state: off the event loop at OFF_THREAD_STATE_BYTES and above, else
   * here from `read` (the live document, read now, before anything changes it). With no worker for it (the pool busy
   * or restarting) it is done here instead. A document that takes a worker more than its time or memory would hold
   * up or stop every document here: its save fails, and is tried again.
   */
  private async partsOf(id: string, state: Uint8Array, read: () => PMNode): Promise<StoreParts> {
    if (state.byteLength < OFF_THREAD_STATE_BYTES) {
      const node = read();
      await nextTurn();
      return storeParts(node);
    }
    try {
      return await this.pool.run<StoreParts>('projectState', [state]);
    } catch (e) {
      if (!(e instanceof ConversionError) || e.kind === 'timeout' || e.kind === 'memory') throw e;
      this.log.warn('projecting a large document off the event loop failed; projecting it here', { documentId: id, kind: e.kind, bytes: state.byteLength });
      const ydoc = new Y.Doc();
      try {
        Y.applyUpdate(ydoc, state);
        return storeParts(yDocToNode(ydoc));
      } finally {
        ydoc.destroy();
      }
    }
  }

  /**
   * Stores a new document that nobody has loaded (POST /internal/documents): built whole in the conversion pool
   * (CreatedState), written here in one SQL transaction with its version 1 and its `Create` row. Nothing is in memory
   * after it: a failure stores nothing, and the same request can simply be sent again (503).
   */
  async storeCreated(id: string, created: CreatedState, reason: 'Created' | 'Import'): Promise<VersionRef> {
    const started = performance.now();
    try {
      const [ref] = await this.db.store(
        {
          documentId: id,
          state: created.state,
          projectionJson: created.projection,
          stateHash: created.stateHash,
          markdown: created.markdown,
          plainText: created.plainText,
          sectionIds: created.sectionIds,
          wordCount: created.wordCount,
          lastEdit: null,
        },
        [{ id: randomUUID(), record: { reason, snapshot: { state: created.state, content: null, contentJson: created.content, markdown: created.markdown }, editors: [] } }],
        [{ changeId: id, kind: 'Create', mode: null }],
      );
      this.log.debug('stored', { documentId: id, bytes: created.state.byteLength, blocks: created.blocks, ms: Math.round(performance.now() - started) });
      return ref!;
    } catch (e) {
      if (isForeignKeyViolation(e)) throw new HttpError(404, 'not-found', 'The documents row must exist before its content is created.');
      this.log.error('storing a new document failed; nothing was stored', { documentId: id, ...errorFields(e) });
      throw new HttpError(503, 'unavailable', 'The document could not be stored; nothing was created. Retry the same request.');
    }
  }

  /** Stores the document again soon, for the block IDs a capped repair left (any change marks it dirty too). */
  private scheduleRepair(document: Document, id: string): void {
    setTimeout(() => {
      if (this.hocuspocus.documents.get(document.name) !== document || this.deleted.has(id)) return;
      this.dirty.add(id);
      void this.storeNow(document);
    }, this.settings.saveDebounceMs).unref();
  }

  private scheduleStoreRetry(document: Document, id: string): void {
    const attempt = (this.storeRetries.get(id) ?? 0) + 1;
    this.storeRetries.set(id, attempt);
    const delay = Math.min(60_000, 1000 * 2 ** Math.min(attempt, 6));
    setTimeout(() => {
      if (this.hocuspocus.documents.get(document.name) !== document || !this.dirty.has(id)) return;
      void this.hocuspocus.storeDocumentHooks(
        document,
        {
          clientsCount: document.getConnectionsCount(),
          document,
          documentName: document.name,
          instance: this.hocuspocus,
          lastContext: {},
          lastTransactionOrigin: { source: 'local' },
        },
        true,
      );
    }, delay).unref();
  }

  private dropPending(id: string, versions: PendingVersion[], applied: PendingApplied[]): void {
    const leftVersions = (this.pendingVersions.get(id) ?? []).filter((v) => !versions.includes(v));
    if (leftVersions.length) this.pendingVersions.set(id, leftVersions);
    else this.pendingVersions.delete(id);
    const leftApplied = (this.pendingApplied.get(id) ?? []).filter((a) => !applied.includes(a));
    if (leftApplied.length) this.pendingApplied.set(id, leftApplied);
    else this.pendingApplied.delete(id);
  }

  private hasPendingWrites(id: string): boolean {
    return !!(this.pendingVersions.get(id)?.length || this.pendingApplied.get(id)?.length);
  }

  /** A queued (not yet stored) applied-change row for this change, if any. */
  hasPendingApplied(id: string, changeId: string, kind: AppliedChangeRecord['kind']): boolean {
    return (this.pendingApplied.get(id) ?? []).some((a) => a.record.changeId === changeId && a.record.kind === kind);
  }

  /** A queued (not yet stored) version matching `match`, if any. */
  hasPendingVersion(id: string, match: (v: VersionRecord) => boolean): boolean {
    return (this.pendingVersions.get(id) ?? []).some((v) => match(v.record));
  }

  /**
   * Stores a loaded document now if it has a change or versions waiting (a retry after a 503). Returns whether
   * everything is stored afterwards.
   */
  async flush(id: string): Promise<boolean> {
    const doc = this.loaded(id);
    if (doc && (this.dirty.has(id) || this.hasPendingWrites(id) || !this.isStored(id))) await this.storeNow(doc);
    return this.isStored(id) && !this.hasPendingWrites(id);
  }

  /** Stores a document now (a retry after a failure); resolves when the attempt is done. */
  async storeNow(document: Document): Promise<void> {
    await this.hocuspocus.storeDocumentHooks(
      document,
      {
        clientsCount: document.getConnectionsCount(),
        document,
        documentName: document.name,
        instance: this.hocuspocus,
        lastContext: {},
        lastTransactionOrigin: { source: 'local' },
      },
      true,
    );
  }

  /** Whether the document's latest change is stored: no store has failed since the last that succeeded. */
  isStored(id: string): boolean {
    return !this.storeFailures.has(id);
  }

  /** The remembered result of a change, while its document is loaded (a fast path). */
  appliedResult(id: string, key: string): AppliedChange | undefined {
    return this.applied.get(id)?.get(key);
  }

  /** Remembers a change's result while its document is loaded. */
  rememberApplied(id: string, key: string, change: AppliedChange): void {
    if (!this.loaded(id)) return;
    let byKey = this.applied.get(id);
    if (!byKey) this.applied.set(id, (byKey = new Map()));
    byKey.set(key, change);
  }

  /** Forgets the remembered results whose key starts with `prefix`: what they did was taken back. */
  forgetApplied(id: string, prefix: string): void {
    const byKey = this.applied.get(id);
    for (const key of byKey?.keys() ?? []) if (key.startsWith(prefix)) byKey!.delete(key);
  }

  /** Stops storing a document and drops what's pending for it (it was deleted). */
  private forgetDocument(id: string): void {
    // Only a loaded document gets an afterUnloadDocument hook to clear this flag. The API may fail to
    // delete the row after the unload, in which case a later restore must be able to store fresh edits.
    if (this.loaded(id)) this.deleted.add(id);
    this.dirty.delete(id);
    this.pendingVersions.delete(id);
    this.pendingApplied.delete(id);
    this.edits.forget(id);
    this.policy.forget(id);
  }

  /** C7 DELETE: closes connections and unloads the document without storing it. Rows stay for the API. */
  async unloadDocument(id: string): Promise<void> {
    const name = documentName(id);
    this.forgetDocument(id);
    this.revocations.revokeDocument(id);
    this.closeConnections(id);
    // Its reader document holds a connection to it until it unloads.
    this.readers.close(id);
    this.dropRenders(id);
    // A store still debounced would hold the document in memory; run it now (it stores nothing for a deleted one).
    void this.hocuspocus.debouncer.executeNow(`onStoreDocument-${name}`);
    const deadline = Date.now() + 5000;
    for (;;) {
      const doc = this.hocuspocus.documents.get(name);
      if (!doc) break;
      if (doc.getConnectionsCount() === 0) {
        await this.hocuspocus.unloadDocument(doc);
        if (!this.hocuspocus.documents.has(name)) break;
      }
      if (Date.now() > deadline) {
        this.log.warn('a deleted document is still in use; it unloads when its last connection closes', { documentId: id });
        break;
      }
      await new Promise((r) => setTimeout(r, 25));
    }
  }

  // ---- reading --------------------------------------------------------------------------------------------

  loaded(id: string): Document | undefined {
    return this.hocuspocus.documents.get(documentName(id));
  }

  /**
   * The document row, for a request on it: 404 when it doesn't exist or has no content, 409 for a change to a
   * document in the trash (trashed documents are read-only, C12).
   */
  async requireDocument(id: string, opts: { forChange: boolean }): Promise<DocumentRow> {
    const row = await this.db.getDocument(id);
    if (!row) throw new HttpError(404, 'not-found', 'The document does not exist.');
    if (!row.hasState && !this.loaded(id)) throw new HttpError(404, 'not-found', 'The document has no content.');
    if (opts.forChange && row.deletedAt) throw new HttpError(409, 'conflict', 'The document is in the trash, so it is read-only.');
    return row;
  }

  /** The projection, from the live document when it's loaded (C7), else as stored (also for one over its caps). */
  async projection(id: string): Promise<Projection | null> {
    const json = await this.projectionJson(id);
    return json === null ? null : (JSON.parse(json) as Projection);
  }

  /** The projection as JSON text: a large live document's built off the event loop. */
  async projectionJson(id: string): Promise<string | null> {
    const doc = this.loaded(id);
    if (doc && !this.sizes.loadedOver(id)) {
      const state = encodedState(doc);
      if (state.byteLength < OFF_THREAD_STATE_BYTES) return JSON.stringify(buildProjection(yDocToNode(doc)));
      return (await this.partsOf(id, state, () => yDocToNode(doc))).projection;
    }
    const stored = await this.db.getProjection(id);
    return stored === null ? null : JSON.stringify(stored);
  }

  /**
   * The reader view of a document over its size caps (its reader document is built once from it, C18.3): its stored
   * accepted Markdown, converted off the event loop. The full document isn't read again: it may be far past a cap.
   */
  async storedReaderContent(id: string): Promise<PMNode> {
    const markdown = (await this.db.getStoredMarkdown(id)) ?? '';
    const json = await this.pool.run<JSONContent>('importContent', ['md', markdown]);
    const node = schema.nodeFromJSON(json);
    node.check();
    return readerView(node);
  }

  /**
   * A document's render (C21, C42.2): its reader or public view as JSON with its renderHash, serialized as the internal
   * API answers it; with `sectionId`, that view cut down to one live section's children (null when the view has no
   * attached node for the section). From the live document when it is loaded, else from the stored state (off the event
   * loop), and for a document over its size caps from its stored accepted Markdown. Renders are kept per (document,
   * view, section, stateHash, renderHash). The full hash must match even if only hidden content changed.
   */
  async render(id: string, view: RenderView, sectionId: string | null): Promise<{ body: string; renderHash: string; cached: boolean } | null> {
    const live = this.loaded(id);
    const liveState = live && !this.sizes.loadedOver(id) ? encodedState(live) : null;
    let rendered: RenderResult | null;
    if (live && liveState && liveState.byteLength < OFF_THREAD_STATE_BYTES) {
      rendered = renderOf(yDocToNode(live), view, sectionId);
    } else if (liveState) {
      // A large live document: rendered off the event loop from its current state.
      rendered = await this.pool.run<RenderResult | null>('render', [liveState, view, sectionId]);
    } else if (live) {
      rendered = renderOf(await this.storedReaderContent(id), view, sectionId);
    } else {
      const state = await this.db.getState(id);
      if (!state) throw new HttpError(404, 'not-found', 'The document has no content.');
      rendered = await this.pool.run<RenderResult | null>('render', [state, view, sectionId]);
    }
    if (!rendered) return null;
    const hash = rendered.renderHash;
    const key = `${id} ${view} ${sectionId ?? '-'} ${rendered.stateHash} ${hash}`;
    const cached = this.renders.get(key);
    if (cached !== undefined) {
      this.renders.delete(key);
      this.renders.set(key, cached);
      return { body: cached, renderHash: hash, cached: true };
    }
    // The content is already JSON text.
    const body = `{"render":{"content":${rendered.content},"stateHash":${JSON.stringify(rendered.stateHash)},"renderHash":${JSON.stringify(hash)}}}`;
    if (Buffer.byteLength(body, 'utf8') > MAX_RENDER_BYTES) {
      throw new HttpError(413, 'invalid-request', `The render is larger than ${MAX_RENDER_BYTES} bytes.`);
    }
    this.renders.set(key, body);
    while (this.renders.size > this.settings.renderCacheEntries) this.renders.delete(this.renders.keys().next().value!);
    return { body, renderHash: hash, cached: false };
  }

  /** Forgets a document's cached renders (it was deleted). */
  private dropRenders(id: string): void {
    for (const key of [...this.renders.keys()]) if (key.startsWith(`${id} `)) this.renders.delete(key);
  }

  /** The current Yjs state, from memory when loaded. */
  async state(id: string): Promise<Uint8Array | null> {
    const doc = this.loaded(id);
    return doc ? encodedState(doc) : this.db.getState(id);
  }

  /** The current content as a version would store it, with its hash; null when there is none. */
  async currentSnapshot(id: string): Promise<{ snapshot: Snapshot; hash: string } | null> {
    const live = this.loaded(id);
    if (live) {
      const state = encodedState(live);
      if (state.byteLength >= OFF_THREAD_STATE_BYTES) {
        try {
          const s = await this.pool.run<{ content: string; markdown: string; hash: string }>('snapshotState', [state]);
          return { snapshot: { state, content: null, contentJson: s.content, markdown: s.markdown }, hash: s.hash };
        } catch (e) {
          if (!(e instanceof ConversionError) || e.kind === 'timeout' || e.kind === 'memory') throw e;
          this.log.warn('a large version snapshot off the event loop failed; taking it here', { documentId: id, kind: e.kind });
        }
      }
      const node = yDocToNode(live);
      return { snapshot: snapshotOf(live, node), hash: docHash(node) };
    }
    const state = await this.db.getState(id);
    if (!state) return null;
    const ydoc = new Y.Doc();
    try {
      Y.applyUpdate(ydoc, state);
      const node = yDocToNode(ydoc);
      return { snapshot: snapshotOf(ydoc, node), hash: docHash(node) };
    } finally {
      ydoc.destroy();
    }
  }

  // ---- server-side changes --------------------------------------------------------------------------------

  /**
   * One server-side change (C7): inside one DirectConnection.transact, read the document, repair block IDs,
   * run the transform, repair again and write it with writeTransactionToYDoc, so it is one Yjs transaction, one
   * broadcast, and no client update lands in between. disconnect() then stores it at once. A store that fails
   * leaves the change applied and in memory (`stored: false`); the store is retried, and the route answers 503
   * "applied, not yet stored".
   */
  async transact<T>(id: string, opts: TransactionOptions, transform: Transform<T>): Promise<TransactionOutcome<T>> {
    if (this.shuttingDown) throw new HttpError(503, 'unavailable', 'The service is shutting down.');
    // Backpressure (C7): a document still holding an unstored change gets no other until that one is stored.
    if (this.loaded(id) && (!this.isStored(id) || this.hasPendingWrites(id)) && !(await this.flush(id))) {
      throw new HttpError(503, 'unavailable', 'An earlier change to this document is not stored yet; nothing was applied. Try again shortly.');
    }
    if (!this.loaded(id) && this.heapUnderPressure()) {
      throw new HttpError(503, 'unavailable', 'The collab service is short of memory; nothing was applied. Try again shortly.');
    }
    const started = Date.now();
    const connection = await this.hocuspocus.openDirectConnection(documentName(id), { server: true, ...opts.context });
    let outcome: TransactionOutcome<T> | undefined;
    try {
      if (this.sizes.loadedOver(id)) {
        if (!opts.replacesContent) {
          throw new HttpError(409, 'conflict', 'The document is over its size limits, so only restoring a version can change it.');
        }
        // Stored before the depth cap: what is nested past it goes first, bottom-up, or deleting it overflows Yjs.
        if (this.sizes.depth(id) > MAX_DOCUMENT_DEPTH && connection.document) {
          const removed = deleteDeepSubtrees(connection.document, MAX_DOCUMENT_DEPTH, { source: 'local' } satisfies LocalTransactionOrigin);
          this.log.info('deleted what a document nested past the depth cap, before restoring it', { documentId: id, types: removed });
        }
      }
      await connection.transact((ydoc) => {
        const node = yDocToNode(ydoc);
        const base = EditorState.create({ schema, doc: node });
        const tr = base.tr;
        repairBlockIds(tr);
        const { tr: change, value } = transform(base.apply(tr));
        if (change) for (const step of change.steps) tr.step(step);
        repairBlockIds(tr);
        // A server change can't take the document past its block or element cap either (checked before it is
        // written; its bytes and structs are checked once it is).
        if (tr.docChanged) {
          const after = countDocument(tr.doc);
          const now = countDocument(node);
          if ((after.blocks > MAX_DOCUMENT_BLOCKS && after.blocks > now.blocks) || (after.nodes > MAX_DOCUMENT_NODES && after.nodes > now.nodes)) {
            throw new HttpError(413, 'too-large-to-convert', `The change would take the document past ${MAX_DOCUMENT_BLOCKS} blocks or ${MAX_DOCUMENT_NODES} elements.`);
          }
        }
        // A document over its size caps is too large to keep as a version.
        const before = opts.captureBefore && !this.sizes.loadedOver(id) ? snapshotOf(ydoc, node) : undefined;
        if (tr.docChanged) writeTransactionToYDoc(ydoc, tr);
        const after = opts.captureAfter && tr.docChanged ? snapshotOf(ydoc, tr.doc) : undefined;
        const result: TransactionOutcome<T> = { value, doc: tr.doc, changed: tr.docChanged, stored: true, queued: [], appliedRows: [], before, after };
        if (result.changed) {
          // Queued inside the Yjs transaction, before any store can see the change, so every store that holds
          // it holds its versions and applied-change rows too.
          result.queued = (opts.versions?.(result as TransactionOutcome<unknown>) ?? []).map((record) => ({ id: randomUUID(), record }));
          result.appliedRows = (opts.applied?.(result as TransactionOutcome<unknown>) ?? []).map((record) => ({ record }));
          if (result.queued.length) this.pendingVersions.set(id, [...(this.pendingVersions.get(id) ?? []), ...result.queued]);
          if (result.appliedRows.length) this.pendingApplied.set(id, [...(this.pendingApplied.get(id) ?? []), ...result.appliedRows]);
        }
        outcome = result;
      });
      if (outcome?.changed && opts.editedBy) this.edits.record(id, opts.editedBy);
    } finally {
      await connection.disconnect();
    }
    const result = outcome!;
    result.stored =
      !(result.changed && (this.storeFailures.get(id)?.last ?? 0) >= started) &&
      storedRefs(result.queued) !== null &&
      result.appliedRows.every((a) => a.stored);
    return result;
  }

  /** Records versions in order; deleting the document meanwhile is not an error. */
  async recordVersions(id: string, versions: VersionRecord[]): Promise<VersionRef[]> {
    return this.db.insertVersions(id, versions);
  }

  private autoVersionDue(id: string): void {
    void this.locks.run(id, () => this.recordAutoVersion(id)).catch((e) => {
      if (isForeignKeyViolation(e)) return;
      this.log.warn('recording an automatic version failed; it is tried again later', { documentId: id, ...errorFields(e) });
    });
  }

  /**
   * An Auto version of the current content, unless it equals the latest version. One that fails gives its editors
   * back to the policy, so it is tried again later (not once the document is deleted, or the service is stopping).
   */
  async recordAutoVersion(id: string): Promise<VersionRef | null> {
    const editors = this.policy.takeEditors(id);
    if (!editors.length || this.sizes.loadedOver(id)) return null;
    try {
      const current = await this.currentSnapshot(id);
      if (!current) return null;
      const latest = await this.db.latestVersion(id);
      if (latest && contentHash(latest.content) === current.hash) return null;
      const [ref] = await this.db.insertVersions(id, [{ reason: 'Auto', snapshot: current.snapshot, editors }]);
      this.log.info('recorded a version', { documentId: id, reason: 'Auto', number: ref!.number });
      return ref!;
    } catch (e) {
      this.returnEditors(id, editors, e);
      throw e;
    }
  }

  /**
   * Gives the editors a version would have named back to the policy after it failed with `error`, so a later version
   * names them (not once the document is deleted, or the service is stopping).
   */
  returnEditors(id: string, editors: string[], error: unknown): void {
    if (editors.length && !isForeignKeyViolation(error) && !this.deleted.has(id) && !this.shuttingDown) this.policy.restoreEditors(id, editors);
  }

  // ---- shutdown -------------------------------------------------------------------------------------------

  /**
   * Graceful shutdown: refuse new connections and changes, close the connections (which stores every document
   * with pending changes at once), wait for internal requests, record pending automatic versions, then stop.
   */
  shutdown(reason: string, timeoutMs = 25_000): Promise<void> {
    this.shutdownPromise ??= this.runShutdown(reason, timeoutMs);
    return this.shutdownPromise;
  }

  private async runShutdown(reason: string, timeoutMs: number): Promise<void> {
    this.shuttingDown = true;
    if (this.bufferCheck) clearInterval(this.bufferCheck);
    if (this.heapSampler) clearInterval(this.heapSampler);
    this.log.info('shutting down', { reason, documents: this.hocuspocus.getDocumentsCount() });
    const deadline = new Promise<'timeout'>((r) => setTimeout(() => r('timeout'), timeoutMs).unref());
    this.internalServer.close();

    // Documents whose last store failed aren't waiting on a debounce: try them again now.
    const retries = [...this.hocuspocus.documents.values()].filter((doc) => {
      const id = mainIdOf(doc.name);
      return id && (this.dirty.has(id) || this.hasPendingWrites(id)) && !this.deleted.has(id) && this.storeFailures.has(id);
    });
    await Promise.race([Promise.all(retries.map((doc) => this.storeNow(doc))), deadline]);

    const flushed = await Promise.race([this.server.destroy().then(() => 'ok' as const), deadline]);
    if (flushed === 'timeout') {
      const unsaved = [...new Set([...this.dirty, ...this.pendingVersions.keys(), ...this.pendingApplied.keys()])].filter((id) => !this.deleted.has(id));
      this.log.error('shutdown timed out before every document was stored', { unsaved });
    }
    await Promise.race([this.locks.idle(), deadline]);

    this.policy.stop();
    for (const id of this.policy.documents()) {
      const done = await Promise.race([this.recordAutoVersion(id).then(() => 'ok' as const, () => 'ok' as const), deadline]);
      if (done === 'timeout') break;
    }

    this.server.httpServer.closeAllConnections();
    this.internalServer.closeAllConnections();
    await this.pool.close();
    await this.db.end().catch(() => undefined);
    this.log.info('stopped');
  }
}

function pathOf(url: string | undefined): string {
  try {
    return new URL(url ?? '/', 'http://collab').pathname;
  } catch {
    return '';
  }
}
