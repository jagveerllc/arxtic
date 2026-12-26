// The full-state encoding of a document, cached until it changes. A store, a version snapshot, an export and every
// new client's first sync each encode the whole state; for a document nobody changed in between, that is the same
// bytes. A reconnecting crowd (readers after a restart, a rebuilt reader document) then costs one encoding, not one
// per client.
import * as Y from 'yjs';

const cache = new WeakMap<Y.Doc, Uint8Array>();
const watched = new WeakSet<Y.Doc>();

/**
 * `Y.encodeStateAsUpdate(doc)`, from the cache when nothing happened to the document since. Any transaction
 * invalidates it (one that only queued an update waiting for a dependency too, which the encoding includes), and
 * inside a transaction the cache is never used.
 */
export function encodedState(doc: Y.Doc): Uint8Array {
  if (doc._transaction !== null) return Y.encodeStateAsUpdate(doc);
  const cached = cache.get(doc);
  if (cached) return cached;
  if (!watched.has(doc)) {
    watched.add(doc);
    const forget = () => cache.delete(doc);
    // Before (observers run with the transaction closed) and after (garbage collection) every transaction.
    doc.on('beforeTransaction', forget);
    doc.on('afterTransaction', forget);
  }
  const bytes = Y.encodeStateAsUpdate(doc);
  cache.set(doc, bytes);
  return bytes;
}
