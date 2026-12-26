// Reader documents (C18.3) and public renders (C21) against a real PostgreSQL: View access syncs `view:<id>`, which
// holds the accepted view without comments and nothing else, stays live, is rebuilt when a refresh fails, is never
// stored, mirrors presence, and closes with the full document.
import { randomUUID } from 'node:crypto';
import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import * as encoding from 'lib0/encoding';
import * as awarenessProtocol from 'y-protocols/awareness';
import * as syncProtocol from 'y-protocols/sync';
import * as Y from 'yjs';
import { buildProjection, getArxticSchema, publicView, readerView, renderHash, type Projection } from '@arxtic/doc-core';
import { collabToken, connect, eventually, typeInFirstParagraph, type Client } from '../support/clients.js';
import { createDocument, projectionOf, SECTION, sectionBlock, suggestionBlocks, withSection } from '../support/documents.js';
import { createTestDatabase, describeWithDb, insertDocument, newUserId, type TestDatabase } from '../support/postgres.js';
import { openRaw, type RawClient } from '../support/raw-client.js';
import { startService, TEST_WORKSPACE, type RunningService } from '../support/service.js';

const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));
const MESSAGE_AWARENESS = 1;
const READER_MAX_WAIT_MS = 2000;
/** What a reader must never hold (C18.5): text in pending insertions, and any suggestion or comment mark. */
const CANARY = 'zebracanary';
const PERSON_CANARY = 'okapicanary';
const MARK_NAMES = ['suggestionInsert', 'suggestionDelete', 'suggestion', 'comment'];

/** Appends `text` to the first paragraph's text, with Yjs formatting attributes (marks) on it. */
function insertMarked(ydoc: Y.Doc, text: string, attributes: Record<string, unknown>): void {
  ydoc.transact(() => {
    const p = ydoc.getXmlFragment('default').toArray().find((c) => c instanceof Y.XmlElement && c.nodeName === 'paragraph') as Y.XmlElement;
    const t = p.toArray().find((c) => c instanceof Y.XmlText) as Y.XmlText;
    t.insert(t.length, text, attributes);
  });
}

/** Formats the first `length` characters of the first paragraph (a comment mark, say). */
function formatFirst(ydoc: Y.Doc, length: number, attributes: Record<string, unknown>): void {
  ydoc.transact(() => {
    const p = ydoc.getXmlFragment('default').toArray().find((c) => c instanceof Y.XmlElement && c.nodeName === 'paragraph') as Y.XmlElement;
    (p.toArray().find((c) => c instanceof Y.XmlText) as Y.XmlText).format(0, length, attributes);
  });
}

