import type { beforeHandleAwarenessPayload } from '@hocuspocus/server';
import { EditorState } from '@tiptap/pm/state';
import { describe, expect, it } from 'vitest';
import * as Y from 'yjs';
import { buildProjection, markdownToDoc, writeNodeToYDoc, writeTransactionToYDoc, yDocToNode } from '@arxtic/doc-core';
import { guardAwareness, MAX_CLIENTS_PER_CONNECTION, MAX_CURSOR_BYTES } from '../../src/awareness.js';
import { MAX_ID_REPAIRS, repairBlockIds, schema, sectionIdsOf, snapshotOf } from '../../src/content.js';
import type { CollabContext } from '../../src/context.js';

describe('block ID repair', () => {
  it('gives blocks without an ID, and duplicates, a fresh one in one step that changes only IDs', () => {
    const doc = schema.nodeFromJSON({
      type: 'doc',
      content: [
        { type: 'paragraph', attrs: { id: 'same' }, content: [{ type: 'text', text: 'a' }] },
        { type: 'paragraph', attrs: { id: 'same' }, content: [{ type: 'text', text: 'b' }] },
        { type: 'paragraph', content: [{ type: 'text', text: 'c' }] },
      ],
    });
    const tr = EditorState.create({ schema, doc }).tr;
    expect(repairBlockIds(tr)).toBe(2);
    const ids = [0, 1, 2].map((i) => tr.doc.child(i).attrs['id']);
    expect(ids[0]).toBe('same');
    expect(new Set(ids).size).toBe(3);
    expect(tr.steps).toHaveLength(1);
    expect(tr.doc.textContent).toBe('abc');
    // Nothing but the IDs differ.
    const strip = (n: typeof doc) => JSON.stringify(n.toJSON()).replace(/"id":(null|"[^"]*")/g, '');
    expect(strip(tr.doc)).toBe(strip(doc));

    const clean = EditorState.create({ schema, doc: tr.doc }).tr;
    repairBlockIds(clean);
    expect(clean.steps).toHaveLength(0);
  });

  it('repairs at most MAX_ID_REPAIRS blocks at a time, in one pass, and the rest on the next call', () => {
    const doc = schema.nodeFromJSON({
      type: 'doc',
      content: Array.from({ length: MAX_ID_REPAIRS + 5 }, (_, i) => ({ type: 'paragraph', content: [{ type: 'text', text: `p${i}` }] })),
    });
    const ydoc = new Y.Doc();
    writeNodeToYDoc(ydoc, doc);
    const started = performance.now();
    const tr = EditorState.create({ schema, doc: yDocToNode(ydoc) }).tr;
    expect(repairBlockIds(tr)).toBe(MAX_ID_REPAIRS);
    writeTransactionToYDoc(ydoc, tr);
    // Quadratic before (a pass and a document copy per repair): 4,000 blocks took over 5 s.
    expect(performance.now() - started).toBeLessThan(5000);
    const missing = (node: typeof doc) => {
      let n = 0;
      node.forEach((c) => (n += c.attrs['id'] ? 0 : 1));
      return n;
    };
    expect(missing(yDocToNode(ydoc))).toBe(5);
    const next = EditorState.create({ schema, doc: yDocToNode(ydoc) }).tr;
    expect(repairBlockIds(next)).toBe(5);
    expect(missing(next.doc)).toBe(0);
  });

  it('writes the repair to the Y.Doc without re-creating text', () => {
    const ydoc = new Y.Doc();
    writeNodeToYDoc(ydoc, schema.nodeFromJSON({ type: 'doc', content: [{ type: 'paragraph', content: [{ type: 'text', text: 'hello world' }] }] }));
    const before = Y.encodeStateVector(ydoc);
    const tr = EditorState.create({ schema, doc: yDocToNode(ydoc) }).tr;
    repairBlockIds(tr);
    let update: Uint8Array = new Uint8Array();
    ydoc.on('update', (u: Uint8Array) => (update = u));
    writeTransactionToYDoc(ydoc, tr);
    expect(yDocToNode(ydoc).child(0).attrs['id']).toBe(tr.doc.child(0).attrs['id']);
    expect(Y.encodeStateAsUpdate(ydoc, before).byteLength).toBe(update.byteLength);
    expect(update.byteLength).toBeLessThan(80);
  });
});

describe('snapshots', () => {
  it('taken inside a Yjs transaction, after the writes, hold the final state', () => {
    const ydoc = new Y.Doc();
    writeNodeToYDoc(ydoc, schema.nodeFromJSON(markdownToDoc('first\n\nsecond')));
    let mid: ReturnType<typeof snapshotOf> | null = null;
    ydoc.transact(() => {
      const state = EditorState.create({ schema, doc: yDocToNode(ydoc) });
      const first = state.doc.child(0).nodeSize;
      const tr = state.tr.delete(first, first + state.doc.child(1).nodeSize).insertText(' and more', first - 1);
      writeTransactionToYDoc(ydoc, tr);
      mid = snapshotOf(ydoc, tr.doc);
    });
    const copy = new Y.Doc();
    Y.applyUpdate(copy, mid!.state);
    expect(yDocToNode(copy).toJSON()).toEqual(yDocToNode(ydoc).toJSON());
    expect(mid!.markdown).toBe('first and more\n');
  });
});

describe('projection columns', () => {
  it('leaves section IDs that are not UUIDs out of the uuid[] column', () => {
    const doc = schema.nodeFromJSON({
      type: 'doc',
      content: [
        { type: 'liveSection', attrs: { sectionId: '7c9e6679-7425-40de-944b-e07fc1f90ae7' }, content: [{ type: 'paragraph' }] },
        { type: 'liveSection', attrs: { sectionId: 'not-a-uuid' }, content: [{ type: 'paragraph' }] },
      ],
    });
    expect(sectionIdsOf(buildProjection(doc))).toEqual(['7c9e6679-7425-40de-944b-e07fc1f90ae7']);
  });
});

describe('awareness guard', () => {
  type Conn = { id: string };
  const setup = (context: CollabContext) => {
    const me: Conn = { id: 'me' };
    const other: Conn = { id: 'other' };
    const clients = new Map<Conn, Set<number>>([
      [me, new Set([1])],
      [other, new Set([2])],
    ]);
    const document = {
      getClients: (c: Conn) => clients.get(c) ?? new Set(),
      getConnections: () => [...clients.keys()],
    };
    const states = new Map<number, Record<string, unknown>>();
    const removedClients = new Set<number>();
    const payload = { connection: me, context, document, states, removedClients } as unknown as beforeHandleAwarenessPayload<CollabContext>;
    return { payload, states, removedClients };
  };
  const editor: CollabContext = { userId: 'u1', name: 'Ada', color: '#2563eb', readOnly: false };

  it('sets the user from the token, so nobody can appear as someone else, and relays only allowlisted fields', () => {
    const { payload, states } = setup(editor);
    states.set(1, { user: { name: 'Mallory', color: '#000000', avatar: 'https://example.test/x.png' }, cursor: { anchor: 1, head: 1 }, sel: { a: 1 }, big: 'x'.repeat(20_000) });
    guardAwareness(payload);
    expect(states.get(1)).toEqual({ user: { name: 'Ada', color: '#2563eb', id: 'u1', readOnly: false }, cursor: { anchor: 1, head: 1 } });
  });

  it('drops a caret that is too large or not an object', () => {
    const { payload, states } = setup(editor);
    states.set(1, { user: {}, cursor: { anchor: 'x'.repeat(MAX_CURSOR_BYTES) } });
    guardAwareness(payload);
    expect(states.get(1)).toEqual({ user: { name: 'Ada', color: '#2563eb', id: 'u1', readOnly: false } });
    states.set(1, { user: {}, cursor: 'text' });
    guardAwareness(payload);
    expect(states.get(1)).not.toHaveProperty('cursor');
    states.set(1, { user: {}, cursor: null });
    guardAwareness(payload);
    expect(states.get(1)).toHaveProperty('cursor', null);
  });

  it('strips the caret and selection of read-only connections but keeps them in presence', () => {
    const { payload, states } = setup({ ...editor, readOnly: true });
    states.set(1, { user: { name: 'x', readOnly: false }, cursor: { anchor: 1, head: 3 }, selection: {} });
    guardAwareness(payload);
    // readOnly comes from the connection, never from the client (C6).
    expect(states.get(1)).toEqual({ user: { name: 'Ada', color: '#2563eb', id: 'u1', readOnly: true } });
  });

  it("drops states and removals for another connection's clients, and too many new clients", () => {
    const { payload, states, removedClients } = setup(editor);
    states.set(2, { user: { name: 'spoofed' } });
    for (let i = 10; i < 10 + MAX_CLIENTS_PER_CONNECTION + 2; i++) states.set(i, {});
    removedClients.add(2);
    removedClients.add(1);
    guardAwareness(payload);
    expect(states.has(2)).toBe(false);
    expect(states.size).toBe(MAX_CLIENTS_PER_CONNECTION - 1);
    expect([...removedClients]).toEqual([1]);
  });

  it('leaves server-side updates alone', () => {
    const server = setup({ server: true });
    server.states.set(9, { user: { name: 'system' } });
    guardAwareness(server.payload);
    expect(server.states.get(9)).toEqual({ user: { name: 'system' } });
  });
});
