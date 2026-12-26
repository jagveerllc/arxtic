// Closing really closes, and access changes stick (C7): a client that ignores
// the server's close frame can't write again, and a token it kept is refused after an access change.
import { randomUUID } from 'node:crypto';
import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import { collabToken, connect, eventually, type Client } from '../support/clients.js';
import { createDocument, projectionOf } from '../support/documents.js';
import { createTestDatabase, describeWithDb, insertDocument, newUserId, type TestDatabase } from '../support/postgres.js';
import { appendParagraph, openRaw, type RawClient } from '../support/raw-client.js';
import { startService, type RunningService } from '../support/service.js';

const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));
const now = () => Math.floor(Date.now() / 1000);

describeWithDb('closing and revocation', () => {
  let db: TestDatabase;
  let svc: RunningService;
  let startedAt = 0;
  const services: RunningService[] = [];
  const clients: Client[] = [];
  const raws: RawClient[] = [];

  beforeAll(async () => {
    db = await createTestDatabase();
    startedAt = now();
    svc = await startService(db.connectionString, { Collab__SaveDebounceMs: '100', Collab__SaveMaxDebounceMs: '500' });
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

  /** The raw client got the close frame, its late update changed nothing, and its socket is cut off. */
  async function expectClosedForGood(s: RunningService, id: string, r: RawClient, watcher: Client) {
    await eventually(() => expect(r.opcodes).toContain(8));
    r.sendUpdate(appendParagraph(r.ydoc, 'written after the close'));
    await eventually(() => expect(r.socketClosed).toBe(true), 5000);
    r.sendUpdate(appendParagraph(r.ydoc, 'written after the socket closed'));
    await sleep(300);
    expect((await projectionOf(s, id)).blocks.map((b) => b.text).join('|')).not.toContain('written after');
    expect(watcher.node().textContent).not.toContain('written after');
    const { rows } = await db.pool.query('SELECT plain_text FROM document_projections WHERE document_id = $1', [id]);
    expect(rows[0].plain_text).not.toContain('written after');
  }

  it('a client that ignores the close after /disconnect writes nothing more, and is cut off', async () => {
    const { id } = await createDocument(svc, db, 'Shared');
    const r = await raw(svc, id, await collabToken({ doc: id }));
    expect(r.auth.scope).toBe('read-write');
    const watcher = await open(svc, id, () => collabToken({ doc: id, acc: 'comment' }));
    // Its updates are applied while it's connected.
    r.sendUpdate(appendParagraph(r.ydoc, 'before the close'));
    await eventually(() => expect(watcher.node().textContent).toContain('before the close'));

    expect((await svc.internal('POST', `/internal/documents/${id}/disconnect`, {})).status).toBe(204);
    await expectClosedForGood(svc, id, r, watcher);
  });

  it('...and after the document is moved to the trash', async () => {
    const { id } = await createDocument(svc, db, 'Doomed');
    const r = await raw(svc, id, await collabToken({ doc: id }));
    const watcher = await open(svc, id, () => collabToken({ doc: id, acc: 'comment' }));
    // What the API does on DELETE documents/{id}: deleted_at, then disconnect.
    await db.pool.query('UPDATE documents SET deleted_at = now() WHERE id = $1', [id]);
    expect((await svc.internal('POST', `/internal/documents/${id}/disconnect`, {})).status).toBe(204);
    await expectClosedForGood(svc, id, r, watcher);
    // A document in the trash serves only its reader view (C18.3): the watcher's provider can't come back to the
    // full document, and a reader gets the content, read-only.
    await eventually(() => expect(watcher.result.failed).toBe('permission-denied'));
    const reader = await connect(svc.wsUrl, id, await collabToken({ doc: id, acc: 'view' }), { name: `view:${id}` });
    clients.push(reader);
    expect(reader.result.authenticated).toBe('readonly');
    expect(reader.node().textContent).toBe('Doomed');
  });

  it('...and after the connection lifetime limit', async () => {
    const short = await startService(db.connectionString, { Collab__MaxConnectionMinutes: '0.02' });
    services.push(short);
    const { id } = await createDocument(short, db, 'Lifetime');
    const r = await raw(short, id, await collabToken({ doc: id }));
    const watcher = await open(short, id, () => collabToken({ doc: id, acc: 'comment' }));
    await expectClosedForGood(short, id, r, watcher);
  });

  describe('revocation', () => {
    it("refuses a user's kept token after a disconnect for them, and everyone's after one for all", async () => {
      const { id } = await createDocument(svc, db, 'Access');
      const ada = newUserId();
      const grace = newUserId();
      const adaKept = await collabToken({ doc: id, sub: ada });
      const graceKept = await collabToken({ doc: id, sub: grace });
      expect((await open(svc, id, adaKept)).result.authenticated).toBe('read-write');

      expect((await svc.internal('POST', `/internal/documents/${id}/disconnect`, { userId: ada })).status).toBe(204);
      expect((await open(svc, id, adaKept)).result.failed).toBe('permission-denied');
      expect((await open(svc, id, graceKept)).result.authenticated).toBe('read-write');
      // A token issued after the change (the API issues one only while the user still has access) works at once.
      expect((await open(svc, id, () => collabToken({ doc: id, sub: ada }))).result.authenticated).toBe('read-write');

      expect((await svc.internal('POST', `/internal/documents/${id}/disconnect`, {})).status).toBe(204);
      expect((await open(svc, id, graceKept)).result.failed).toBe('permission-denied');
      expect((await open(svc, id, () => collabToken({ doc: id, sub: grace }))).result.authenticated).toBe('read-write');
    });

    it("compares in milliseconds with the API's time of the change: 1 ms before is refused, 1 ms after or at it isn't", async () => {
      const { id } = await createDocument(svc, db, 'Milliseconds');
      const user = newUserId();
      // In the middle of a second, so all of these share it.
      while (Date.now() % 1000 < 300 || Date.now() % 1000 > 600) await sleep(5);
      const changedAt = Date.now();
      expect((await svc.internal('POST', `/internal/documents/${id}/disconnect`, { userId: user, issuedBefore: changedAt })).status).toBe(204);
      const token = (iatMs: number) => collabToken({ doc: id, sub: user, iatMs });
      expect((await open(svc, id, await token(changedAt - 1))).result.failed).toBe('permission-denied');
      expect((await open(svc, id, await token(changedAt))).result.authenticated).toBe('read-write');
      expect((await open(svc, id, await token(changedAt + 1))).result.authenticated).toBe('read-write');
      await eventually(() => expect(svc.logs.some((l) => l['message'] === 'connection refused' && l['reason'] === 'revoked for this document')).toBe(true));
      // The workspace route is the same.
      const member = newUserId();
      const workspace = '5f0c1c9e-8f6a-4d8b-9c39-0a7e1c2b3d4e';
      expect((await svc.internal('POST', `/internal/workspaces/${workspace}/disconnect`, { userId: member, issuedBefore: changedAt })).status).toBe(204);
      expect((await open(svc, id, await collabToken({ doc: id, sub: member, iatMs: changedAt - 1 }))).result.failed).toBe('permission-denied');
      expect((await open(svc, id, await collabToken({ doc: id, sub: member, iatMs: changedAt + 1 }))).result.authenticated).toBe('read-write');
      expect((await svc.internal('POST', `/internal/documents/${id}/disconnect`, { issuedBefore: 'soon' })).status).toBe(400);
    });

    it('refuses a token without iat_ms (an older API) issued in the second of the change, and accepts one from the next', async () => {
      const { id } = await createDocument(svc, db, 'Whole seconds');
      const user = newUserId();
      const changedAt = Date.now();
      expect((await svc.internal('POST', `/internal/documents/${id}/disconnect`, { userId: user, issuedBefore: changedAt })).status).toBe(204);
      const second = Math.floor(changedAt / 1000);
      const old = (iat: number) => collabToken({ doc: id, sub: user, iat, omit: ['iat_ms'] });
      expect((await open(svc, id, await old(second))).result.failed).toBe('permission-denied');
      await sleep(1000 - (Date.now() % 1000) + 50);
      expect((await open(svc, id, await old(second + 1))).result.authenticated).toBe('read-write');
    });

    it('refuses the newest token a demoted member kept by asking for one every 50 ms', async () => {
      const { id } = await createDocument(svc, db, 'Kept token');
      const member = newUserId();
      // Tokens as the API would issue them while the member still edits, the newest kept.
      let newest = '';
      for (let k = 0; k < 12; k++) {
        newest = await collabToken({ doc: id, sub: member });
        await sleep(50);
      }
      // The role change, then the revocation with the API's time of it.
      const workspace = '5f0c1c9e-8f6a-4d8b-9c39-0a7e1c2b3d4e';
      expect((await svc.internal('POST', `/internal/workspaces/${workspace}/disconnect`, { userId: member, issuedBefore: Date.now() })).status).toBe(204);
      expect((await open(svc, id, newest)).result.failed).toBe('permission-denied');
      // What the API issues afterwards (with the new role) is accepted.
      expect((await open(svc, id, () => collabToken({ doc: id, sub: member, acc: 'comment' }))).result.authenticated).toBe('readonly');
    });

    it('keeps a connection opened after the change when a late retry of the disconnect arrives', async () => {
      const { id } = await createDocument(svc, db, 'Late retry');
      const changedAt = Date.now();
      await sleep(20);
      const fresh = await open(svc, id, () => collabToken({ doc: id }));
      expect((await svc.internal('POST', `/internal/documents/${id}/disconnect`, { issuedBefore: changedAt })).status).toBe(204);
      await sleep(500);
      expect(fresh.closes).toEqual([]);
      expect(fresh.tokenCalls).toBe(1);
    });

    it('refuses kept tokens after DELETE', async () => {
      const { id } = await createDocument(svc, db, 'Deleted');
      const kept = await collabToken({ doc: id });
      await sleep(1100);
      expect((await svc.internal('DELETE', `/internal/documents/${id}`)).status).toBe(204);
      expect((await open(svc, id, kept)).result.failed).toBe('permission-denied');
    });

    it('stores fresh edits when a purge stopped after unloading a document that was already closed', async () => {
      const { id } = await createDocument(svc, db, 'Still here');
      // The API unloads before deleting the rows. If it fails there, a restore and a fresh token reopen them.
      await db.pool.query('UPDATE documents SET deleted_at = now() WHERE id = $1', [id]);
      expect((await svc.internal('DELETE', '/internal/documents/' + id)).status).toBe(204);
      await db.pool.query('UPDATE documents SET deleted_at = NULL WHERE id = $1', [id]);
      const fresh = await raw(svc, id, await collabToken({ doc: id }));
      fresh.sendUpdate(appendParagraph(fresh.ydoc, 'After restore'));
      await eventually(async () => {
        const { rows } = await db.pool.query('SELECT plain_text FROM document_projections WHERE document_id = $1', [id]);
        expect(rows[0].plain_text).toBe('Still here\nAfter restore');
      });
    });

    it("closes a user's connections on every document of a workspace and refuses their kept tokens there", async () => {
      const user = newUserId();
      const otherWorkspace = randomUUID();
      const first = await createDocument(svc, db, 'One');
      const second = await createDocument(svc, db, 'Two');
      const elsewhereId = await insertDocument(db.pool, { workspaceId: otherWorkspace });
      expect((await svc.internal('POST', '/internal/documents', { documentId: elsewhereId, content: { markdown: 'Elsewhere' }, reason: 'Created' })).status).toBe(201);
      const a = await open(svc, first.id, () => collabToken({ doc: first.id, sub: user }));
      const b = await open(svc, second.id, () => collabToken({ doc: second.id, sub: user }));
      const bystander = await open(svc, first.id, () => collabToken({ doc: first.id }));
      const keptFirst = await collabToken({ doc: first.id, sub: user });
      const keptElsewhere = await collabToken({ doc: elsewhereId, sub: user, ws: otherWorkspace });
      await sleep(1100);

      const ws = '5f0c1c9e-8f6a-4d8b-9c39-0a7e1c2b3d4e';
      expect((await svc.internal('POST', `/internal/workspaces/${ws}/disconnect`, { userId: user })).status).toBe(204);
      await eventually(() => expect([a.tokenCalls, b.tokenCalls]).toEqual([2, 2]));
      expect(bystander.tokenCalls).toBe(1);
      expect((await open(svc, first.id, keptFirst)).result.failed).toBe('permission-denied');
      expect((await open(svc, elsewhereId, keptElsewhere)).result.authenticated).toBe('read-write');
      // Fresh tokens (the API issues them only while the user still has access) work.
      await eventually(() => expect(a.provider.isSynced && b.provider.isSynced).toBe(true));
      expect((await svc.internal('POST', `/internal/workspaces/${ws}/disconnect`, {})).status).toBe(400);
      expect((await svc.internal('POST', '/internal/workspaces/acme/disconnect', { userId: user })).status).toBe(404);
    });

    it('refuses every token issued before the service started', async () => {
      const { id } = await createDocument(svc, db, 'Old tokens');
      // Valid in every other way: 15 minutes long, not expired, but signed before this process started.
      const before = startedAt - 2;
      expect((await open(svc, id, await collabToken({ doc: id, iat: before, exp: before + 900 }))).result.failed).toBe('permission-denied');
      await eventually(() =>
        expect(svc.logs.some((l) => l['message'] === 'connection refused' && l['reason'] === 'issued before this service started')).toBe(true),
      );
    });
  });
});
