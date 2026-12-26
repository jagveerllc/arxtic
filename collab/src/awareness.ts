// Presence rules, applied to every inbound awareness update (beforeHandleAwareness):
// - a connection speaks only for its own Yjs clients: it can't overwrite or remove another connection's
//   presence, nor the presence collab mirrors between a document and its reader document (C18), and it can announce
//   only a few clients;
// - only allowlisted fields are relayed: `user`, which carries the token's ID, name and colour, whether the
//   connection is read-only (C6) and whether it is a guest's (C17), so nobody can appear as someone else, as an
//   editor or as a member; and `cursor` (the caret
//   and selection) for editors, within a size limit. Anything else a client puts in its state is dropped;
// - read-only connections (view, comment, trashed documents) stay in presence, but without a caret, so nobody sees
//   a viewer's caret (CONTRACTS C6).
// Presence past its rate, or messages too large for real presence, are dropped before this (service.ts).
import type { beforeHandleAwarenessPayload } from '@hocuspocus/server';
import type { CollabContext } from './context.js';

/** Yjs clients one connection may announce (one editor has one; a reload briefly has two). */
export const MAX_CLIENTS_PER_CONNECTION = 4;
/** A caret larger than this is dropped (y-tiptap's is two relative positions, about 200 bytes). */
export const MAX_CURSOR_BYTES = 1024;

const isPlainObject = (v: unknown): v is Record<string, unknown> => typeof v === 'object' && v !== null && !Array.isArray(v);

/**
 * @param mirrored the clients whose presence collab copies into this document from the other one (its reader
 *   document, or the full document): nobody here may announce or remove them.
 */
export function guardAwareness(payload: beforeHandleAwarenessPayload<CollabContext>, mirrored: ReadonlySet<number> = new Set()): void {
  const { connection, context, document, states, removedClients } = payload;
  if (!connection || !context?.userId) return;

  const own = document.getClients(connection);
  const others = new Set<number>(mirrored);
  for (const other of document.getConnections()) {
    if (other === connection) continue;
    for (const id of document.getClients(other)) others.add(id);
  }

  let announced = own.size;
  for (const [clientId, state] of [...states]) {
    if (others.has(clientId)) {
      states.delete(clientId);
      continue;
    }
    if (!own.has(clientId)) {
      if (announced >= MAX_CLIENTS_PER_CONNECTION) {
        states.delete(clientId);
        continue;
      }
      announced++;
    }
    if (!isPlainObject(state)) {
      states.delete(clientId);
      continue;
    }
    const user: Record<string, unknown> = { id: context.userId, name: context.name ?? '', color: context.color ?? '', readOnly: context.readOnly === true };
    if (context.guest) user['guest'] = true;
    const kept: Record<string, unknown> = { user };
    const cursor = state['cursor'];
    if (!context.readOnly && (cursor === null || (isPlainObject(cursor) && JSON.stringify(cursor).length <= MAX_CURSOR_BYTES))) {
      kept['cursor'] = cursor;
    }
    states.set(clientId, kept);
  }

  for (const clientId of [...removedClients]) {
    if (!own.has(clientId)) removedClients.delete(clientId);
  }
}
