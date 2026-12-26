// Limits that keep one client from stalling or exhausting the service (C7): block ID repair in one pass, the
// document size caps, the message cap, the rate limits, clients that don't read, the connection caps, the limits
// before authentication, and connections that end when their token expires.
import { randomBytes, randomUUID } from 'node:crypto';
import { connect as tcp } from 'node:net';
import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import * as encoding from 'lib0/encoding';
import * as awarenessProtocol from 'y-protocols/awareness';
import * as syncProtocol from 'y-protocols/sync';
import * as Y from 'yjs';
import { collabToken, connect, eventually, typeInFirstParagraph, type Client } from '../support/clients.js';
import { createDocument } from '../support/documents.js';
import { createTestDatabase, describeWithDb, newUserId, versionsOf, type TestDatabase } from '../support/postgres.js';
import { appendParagraph, openRaw, type RawClient } from '../support/raw-client.js';
import { startService, type RunningService } from '../support/service.js';

const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));
const MESSAGE_SYNC = 0;
const MESSAGE_AWARENESS = 1;
const MESSAGE_AUTH = 2;

/** An update appending `count` paragraphs: with no ID, all with the same ID, or each with its own. */
function paragraphs(ydoc: Y.Doc, count: number, ids: 'missing' | 'duplicate' | 'unique', text = (i: number) => `paragraph ${i}`): Uint8Array {
  const before = Y.encodeStateVector(ydoc);
  ydoc.transact(() => {
    const fragment = ydoc.getXmlFragment('default');
    const items: Y.XmlElement[] = [];
    for (let i = 0; i < count; i++) {
      const p = new Y.XmlElement('paragraph');
      if (ids === 'duplicate') p.setAttribute('id', 'one-id-for-all');
      if (ids === 'unique') p.setAttribute('id', `b${i}`);
      p.insert(0, [new Y.XmlText(text(i))]);
      items.push(p);
    }
    for (let i = 0; i < items.length; i += 5000) fragment.insert(fragment.length, items.slice(i, i + 5000));
  });
  return Y.encodeStateAsUpdate(ydoc, before);
}

/** The longest the service took to answer /health/live while `run` ran: how long its event loop was stalled. */
async function longestStall<T>(svc: RunningService, run: () => Promise<T>): Promise<{ value: T; stallMs: number }> {
  let stallMs = 0;
  let sampling = true;
  const sampler = (async () => {
    while (sampling) {
      const t = performance.now();
      await fetch(`${svc.url}/health/live`).catch(() => undefined);
      stallMs = Math.max(stallMs, performance.now() - t);
      await sleep(25);
    }
  })();
  try {
    return { value: await run(), stallMs };
  } finally {
    sampling = false;
    await sampler;
  }
}

/** The stored projection's block IDs, from the database (asking the service would build one on its event loop). */
async function storedBlockIds(db: TestDatabase, id: string): Promise<string[]> {
  const { rows } = await db.pool.query<{ ids: string[] }>(
    `SELECT ARRAY(SELECT b->>'id' FROM jsonb_array_elements(projection->'blocks') b) AS ids FROM document_projections WHERE document_id = $1`,
    [id],
  );
  return rows[0]?.ids ?? [];
}

async function storedText(db: TestDatabase, id: string): Promise<string> {
  const { rows } = await db.pool.query<{ plain_text: string }>('SELECT plain_text FROM document_projections WHERE document_id = $1', [id]);
  return rows[0]?.plain_text ?? '';
}

/** A bare WebSocket: when it closed, and with what code. */
function bareSocket(svc: RunningService): Promise<{ ws: WebSocket; closed: Promise<{ code: number; atMs: number }> }> {
  const opened = Date.now();
  const ws = new WebSocket(svc.wsUrl);
  ws.binaryType = 'arraybuffer';
  const closed = new Promise<{ code: number; atMs: number }>((resolve) =>
    ws.addEventListener('close', (e) => resolve({ code: e.code, atMs: Date.now() - opened })),
  );
  return new Promise((resolve, reject) => {
    ws.addEventListener('open', () => resolve({ ws, closed }));
    ws.addEventListener('error', reject);
  });
}