describeWithDb('reader documents (C18)', () => {
  let db: TestDatabase;
  let svc: RunningService;
  const services: RunningService[] = [];
  const clients: Client[] = [];
  const raws: RawClient[] = [];

  beforeAll(async () => {
    db = await createTestDatabase();
    svc = await startService(db.connectionString, {
      Collab__SaveDebounceMs: '200',
      Collab__SaveMaxDebounceMs: '1000',
      ARXTIC_COLLAB_TEST_FAULTS: 'reader-refresh',
    });
    services.push(svc);
  });
  afterAll(async () => {
    for (const c of clients) c.close();
    for (const r of raws) r.destroy();
    await Promise.all(services.map((s) => s.stop()));
    await db.drop();
  });

  const editor = async (id: string, opts: { sub?: string; acc?: string; s?: RunningService } = {}) => {
    const c = await connect((opts.s ?? svc).wsUrl, id, () => collabToken({ doc: id, sub: opts.sub, acc: opts.acc ?? 'edit' }));
    clients.push(c);
    return c;
  };
  const reader = async (id: string, opts: { sub?: string; name?: string; extra?: Record<string, unknown>; s?: RunningService } = {}) => {
    const c = await connect((opts.s ?? svc).wsUrl, id, () => collabToken({ doc: id, sub: opts.sub, acc: 'view', name: opts.name, extra: opts.extra }), {
      name: `view:${id}`,
    });
    clients.push(c);
    return c;
  };
  const patch = async (id: string, body: Record<string, unknown>) => {
    const res = await svc.internal('POST', `/internal/documents/${id}/patch`, body);
    const text = await res.text();
    expect(res.status, text).toBe(200);
    return JSON.parse(text) as { applied: number[]; projection: Projection };
  };
  const resolve = async (id: string, suggestionId: string, action: 'accept' | 'reject') => {
    const res = await svc.internal('POST', `/internal/documents/${id}/suggestions/${suggestionId}/resolve`, {
      action,
      blocks: await suggestionBlocks(svc, id, suggestionId),
      userId: newUserId(),
    });
    expect(res.status, await res.clone().text()).toBe(200);
  };

  /** What of the leak checklist the reader's whole Yjs state holds: the binary update, and the decoded document. */
  function leaks(c: Client, extra: string[] = []): string[] {
    const binary = Buffer.from(Y.encodeStateAsUpdate(c.ydoc));
    // The Y.Doc as XML (attributes and formatting by name), and the document without its empty (null) attributes.
    const decoded = c.ydoc.getXmlFragment('default').toString() + JSON.stringify(c.node().toJSON(), (_k, v: unknown) => (v === null ? undefined : v));
    return [CANARY, PERSON_CANARY, ...MARK_NAMES, ...extra].filter((s) => binary.includes(Buffer.from(s, 'utf8')) || decoded.includes(s));
  }

  /** The reader holds exactly the reader view of what the editor holds. */
  const sameAsReaderView = (r: Client, full: Client) =>
    eventually(() => expect(r.node().toJSON()).toEqual(readerView(full.node()).toJSON()), 10_000);

  describe('content', () => {
    it('holds none of the leak checklist after an AI suggestion, a person\'s suggestion, a comment, an accept, a reject and a restore', async () => {
      const { id, projection } = await createDocument(svc, db, withSection('Starter costs twelve dollars a month.'));
      const ada = newUserId();
      const full = await editor(id, { sub: ada });
      const view = await reader(id);
      expect(view.result.authenticated).toBe('readonly');
      await sameAsReaderView(view, full);
      expect(leaks(view)).toEqual([]);

      // An AI suggestion holding the canary.
      const ai = randomUUID();
      const target = sectionBlock(projection);
      expect((await patch(id, { sectionId: SECTION, suggestionId: ai, mode: 'suggest', edits: [{ op: 'replace', ...target, markdown: `Starter costs ${CANARY} dollars a month.` }] })).applied).toEqual([0]);
      await eventually(() => expect(full.node().textContent).toContain(CANARY));
      // A named version while it is pending, restored at the end.
      const named = (await (await svc.internal('POST', `/internal/documents/${id}/versions`, { reason: 'Named', name: 'pending', userId: newUserId() })).json()) as { id: string };

      // A person's suggestion, registered (C20.3) and written by the person's editor, and a comment anchored by the
      // comments route (C19.3).
      const person = randomUUID();
      const thread = randomUUID();
      expect((await svc.internal('POST', `/internal/documents/${id}/suggestions/register`, { suggestionId: person, userId: ada })).status).toBe(204);
      insertMarked(full.ydoc, ` ${PERSON_CANARY}`, { suggestionInsert: { suggestionId: person } });
      const intro = projection.blocks.find((b) => b.text === 'Intro outside the section.')!.id;
      const anchored = await svc.internal('POST', `/internal/documents/${id}/comments`, {
        action: 'add',
        threadId: thread,
        start: { block: intro, offset: 0 },
        end: { block: intro, offset: 5 },
        quote: 'Intro',
      });
      expect(anchored.status, await anchored.clone().text()).toBe(200);
      await eventually(() => expect(full.node().toJSON()).toMatchObject({ type: 'doc' }));
      await sleep(READER_MAX_WAIT_MS + 300);
      await sameAsReaderView(view, full);
      expect(leaks(view, [ai, person, thread])).toEqual([]);
      // The check finds them where they are: in the full document.
      expect(leaks(full, [ai, person, thread])).toEqual(expect.arrayContaining([CANARY, PERSON_CANARY, 'suggestionInsert', 'suggestionDelete', 'comment', ai, person, thread]));

      // An accept: a second AI suggestion's text becomes the reader's.
      const accepted = randomUUID();
      await patch(id, { sectionId: SECTION, suggestionId: accepted, mode: 'suggest', edits: [{ op: 'insert_after', block: sectionBlock(projection).block, markdown: 'Pro costs forty dollars.' }] });
      await resolve(id, accepted, 'accept');
      await eventually(() => expect(view.node().textContent).toContain('Pro costs forty dollars.'), READER_MAX_WAIT_MS + 3000);
      // A reject: the canary leaves the full document too.
      await resolve(id, ai, 'reject');
      await eventually(() => expect(full.node().textContent).not.toContain(CANARY));
      await sameAsReaderView(view, full);
      expect(leaks(view, [ai, person, thread, accepted])).toEqual([]);

      // A restore of the version that held the pending canary.
      expect((await svc.internal('POST', `/internal/documents/${id}/restore`, { versionId: named.id, userId: newUserId() })).status).toBe(200);
      await eventually(() => expect(full.node().textContent).toContain(CANARY));
      await sameAsReaderView(view, full);
      expect(leaks(view, [ai, person, thread, accepted])).toEqual([]);

      // A reader that connects now gets the same, from a fresh Y.Doc.
      const late = await reader(id);
      expect(late.node().toJSON()).toEqual(view.node().toJSON());
      expect(leaks(late, [ai, person, thread])).toEqual([]);
    }, 90_000);

    it('keeps block IDs, sections and mentions; drops comment marks, and shows pending deletions as plain text', async () => {
      const ada = randomUUID();
      const { id, projection: created } = await createDocument(svc, db, `${withSection('Kept text.')}\nHello @[Ada](arxtic-user:${ada}).\n`);
      const bea = newUserId();
      const full = await editor(id, { sub: bea });
      const view = await reader(id);
      const heading = created.blocks[0]!.id;
      const thread = randomUUID();
      const anchored = await svc.internal('POST', `/internal/documents/${id}/comments`, { action: 'add', threadId: thread, start: { block: heading, offset: 0 }, end: { block: heading, offset: 3 }, quote: 'Pri' });
      expect(anchored.status).toBe(200);
      // Bea's registered suggestion deleting "Pr" (a person's suggestion, C20.3).
      const del = randomUUID();
      expect((await svc.internal('POST', `/internal/documents/${id}/suggestions/register`, { suggestionId: del, userId: bea })).status).toBe(204);
      formatFirst(full.ydoc, 2, { suggestionDelete: { suggestionId: del } });
      await eventually(() => expect(JSON.stringify(full.node().toJSON())).toContain(del));
      await eventually(() => expect(JSON.stringify(full.node().toJSON())).toContain(thread));
      await sameAsReaderView(view, full);
      const node = view.node();
      const projection = buildProjection(node);
      expect(projection.sections.map((s) => s.sectionId)).toEqual([SECTION]);
      expect(projection.blocks.map((b) => b.id)).toEqual(buildProjection(full.node()).blocks.map((b) => b.id));
      expect(JSON.stringify(node.toJSON())).toContain(ada);
      expect(leaks(view, [del, thread])).toEqual([]);
      expect(node.textContent).toContain('Pricing');
    });
  });

  describe('live', () => {
    it(`reaches a reader within ReaderMaxWaitMs + 500 ms, even while the full document keeps changing`, async () => {
      const { id } = await createDocument(svc, db, 'Live text');
      const full = await editor(id);
      const view = await reader(id);
      // Typing every 100 ms for 3 s: the trailing debounce never settles, so only the maximum wait refreshes.
      const started = Date.now();
      let seenAt = 0;
      const watch = setInterval(() => {
        if (!seenAt && view.node().textContent.includes('Live text a')) seenAt = Date.now();
      }, 20);
      for (let k = 0; k < 30; k++) {
        typeInFirstParagraph(full.ydoc, k === 0 ? ' a' : 'b');
        await sleep(100);
      }
      clearInterval(watch);
      expect(seenAt, 'the first change reached the reader while typing went on').toBeGreaterThan(0);
      expect(seenAt - started).toBeLessThan(READER_MAX_WAIT_MS + 500);
      await eventually(() => expect(view.node().textContent).toBe(full.node().textContent), READER_MAX_WAIT_MS + 500);
    });

    it('brings an accepted change to a reader within ReaderMaxWaitMs + 500 ms', async () => {
      const { id, projection } = await createDocument(svc, db, withSection());
      const view = await reader(id);
      const suggestionId = randomUUID();
      await patch(id, { sectionId: SECTION, suggestionId, mode: 'suggest', edits: [{ op: 'replace', ...sectionBlock(projection), markdown: 'Starter costs $15 per month.' }] });
      await sleep(READER_MAX_WAIT_MS + 300);
      expect(view.node().textContent).toContain('$12');
      expect(view.node().textContent).not.toContain('$15');
      const accepted = Date.now();
      await resolve(id, suggestionId, 'accept');
      await eventually(() => expect(view.node().textContent).toContain('$15 per month'), READER_MAX_WAIT_MS + 500, 10);
      expect(Date.now() - accepted).toBeLessThan(READER_MAX_WAIT_MS + 500);
    });
  });

  describe('rebuilding', () => {
    it('closes readers with 4206 when a refresh fails; a fresh Y.Doc then gets exactly the reader view, nothing doubled', async () => {
      const { id } = await createDocument(svc, db, 'Before the failure');
      const full = await editor(id);
      const broken = await reader(id);
      typeInFirstParagraph(full.ydoc, ' fail-reader-refresh');
      await eventually(() => expect(broken.closes).toContain(4206), READER_MAX_WAIT_MS + 3000);
      broken.close();
      await eventually(() => expect(svc.logs.some((l) => l['message'] === 'refreshing a reader document failed; its readers reconnect to a fresh one' && l['documentId'] === id)).toBe(true));
      const fresh = await reader(id);
      expect(fresh.result.authenticated).toBe('readonly');
      expect(fresh.node().textContent).toBe('Before the failure fail-reader-refresh');
      await sameAsReaderView(fresh, full);
      // It is a new reader document: it refreshes again once the trouble is gone.
      full.ydoc.transact(() => {
        const t = (full.ydoc.getXmlFragment('default').get(0) as Y.XmlElement).get(0) as Y.XmlText;
        t.delete(t.length - ' fail-reader-refresh'.length, ' fail-reader-refresh'.length);
        t.insert(t.length, ' and after');
      });
      await eventually(() => expect(fresh.node().textContent).toBe('Before the failure and after'), READER_MAX_WAIT_MS + 3000);
      expect(fresh.closes).not.toContain(4206);
    });
  });

  describe('never stored, always read-only', () => {
    it('stores nothing for a reader document, and drops what a reader writes', async () => {
      const { id } = await createDocument(svc, db, 'Stored once');
      const stores = () => svc.logs.filter((l) => l['message'] === 'stored' && l['documentId'] === id).length;
      await eventually(() => expect(stores()).toBe(1));
      const { rows: before } = await db.pool.query<{ updated_at: Date }>('SELECT updated_at FROM document_states WHERE document_id = $1', [id]);
      const view = await reader(id);
      const other = await reader(id);
      typeInFirstParagraph(view.ydoc, ' vandalism');
      await sleep(1500);
      expect(other.node().textContent).toBe('Stored once');
      expect((await projectionOf(svc, id)).blocks[0]!.text).toBe('Stored once');
      const { rows: after } = await db.pool.query<{ updated_at: Date }>('SELECT updated_at FROM document_states WHERE document_id = $1', [id]);
      expect(after[0]!.updated_at).toEqual(before[0]!.updated_at);
      expect(stores()).toBe(1);
    });

    it('unloads the reader document with its last reader, and lets the full document go', async () => {
      const { id } = await createDocument(svc, db, 'Comes and goes');
      const view = await reader(id);
      await eventually(() => expect(svc.logs.some((l) => l['message'] === 'loaded a reader document' && l['documentId'] === id)).toBe(true));
      view.close();
      await eventually(() => expect(svc.logs.some((l) => l['message'] === 'unloaded a reader document' && l['documentId'] === id)).toBe(true));
      await eventually(() => expect(svc.logs.some((l) => l['message'] === 'unloaded' && l['documentId'] === id)).toBe(true));
    });
  });

  describe('presence', () => {
    it('mirrors readers and editors to each other, without carets, and nobody can speak for a mirrored client', async () => {
      const { id } = await createDocument(svc, db, 'Presence');
      const editorId = newUserId();
      const readerId = newUserId();
      const full = await editor(id, { sub: editorId });
      full.provider.setAwarenessField('user', { readOnly: false });
      full.provider.setAwarenessField('cursor', { anchor: 1, head: 2 });
      const watcher = await editor(id, { acc: 'comment' });
      const view = await reader(id, { sub: readerId, name: 'Rita', extra: { gst: true } });
      view.provider.setAwarenessField('user', { readOnly: true });
      view.provider.setAwarenessField('cursor', { anchor: 1, head: 1 });
      // The editor sees the reader: read-only, a guest, no caret.
      await eventually(() => {
        const seen = [...full.provider.awareness!.getStates().values()].find((s) => s['user']?.id === readerId);
        expect(seen).toEqual({ user: { id: readerId, name: 'Rita', color: '#2563eb', readOnly: true, guest: true } });
      });
      // The reader sees the editor, without a caret.
      await eventually(() => {
        const seen = [...view.provider.awareness!.getStates().values()].find((s) => s['user']?.id === editorId);
        expect(seen).toEqual({ user: { id: editorId, name: 'Ada', color: '#2563eb', readOnly: false } });
      });

      // A reader announcing the editor's client ID changes nothing on either side.
      const mallory = await openRaw(svc.port, id, await collabToken({ doc: id, acc: 'view' }), { name: `view:${id}` });
      raws.push(mallory);
      const forged = new awarenessProtocol.Awareness(new Y.Doc());
      forged.clientID = full.ydoc.clientID;
      forged.setLocalState({ user: { name: 'Mallory' } });
      forged.setLocalState({ user: { name: 'Mallory again' } });
      const update = awarenessProtocol.encodeAwarenessUpdate(forged, [forged.clientID]);
      mallory.send(MESSAGE_AWARENESS, (e) => encoding.writeVarUint8Array(e, update));
      await sleep(500);
      expect(watcher.provider.awareness!.getStates().get(full.ydoc.clientID)).toEqual({ user: { id: editorId, name: 'Ada', color: '#2563eb', readOnly: false }, cursor: { anchor: 1, head: 2 } });
      expect(view.provider.awareness!.getStates().get(full.ydoc.clientID)).toEqual({ user: { id: editorId, name: 'Ada', color: '#2563eb', readOnly: false } });

      // Leaving takes the mirrored state with it.
      view.close();
      await eventually(() => expect([...full.provider.awareness!.getStates().values()].some((s) => s['user']?.id === readerId)).toBe(false));
      const second = await reader(id);
      full.close();
      await eventually(() => expect([...second.provider.awareness!.getStates().values()].some((s) => s['user']?.id === editorId)).toBe(false));
    });
  });

  describe('closing', () => {
    it('closes the named users on both documents (userIds), to the millisecond, and leaves everyone else', async () => {
      const { id } = await createDocument(svc, db, 'Link revoked');
      const [vera, carl, eddy] = [newUserId(), newUserId(), newUserId()];
      const veraKept = await collabToken({ doc: id, sub: vera, acc: 'view' });
      const veraConn = await connect(svc.wsUrl, id, veraKept, { name: `view:${id}` });
      clients.push(veraConn);
      const carlConn = await editor(id, { sub: carl, acc: 'comment' });
      const eddyConn = await editor(id, { sub: eddy });
      const changedAt = Date.now();
      await sleep(2);
      const veraAfter = await collabToken({ doc: id, sub: vera, acc: 'view', iatMs: Date.now() });
      const res = await svc.internal('POST', `/internal/documents/${id}/disconnect`, { userIds: [vera, carl], issuedBefore: changedAt });
      expect(res.status).toBe(204);
      await eventually(() => expect(veraConn.closes).toContain(4205));
      await eventually(() => expect(carlConn.closes).toContain(4205));
      await sleep(300);
      expect(eddyConn.closes).toEqual([]);
      // A token from before the change is refused; one issued a millisecond after it is accepted.
      const stale = await connect(svc.wsUrl, id, veraKept, { name: `view:${id}` });
      clients.push(stale);
      expect(stale.result.failed).toBe('permission-denied');
      const fresh = await connect(svc.wsUrl, id, veraAfter, { name: `view:${id}` });
      clients.push(fresh);
      expect(fresh.result.authenticated).toBe('readonly');
    });

    it('refuses a malformed userIds, or one with userId', async () => {
      const id = randomUUID();
      for (const body of [{ userIds: [] }, { userIds: ['x'] }, { userIds: 'x' }, { userId: newUserId(), userIds: [newUserId()] }]) {
        expect((await svc.internal('POST', `/internal/documents/${id}/disconnect`, body)).status).toBe(400);
      }
      const many = Array.from({ length: 1001 }, () => newUserId());
      expect((await svc.internal('POST', `/internal/documents/${id}/disconnect`, { userIds: many })).status).toBe(413);
    });

    it('closes readers with a document-wide disconnect, a workspace disconnect, and a delete', async () => {
      const { id } = await createDocument(svc, db, 'Everyone out');
      const user = newUserId();
      const a = await reader(id, { sub: user });
      expect((await svc.internal('POST', `/internal/documents/${id}/disconnect`, { issuedBefore: Date.now() })).status).toBe(204);
      await eventually(() => expect(a.closes).toContain(4205));
      a.close();
      await sleep(5);
      const b = await reader(id, { sub: user });
      expect((await svc.internal('POST', `/internal/workspaces/${TEST_WORKSPACE}/disconnect`, { userId: user, issuedBefore: Date.now() })).status).toBe(204);
      await eventually(() => expect(b.closes).toContain(4205));
      b.close();
      await sleep(5);
      const c = await reader(id);
      expect((await svc.internal('DELETE', `/internal/documents/${id}`)).status).toBe(204);
      await eventually(() => expect(c.closes).toContain(4205));
      await eventually(() => expect(svc.logs.some((l) => l['message'] === 'unloaded a reader document' && l['documentId'] === id)).toBe(true));
    });
  });

  describe('limits', () => {
    it('counts reader connections toward the per-user caps, under the document', async () => {
      const capped = await startService(db.connectionString, { Collab__MaxConnectionsPerUserPerDocument: '2' });
      services.push(capped);
      const { id } = await createDocument(capped, db, 'Capped');
      const user = newUserId();
      expect((await reader(id, { sub: user, s: capped })).result.authenticated).toBe('readonly');
      expect((await editor(id, { sub: user, acc: 'comment', s: capped })).result.authenticated).toBe('readonly');
      expect((await reader(id, { sub: user, s: capped })).result.failed).toBe('too-many-connections');
    });

    it('refuses to load a reader document when the heap is nearly full (1013 "try again")', async () => {
      const { id } = await createDocument(svc, db, 'Seed');
      const tight = await startService(db.connectionString, { NODE_OPTIONS: '--max-old-space-size=512', Collab__HeapGuardPercent: '1' });
      services.push(tight);
      expect((await reader(id, { s: tight })).result.failed).toBe('unavailable');
    });

    it('rate-limits a reader asking for the document again and again (4429)', async () => {
      const { id } = await createDocument(svc, db, 'Seed');
      const r = await openRaw(svc.port, id, await collabToken({ doc: id, acc: 'view' }), { name: `view:${id}` });
      raws.push(r);
      expect(r.auth.scope).toBe('readonly');
      const empty = new Y.Doc();
      for (let k = 0; k < 20; k++) r.send(0, (e) => syncProtocol.writeSyncStep1(e, empty));
      await eventually(() => expect(r.closeCode).toBe(4429));
    });

    it('builds the reader document of a document over its caps once, from its stored Markdown', async () => {
      // A document stored past the 20,000-block cap (as before the caps): read-only for everyone.
      const id = await insertDocument(db.pool);
      const ydoc = new Y.Doc();
      ydoc.transact(() => {
        const fragment = ydoc.getXmlFragment('default');
        const items: Y.XmlElement[] = [];
        for (let i = 0; i < 20_050; i++) {
          const p = new Y.XmlElement('paragraph');
          p.setAttribute('id', randomUUID());
          p.insert(0, [new Y.XmlText(`p${i}`)]);
          items.push(p);
        }
        fragment.insert(0, items);
      });
      await db.pool.query('INSERT INTO document_states (document_id, state, updated_at) VALUES ($1, $2, now())', [id, Buffer.from(Y.encodeStateAsUpdate(ydoc))]);
      await db.pool.query(
        `INSERT INTO document_projections (document_id, state_hash, projection, markdown, plain_text, search_vector, section_ids, word_count, updated_at)
         VALUES ($1, 'x', '{}'::jsonb, $2, '', to_tsvector('simple', ''), '{}', 0, now())`,
        [id, 'The stored accepted view.\n'],
      );
      const view = await reader(id);
      expect(view.result.authenticated).toBe('readonly');
      expect(view.node().textContent).toBe('The stored accepted view.');
    }, 60_000);
  });
});

