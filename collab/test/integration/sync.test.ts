// Real-time sync against a real PostgreSQL: editing, persistence across restarts, the projection and search
// vector, last edited, read-only connections and presence.
import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import type * as Y from 'yjs';
import { collabToken, connect, eventually, typeInFirstParagraph, type Client } from '../support/clients.js';
import { createDocument, projectionOf } from '../support/documents.js';
import { createTestDatabase, describeWithDb, insertDocument, newUserId, type TestDatabase, versionsOf } from '../support/postgres.js';
import { startService, type RunningService } from '../support/service.js';

describeWithDb('sync and persistence', () => {
  let db: TestDatabase;
  const clients: Client[] = [];
  const services: RunningService[] = [];
  const start = async (env: Record<string, string> = {}) => {
    const svc = await startService(db.connectionString, { Collab__SaveDebounceMs: '300', Collab__SaveMaxDebounceMs: '1000', ...env });
    services.push(svc);
    return svc;
  };
  /** A client on the document its token opens: `view:` for a view token, `doc:` otherwise (C17). */
  const open = async (svc: RunningService, id: string, opts: { sub?: string; acc?: string; name?: string } = {}) => {
    const client = await connect(svc.wsUrl, id, () => collabToken({ doc: id, ...opts }), { name: `${opts.acc === 'view' ? 'view' : 'doc'}:${id}` });
    clients.push(client);
    return client;
  };

  beforeAll(async () => {
    db = await createTestDatabase();
  });
  afterAll(async () => {
    for (const c of clients) c.close();
    await Promise.all(services.map((s) => s.stop()));
    await db.drop();
  });

  it('two people edit, the service restarts, and the content persists (flushed on shutdown)', async () => {
    // A long debounce: nothing would be stored before the shutdown, so the shutdown must flush it.
    const svc = await start({ Collab__SaveDebounceMs: '60000', Collab__SaveMaxDebounceMs: '120000' });
    const { id } = await createDocument(svc, db, 'Hello');
    const ada = newUserId();
    const a = await open(svc, id, { sub: ada, name: 'Ada' });
    const b = await open(svc, id, { name: 'Grace' });
    expect(a.result.authenticated).toBe('read-write');

    typeInFirstParagraph(a.ydoc, ' from A');
    await eventually(() => expect(b.node().textContent).toContain('from A'));
    typeInFirstParagraph(b.ydoc, ' and B');
    await eventually(() => expect(a.node().textContent).toBe('Hello from A and B'));

    expect(await svc.stop('SIGTERM')).toBe(0);
    a.close();
    b.close();
    expect(svc.logs.some((l) => l['message'] === 'stopped')).toBe(true);

    const again = await start();
    const c = await open(again, id);
    expect(c.node().textContent).toBe('Hello from A and B');
    const { rows } = await db.pool.query('SELECT plain_text FROM document_projections WHERE document_id = $1', [id]);
    expect(rows[0].plain_text).toBe('Hello from A and B');
  });

  it('keeps what two people draw on one board at once', async () => {
    const svc = await start();
    const { id } = await createDocument(svc, db, '```whiteboard\n{"v":1,"h":900,"items":[]}\n```');
    const people = await Promise.all([open(svc, id), open(svc, id)]);
    const board = (client: Client) => client.ydoc.getXmlFragment('default').get(0) as Y.XmlElement;
    const words = (client: Client) => ['Ada', 'Bob'].filter((name) => client.node().firstChild!.attrs['scene'].includes(name));
    // Both write before either hears of the other: the messages leave after this turn.
    for (const [i, t] of ['Ada', 'Bob'].entries()) {
      board(people[i]!).setAttribute('scene', JSON.stringify({ v: 1, h: 900, items: [{ id: `n${i}`, k: 'text', c: 'ink', z: 2, x: 0, y: 0, t }] }));
    }
    await eventually(() => expect(people.map(words)).toEqual([['Ada', 'Bob'], ['Ada', 'Bob']]));
    await eventually(async () => expect(JSON.stringify(await projectionOf(svc, id))).toMatch(/Ada.*Bob|Bob.*Ada/));
  });

  it('stores within the debounce, so a crash loses nothing that was stored', async () => {
    const svc = await start();
    const { id } = await createDocument(svc, db, 'Before');
    const a = await open(svc, id);
    typeInFirstParagraph(a.ydoc, ' crash-proof');
    await eventually(async () => {
      const { rows } = await db.pool.query('SELECT plain_text FROM document_projections WHERE document_id = $1', [id]);
      expect(rows[0].plain_text).toBe('Before crash-proof');
    });
    await svc.stop('SIGKILL');
    a.close();
    const again = await start();
    expect((await open(again, id)).node().textContent).toBe('Before crash-proof');

    // No version holds the text, and nobody remembers who wrote it: restoring an older one still keeps it in history.
    const [created] = await versionsOf(db.pool, id);
    expect((await again.internal('POST', `/internal/documents/${id}/restore`, { versionId: created!.id, userId: newUserId() })).status).toBe(200);
    const versions = await versionsOf(db.pool, id);
    expect(versions.map((v) => [v.reason, v.markdown])).toEqual([
      ['Created', 'Before\n'],
      ['Auto', 'Before crash-proof\n'],
      ['Restore', 'Before\n'],
    ]);
  });

  it('indexes text written between < and >', async () => {
    const svc = await start();
    const { id } = await createDocument(svc, db, 'Wrap it in <blink>markup</blink> or a <custom tag>.');
    const { rows } = await db.pool.query<{ found: boolean; both: boolean }>(
      `SELECT search_vector @@ to_tsquery('simple', 'blink') AS found, search_vector @@ to_tsquery('simple', 'custom & tag') AS both
         FROM document_projections WHERE document_id = $1`,
      [id],
    );
    expect(rows[0]).toEqual({ found: true, both: true });
  });

  it('writes the projection, the search vector, section IDs and the last editor with the state', async () => {
    const svc = await start();
    const section = '0f8fad5b-d9cb-469f-a165-70867728950e';
    const { id } = await createDocument(svc, db, `# Report\n\n<!-- live:${section} -->\n\nQuarterly numbers\n\n<!-- /live -->\n`);
    const ada = newUserId();
    const a = await open(svc, id, { sub: ada });
    const before = new Date();
    typeInFirstParagraph(a.ydoc, ' zebrafish');
    await eventually(async () => {
      const { rows } = await db.pool.query(
        `SELECT p.projection, p.plain_text, p.markdown, p.section_ids, p.word_count, p.state_hash,
                p.search_vector @@ to_tsquery('simple', 'zebrafish') AS found,
                d.last_edited_at, d.last_edited_by_user_id
           FROM document_projections p JOIN documents d ON d.id = p.document_id WHERE p.document_id = $1`,
        [id],
      );
      const r = rows[0];
      expect(r.found).toBe(true);
      expect(r.last_edited_by_user_id).toBe(ada);
      expect(new Date(r.last_edited_at).getTime()).toBeGreaterThanOrEqual(before.getTime() - 1000);
      expect(r.plain_text).toBe('Report\nQuarterly numbers zebrafish');
      expect(r.markdown).toBe(`# Report\n\n<!-- live:${section} -->\n\nQuarterly numbers zebrafish\n\n<!-- /live -->\n`);
      expect(r.section_ids).toEqual([section]);
      expect(r.word_count).toBe(4);
      expect(r.projection.v).toBe(1);
      expect(r.projection.stateHash).toBe(r.state_hash);
      expect(r.projection.sections[0].sectionId).toBe(section);
    });
    // The live projection agrees with the stored one.
    const live = await projectionOf(svc, id);
    expect(live.blocks.map((b) => b.text)).toEqual(['Report', 'Quarterly numbers zebrafish']);
  });

  it('repairs block IDs a client wrote badly, in the document and the projection', async () => {
    const svc = await start();
    const { id } = await createDocument(svc, db, 'One\n\nTwo');
    const a = await open(svc, id);
    // A client duplicates the first block's ID onto the second.
    const fragment = a.ydoc.getXmlFragment('default');
    const [first, second] = fragment.toArray() as import('yjs').XmlElement[];
    a.ydoc.transact(() => second!.setAttribute('id', first!.getAttribute('id') as string));
    await eventually(async () => {
      const { rows } = await db.pool.query('SELECT projection FROM document_projections WHERE document_id = $1', [id]);
      const ids = rows[0].projection.blocks.map((b: { id: string }) => b.id);
      expect(new Set(ids).size).toBe(2);
      expect(rows[0].projection.duplicateBlockIds).toEqual([]);
    });
    // The repair reached the client too.
    await eventually(() => expect(a.node().child(1).attrs['id']).not.toBe(a.node().child(0).attrs['id']));
  });

  describe('read-only connections', () => {
    it('drops the edits of view connections (on the reader document) and comment connections', async () => {
      const svc = await start();
      const { id } = await createDocument(svc, db, 'Original');
      const editor = await open(svc, id);
      for (const acc of ['view', 'comment']) {
        const viewer = await open(svc, id, { acc });
        expect(viewer.result.authenticated).toBe('readonly');
        typeInFirstParagraph(viewer.ydoc, ` by ${acc}`);
        expect(viewer.node().textContent).toContain(` by ${acc}`);
        // The editor's own change still round-trips; the viewer's never arrives.
        typeInFirstParagraph(editor.ydoc, '!');
        await eventually(() => expect(viewer.node().textContent).toContain('!'));
        await new Promise((r) => setTimeout(r, 300));
        expect(editor.node().textContent).not.toContain(acc);
        expect((await projectionOf(svc, id)).blocks[0]!.text).not.toContain(acc);
      }
    });

    it('serves a trashed document only as its reader view, read-only, and refuses changes to it', async () => {
      const svc = await start();
      const { id, projection } = await createDocument(svc, db, 'In the trash');
      await db.pool.query('UPDATE documents SET deleted_at = now() WHERE id = $1', [id]);
      for (const acc of ['edit', 'comment']) expect((await open(svc, id, { acc })).result.failed).toBe('permission-denied');
      const reader = await open(svc, id, { acc: 'view' });
      expect(reader.result.authenticated).toBe('readonly');
      expect(reader.node().textContent).toBe('In the trash');
      typeInFirstParagraph(reader.ydoc, ' edited');
      await new Promise((r) => setTimeout(r, 300));
      expect((await projectionOf(svc, id)).blocks[0]!.text).toBe('In the trash');
      const { rows } = await db.pool.query('SELECT id FROM document_versions WHERE document_id = $1', [id]);
      const restore = await svc.internal('POST', `/internal/documents/${id}/restore`, { versionId: rows[0].id, userId: newUserId() });
      expect(restore.status).toBe(409);
      const patch = await svc.internal('POST', `/internal/documents/${id}/live-sections`, { sectionId: newUserId(), afterBlock: projection.blocks[0]!.id });
      expect(patch.status).toBe(409);
      expect(((await patch.json()) as { type: string }).type).toBe('conflict');
    });

    it("shows a commenter in presence with the token's name, without a caret, and nobody can spoof a name", async () => {
      const svc = await start();
      const { id } = await createDocument(svc, db, 'Presence');
      const editorId = newUserId();
      const viewerId = newUserId();
      const editor = await open(svc, id, { sub: editorId, name: 'Ada' });
      const viewer = await open(svc, id, { sub: viewerId, acc: 'comment', name: 'Vera' });
      viewer.provider.setAwarenessField('user', { name: 'Not Vera', color: '#000000', readOnly: false });
      viewer.provider.setAwarenessField('cursor', { anchor: 1, head: 3 });
      editor.provider.setAwarenessField('user', { name: 'Mallory' });
      editor.provider.setAwarenessField('cursor', { anchor: 2, head: 2 });
      await eventually(() => {
        const seen = [...editor.provider.awareness!.getStates().values()].find((s) => s['user']?.id === viewerId);
        expect(seen).toBeDefined();
        expect(seen!['user']).toMatchObject({ id: viewerId, name: 'Vera', color: '#2563eb', readOnly: true });
        expect(seen!['cursor']).toBeUndefined();
      });
      await eventually(() => {
        const seen = [...viewer.provider.awareness!.getStates().values()].find((s) => s['user']?.id === editorId);
        expect(seen!['user']).toMatchObject({ name: 'Ada', readOnly: false });
        expect(seen!['cursor']).toEqual({ anchor: 2, head: 2 });
      });
    });
  });

  describe('authentication (C6)', () => {
    let svc: RunningService;
    let id: string;
    beforeAll(async () => {
      svc = await start();
      ({ id } = await createDocument(svc, db, 'Secret'));
    });
    const refused = async (token: string, name?: string) => {
      const client = await connect(svc.wsUrl, id, token, { name });
      clients.push(client);
      expect(client.result.failed).toBe('permission-denied');
      expect(client.ydoc.getXmlFragment('default').length).toBe(0);
    };
    const now = () => Math.floor(Date.now() / 1000);

    it('refuses a token for another document, and another spelling of the name', async () => {
      await refused(await collabToken({ doc: newUserId() }));
      await refused(await collabToken({ doc: id }), `doc:${id.toUpperCase()}`);
      await refused(await collabToken({ doc: id }), `doc:${newUserId()}`);
      await refused(await collabToken({ doc: id, acc: 'view' }), `view:${id.toUpperCase()}`);
      await refused(await collabToken({ doc: id }), `other:${id}`);
    });

    it('opens the reader document only with a view token, and the full document only with comment or edit (C17)', async () => {
      await refused(await collabToken({ doc: id, acc: 'view' }), `doc:${id}`);
      await refused(await collabToken({ doc: id, acc: 'comment' }), `view:${id}`);
      await refused(await collabToken({ doc: id, acc: 'edit' }), `view:${id}`);
      const reader = await connect(svc.wsUrl, id, await collabToken({ doc: id, acc: 'view' }), { name: `view:${id}` });
      clients.push(reader);
      expect(reader.result.authenticated).toBe('readonly');
      expect(reader.node().textContent).toBe('Secret');
      const commenter = await connect(svc.wsUrl, id, await collabToken({ doc: id, acc: 'comment' }));
      clients.push(commenter);
      expect(commenter.result.authenticated).toBe('readonly');
    });

    it('refuses an expired token and one living longer than 15 minutes', async () => {
      await refused(await collabToken({ doc: id, iat: now() - 1200, exp: now() - 300 }));
      await refused(await collabToken({ doc: id, iat: now(), exp: now() + 3600 }));
    });

    it('refuses the wrong audience, issuer or secret', async () => {
      await refused(await collabToken({ doc: id, aud: 'someone' }));
      await refused(await collabToken({ doc: id, iss: 'someone' }));
      await refused(await collabToken({ doc: id, secret: 'not-the-token-secret-0123456789abcdefghij' }));
      await refused('');
    });

    it('refuses a token for another workspace', async () => {
      await refused(await collabToken({ doc: id, ws: newUserId() }));
    });

    it('refuses a deleted document and one without content', async () => {
      const gone = await insertDocument(db.pool);
      const goneClient = await connect(svc.wsUrl, gone, await collabToken({ doc: gone }));
      clients.push(goneClient);
      expect(goneClient.result.failed).toBe('permission-denied');
      const deleted = await createDocument(svc, db, 'Doomed');
      await db.pool.query('DELETE FROM documents WHERE id = $1', [deleted.id]);
      const deletedClient = await connect(svc.wsUrl, deleted.id, await collabToken({ doc: deleted.id }));
      clients.push(deletedClient);
      expect(deletedClient.result.failed).toBe('permission-denied');
    });

    it('accepts upgrades only on /collab, and never logs a token', async () => {
      for (const path of ['/', '/internal/documents', '/collab/x', '/collabx']) {
        const ws = new WebSocket(`ws://127.0.0.1:${svc.port}${path}`);
        const outcome = await new Promise<string>((resolve) => {
          ws.onopen = () => resolve('open');
          ws.onerror = () => resolve('refused');
        });
        expect(outcome, path).toBe('refused');
      }
      const plain = await fetch(`${svc.url}/collab`);
      expect(plain.status).toBe(404);
      const token = await collabToken({ doc: id });
      const ok = await connect(svc.wsUrl, id, token);
      clients.push(ok);
      expect(ok.result.authenticated).toBe('read-write');
      expect(JSON.stringify(svc.logs)).not.toContain(token.split('.')[2]);
    });
  });
});
