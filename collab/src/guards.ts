// Limits on WebSocket connections (C7 "Connection limits"), so one client can't make the service buffer, send or
// hold without bound: the size of a message, what an unauthenticated connection may queue and how long it may
// stay, how much the service holds for a client that doesn't read, how often a connection (and a user, across
// connections) may authenticate, ask for the whole document or announce presence, how many connections one user
// may hold, and how much of the heap the service lets documents take.
import { getHeapStatistics } from 'node:v8';

/** Largest WebSocket message from a client (a big paste is one Yjs update). Applies before authentication too. */
export const MAX_CLIENT_MESSAGE_BYTES = 2 * 1024 * 1024;
/** What an unauthenticated connection may queue before it is closed. */
export const MAX_UNAUTHENTICATED_QUEUE_BYTES = 256 * 1024;
/** A connection that hasn't authenticated a document this long after it opened is closed. */
export const PRE_AUTH_DEADLINE_MS = 10_000;
/** A connection with more than this waiting to be sent to it isn't reading: it is closed. */
export const MAX_BUFFERED_BYTES = 16 * 1024 * 1024;
/** How often every connection's send buffer is checked (between its own messages). */
export const BUFFER_CHECK_INTERVAL_MS = 2000;
/**
 * SyncStep1 asks for everything the client lacks, which for a new client is the whole document. A provider sends
 * one when it connects; a connection that sends more than this many is closed.
 */
export const SYNC_REQUESTS = { burst: 10, perSecond: 1 / 6 };
/**
 * Updates whose dependencies never arrived are held (and stored) without being applied; a client that leaves more
 * than this pending has them dropped and is closed. On the server they only come from a client that withheld or
 * forged part of an update: every client syncs with the server's state before it sends anything.
 */
export const MAX_PENDING_UPDATE_BYTES = 1024 * 1024;
/** Presence updates (carets move with every keystroke and selection); more than this many are dropped. */
export const AWARENESS_UPDATES = { burst: 120, perSecond: 30 };
/** A presence message larger than this is dropped before it is decoded (a real one is well under 1 KiB). */
export const MAX_AWARENESS_MESSAGE_BYTES = 64 * 1024;
/**
 * Per user and document, across all their connections: authentications, and SyncStep1. A reconnecting client
 * needs one of each per connection; one that reconnects in a loop to make the service send the document again
 * is refused (and its SyncStep1 closes the connection).
 */
export const USER_AUTHENTICATIONS = { burst: 10, perSecond: 1 / 2 };
export const USER_SYNC_REQUESTS = { burst: 10, perSecond: 1 / 6 };

/** A token bucket: up to `burst` at once, refilled at `perSecond`. */
export class TokenBucket {
  private tokens: number;
  private last: number;

  constructor(
    private readonly rate: { burst: number; perSecond: number },
    private readonly now: () => number = Date.now,
  ) {
    this.tokens = rate.burst;
    this.last = now();
  }

  /** How long since it was last used. */
  idleMs(now: number): number {
    return now - this.last;
  }

  /** Takes one token; false when there is none left. */
  take(): boolean {
    const t = this.now();
    this.tokens = Math.min(this.rate.burst, this.tokens + ((t - this.last) / 1000) * this.rate.perSecond);
    this.last = t;
    if (this.tokens < 1) return false;
    this.tokens -= 1;
    return true;
  }
}

/** Token buckets by key (user and document), forgotten once they are full again. */
export class KeyedBuckets {
  private readonly buckets = new Map<string, TokenBucket>();
  private last = 0;

  constructor(
    private readonly rate: { burst: number; perSecond: number },
    private readonly now: () => number = Date.now,
  ) {}

  take(key: string): boolean {
    this.prune();
    let bucket = this.buckets.get(key);
    if (!bucket) this.buckets.set(key, (bucket = new TokenBucket(this.rate, this.now)));
    return bucket.take();
  }

  /** Drops buckets idle long enough to be full: a new one is the same. */
  private prune(): void {
    const t = this.now();
    const fullAfterMs = (this.rate.burst / this.rate.perSecond) * 1000;
    if (t - this.last < fullAfterMs) return;
    this.last = t;
    for (const [key, bucket] of this.buckets) if (bucket.idleMs(t) >= fullAfterMs) this.buckets.delete(key);
  }
}