describeWithDb('limits', () => {
  let db: TestDatabase;
  let svc: RunningService;
  const services: RunningService[] = [];
  const raws: RawClient[] = [];
  const clients: Client[] = [];

  beforeAll(async () => {
    db = await createTestDatabase();
    // The main thread's heap as the image sets it.
    svc = await startService(db.connectionString, {
      NODE_OPTIONS: '--max-old-space-size=512',
      Collab__SaveDebounceMs: '200',
      Collab__SaveMaxDebounceMs: '1000',
    });
    services.push(svc);
  });
  afterAll(async () => {
    for (const c of clients) c.close();
    for (const r of raws) r.destroy();
    await Promise.all(services.map((s) => s.stop()));
    await db.drop();
  });

  const raw = async (s: RunningService, id: string, token: string) => {
    const r = await openRaw(s.port, id, token);
    raws.push(r);
    return r;
  };
  const open = async (s: RunningService, id: string, token: string | (() => Promise<string>)) => {
    const c = await connect(s.wsUrl, id, token);
    clients.push(c);
    return c;
  };
  const storedWith = (s: RunningService, id: string, blocks: number) =>
    s.logs.find((l) => l['message'] === 'stored' && l['documentId'] === id && l['blocks'] === blocks);

  describe('block ID repair', () => {
    it.each(['missing', 'duplicate'] as const)(
      'gives 20,000 blocks with %s IDs their own in one store, without stalling the service',
      async (ids) => {
        const { id } = await createDocument(svc, db, 'Seed');
        const r = await raw(svc, id, await collabToken({ doc: id }));
        const update = paragraphs(r.ydoc, 19_998, ids);
        const started = Date.now();
        const { stallMs } = await longestStall(svc, async () => {
          r.sendUpdate(update);
          await eventually(() => expect(storedWith(svc, id, 19_999)).toBeDefined(), 30_000);
        });
        const storedAfterMs = Date.now() - started;
        const stored = await storedBlockIds(db, id);
        expect(stored).toHaveLength(19_999);
        expect(new Set(stored).size).toBe(19_999);
        expect(svc.logs.some((l) => l['message'] === 'repaired block IDs a client wrote' && l['documentId'] === id && l['blocks'] === (ids === 'missing' ? 19_998 : 19_997))).toBe(true);
        // Measured at about 2.2 s (0.2 s of it the save debounce) and 0.5 s on a shared laptop, and up to 2 s in CI
        // next to the image builds; the bounds leave room for a busy machine (as the struct cap's below does). Before
        // the one-pass repair, 15,000 such blocks ran the service out of memory.
        expect(storedAfterMs).toBeLessThan(15_000);
        expect(stallMs).toBeLessThan(3000);
        // The connection and the service are fine: the client's next edit is stored too.
        r.sendUpdate(appendParagraph(r.ydoc, 'one more'));
        await eventually(async () => expect(await storedText(db, id)).toContain('one more'), 20_000);
      },
      90_000,
    );
  });

  it('keeps serving whatever IDs the items of a whiteboard have', async () => {
    const { id } = await createDocument(svc, db, 'Seed');
    const r = await raw(svc, id, await collabToken({ doc: id }));
    const note = (item: string) => ({ id: item, k: 'note', c: 'yellow', x: 0, y: 0, w: 300, h: 300, t: item });
    const before = Y.encodeStateVector(r.ydoc);
    const board = new Y.XmlElement('whiteboard');
    board.setAttribute('id', 'board');
    board.setAttribute('scene', JSON.stringify({ v: 1, h: 900, items: ['n2', 'n2x2', 'NOT AN ID'].map(note) }));
    r.ydoc.getXmlFragment('default').push([board]);
    const { stallMs } = await longestStall(svc, async () => {
      r.sendUpdate(Y.encodeStateAsUpdate(r.ydoc, before));
      await eventually(async () => expect(await storedText(db, id)).toContain('NOT AN ID'), 20_000);
    });
    expect(stallMs).toBeLessThan(3000);
  });

  describe('document size caps', () => {
    it('refuses, unapplied, an update that would take a document past 20,000 blocks (4413), and the document stays editable', async () => {
      const { id } = await createDocument(svc, db, 'Seed');
      const editor = await raw(svc, id, await collabToken({ doc: id }));
      const other = await raw(svc, id, await collabToken({ doc: id }));
      // 20,000 more blocks in one message (under 2 MiB): 20,001 with the seed.
      editor.sendUpdate(paragraphs(editor.ydoc, 20_000, 'unique'));
      await eventually(() => expect(editor.closeCode).toBe(4413), 20_000);
      await eventually(() =>
        expect(svc.logs.find((l) => l['message'] === 'refusing an update' && l['documentId'] === id)).toMatchObject({ reason: 'too-large', detail: 'more than 20000 blocks' }),
      );
      // Nothing of it reached the other editor or the store, and the document takes ordinary edits.
      expect(other.ydoc.getXmlFragment('default').length).toBe(1);
      other.sendUpdate(appendParagraph(other.ydoc, 'still editable'));
      await eventually(async () => expect(await storedText(db, id)).toBe('Seed\nstill editable'), 20_000);
      expect(svc.logs.some((l) => l['message'] === 'stored' && l['documentId'] === id && Number(l['blocks']) > 2)).toBe(false);
    }, 60_000);

    it('refuses the update that would take a document past 8 MiB of state', async () => {
      const { id } = await createDocument(svc, db, 'Seed');
      const editor = await raw(svc, id, await collabToken({ doc: id }));
      const chunk = 'lorem ipsum '.repeat(150_000); // 1.8 MB per message, under the 2 MiB message cap
      // The raw client's reply to the server's SyncStep1 is acknowledged first.
      await eventually(() => expect(editor.syncStatus).toHaveLength(1));
      for (let k = 0; k < 4; k++) {
        editor.sendUpdate(appendParagraph(editor.ydoc, `${k} ${chunk}`));
        await eventually(() => expect(editor.syncStatus).toHaveLength(k + 2), 20_000);
      }
      editor.sendUpdate(appendParagraph(editor.ydoc, `4 ${chunk}`));
      await eventually(() => expect(editor.closeCode).toBe(4413), 20_000);
      await eventually(() => expect(svc.logs.find((l) => l['message'] === 'refusing an update' && l['documentId'] === id)?.['detail']).toMatch(/bytes of state/));
      await eventually(async () => {
        const { rows } = await db.pool.query<{ n: number }>('SELECT octet_length(state) AS n FROM document_states WHERE document_id = $1', [id]);
        expect(rows[0]!.n).toBeGreaterThan(7_000_000);
        expect(rows[0]!.n).toBeLessThanOrEqual(8 * 1024 * 1024);
      }, 20_000);
    }, 120_000);

    it('refuses types nested past 64 levels (4429), in one update or on top of the document, and other editors keep syncing', async () => {
      const { id } = await createDocument(svc, db, 'Shared');
      const a = await raw(svc, id, await collabToken({ doc: id }));
      const b = await raw(svc, id, await collabToken({ doc: id }));
      const mallory = await raw(svc, id, await collabToken({ doc: id }));
      const nest = (doc: Y.Doc, parent: Y.XmlFragment | Y.XmlElement, depth: number): { update: Uint8Array; deepest: Y.XmlElement } => {
        const sv = Y.encodeStateVector(doc);
        let at = parent;
        doc.transact(() => {
          for (let k = 0; k < depth; k++) {
            const child = new Y.XmlElement('blockquote');
            child.setAttribute('id', randomUUID());
            at.insert(at === parent ? at.length : 0, [child]);
            at = child;
          }
        });
        return { update: Y.encodeStateAsUpdate(doc, sv), deepest: at as Y.XmlElement };
      };
      // 10,000 levels in one message.
      mallory.sendUpdate(nest(mallory.ydoc, mallory.ydoc.getXmlFragment('default'), 10_000).update);
      await eventually(() => expect(mallory.closeCode).toBe(4429), 20_000);
      await eventually(() => expect(svc.logs.find((l) => l['message'] === 'refusing an update' && l['documentId'] === id)?.['reason']).toBe('too-deep'));
      // 60 levels are fine; 10 more on top of them aren't.
      const first = nest(a.ydoc, a.ydoc.getXmlFragment('default'), 60);
      a.sendUpdate(first.update);
      await eventually(() => expect(b.ydoc.getXmlFragment('default').length).toBe(2));
      a.sendUpdate(nest(a.ydoc, first.deepest, 10).update);
      await eventually(() => expect(a.closeCode).toBe(4429), 20_000);
      // B's edits still reach the store, and a newcomer sees them.
      b.sendUpdate(appendParagraph(b.ydoc, 'typed by B'));
      await eventually(async () => expect(await storedText(db, id)).toContain('typed by B'), 20_000);
      const newcomer = await raw(svc, id, await collabToken({ doc: id }));
      expect(JSON.stringify(newcomer.ydoc.getXmlFragment('default').toJSON())).toContain('typed by B');
      expect(svc.logs.some((l) => l['level'] === 'error' && l['documentId'] === id)).toBe(false);
    }, 90_000);

    it('refuses a document past 250,000 structs, and holds three documents at that cap within the heap', async () => {
      const started = Date.now();
      const { stallMs } = await longestStall(svc, async () => {
        for (let d = 0; d < 3; d++) {
          const { id } = await createDocument(svc, db, 'x');
          const c = await raw(svc, id, await collabToken({ doc: id }));
          const text = (c.ydoc.getXmlFragment('default').get(0) as Y.XmlElement).get(0) as Y.XmlText;
          await eventually(() => expect(c.syncStatus).toHaveLength(1));
          // Characters Yjs can't merge (each typed before the last): one struct each, about 10 bytes on the wire.
          for (let k = 1; k <= 3 && c.closeCode === undefined; k++) {
            const sv = Y.encodeStateVector(c.ydoc);
            c.ydoc.transact(() => {
              for (let i = 0; i < 120_000; i++) text.insert(0, 'a');
            });
            c.sendUpdate(Y.encodeStateAsUpdate(c.ydoc, sv));
            await eventually(() => expect(c.syncStatus.length > k || c.closeCode !== undefined).toBe(true), 30_000);
          }
          expect(c.closeCode).toBe(4413);
          await eventually(() => expect(svc.logs.find((l) => l['message'] === 'refusing an update' && l['documentId'] === id)?.['detail']).toBe('more than 250000 structs'));
        }
      });
      // The service answered throughout and still takes edits.
      expect(stallMs).toBeLessThan(3000);
      const { id } = await createDocument(svc, db, 'After');
      const c = await raw(svc, id, await collabToken({ doc: id }));
      c.sendUpdate(appendParagraph(c.ydoc, 'fine'));
      await eventually(async () => expect(await storedText(db, id)).toContain('fine'), 20_000);
      expect(svc.logs.some((l) => l['message'] === 'the heap is nearly full: refusing to load documents or let them grow')).toBe(false);
      expect(Date.now() - started).toBeLessThan(120_000);
    }, 180_000);

    it('drops updates that can never apply (their dependencies withheld), and closes the connection', async () => {
      const { id } = await createDocument(svc, db, 'Seed');
      const r = await raw(svc, id, await collabToken({ doc: id }));
      // A paragraph the server never gets, then 1.5 MB typed into it.
      appendParagraph(r.ydoc, 'withheld');
      const fragment = r.ydoc.getXmlFragment('default');
      const paragraph = fragment.get(fragment.length - 1) as Y.XmlElement;
      const before = Y.encodeStateVector(r.ydoc);
      (paragraph.get(0) as Y.XmlText).insert(8, ' and more'.repeat(170_000));
      r.sendUpdate(Y.encodeStateAsUpdate(r.ydoc, before));
      await eventually(() => expect(r.closeCode).toBe(4429), 10_000);
      await eventually(() =>
        expect(svc.logs.some((l) => l['message'] === 'dropping updates that cannot be applied, and closing the connection that sent them' && l['documentId'] === id)).toBe(true),
      );
      // Nothing of it is kept.
      const editor = await raw(svc, id, await collabToken({ doc: id }));
      editor.sendUpdate(appendParagraph(editor.ydoc, 'next'));
      await eventually(async () => expect(await storedText(db, id)).toContain('next'), 20_000);
      const { rows } = await db.pool.query<{ n: number }>('SELECT octet_length(state) AS n FROM document_states WHERE document_id = $1', [id]);
      expect(rows[0]!.n).toBeLessThan(10_000);
    });

    it('closes a connection that sends a message over 2 MiB', async () => {
      const { id } = await createDocument(svc, db, 'Seed');
      const editor = await raw(svc, id, await collabToken({ doc: id }));
      editor.sendUpdate(appendParagraph(editor.ydoc, 'x'.repeat(2 * 1024 * 1024 + 100)));
      await eventually(() => expect(editor.socketClosed).toBe(true), 10_000);
      expect(editor.closeCode).toBe(1009);
      expect(await storedText(db, id)).toBe('Seed');
    });
  });

  describe('documents stored over the caps', () => {
    /** Replaces a document's stored state (it must be unloaded), as one stored before the caps could be. */
    async function storeState(id: string, change: (root: Y.XmlFragment) => void): Promise<void> {
      const { rows } = await db.pool.query<{ state: Buffer }>('SELECT state FROM document_states WHERE document_id = $1', [id]);
      const ydoc = new Y.Doc();
      Y.applyUpdate(ydoc, rows[0]!.state);
      ydoc.transact(() => change(ydoc.getXmlFragment('default')));
      await db.pool.query('UPDATE document_states SET state = $2 WHERE document_id = $1', [id, Buffer.from(Y.encodeStateAsUpdate(ydoc))]);
    }

    it('one over the block cap is read-only and not projected again; only a restore changes it, and then it is editable', async () => {
      const { id, projection } = await createDocument(svc, db, 'Seed');
      await storeState(id, (root) => root.insert(root.length, Array.from({ length: 25_000 }, (_, i) => {
        const p = new Y.XmlElement('paragraph');
        p.setAttribute('id', `old${i}`);
        return p;
      })));
      const editor = await raw(svc, id, await collabToken({ doc: id }));
      await eventually(() => expect(editor.stateless.map((m) => JSON.parse(m))).toContainEqual(expect.objectContaining({ type: 'read-only', reason: 'too-large' })));
      editor.sendUpdate(appendParagraph(editor.ydoc, 'refused'));
      await eventually(() => expect(editor.syncStatus.at(-1)).toBe(false));
      // The internal API: the stored projection, no patch or named version, and a restore works.
      const live = await svc.internal('GET', `/internal/documents/${id}/projection`);
      expect(((await live.json()) as { projection: { stateHash: string } }).projection.stateHash).toBe(projection.stateHash);
      const section = await svc.internal('POST', `/internal/documents/${id}/live-sections`, { sectionId: randomUUID() });
      expect(section.status).toBe(409);
      // A direct patch is refused for the size before anything is measured: a conflict, not a large deletion.
      const direct = await svc.internal('POST', `/internal/documents/${id}/patch`, {
        sectionId: randomUUID(),
        suggestionId: randomUUID(),
        mode: 'direct',
        maxDeletionShare: 0.4,
        edits: [{ op: 'delete', block: projection.blocks[0]!.id, baseHash: projection.blocks[0]!.hash }],
      });
      expect(direct.status).toBe(409);
      const refusal = (await direct.json()) as { type: string; reason?: string; detail: string };
      expect(refusal).toMatchObject({ type: 'conflict', detail: expect.stringContaining('size limits') });
      expect(refusal.reason).toBeUndefined();
      expect((await svc.internal('POST', `/internal/documents/${id}/versions`, { reason: 'Named', name: 'x', userId: newUserId() })).status).toBe(409);
      const [first] = await versionsOf(db.pool, id);
      expect((await svc.internal('POST', `/internal/documents/${id}/restore`, { versionId: first!.id, userId: newUserId() })).status).toBe(200);
      await eventually(() => expect(editor.closeCode).toBe(4206), 20_000);
      const again = await raw(svc, id, await collabToken({ doc: id }));
      expect(again.stateless).toHaveLength(0);
      again.sendUpdate(appendParagraph(again.ydoc, 'editable again'));
      await eventually(async () => expect(await storedText(db, id)).toBe('Seed\neditable again'), 20_000);
    }, 90_000);

    it('one nested 10,000 deep loads read-only, a restore deletes the nest bottom-up, and editing goes on', async () => {
      const { id } = await createDocument(svc, db, 'Seed');
      await storeState(id, (root) => {
        let parent: Y.XmlFragment | Y.XmlElement = root;
        for (let k = 0; k < 10_000; k++) {
          const child = new Y.XmlElement('blockquote');
          child.setAttribute('id', `q${k}`);
          parent.insert(parent === root ? root.length : 0, [child]);
          parent = child;
        }
      });
      const a = await raw(svc, id, await collabToken({ doc: id }));
      const b = await raw(svc, id, await collabToken({ doc: id }));
      await eventually(() => expect([a.stateless.length, b.stateless.length]).toEqual([1, 1]));
      // A client's delete of the outer blockquote (what overflows Yjs on a nest this deep) isn't applied. Made by
      // hand: deleting it here would overflow this process's Yjs too.
      const outer = (a.ydoc.getXmlFragment('default').get(1) as unknown as { _item: Y.Item })._item.id;
      const del = encoding.createEncoder();
      for (const n of [0, 1, outer.client, 1, outer.clock, 1]) encoding.writeVarUint(del, n);
      a.sendUpdate(encoding.toUint8Array(del));
      await eventually(() => expect(a.syncStatus.at(-1)).toBe(false));
      expect(b.ydoc.getXmlFragment('default').length).toBe(2);
      const [first] = await versionsOf(db.pool, id);
      expect((await svc.internal('POST', `/internal/documents/${id}/restore`, { versionId: first!.id, userId: newUserId() })).status).toBe(200);
      await eventually(() =>
        expect(svc.logs.find((l) => l['message'] === 'deleted what a document nested past the depth cap, before restoring it' && l['documentId'] === id)?.['types']).toBe(10_000 - 64),
      );
      // The restore deleted the rest of the nest; the document syncs and stores again.
      const c = await raw(svc, id, await collabToken({ doc: id }));
      const d = await raw(svc, id, await collabToken({ doc: id }));
      c.sendUpdate(appendParagraph(c.ydoc, 'typed by C'));
      await eventually(() => expect(JSON.stringify(d.ydoc.getXmlFragment('default').toJSON())).toContain('typed by C'));
      await eventually(async () => expect(await storedText(db, id)).toBe('Seed\ntyped by C'), 20_000);
      expect(svc.logs.some((l) => l['level'] === 'error' && l['documentId'] === id)).toBe(false);
    }, 90_000);

    it('loads no document and takes no server change while the heap is nearly full', async () => {
      const { id } = await createDocument(svc, db, 'Seed');
      const tight = await startService(db.connectionString, { NODE_OPTIONS: '--max-old-space-size=512', Collab__HeapGuardPercent: '1' });
      services.push(tight);
      expect((await open(tight, id, () => collabToken({ doc: id }))).result.failed).toBe('unavailable');
      const res = await tight.internal('POST', `/internal/documents/${id}/live-sections`, { sectionId: randomUUID() });
      expect(res.status).toBe(503);
      await eventually(() => expect(tight.logs.some((l) => l['message'] === 'the heap is nearly full: refusing to load documents or let them grow')).toBe(true));
    });
  });

  describe('connections', () => {
    it('closes a connection that asks for the whole document again and again', async () => {
      const { id } = await createDocument(svc, db, 'Seed');
      const r = await raw(svc, id, await collabToken({ doc: id, acc: 'comment' }));
      const empty = new Y.Doc();
      for (let k = 0; k < 20; k++) r.send(MESSAGE_SYNC, (e) => syncProtocol.writeSyncStep1(e, empty));
      await eventually(() => expect(r.closeCode).toBe(4429));
      await eventually(() => expect(svc.logs.some((l) => l['message'] === 'closing a connection that asks for the document too often' && l['documentId'] === id)).toBe(true));
    });

    it("closes a connection that doesn't read what it is sent", async () => {
      // About 4 MB of state, sent whole for every SyncStep1.
      const { id } = await createDocument(svc, db, 'Seed');
      const editor = await raw(svc, id, await collabToken({ doc: id }));
      // The raw client's reply to the server's SyncStep1 is acknowledged first.
      await eventually(() => expect(editor.syncStatus).toHaveLength(1));
      const acked = 1;
      for (let k = 0; k < 2; k++) {
        editor.sendUpdate(appendParagraph(editor.ydoc, `${k} ${'dolor sit amet '.repeat(130_000)}`));
        await eventually(() => expect(editor.syncStatus).toHaveLength(acked + k + 1), 20_000);
      }
      // A commenter (read-only) that stops reading after it authenticates, then asks for the document a few times.
      const name = `doc:${id}`;
      const socket = tcp(svc.port, '127.0.0.1');
      let closed = false;
      socket.on('close', () => (closed = true));
      socket.on('error', () => undefined);
      await new Promise((r) => socket.once('connect', r));
      const mask = (payload: Uint8Array) => {
        const key = randomBytes(4);
        const len = payload.length;
        const header = len < 126 ? Buffer.from([0x82, 0x80 | len]) : Buffer.from([0x82, 0x80 | 126, len >> 8, len & 0xff]);
        return Buffer.concat([header, key, Buffer.from(payload.map((b, i) => b ^ key[i % 4]!))]);
      };
      const message = (type: number, write: (e: encoding.Encoder) => void) => {
        const e = encoding.createEncoder();
        encoding.writeVarString(e, name);
        encoding.writeVarUint(e, type);
        write(e);
        return mask(encoding.toUint8Array(e));
      };
      socket.write(`GET /collab HTTP/1.1\r\nHost: x\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: ${randomBytes(16).toString('base64')}\r\nSec-WebSocket-Version: 13\r\n\r\n`);
      await new Promise((r) => socket.once('data', r));
      const token = await collabToken({ doc: id, acc: 'comment' });
      socket.write(message(2, (e) => { encoding.writeVarUint(e, 0); encoding.writeVarString(e, token); }));
      await sleep(500);
      socket.pause();
      const empty = new Y.Doc();
      for (let k = 0; k < 9; k++) {
        socket.write(message(MESSAGE_SYNC, (e) => syncProtocol.writeSyncStep1(e, empty)));
        await sleep(100);
      }
      await eventually(() => expect(svc.logs.some((l) => l['message'] === 'closing a connection that does not read what is sent to it' && l['documentId'] === id)).toBe(true), 15_000);
      socket.resume();
      await eventually(() => expect(closed).toBe(true), 10_000);
    }, 90_000);

    it('drops presence updates past the rate, and keeps the connection', async () => {
      const { id } = await createDocument(svc, db, 'Seed');
      const r = await raw(svc, id, await collabToken({ doc: id }));
      const awareness = new awarenessProtocol.Awareness(new Y.Doc());
      for (let k = 0; k < 400; k++) {
        awareness.setLocalStateField('cursor', { anchor: k, head: k });
        const update = awarenessProtocol.encodeAwarenessUpdate(awareness, [awareness.clientID]);
        r.send(MESSAGE_AWARENESS, (e) => encoding.writeVarUint8Array(e, update));
      }
      await eventually(() => expect(svc.logs.some((l) => l['message'] === 'dropping presence updates from a connection that sends too many' && l['documentId'] === id)).toBe(true));
      r.sendUpdate(appendParagraph(r.ydoc, 'still here'));
      await eventually(async () => expect(await storedText(db, id)).toContain('still here'), 20_000);
      expect(r.closeCode).toBeUndefined();
    });

    it('limits authentications and SyncStep1 per user and document, across connections', async () => {
      const { id } = await createDocument(svc, db, 'Seed');
      const user = newUserId();
      // SyncStep1 is shared across a user's connections. Each raw client sends one when it connects, and answers the
      // service's own SyncStep1 (which its per-connection limit counts too), so three requests each stay within that.
      const conns: RawClient[] = [];
      for (let k = 0; k < 3; k++) conns.push(await raw(svc, id, await collabToken({ doc: id, sub: user, acc: 'comment' })));
      const empty = new Y.Doc();
      const ask = async (c: RawClient, n: number) => {
        for (let k = 0; k < n; k++) c.send(MESSAGE_SYNC, (e) => syncProtocol.writeSyncStep1(e, empty));
        await sleep(300);
      };
      await ask(conns[0]!, 3);
      await ask(conns[1]!, 3);
      expect(conns.map((c) => c.closeCode)).toEqual([undefined, undefined, undefined]);
      // Three on connecting and six since: the third connection's second request is the eleventh.
      await ask(conns[2]!, 2);
      await eventually(() => expect(conns.map((c) => c.closeCode)).toEqual([undefined, undefined, 4429]));
      // Authentications: a burst of ten per user and document, then refused (another user, whose SyncStep1s are
      // still to spend: each of these connections sends one).
      const other = newUserId();
      const results: string[] = [];
      for (let k = 0; k < 12; k++) {
        const r = await openRaw(svc.port, id, await collabToken({ doc: id, sub: other, acc: 'comment' }));
        raws.push(r);
        results.push(r.auth.scope ?? r.auth.denied ?? '');
        r.destroy();
      }
      expect(results.slice(0, 10).every((r) => r === 'readonly')).toBe(true);
      expect(results.slice(10)).toEqual(['rate-limited', 'rate-limited']);
      expect((await open(svc, id, () => collabToken({ doc: id, acc: 'comment' }))).result.authenticated).toBe('readonly');
    });

    it('refuses authentications past the per-user limit before reading the database', async () => {
      const { id } = await createDocument(svc, db, 'Seed');
      const user = newUserId();
      for (let k = 0; k < 10; k++) {
        const r = await openRaw(svc.port, id, await collabToken({ doc: id, sub: user, acc: 'comment' }));
        raws.push(r);
        expect(r.auth.scope).toBe('readonly');
        r.destroy();
      }
      // With the document's row locked, a lookup would wait: the refusal comes at once, so it made none.
      const lock = await db.pool.connect();
      try {
        await lock.query('BEGIN');
        await lock.query('LOCK TABLE documents IN ACCESS EXCLUSIVE MODE');
        const started = Date.now();
        const r = await openRaw(svc.port, id, await collabToken({ doc: id, sub: user, acc: 'comment' }));
        raws.push(r);
        expect(r.auth.denied).toBe('rate-limited');
        expect(Date.now() - started).toBeLessThan(3000);
        r.destroy();
      } finally {
        await lock.query('COMMIT');
        lock.release();
      }
    });

    it('drops presence messages over 64 KiB before decoding them, and relays only allowlisted fields', async () => {
      const { id } = await createDocument(svc, db, 'Seed');
      const sender = await raw(svc, id, await collabToken({ doc: id }));
      const watcher = await open(svc, id, () => collabToken({ doc: id }));
      const awareness = new awarenessProtocol.Awareness(new Y.Doc());
      const send = () => {
        const update = awarenessProtocol.encodeAwarenessUpdate(awareness, [awareness.clientID]);
        sender.send(MESSAGE_AWARENESS, (e) => encoding.writeVarUint8Array(e, update));
      };
      awareness.setLocalState({ user: { name: 'Mallory', avatar: 'https://example.test/a.png' }, cursor: { anchor: 1 }, junk: 'x'.repeat(70 * 1024) });
      send();
      awareness.setLocalState({ user: { name: 'Mallory', avatar: 'https://example.test/a.png' }, cursor: { anchor: 2 }, sel: { a: 1 } });
      send();
      await eventually(() => expect(watcher.provider.awareness?.getStates().get(awareness.clientID)).toBeDefined());
      const seen = watcher.provider.awareness!.getStates().get(awareness.clientID)!;
      expect(seen).toEqual({ user: { id: expect.any(String), name: 'Ada', color: '#2563eb', readOnly: false }, cursor: { anchor: 2 } });
      await eventually(() => expect(svc.logs.some((l) => l['message'] === 'dropping a presence update that is too large' && l['documentId'] === id)).toBe(true));
      expect(sender.closeCode).toBeUndefined();
    });

    it('caps connections per user and document, and per user', async () => {
      const capped = await startService(db.connectionString, { Collab__MaxConnectionsPerUserPerDocument: '2', Collab__MaxConnectionsPerUser: '3' });
      services.push(capped);
      const user = newUserId();
      const [a, b, c] = [await createDocument(capped, db, 'A'), await createDocument(capped, db, 'B'), await createDocument(capped, db, 'C')];
      const tokenFor = (doc: string) => () => collabToken({ doc, sub: user });
      const a1 = await open(capped, a.id, tokenFor(a.id));
      expect((await open(capped, a.id, tokenFor(a.id))).result.authenticated).toBe('read-write');
      expect((await open(capped, a.id, tokenFor(a.id))).result.failed).toBe('too-many-connections');
      expect((await open(capped, b.id, tokenFor(b.id))).result.authenticated).toBe('read-write');
      expect((await open(capped, c.id, tokenFor(c.id))).result.failed).toBe('too-many-connections');
      // Someone else isn't affected.
      expect((await open(capped, a.id, () => collabToken({ doc: a.id }))).result.authenticated).toBe('read-write');
      // A closed connection no longer counts.
      a1.close();
      await eventually(async () => expect((await open(capped, c.id, tokenFor(c.id))).result.authenticated).toBe('read-write'));
    }, 60_000);

    it('closes a connection that does not authenticate within 10 seconds, or queues more than 256 KiB first', async () => {
      const { id } = await createDocument(svc, db, 'Seed');
      const idle = await bareSocket(svc);
      const flooding = await bareSocket(svc);
      const forged = await bareSocket(svc);
      const e = encoding.createEncoder();
      encoding.writeVarString(e, `doc:${id}`);
      encoding.writeVarUint(e, MESSAGE_SYNC);
      encoding.writeVarUint8Array(e, new Uint8Array(300 * 1024));
      flooding.ws.send(encoding.toUint8Array(e));
      // A token that doesn't verify (signed with another key) doesn't count as authenticating either.
      const auth = encoding.createEncoder();
      encoding.writeVarString(auth, `doc:${id}`);
      encoding.writeVarUint(auth, MESSAGE_AUTH);
      encoding.writeVarUint(auth, 0);
      encoding.writeVarString(auth, await collabToken({ doc: id, secret: 'another-token-secret-0123456789abcdefghijk' }));
      forged.ws.send(encoding.toUint8Array(auth));
      // An editor that authenticated and then says nothing stays connected.
      const editor = await open(svc, id, () => collabToken({ doc: id }));
      const flood = await flooding.closed;
      expect(flood.atMs).toBeLessThan(5000);
      for (const socket of [idle, forged]) {
        const closed = await socket.closed;
        expect(closed.atMs).toBeGreaterThanOrEqual(9500);
        expect(closed.atMs).toBeLessThan(15_000);
      }
      expect(editor.closes).toEqual([]);
      expect(editor.provider.isSynced).toBe(true);
    }, 60_000);

    it('holds a socket whose valid token was then refused to that deadline', async () => {
      // A verified token for a document that doesn't exist: refused after the lookup, and never authenticated.
      const missing = randomUUID();
      const refused = await bareSocket(svc);
      const auth = encoding.createEncoder();
      encoding.writeVarString(auth, `doc:${missing}`);
      encoding.writeVarUint(auth, MESSAGE_AUTH);
      encoding.writeVarUint(auth, 0);
      encoding.writeVarString(auth, await collabToken({ doc: missing }));
      refused.ws.send(encoding.toUint8Array(auth));
      const closed = await refused.closed;
      expect(closed.atMs).toBeGreaterThanOrEqual(9500);
      expect(closed.atMs).toBeLessThan(15_000);
    }, 60_000);

    it("doesn't count collab's own time against that deadline: a valid token waits for a slow database, not cut off", async () => {
      const { id } = await createDocument(svc, db, 'Seed');
      // Reading the document's row waits 12 s, as a database too busy to answer would make it.
      const lock = await db.pool.connect();
      const since = svc.logs.length;
      let editor: Client;
      try {
        await lock.query('BEGIN');
        await lock.query('LOCK TABLE documents IN ACCESS EXCLUSIVE MODE');
        const pending = connect(svc.wsUrl, id, () => collabToken({ doc: id }), { timeoutMs: 40_000 });
        await sleep(12_000);
        await lock.query('COMMIT');
        editor = await pending;
      } finally {
        lock.release();
      }
      clients.push(editor);
      expect(editor.result.authenticated).toBe('read-write');
      expect(editor.closes).toEqual([]);
      expect(editor.tokenCalls).toBe(1);
      expect(svc.logs.slice(since).some((l) => l['message'] === 'closing a connection that did not authenticate in time')).toBe(false);
    }, 60_000);
  });

  describe('token expiry', () => {
    it('closes a connection when its token expires (4206), and the client resumes with a fresh token, keeping its edits', async () => {
      const { id } = await createDocument(svc, db, 'Before expiry');
      let calls = 0;
      // The first token expires in 3 seconds; the next ones are ordinary.
      const editor = await open(svc, id, () => {
        const now = Math.floor(Date.now() / 1000);
        return collabToken({ doc: id, ...(calls++ === 0 ? { iat: now, exp: now + 3 } : {}) });
      });
      const r = await raw(svc, id, await collabToken({ doc: id, exp: Math.floor(Date.now() / 1000) + 3 }));
      await eventually(() => expect(editor.closes).toContain(4206), 10_000);
      // An edit while it reconnects stays in the client's Y.Doc and is sent once it is back.
      typeInFirstParagraph(editor.ydoc, ' and after');
      await eventually(() => expect(r.closeCode).toBe(4206));
      await eventually(() => expect(editor.tokenCalls).toBe(2), 10_000);
      await eventually(async () => expect(await storedText(db, id)).toContain('Before expiry and after'), 20_000);
      await eventually(() => expect(svc.logs.some((l) => l['message'] === 'token expired; closing its connection' && l['documentId'] === id)).toBe(true));
    }, 60_000);
  });
});