describeWithDb('public renders (C21)', () => {
  let db: TestDatabase;
  let svc: RunningService;
  const schema = getArxticSchema();

  beforeAll(async () => {
    db = await createTestDatabase();
    svc = await startService(db.connectionString, { Collab__SaveDebounceMs: '200', Collab__SaveMaxDebounceMs: '1000' });
  });
  afterAll(async () => {
    await svc.stop();
    await db.drop();
  });

  const render = async (id: string) => {
    const res = await svc.internal('GET', `/internal/documents/${id}/render?view=public`);
    const text = await res.text();
    expect(res.status, text).toBe(200);
    return (JSON.parse(text) as { render: { content: unknown; renderHash: string } }).render;
  };
  const cachedFor = (id: string) =>
    svc.logs.filter((l) => l['message'] === 'rendered a view' && l['view'] === 'public' && l['sectionId'] === null && l['documentId'] === id).map((l) => l['cached']);

  it('renders the public view: no pending suggestions, comments, mention IDs or arxtic- links; only C2 links', async () => {
    const ada = randomUUID();
    const other = randomUUID();
    const { id, projection } = await createDocument(
      svc,
      db,
      `${withSection('Starter costs $12.')}\nHi @[Ada](arxtic-user:${ada}), see [the other](arxtic-document:${other}), [the site](https://example.com) and [pricing](#pricing).\n`,
    );
    const suggestionId = randomUUID();
    const res = await svc.internal('POST', `/internal/documents/${id}/patch`, {
      sectionId: SECTION,
      suggestionId,
      mode: 'suggest',
      edits: [{ op: 'replace', ...sectionBlock(projection), markdown: `Starter costs ${CANARY}.` }],
    });
    expect(res.status).toBe(200);
    const r = await render(id);
    const json = JSON.stringify(r.content);
    for (const leak of [CANARY, ada, other, 'arxtic-', 'suggestionInsert', 'suggestionDelete', '"suggestion":{', 'comment', suggestionId, 'mention']) {
      expect(json, leak).not.toContain(leak);
    }
    expect(json).toContain('@Ada');
    expect(json).toContain('https://example.com');
    expect(json).toContain('#pricing');
    expect(json).toContain('Starter costs $12.');
    const node = schema.nodeFromJSON(r.content);
    expect(r.renderHash).toBe(renderHash(node));
    expect(publicView(node).toJSON()).toEqual(node.toJSON());
  });

  it('answers a render whose hash it has from memory; a pending suggestion keeps the hash but renders again', async () => {
    const { id, projection } = await createDocument(svc, db, withSection());
    const first = await render(id);
    const second = await render(id);
    expect(second).toEqual(first);
    await eventually(() => expect(cachedFor(id)).toEqual([false, true]));
    const res = await svc.internal('POST', `/internal/documents/${id}/patch`, {
      sectionId: SECTION,
      suggestionId: randomUUID(),
      mode: 'suggest',
      edits: [{ op: 'replace', ...sectionBlock(projection), markdown: 'Starter costs $99.' }],
    });
    expect(res.status).toBe(200);
    const pending = await render(id);
    expect(pending.renderHash).toBe(first.renderHash);
    // Renders are cached per state hash too, so the hidden suggestion is a new entry with the same render hash.
    await eventually(() => expect(cachedFor(id)).toEqual([false, true, false]));
  });

  it('renders the same from the stored state as from the live document', async () => {
    const { id } = await createDocument(svc, db, withSection('Stored or live.'));
    // Not loaded: from the stored state, in the conversion pool.
    const stored = await render(id);
    const full = await connect(svc.wsUrl, id, () => collabToken({ doc: id }));
    try {
      const live = await render(id);
      expect(live).toEqual(stored);
      typeInFirstParagraph(full.ydoc, ' Changed.');
      await eventually(async () => expect(JSON.stringify((await render(id)).content)).toContain('Changed.'));
    } finally {
      full.close();
    }
  });

  it('refuses another view, an unknown document and one without content', async () => {
    const { id } = await createDocument(svc, db, 'x');
    expect((await svc.internal('GET', `/internal/documents/${id}/render`)).status).toBe(400);
    expect((await svc.internal('GET', `/internal/documents/${id}/render?view=full`)).status).toBe(400);
    // The reader view is a render of its own (C42.2).
    expect((await svc.internal('GET', `/internal/documents/${id}/render?view=reader`)).status).toBe(200);
    expect((await svc.internal('POST', `/internal/documents/${id}/render?view=public`)).status).toBe(405);
    expect((await svc.internal('GET', `/internal/documents/${randomUUID()}/render?view=public`)).status).toBe(404);
    const empty = await insertDocument(db.pool);
    expect((await svc.internal('GET', `/internal/documents/${empty}/render?view=public`)).status).toBe(404);
  });
});