/** Open connections per user, in all and per document, against the Collab:MaxConnectionsPerUser* settings. */
export class ConnectionCounts {
  private readonly perUser = new Map<string, number>();
  private readonly perUserDocument = new Map<string, number>();

  constructor(
    private readonly maxPerUser: number,
    private readonly maxPerUserDocument: number,
  ) {}

  /** Why one more connection would be refused, or null. */
  refusal(userId: string, documentId: string): string | null {
    if ((this.perUserDocument.get(`${userId} ${documentId}`) ?? 0) >= this.maxPerUserDocument) return 'too many connections to this document';
    if ((this.perUser.get(userId) ?? 0) >= this.maxPerUser) return 'too many connections';
    return null;
  }

  /** Counts a connection; the returned function uncounts it (once, however often it is called). */
  add(userId: string, documentId: string): () => void {
    const key = `${userId} ${documentId}`;
    bump(this.perUser, userId, 1);
    bump(this.perUserDocument, key, 1);
    let released = false;
    return () => {
      if (released) return;
      released = true;
      bump(this.perUser, userId, -1);
      bump(this.perUserDocument, key, -1);
    };
  }
}

function bump(map: Map<string, number>, key: string, by: number): void {
  const n = (map.get(key) ?? 0) + by;
  if (n > 0) map.set(key, n);
  else map.delete(key);
}

/** The heap in use, as a share of the limit (`--max-old-space-size`). */
export function heapShare(): number {
  const { used_heap_size: used, heap_size_limit: limit } = getHeapStatistics();
  return used / limit;
}

/** The heap guard's window: its share is the mean of the samples this recent. */
export const HEAP_WINDOW_MS = 2000;
const HEAP_SAMPLE_MS = 100;

/**
 * The heap guard's reading (C7 "a heap guard"): the heap in use averaged over the last HEAP_WINDOW_MS, so garbage
 * the collector hasn't reclaimed yet doesn't refuse documents for an instant, while the heap that stays in use does.
 * It is over only while the heap is over now as well, so it frees as soon as a collection brings the heap down. A
 * sharp rise past `ceiling` counts at once: growth faster than the window must not reach the limit first.
 */
export class HeapGauge {
  private readonly samples: { at: number; share: number }[] = [];

  constructor(
    private readonly sample: () => number = heapShare,
    private readonly now: () => number = Date.now,
  ) {}

  /** Whether the heap is past `guard` (the window's mean), or past `ceiling` right now. */
  over(guard: number, ceiling: number): { over: boolean; share: number } {
    const t = this.now();
    const last = this.samples[this.samples.length - 1];
    const current = !last || t - last.at >= HEAP_SAMPLE_MS ? this.take(t) : last.share;
    const mean = this.samples.reduce((sum, s) => sum + s.share, 0) / this.samples.length;
    return { over: (mean > guard && current > guard) || current > ceiling, share: Math.max(mean, current) };
  }

  /** Takes a sample now (also on a timer, so the window covers time rather than calls). */
  take(t = this.now()): number {
    const share = this.sample();
    this.samples.push({ at: t, share });
    while (this.samples.length > 1 && t - this.samples[0]!.at > HEAP_WINDOW_MS) this.samples.shift();
    return share;
  }
}

/** A Hocuspocus message's type (after the document name), and where it is, or null when it can't be read. */
export function messageType(message: Uint8Array): { type: number; at: number } | null {
  let at = 0;
  const varUint = (): number | null => {
    let n = 0;
    for (let shift = 0; shift < 35; shift += 7) {
      if (at >= message.length) return null;
      const b = message[at++]!;
      n += (b & 0x7f) * 2 ** shift;
      if (b < 0x80) return n;
    }
    return null;
  };
  const nameLength = varUint();
  if (nameLength === null) return null;
  at += nameLength;
  const start = at;
  const type = varUint();
  return type === null ? null : { type, at: start };
}
