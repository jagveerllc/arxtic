// Changes are idempotent across a 503 (C7 "Idempotent changes", "Durable"): with projection or version writes
// failing (triggers), a change is applied and live but not stored; the route answers 503 `unavailable` ("applied,
// not yet stored"); its versions are stored with the state, together or not at all; and retrying the same
// request never applies it twice, also once the document has been stored and unloaded in between.
import { randomUUID } from 'node:crypto';
import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import { Db } from '../../src/db.js';
import { createLogger } from '../../src/log.js';
import { databaseSettings } from '../../src/npgsql.js';
import { collabToken, connect, eventually, typeInFirstParagraph, type Client } from '../support/clients.js';
import { createDocument, MAX_DELETION_SHARE, projectionOf, SECTION, sectionBlock, suggestionBlocks, withSection } from '../support/documents.js';
import { createTestDatabase, describeWithDb, insertDocument, versionsOf, type TestDatabase } from '../support/postgres.js';
import { startService, type RunningService } from '../support/service.js';

describeWithDb('idempotent changes', () => {
  let db: TestDatabase;
  let svc: RunningService;
  const clients: Client[] = [];
  const services: RunningService[] = [];

  /** While a row is in fail_store, every projection write (so every store) fails; fail_versions, every version write. */
  const failStores = (on: boolean) => db.pool.query(on ? 'INSERT INTO fail_store VALUES (true)' : 'DELETE FROM fail_store');
  const failVersions = (on: boolean) => db.pool.query(on ? 'INSERT INTO fail_versions VALUES (true)' : 'DELETE FROM fail_versions');
  /** Waits until the service unloads the document (stored, nobody connected) after log line `since`. */
  const unloaded = (s: RunningService, id: string, since: number) =>
    eventually(() => expect(s.logs.slice(since).some((l) => l['message'] === 'unloaded' && l['documentId'] === id)).toBe(true), 30_000);
  const insertedCount = async (id: string, text: string) => {
    const { rows } = await db.pool.query('SELECT plain_text FROM document_projections WHERE document_id = $1', [id]);
    return (rows[0].plain_text as string).split('\n').filter((t) => t === text).length;
  };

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
      CREATE TABLE fail_versions (on_ boolean);
      CREATE FUNCTION fail_versions() RETURNS trigger LANGUAGE plpgsql AS $$
      BEGIN
        IF EXISTS (SELECT 1 FROM fail_versions) THEN RAISE EXCEPTION 'version writes are failing for this test'; END IF;
        RETURN NEW;
      END $$;
      CREATE TRIGGER fail_versions BEFORE INSERT ON document_versions FOR EACH ROW EXECUTE FUNCTION fail_versions();
    `);
    svc = await startService(db.connectionString, { Collab__SaveDebounceMs: '100', Collab__SaveMaxDebounceMs: '500' });
    services.push(svc);
  });
  afterAll(async () => {
    for (const c of clients) c.close();
    await Promise.all(services.map((s) => s.stop()));
    await db.drop();
  });

  const problem = async (res: Response, status: number) => {
    const text = await res.text();
    expect(res.status, text).toBe(status);
    return JSON.parse(text) as { type: string; detail: string };
  };

  it('a direct patch that cannot be stored is 503; retries return its result, applied once, with its versions', async () => {
    const { id, projection } = await createDocument(svc, db, withSection());
    const target = sectionBlock(projection);
    const body = { sectionId: SECTION, suggestionId: randomUUID(), mode: 'direct', maxDeletionShare: MAX_DELETION_SHARE, edits: [{ op: 'insert_after', block: target.block, markdown: 'Inserted once.' }] };
    await failStores(true);
    try {
      expect((await problem(await svc.internal('POST', `/internal/documents/${id}/patch`, body), 503)).type).toBe('unavailable');
      // Applied and live, but neither the state nor its versions are stored: they go together.
      const count = async () => (await projectionOf(svc, id)).blocks.filter((b) => b.text === 'Inserted once.').length;
      expect(await count()).toBe(1);
      expect((await versionsOf(db.pool, id)).map((v) => v.reason)).toEqual(['Created']);
      // A retry while the store still fails: 503 again, nothing applied twice.
      expect((await problem(await svc.internal('POST', `/internal/documents/${id}/patch`, body), 503)).type).toBe('unavailable');
      expect(await count()).toBe(1);
      expect(await versionsOf(db.pool, id)).toHaveLength(1);
    } finally {
      await failStores(false);
    }
    // Once storing works, the retry stores it and returns the first result.
    const res = await svc.internal('POST', `/internal/documents/${id}/patch`, body);
    expect(res.status).toBe(200);
    const result = (await res.json()) as { applied: number[]; versions: { before: { id: string }; after: { id: string } } };
    const versions = await versionsOf(db.pool, id);
    expect(result.applied).toEqual([0]);
    expect(result.versions).toEqual({ before: { id: versions[1]!.id, number: 2 }, after: { id: versions[2]!.id, number: 3 } });
    const { rows } = await db.pool.query('SELECT plain_text FROM document_projections WHERE document_id = $1', [id]);
    expect(rows[0].plain_text.split('\n').filter((t: string) => t === 'Inserted once.')).toHaveLength(1);
    // Later retries: the same result while the document is loaded, 409 already-applied once it isn't.
    const later = await svc.internal('POST', `/internal/documents/${id}/patch`, body);
    expect([200, 409]).toContain(later.status);
    if (later.status === 409) expect(((await later.json()) as { type: string }).type).toBe('already-applied');
    expect(await versionsOf(db.pool, id)).toHaveLength(3);
  });

  it('an accept that cannot be stored is 503; its retry returns the result with the versions recorded once', async () => {
    const { id, projection } = await createDocument(svc, db, withSection());
    const suggestionId = randomUUID();
    expect(
      (await svc.internal('POST', `/internal/documents/${id}/patch`, {
        sectionId: SECTION,
        suggestionId,
        mode: 'suggest',
        edits: [{ op: 'replace', ...sectionBlock(projection), markdown: 'Starter costs $15 per month.' }],
      })).status,
    ).toBe(200);
    const accept = { action: 'accept', blocks: [sectionBlock(projection).block], userId: randomUUID() };
    await failStores(true);
    try {
      expect((await svc.internal('POST', `/internal/documents/${id}/suggestions/${suggestionId}/resolve`, accept)).status).toBe(503);
      expect((await svc.internal('POST', `/internal/documents/${id}/suggestions/${suggestionId}/resolve`, accept)).status).toBe(503);
    } finally {
      await failStores(false);
    }
    const res = await svc.internal('POST', `/internal/documents/${id}/suggestions/${suggestionId}/resolve`, accept);
    expect(res.status).toBe(200);
    const body = (await res.json()) as { versions?: unknown };
    expect(body.versions).toBeDefined();
    expect((await versionsOf(db.pool, id)).map((v) => v.reason)).toEqual(['Created', 'BeforeAi', 'AfterAi']);
  });

  it('a restore that cannot be stored is 503; its retries record one Restore version', async () => {
    const { id } = await createDocument(svc, db, 'Original');
    const editor = randomUUID();
    const a = await connect(svc.wsUrl, id, () => collabToken({ doc: id, sub: editor }));
    clients.push(a);
    typeInFirstParagraph(a.ydoc, ' changed');
    await eventually(async () => expect((await projectionOf(svc, id)).blocks[0]!.text).toBe('Original changed'));
    const body = { versionId: (await versionsOf(db.pool, id))[0]!.id, userId: randomUUID() };
    await failStores(true);
    try {
      await problem(await svc.internal('POST', `/internal/documents/${id}/restore`, body), 503);
      await problem(await svc.internal('POST', `/internal/documents/${id}/restore`, body), 503);
    } finally {
      await failStores(false);
    }
    expect((await svc.internal('POST', `/internal/documents/${id}/restore`, body)).status).toBe(200);
    const versions = await versionsOf(db.pool, id);
    expect(versions.map((v) => v.reason)).toEqual(['Created', 'Auto', 'Restore']);
    expect(versions[1]!.editor_user_ids).toEqual([editor]);
  });

  it('a named version that fails keeps the people who edited for the next one', async () => {
    const { id } = await createDocument(svc, db, 'Draft');
    const editor = randomUUID();
    const a = await connect(svc.wsUrl, id, () => collabToken({ doc: id, sub: editor }));
    clients.push(a);
    typeInFirstParagraph(a.ydoc, ' one');
    await eventually(async () => expect((await projectionOf(svc, id)).blocks[0]!.text).toBe('Draft one'));
    const namer = randomUUID();
    const body = { reason: 'Named', name: 'Launch', userId: namer };
    await failVersions(true);
    try {
      expect((await svc.internal('POST', `/internal/documents/${id}/versions`, body)).status).toBeGreaterThanOrEqual(500);
    } finally {
      await failVersions(false);
    }
    expect((await svc.internal('POST', `/internal/documents/${id}/versions`, body)).status).toBe(201);
    const versions = await versionsOf(db.pool, id);
    expect(versions[1]!.editor_user_ids.sort()).toEqual([editor, namer].sort());
  });

  describe('the document is stored and unloaded between the 503 and the retry', () => {
    it('a direct patch (state and version writes failing) is not applied again: 409 already-applied', async () => {
      const { id, projection } = await createDocument(svc, db, withSection());
      const body = { sectionId: SECTION, suggestionId: randomUUID(), mode: 'direct', maxDeletionShare: MAX_DELETION_SHARE, edits: [{ op: 'insert_after', block: sectionBlock(projection).block, markdown: 'Added by A.' }] };
      await failStores(true);
      await failVersions(true);
      try {
        expect((await problem(await svc.internal('POST', `/internal/documents/${id}/patch`, body), 503)).type).toBe('unavailable');
      } finally {
        await failStores(false);
        await failVersions(false);
      }
      const since = svc.logs.length;
      // The scheduled store retry stores the change with its versions, then the document unloads.
      await unloaded(svc, id, since);
      expect((await problem(await svc.internal('POST', `/internal/documents/${id}/patch`, body), 409)).type).toBe('already-applied');
      expect(await insertedCount(id, 'Added by A.')).toBe(1);
      expect((await versionsOf(db.pool, id)).map((v) => [v.reason, v.suggestion_id])).toEqual([
        ['Created', null],
        ['BeforeAi', body.suggestionId],
        ['AfterAi', body.suggestionId],
      ]);
    });

    it('a direct patch (only version writes failing) is not stored without its versions, nor applied again', async () => {
      const { id, projection } = await createDocument(svc, db, withSection());
      const body = { sectionId: SECTION, suggestionId: randomUUID(), mode: 'direct', maxDeletionShare: MAX_DELETION_SHARE, edits: [{ op: 'insert_after', block: sectionBlock(projection).block, markdown: 'Added by B.' }] };
      await failVersions(true);
      try {
        expect((await problem(await svc.internal('POST', `/internal/documents/${id}/patch`, body), 503)).type).toBe('unavailable');
        // The state wasn't stored either: it waits for its versions.
        expect(await insertedCount(id, 'Added by B.')).toBe(0);
      } finally {
        await failVersions(false);
      }
      await unloaded(svc, id, svc.logs.length);
      expect((await problem(await svc.internal('POST', `/internal/documents/${id}/patch`, body), 409)).type).toBe('already-applied');
      expect(await insertedCount(id, 'Added by B.')).toBe(1);
      expect((await versionsOf(db.pool, id)).map((v) => v.reason)).toEqual(['Created', 'BeforeAi', 'AfterAi']);
    });

    it('an accept (version writes failing) answers its retry with its stored versions', async () => {
      const { id, projection } = await createDocument(svc, db, withSection());
      const suggestionId = randomUUID();
      expect(
        (await svc.internal('POST', `/internal/documents/${id}/patch`, {
          sectionId: SECTION,
          suggestionId,
          mode: 'suggest',
          edits: [{ op: 'replace', ...sectionBlock(projection), markdown: 'Starter costs $15 per month.' }],
        })).status,
      ).toBe(200);
      const accept = { action: 'accept', blocks: [sectionBlock(projection).block], userId: randomUUID() };
      await failVersions(true);
      try {
        expect((await svc.internal('POST', `/internal/documents/${id}/suggestions/${suggestionId}/resolve`, accept)).status).toBe(503);
      } finally {
        await failVersions(false);
      }
      await unloaded(svc, id, svc.logs.length);
      const res = await svc.internal('POST', `/internal/documents/${id}/suggestions/${suggestionId}/resolve`, accept);
      expect(res.status).toBe(200);
      const body = (await res.json()) as { versions?: { before: { id: string }; after: { id: string } } };
      const versions = await versionsOf(db.pool, id);
      expect(versions.map((v) => v.reason)).toEqual(['Created', 'BeforeAi', 'AfterAi']);
      expect(body.versions).toEqual({ before: { id: versions[1]!.id, number: 2 }, after: { id: versions[2]!.id, number: 3 } });
      expect(await insertedCount(id, 'Starter costs $15 per month.')).toBe(1);
    });

    // A create is built off the event loop and stored in one SQL transaction: a failure stores and
    // keeps nothing, so the retry creates it, once.
    it('a create (version writes failing, or state and versions) answers its retry with 201 and one version 1', async () => {
      for (const both of [false, true]) {
        const id = await insertDocument(db.pool);
        const body = { documentId: id, content: { markdown: '# Created once' }, reason: 'Created' };
        await failVersions(true);
        if (both) await failStores(true);
        try {
          expect((await problem(await svc.internal('POST', '/internal/documents', body), 503)).type).toBe('unavailable');
          expect((await db.pool.query('SELECT 1 FROM document_states WHERE document_id = $1', [id])).rowCount).toBe(0);
        } finally {
          await failVersions(false);
          await failStores(false);
        }
        // Nothing of it stayed in memory: the document was never loaded.
        expect(svc.logs.some((l) => l['message'] === 'unloaded' && l['documentId'] === id)).toBe(false);
        const res = await svc.internal('POST', '/internal/documents', body);
        expect(res.status, `both=${both}`).toBe(201);
        expect(((await res.json()) as { projection: { blocks: { text: string }[] } }).projection.blocks.map((b) => b.text)).toEqual(['Created once']);
        expect((await versionsOf(db.pool, id)).map((v) => v.reason)).toEqual(['Created']);
      }
    });
  });

  describe('a person resolves the suggestion before the retry', () => {
    const suggest = (projection: Parameters<typeof sectionBlock>[0], markdown: string) => ({
      sectionId: SECTION,
      suggestionId: randomUUID(),
      mode: 'suggest',
      edits: [{ op: 'insert_after', block: sectionBlock(projection).block, markdown }],
    });
    const pendingIds = async (id: string) => (await projectionOf(svc, id)).suggestions.map((x) => x.id);
    const rows = async (id: string) =>
      (await db.pool.query('SELECT change_id, kind, mode FROM document_applied_changes WHERE document_id = $1 ORDER BY kind, change_id', [id])).rows;

    for (const action of ['reject', 'accept'] as const) {
      it(`after a 503, a store, an unload and a ${action}: the retry is 409 already-applied, applied once`, async () => {
        const { id, projection } = await createDocument(svc, db, withSection());
        const body = suggest(projection, `A NEW ROW (${action})`);
        await failStores(true);
        try {
          expect((await problem(await svc.internal('POST', `/internal/documents/${id}/patch`, body), 503)).type).toBe('unavailable');
        } finally {
          await failStores(false);
        }
        await unloaded(svc, id, svc.logs.length);
        expect(await rows(id)).toContainEqual({ change_id: body.suggestionId, kind: 'Patch', mode: 'suggest' });
        // A person resolves it; its marks are gone, and the document closes again.
        const blocks = await suggestionBlocks(svc, id, body.suggestionId);
        const since = svc.logs.length;
        expect((await svc.internal('POST', `/internal/documents/${id}/suggestions/${body.suggestionId}/resolve`, { action, blocks, userId: randomUUID() })).status).toBe(200);
        await unloaded(svc, id, since);
        expect((await problem(await svc.internal('POST', `/internal/documents/${id}/patch`, body), 409)).type).toBe('already-applied');
        expect(await pendingIds(id)).toEqual([]);
        expect(await insertedCount(id, `A NEW ROW (${action})`)).toBe(action === 'accept' ? 1 : 0);
      });
    }

    it('without a 503: a re-send after a timeout and a reject is 409 already-applied', async () => {
      const { id, projection } = await createDocument(svc, db, withSection());
      const body = suggest(projection, 'Sent twice.');
      expect((await svc.internal('POST', `/internal/documents/${id}/patch`, body)).status).toBe(200);
      const blocks = await suggestionBlocks(svc, id, body.suggestionId);
      const since = svc.logs.length;
      expect((await svc.internal('POST', `/internal/documents/${id}/suggestions/${body.suggestionId}/resolve`, { action: 'reject', blocks, userId: randomUUID() })).status).toBe(200);
      await unloaded(svc, id, since);
      expect((await problem(await svc.internal('POST', `/internal/documents/${id}/patch`, body), 409)).type).toBe('already-applied');
      expect(await pendingIds(id)).toEqual([]);
      expect(await insertedCount(id, 'Sent twice.')).toBe(0);
    });

    it('records every applied patch and every create, in either mode', async () => {
      const { id, projection } = await createDocument(svc, db, withSection());
      const direct = { ...suggest(projection, 'Direct row.'), mode: 'direct', maxDeletionShare: MAX_DELETION_SHARE };
      expect((await svc.internal('POST', `/internal/documents/${id}/patch`, direct)).status).toBe(200);
      expect(await rows(id)).toEqual(
        expect.arrayContaining([
          { change_id: id, kind: 'Create', mode: null },
          { change_id: direct.suggestionId, kind: 'Patch', mode: 'direct' },
        ]),
      );
    });
  });

  it('backpressure: during a write outage a document takes one change; the next ones are 503, not applied', async () => {
    const { id, projection } = await createDocument(svc, db, withSection());
    const block = sectionBlock(projection).block;
    const bodies = Array.from({ length: 6 }, (_, i) => ({
      sectionId: SECTION,
      suggestionId: randomUUID(),
      mode: 'direct',
      maxDeletionShare: MAX_DELETION_SHARE,
      edits: [{ op: 'insert_after', block, markdown: `Outage row ${i}.` }],
    }));
    await failStores(true);
    try {
      for (const body of bodies) {
        expect((await problem(await svc.internal('POST', `/internal/documents/${id}/patch`, body), 503)).type).toBe('unavailable');
      }
      // Only the first is applied (and live); the others were refused before applying anything.
      const live = (await projectionOf(svc, id)).blocks.map((b) => b.text);
      expect(live.filter((t) => t.startsWith('Outage row'))).toEqual(['Outage row 0.']);
    } finally {
      await failStores(false);
    }
    await unloaded(svc, id, svc.logs.length);
    expect(await insertedCount(id, 'Outage row 0.')).toBe(1);
    for (let i = 1; i < 6; i++) expect(await insertedCount(id, `Outage row ${i}.`)).toBe(0);
    expect((await versionsOf(db.pool, id)).map((v) => v.reason)).toEqual(['Created', 'BeforeAi', 'AfterAi']);
    // The refused ones were never applied, so sending them now applies them.
    expect((await svc.internal('POST', `/internal/documents/${id}/patch`, bodies[1])).status).toBe(200);
  });

  it('a create that cannot be stored is 503, and its retry creates it once', async () => {
    const id = await insertDocument(db.pool);
    const body = { documentId: id, content: { markdown: '# Retried' }, reason: 'Created' };
    await failStores(true);
    try {
      expect((await problem(await svc.internal('POST', '/internal/documents', body), 503)).type).toBe('unavailable');
      expect((await problem(await svc.internal('POST', '/internal/documents', body), 503)).type).toBe('unavailable');
    } finally {
      await failStores(false);
    }
    const res = await svc.internal('POST', '/internal/documents', body);
    expect(res.status).toBe(201);
    const created = (await res.json()) as { projection: { blocks: { text: string }[] } };
    expect(created.projection.blocks.map((b) => b.text)).toEqual(['Retried']);
    expect((await versionsOf(db.pool, id)).map((v) => v.reason)).toEqual(['Created']);
    expect((await db.pool.query('SELECT 1 FROM document_states WHERE document_id = $1', [id])).rowCount).toBe(1);
  });

  it('stores again what was committed without an answer: the same version, once', async () => {
    const id = await insertDocument(db.pool);
    const collabDb = new Db(databaseSettings({ ConnectionStrings__Database: db.connectionString }), createLogger('error', () => undefined));
    const record = { documentId: id, state: new Uint8Array(), projectionJson: '{}', stateHash: '', markdown: '', plainText: '', sectionIds: [], wordCount: 0, lastEdit: null };
    const version = { id: randomUUID(), record: { reason: 'Named' as const, snapshot: { state: new Uint8Array(), content: {}, markdown: '' }, editors: [] } };
    try {
      expect(await collabDb.store(record, [version])).toEqual([{ id: version.id, number: 1 }]);
      expect(await collabDb.store(record, [version, { ...version, id: randomUUID() }])).toEqual([{ id: version.id, number: 1 }, { id: expect.any(String), number: 2 }]);
      expect(await versionsOf(db.pool, id)).toHaveLength(2);
    } finally {
      await collabDb.end();
    }
  });

  it('retries a failed store at once on shutdown', async () => {
    const own = await startService(db.connectionString, { Collab__SaveDebounceMs: '100', Collab__SaveMaxDebounceMs: '500' });
    services.push(own);
    const { id } = await createDocument(own, db, 'Saved');
    const a = await connect(own.wsUrl, id, () => collabToken({ doc: id }));
    clients.push(a);
    await failStores(true);
    try {
      typeInFirstParagraph(a.ydoc, ' on shutdown');
      await eventually(() => expect(own.logs.some((l) => l['message'] === 'storing a document failed; it stays in memory and is retried')).toBe(true));
    } finally {
      await failStores(false);
    }
    // Before the scheduled retry (2 s later), the shutdown stores it.
    expect(await own.stop('SIGTERM')).toBe(0);
    const { rows } = await db.pool.query('SELECT plain_text FROM document_projections WHERE document_id = $1', [id]);
    expect(rows[0].plain_text).toBe('Saved on shutdown');
  });
});

