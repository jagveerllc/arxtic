// The comments route (C19.3) against a real PostgreSQL: anchoring a thread's marks over a range whose text is still
// the quote, removing them, retries, refusals and caps.
import { randomUUID } from 'node:crypto';
import { afterAll, beforeAll, expect, it } from 'vitest';
import * as Y from 'yjs';
import { listCommentThreads, type Projection } from '@arxtic/doc-core';
import { collabToken, connect, eventually, typeInFirstParagraph, type Client } from '../support/clients.js';
import { createDocument, projectionOf } from '../support/documents.js';
import { createTestDatabase, describeWithDb, type TestDatabase } from '../support/postgres.js';
import { startService, type RunningService } from '../support/service.js';

interface Added {
  blocks: string[];
  quote: string;
  projection: Projection;
}

describeWithDb('comments (C19.3)', () => {
  let db: TestDatabase;
  let svc: RunningService;
  const clients: Client[] = [];

  beforeAll(async () => {
    db = await createTestDatabase();
    await db.pool.query(`
      CREATE TABLE fail_store (on_ boolean);
      CREATE FUNCTION fail_store() RETURNS trigger LANGUAGE plpgsql AS $$
      BEGIN
        IF EXISTS (SELECT 1 FROM fail_store) THEN RAISE EXCEPTION 'stores are failing for this test'; END IF;
        RETURN NEW;
      END $$;
      CREATE TRIGGER fail_store BEFORE INSERT OR UPDATE ON document_projections FOR EACH ROW EXECUTE FUNCTION fail_store();
    `);
    svc = await startService(db.connectionString, { Collab__SaveDebounceMs: '200', Collab__SaveMaxDebounceMs: '1000' });
  });
  afterAll(async () => {
    for (const c of clients) c.close();
    await svc.stop();
    await db.drop();
  });

  const comment = (id: string, body: Record<string, unknown>) => svc.internal('POST', `/internal/documents/${id}/comments`, body);
  const json = async <T>(res: Response, status: number): Promise<T> => {
    const text = await res.text();
    expect(res.status, text).toBe(status);
    return JSON.parse(text) as T;
  };
  const add = (id: string, threadId: string, block: string, from: number, to: number, quote: string, endBlock = block) =>
    comment(id, { action: 'add', threadId, start: { block, offset: from }, end: { block: endBlock, offset: to }, quote });

  it('anchors a thread over the quoted text, live and stored, and registers it; remove takes its marks away', async () => {
    const { id, projection } = await createDocument(svc, db, 'First paragraph here.\n\nSecond one there.');
    const [first, second] = projection.blocks.map((b) => b.id);
    const watcher = await connect(svc.wsUrl, id, () => collabToken({ doc: id, acc: 'comment' }));
    clients.push(watcher);
    const threadId = randomUUID();
    const added = await json<Added>(await add(id, threadId, first!, 6, 9, 'par'), 200);
    expect(added.blocks).toEqual([first]);
    expect(added.quote).toBe('par');
    expect(added.projection.threads).toEqual([{ threadId, blocks: [first], quote: 'par' }]);
    await eventually(() => expect(listCommentThreads(watcher.node())).toEqual([{ threadId, blocks: [first], quote: 'par' }]));
    const { rows } = await db.pool.query("SELECT kind FROM document_applied_changes WHERE document_id = $1 AND change_id = $2", [id, threadId]);
    expect(rows).toEqual([{ kind: 'CommentThread' }]);

    // A range over two blocks; the quote joins them with a line break.
    const across = randomUUID();
    const two = await json<Added>(await add(id, across, first!, 16, 6, 'here.\nSecond', second), 200);
    expect(two.blocks).toEqual([first, second]);

    // Again: no change, the same answer (a retry).
    const again = await json<Added>(await add(id, threadId, first!, 6, 9, 'par'), 200);
    expect(again.blocks).toEqual([first]);

    const removed = await json<{ projection: Projection }>(await comment(id, { action: 'remove', threadId }), 200);
    expect(removed.projection.threads.map((t) => t.threadId)).toEqual([across]);
    await eventually(() => expect(listCommentThreads(watcher.node()).map((t) => t.threadId)).toEqual([across]));
    // Idempotent.
    expect((await comment(id, { action: 'remove', threadId })).status).toBe(200);
    expect((await comment(id, { action: 'remove', threadId: randomUUID() })).status).toBe(200);
  });

  it('is 409 anchor-moved when the text changed or a block is gone, with the block\'s text for one block', async () => {
    const { id, projection } = await createDocument(svc, db, 'Original words.');
    const block = projection.blocks[0]!.id;
    const editor = await connect(svc.wsUrl, id, () => collabToken({ doc: id }));
    clients.push(editor);
    typeInFirstParagraph(editor.ydoc, ' Changed.');
    await eventually(async () => expect((await projectionOf(svc, id)).blocks[0]!.text).toBe('Original words. Changed.'));
    const moved = await json<{ reason: string; blockText: string }>(await add(id, randomUUID(), block, 0, 8, 'Origin'), 409);
    expect(moved).toMatchObject({ reason: 'anchor-moved', blockText: 'Original words. Changed.' });
    const gone = await json<{ reason: string }>(await add(id, randomUUID(), randomUUID(), 0, 3, 'Ori'), 409);
    expect(gone.reason).toBe('anchor-moved');
    const past = await json<{ reason: string }>(await add(id, randomUUID(), block, 0, 500, 'Ori'), 409);
    expect(past.reason).toBe('anchor-moved');
  });

  it('refuses malformed points, a backwards range, too many blocks or characters, a trashed document', async () => {
    const paragraphs = Array.from({ length: 52 }, (_, i) => `Paragraph ${i}.`).join('\n\n');
    const { id, projection } = await createDocument(svc, db, `${paragraphs}\n\n${'x'.repeat(10_050)}`);
    const ids = projection.blocks.map((b) => b.id);
    for (const body of [
      { action: 'add', threadId: randomUUID(), start: { block: ids[0], offset: -1 }, end: { block: ids[0], offset: 2 }, quote: 'Pa' },
      { action: 'add', threadId: randomUUID(), start: { block: ids[0], offset: 0.5 }, end: { block: ids[0], offset: 2 }, quote: 'Pa' },
      { action: 'add', threadId: randomUUID(), start: { block: ids[0] }, end: { block: ids[0], offset: 2 }, quote: 'Pa' },
      { action: 'add', threadId: 'nope', start: { block: ids[0], offset: 0 }, end: { block: ids[0], offset: 2 }, quote: 'Pa' },
      { action: 'add', threadId: randomUUID(), start: { block: ids[0], offset: 0 }, end: { block: ids[0], offset: 2 } },
      { action: 'move', threadId: randomUUID() },
      { action: 'add', threadId: randomUUID(), start: { block: ids[0], offset: 4 }, end: { block: ids[0], offset: 2 }, quote: '' },
    ]) {
      expect((await comment(id, body)).status, JSON.stringify(body)).toBe(400);
    }
    // 51 blocks, and 10,001 characters.
    const wide = await add(id, randomUUID(), ids[0]!, 0, 3, 'x', ids[50]!);
    expect(wide.status).toBe(413);
    const long = await add(id, randomUUID(), ids[52]!, 0, 10_001, 'x'.repeat(10_001));
    expect(long.status).toBe(413);
    expect((await svc.internal('GET', `/internal/documents/${id}/comments`)).status).toBe(405);
    await db.pool.query('UPDATE documents SET deleted_at = now() WHERE id = $1', [id]);
    expect((await add(id, randomUUID(), ids[0]!, 0, 9, 'Paragraph')).status).toBe(409);
    expect((await comment(id, { action: 'remove', threadId: randomUUID() })).status).toBe(409);
    expect((await add(randomUUID(), randomUUID(), ids[0]!, 0, 9, 'Paragraph')).status).toBe(404);
  });

  it('answers 503 when it cannot be stored, and its retry returns the result, anchored once', async () => {
    const { id, projection } = await createDocument(svc, db, 'Retry this anchor.');
    const block = projection.blocks[0]!.id;
    const threadId = randomUUID();
    await db.pool.query('INSERT INTO fail_store VALUES (true)');
    try {
      expect((await add(id, threadId, block, 0, 5, 'Retry')).status).toBe(503);
      expect((await add(id, threadId, block, 0, 5, 'Retry')).status).toBe(503);
    } finally {
      await db.pool.query('DELETE FROM fail_store');
    }
    const retried = await json<Added>(await add(id, threadId, block, 0, 5, 'Retry'), 200);
    expect(retried.quote).toBe('Retry');
    const { rows } = await db.pool.query('SELECT projection FROM document_projections WHERE document_id = $1', [id]);
    expect((rows[0].projection as Projection).threads).toEqual([{ threadId, blocks: [block], quote: 'Retry' }]);
    const { rowCount } = await db.pool.query('SELECT 1 FROM document_applied_changes WHERE change_id = $1', [threadId]);
    expect(rowCount).toBe(1);
  });

  it("a registered thread's marks may be written back by a client (C20.3); an unregistered one's may not", async () => {
    const { id, projection } = await createDocument(svc, db, 'Commented text here.');
    const block = projection.blocks[0]!.id;
    const threadId = randomUUID();
    await json<Added>(await add(id, threadId, block, 0, 9, 'Commented'), 200);
    const editor = await connect(svc.wsUrl, id, () => collabToken({ doc: id }));
    clients.push(editor);
    await eventually(() => expect(listCommentThreads(editor.node())).toHaveLength(1));
    const text = (editor.ydoc.getXmlFragment('default').get(0) as Y.XmlElement).get(0) as Y.XmlText;
    const key = Object.keys((text.toDelta() as { attributes: Record<string, unknown> }[])[0]!.attributes)[0]!;
    // Extends the registered thread over "here", and marks "text" with a thread nobody registered.
    editor.ydoc.transact(() => text.format(15, 4, { [key]: { threadId } }));
    editor.ydoc.transact(() => text.format(10, 4, { 'comment--Zy12Zy12': { threadId: randomUUID() } }));
    await eventually(() => expect(listCommentThreads(editor.node())).toEqual([{ threadId, blocks: [block], quote: 'Commented here' }]));
    await eventually(() => expect(svc.logs.some((l) => l['message'] === 'removed suggestion or comment marks a client wrote without the right' && l['documentId'] === id)).toBe(true));
  });
});
