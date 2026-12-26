// The internal API (C7) against a real PostgreSQL, with browsers connected where changes must reach them live.
import { randomUUID } from 'node:crypto';
import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import { buildProjection, listSuggestions, type Projection } from '@arxtic/doc-core';
import { collabToken, connect, eventually, typeInFirstParagraph, type Client } from '../support/clients.js';
import { createDocument, MAX_DELETION_SHARE, projectionOf, SECTION, sectionBlock, withSection } from '../support/documents.js';
import { createTestDatabase, describeWithDb, insertDocument, newUserId, versionsOf, type TestDatabase } from '../support/postgres.js';
import { INTERNAL_SECRET, startService, type RunningService } from '../support/service.js';


interface PatchResponse {
  applied: number[];
  conflicts: { edit: number; reason: string }[];
  projection: Projection;
  versions?: { before: { id: string; number: number }; after: { id: string; number: number } };
  superseded: string[];
  editBlocks: string[][];
}

describeWithDb('internal API', () => {
  let db: TestDatabase;
  let svc: RunningService;
  const clients: Client[] = [];
  const open = async (id: string, opts: { sub?: string; acc?: string } = {}) => {
    const c = await connect(svc.wsUrl, id, () => collabToken({ doc: id, ...opts }));
    clients.push(c);
    return c;
  };
  const json = async <T>(res: Response, status: number): Promise<T> => {
    const text = await res.text();
    expect(res.status, text).toBe(status);
    return (text ? JSON.parse(text) : undefined) as T;
  };
  const patch = (id: string, body: Record<string, unknown>) => svc.internal('POST', `/internal/documents/${id}/patch`, body);

  beforeAll(async () => {
    db = await createTestDatabase();
    svc = await startService(db.connectionString, { Collab__SaveDebounceMs: '200', Collab__SaveMaxDebounceMs: '1000' });
  });
  afterAll(async () => {
    for (const c of clients) c.close();
    await svc.stop();
    await db.drop();
  });

  describe('the internal secret', () => {
    it.each([
      ['no header', {}],
      ['a wrong secret', { Authorization: 'Bearer wrong-secret-0123456789abcdefghijklmnop' }],
      ['a prefix of the secret', { Authorization: `Bearer ${INTERNAL_SECRET.slice(0, -1)}` }],
      ['another scheme', { Authorization: `Basic ${INTERNAL_SECRET}` }],
      ['the token secret', { Authorization: 'Bearer test-token-secret-0123456789abcdefghijklmnop' }],
    ])('is required: %s is 401', async (_name, headers) => {
      for (const [method, path] of [
        ['GET', `/internal/documents/${randomUUID()}/projection`],
        ['POST', '/internal/documents'],
        ['POST', '/internal/import'],
        ['DELETE', `/internal/documents/${randomUUID()}`],
        ['GET', '/internal/nothing-here'],
      ] as const) {
        const res = await fetch(svc.internalUrl + path, { method, headers });
        expect(res.status, `${method} ${path}`).toBe(401);
        expect(res.headers.get('content-type')).toContain('application/problem+json');
        expect(((await res.json()) as { type: string }).type).toBe('unauthorized');
      }
    });

    it('serves health without it, on the public port only', async () => {
      expect((await fetch(`${svc.url}/health/live`)).status).toBe(200);
      const ready = await fetch(`${svc.url}/health/ready`);
      expect(ready.status).toBe(200);
      expect(await ready.json()).toEqual({ status: 'Healthy' });
      expect((await fetch(`${svc.url}/elsewhere`)).status).toBe(404);
      expect((await svc.internal('GET', '/health/live')).status).toBe(404);
    });

    it('is not ready before the API has migrated the database for this version (document_applied_changes.user_id)', async () => {
      const old = await createTestDatabase();
      try {
        await old.pool.query('ALTER TABLE document_applied_changes DROP COLUMN user_id');
        const early = await startService(old.connectionString);
        try {
          const ready = await fetch(`${early.url}/health/ready`);
          expect(ready.status).toBe(503);
          expect(await ready.json()).toEqual({ status: 'Unhealthy', reason: 'database unreachable or not migrated' });
        } finally {
          await early.stop();
        }
      } finally {
        await old.drop();
      }
    });

    it('is never served on the public port: /internal* is 404 there, even with the secret', async () => {
      const id = await insertDocument(db.pool);
      for (const [method, path] of [
        ['POST', '/internal/documents'],
        ['GET', `/internal/documents/${id}/projection`],
        ['POST', '/internal/import'],
        ['GET', '/internal'],
        ['GET', '/internalx'],
        ['GET', '/internal/import%2F..%2F..%2Fcollab'],
        ['GET', '/collab/../internal/import'],
      ] as const) {
        const res = await fetch(svc.url + path, {
          method,
          headers: { Authorization: `Bearer ${INTERNAL_SECRET}`, 'Content-Type': 'application/json' },
          body: method === 'POST' ? JSON.stringify({ documentId: id, format: 'md', content: 'x' }) : undefined,
        });
        expect(res.status, `${method} ${path}`).toBe(404);
        expect(((await res.json()) as { type: string }).type).toBe('not-found');
      }
      expect((await db.pool.query('SELECT 1 FROM document_states WHERE document_id = $1', [id])).rowCount).toBe(0);
    });
  });

  describe('create', () => {
    it('creates the state, the projection and version 1 from Markdown, JSON or nothing', async () => {
      const md = await createDocument(svc, db, '# Title\n\nBody');
      expect(md.projection.blocks.map((b) => b.text)).toEqual(['Title', 'Body']);
      expect((await versionsOf(db.pool, md.id)).map((v) => [v.number, v.reason, v.markdown])).toEqual([[1, 'Created', '# Title\n\nBody\n']]);

      const fromJson = await insertDocument(db.pool);
      const created = await json<{ projection: Projection }>(
        await svc.internal('POST', '/internal/documents', {
          documentId: fromJson.toUpperCase(),
          reason: 'Import',
          content: { json: { type: 'doc', content: [{ type: 'bogus', content: [{ type: 'text', text: 'kept' }] }, { type: 'paragraph', attrs: { id: 'x' } }] } },
        }),
        201,
      );
      expect(created.projection.blocks[0]!.text).toBe('kept');
      expect(created.projection.blocks.every((b) => /^[0-9a-f-]{36}$|^x$/.test(b.id))).toBe(true);
      expect((await versionsOf(db.pool, fromJson))[0]!.reason).toBe('Import');

      const empty = await insertDocument(db.pool);
      const blank = await json<{ projection: Projection }>(await svc.internal('POST', '/internal/documents', { documentId: empty, content: null, reason: 'Created' }), 201);
      expect(blank.projection.blocks).toHaveLength(1);
      expect(blank.projection.blocks[0]!.id).toMatch(/^[0-9a-f-]{36}$/);
    });

    it('needs the documents row, refuses a second create, and checks the body', async () => {
      const missing = await svc.internal('POST', '/internal/documents', { documentId: randomUUID(), content: { markdown: 'x' }, reason: 'Created' });
      expect((await json<{ type: string }>(missing, 404)).type).toBe('not-found');
      const { id } = await createDocument(svc, db, 'Once');
      // A document that has its state and version 1 is created: a repeat answers 201 with what's stored (C7 "Durable").
      const again = await svc.internal('POST', '/internal/documents', { documentId: id, content: { markdown: 'Twice' }, reason: 'Created' });
      expect((await json<{ projection: Projection }>(again, 201)).projection.blocks.map((b) => b.text)).toEqual(['Once']);
      expect((await projectionOf(svc, id)).blocks[0]!.text).toBe('Once');
      expect(await versionsOf(db.pool, id)).toHaveLength(1);
      // Content from somewhere else (a state without version 1) is a conflict.
      const other = await insertDocument(db.pool);
      await db.pool.query('INSERT INTO document_states (document_id, state, updated_at) SELECT $1, state, now() FROM document_states WHERE document_id = $2', [other, id]);
      const clash = await svc.internal('POST', '/internal/documents', { documentId: other, content: { markdown: 'New' }, reason: 'Created' });
      expect((await json<{ type: string }>(clash, 409)).type).toBe('conflict');
      for (const body of [
        { documentId: 'nope' },
        { documentId: randomUUID(), reason: 'Whatever' },
        { documentId: randomUUID(), content: { markdown: 'a', json: {} } },
        { documentId: randomUUID(), content: 'text' },
      ]) {
        expect((await json<{ type: string }>(await svc.internal('POST', '/internal/documents', body), 400)).type).toBe('invalid-request');
      }
      const notJson = await svc.internal('POST', '/internal/documents', undefined, { 'Content-Type': 'application/json' });
      expect(notJson.status).toBe(400);
    });
  });

  describe('suggestions', () => {
    it('reaches connected clients as suggestions; accept applies them and records versions', async () => {
      const { id, projection } = await createDocument(svc, db, withSection());
      const a = await open(id);
      const b = await open(id);
      const suggestionId = randomUUID();
      const target = sectionBlock(projection);
      const result = await json<PatchResponse>(
        await patch(id, {
          sectionId: SECTION,
          suggestionId,
          mode: 'suggest',
          edits: [{ op: 'replace', block: target.block, markdown: 'Starter costs $15 per month.', baseHash: target.baseHash }],
        }),
        200,
      );
      expect(result).toMatchObject({ applied: [0], conflicts: [], superseded: [], editBlocks: [[target.block]] });
      expect(result.versions).toBeUndefined();
      // The projection is the accepted view: unchanged while the suggestion is pending.
      expect(result.projection.blocks.find((x) => x.id === target.block)!.hash).toBe(target.baseHash);
      expect(result.projection.suggestions.map((s) => s.id)).toEqual([suggestionId]);
      for (const c of [a, b]) {
        await eventually(() => expect(listSuggestions(c.node()).map((s) => s.id)).toEqual([suggestionId]));
      }

      const userId = newUserId();
      const accepted = await json<{ remainingBlocks: string[]; resolvedBlocks: string[]; projection: Projection; versions: PatchResponse['versions'] }>(
        await svc.internal('POST', `/internal/documents/${id}/suggestions/${suggestionId}/resolve`, { action: 'accept', blocks: [target.block], userId }),
        200,
      );
      expect(accepted.remainingBlocks).toEqual([]);
      expect(accepted.resolvedBlocks).toEqual([target.block]);
      expect(accepted.projection.blocks.find((x) => x.id === target.block)!.text).toBe('Starter costs $15 per month.');
      for (const c of [a, b]) {
        await eventually(() => {
          expect(listSuggestions(c.node())).toEqual([]);
          expect(c.node().textContent).toContain('$15 per month.');
          expect(c.node().textContent).not.toContain('$12');
        });
      }
      const versions = await versionsOf(db.pool, id);
      expect(versions.map((v) => [v.number, v.reason, v.suggestion_id])).toEqual([
        [1, 'Created', null],
        [2, 'BeforeAi', suggestionId],
        [3, 'AfterAi', suggestionId],
      ]);
      expect(accepted.versions).toEqual({ before: { id: versions[1]!.id, number: 2 }, after: { id: versions[2]!.id, number: 3 } });
      expect(versions[1]!.markdown).toContain('$12');
      expect(versions[2]!.markdown).toContain('$15');
      expect(versions[2]!.editor_user_ids).toEqual([userId]);
      const { rows } = await db.pool.query('SELECT last_edited_by_user_id FROM documents WHERE id = $1', [id]);
      await eventually(async () => {
        const { rows: r } = await db.pool.query('SELECT last_edited_by_user_id FROM documents WHERE id = $1', [id]);
        expect(r[0].last_edited_by_user_id).toBe(userId);
      });
      expect(rows).toHaveLength(1);
    });

    it('reject restores the text and records no version; resolving again changes nothing', async () => {
      const { id, projection } = await createDocument(svc, db, withSection());
      const a = await open(id);
      const suggestionId = randomUUID();
      const target = sectionBlock(projection);
      await json(await patch(id, { sectionId: SECTION, suggestionId, mode: 'suggest', edits: [{ op: 'delete', ...target }] }), 200);
      await eventually(() => expect(listSuggestions(a.node())).toHaveLength(1));
      const rejected = await json<{ remainingBlocks: string[]; versions?: unknown }>(
        await svc.internal('POST', `/internal/documents/${id}/suggestions/${suggestionId}/resolve`, { action: 'reject', blocks: [target.block], userId: newUserId() }),
        200,
      );
      expect(rejected.versions).toBeUndefined();
      await eventually(() => {
        expect(listSuggestions(a.node())).toEqual([]);
        expect(a.node().textContent).toContain('Starter costs $12 per month.');
      });
      expect((await versionsOf(db.pool, id)).map((v) => v.reason)).toEqual(['Created']);
      const again = await json<{ remainingBlocks: string[]; versions?: unknown }>(
        await svc.internal('POST', `/internal/documents/${id}/suggestions/${suggestionId}/resolve`, { action: 'accept', blocks: [target.block], userId: newUserId() }),
        200,
      );
      expect(again).toMatchObject({ remainingBlocks: [] });
      expect(again.versions).toBeUndefined();
    });

    it('resolves only the blocks it is given: without any it is 400 and changes nothing', async () => {
      const { id, projection } = await createDocument(svc, db, withSection());
      const suggestionId = randomUUID();
      const target = sectionBlock(projection);
      await json(await patch(id, { sectionId: SECTION, suggestionId, mode: 'suggest', edits: [{ op: 'delete', ...target }] }), 200);
      const resolve = (body: Record<string, unknown>) => svc.internal('POST', `/internal/documents/${id}/suggestions/${suggestionId}/resolve`, body);
      for (const blocks of [undefined, null, [], 'all', [''], [7]]) {
        expect((await json<{ type: string }>(await resolve({ action: 'accept', blocks, userId: newUserId() }), 400)).type).toBe('invalid-request');
      }
      expect((await projectionOf(svc, id)).suggestions.map((s) => s.id)).toEqual([suggestionId]);
      // Blocks that don't hold it resolve nothing.
      const elsewhere = await json<{ resolvedBlocks: string[] }>(await resolve({ action: 'accept', blocks: [projection.blocks[0]!.id], userId: newUserId() }), 200);
      expect(elsewhere.resolvedBlocks).toEqual([]);
      expect((await projectionOf(svc, id)).suggestions.map((s) => s.id)).toEqual([suggestionId]);
    });

    it('accepts part of a suggestion by block', async () => {
      const { id, projection } = await createDocument(svc, db, `## H\n\n<!-- live:${SECTION} -->\n\nFirst $1.\n\nSecond $2.\n\n<!-- /live -->\n`);
      const [first, second] = projection.sections[0]!.blocks.map((b) => ({ block: b, baseHash: projection.blocks.find((x) => x.id === b)!.hash }));
      const suggestionId = randomUUID();
      await json(
        await patch(id, {
          sectionId: SECTION,
          suggestionId,
          mode: 'suggest',
          edits: [
            { op: 'replace', ...first, markdown: 'First $10.' },
            { op: 'replace', ...second, markdown: 'Second $20.' },
          ],
        }),
        200,
      );
      const partial = await json<{ remainingBlocks: string[]; resolvedBlocks: string[]; projection: Projection }>(
        await svc.internal('POST', `/internal/documents/${id}/suggestions/${suggestionId}/resolve`, { action: 'accept', blocks: [first!.block], userId: newUserId() }),
        200,
      );
      expect(partial.remainingBlocks).toEqual([second!.block]);
      expect(partial.resolvedBlocks).toEqual([first!.block]);
      expect(partial.projection.blocks.filter((b) => b.sectionId).map((b) => b.text)).toEqual(['First $10.', 'Second $2.']);
    });

    it.each(['accept', 'reject'] as const)('takes back an %s: the suggestion waits again, and can be resolved anew', async (action) => {
      const { id, projection } = await createDocument(svc, db, withSection());
      const a = await open(id);
      const suggestionId = randomUUID();
      const target = sectionBlock(projection);
      const edits = [{ op: 'replace', ...target, markdown: 'Starter costs $15 per month.' }];
      await json(await patch(id, { sectionId: SECTION, suggestionId, mode: 'suggest', edits }), 200);
      const pending = (await projectionOf(svc, id)).changes;
      expect(pending).toMatchObject([{ suggestionId, block: target.block, op: 'change' }]);

      const userId = newUserId();
      const send = (route: string, body: object) =>
        svc.internal('POST', `/internal/documents/${id}/suggestions/${suggestionId}/${route}`, { blocks: [target.block], userId, ...body });
      await json(await send('resolve', { action }), 200);
      // Nobody else takes it back, nor a block it didn't change.
      for (const body of [{ userId: newUserId() }, { blocks: [projection.blocks[0]!.id] }]) {
        expect(await json(await send('undo', body), 409)).toMatchObject({ type: 'conflict', reason: 'too-late' });
      }
      for (let retry = 0; retry < 2; retry++) {
        const undone = await json<{ reopenedBlocks: string[]; projection: Projection }>(await send('undo', {}), 200);
        expect(undone.reopenedBlocks).toEqual([target.block]);
        expect(undone.projection.changes).toEqual(pending);
      }
      await eventually(() => expect(listSuggestions(a.node()).map((s) => s.id)).toEqual([suggestionId]));

      const again = await json<{ resolvedBlocks: string[]; projection: Projection }>(await send('resolve', { action }), 200);
      expect(again.resolvedBlocks).toEqual([target.block]);
      expect(again.projection.blocks.find((b) => b.id === target.block)!.text).toBe(`Starter costs $${action === 'accept' ? 15 : 12} per month.`);
      await eventually(() => expect(listSuggestions(a.node())).toEqual([]));

      // What people write elsewhere doesn't get in the way.
      typeInFirstParagraph(a.ydoc, ' (edited)');
      await json(await send('undo', {}), 200);
    });

    it('refuses to take back an accept whose text people changed since', async () => {
      const { id, projection } = await createDocument(svc, db, 'Costs $1.\n');
      const a = await open(id);
      const suggestionId = randomUUID();
      const { id: block, hash: baseHash } = projection.blocks[0]!;
      await json(await patch(id, { sectionId: null, suggestionId, mode: 'suggest', edits: [{ op: 'replace', block, baseHash, markdown: 'Costs $2.' }] }), 200);
      const userId = newUserId();
      const send = (route: string, body: object) =>
        svc.internal('POST', `/internal/documents/${id}/suggestions/${suggestionId}/${route}`, { blocks: [block], userId, ...body });
      await json(await send('resolve', { action: 'accept' }), 200);
      await eventually(() => expect(a.node().textContent).toBe('Costs $2.'));
      typeInFirstParagraph(a.ydoc, ' (edited)');
      await eventually(async () => expect((await projectionOf(svc, id)).blocks[0]!.text).toContain('(edited)'));
      expect(await json(await send('undo', {}), 409)).toMatchObject({ type: 'conflict', reason: 'too-late' });
      expect((await projectionOf(svc, id)).blocks[0]!.text).toContain('Costs $2.');
    });

    it('applies direct patches with BeforeAi and AfterAi versions, live in connected clients', async () => {
      const { id, projection } = await createDocument(svc, db, withSection());
      const editorId = newUserId();
      const a = await open(id, { sub: editorId });
      typeInFirstParagraph(a.ydoc, ' (edited)');
      await eventually(async () => expect((await projectionOf(svc, id)).blocks.some((b) => b.text.includes('(edited)'))).toBe(true));
      const live = await projectionOf(svc, id);
      const suggestionId = randomUUID();
      const target = sectionBlock(live);
      const result = await json<PatchResponse>(
        await patch(id, {
          sectionId: SECTION,
          suggestionId,
          mode: 'direct',
          maxDeletionShare: MAX_DELETION_SHARE,
          edits: [
            { op: 'replace', ...target, markdown: 'Starter costs $15 per month.' },
            { op: 'replace', block: target.block, markdown: 'twice', baseHash: target.baseHash },
            { op: 'insert_after', block: 'missing', markdown: 'x' },
          ],
        }),
        200,
      );
      expect(result.applied).toEqual([0]);
      expect(result.conflicts.map((c) => c.reason)).toEqual(['hash-mismatch', 'missing-block']);
      expect(result.projection.suggestions).toEqual([]);
      await eventually(() => expect(a.node().textContent).toContain('$15 per month.'));
      const versions = await versionsOf(db.pool, id);
      expect(versions.map((v) => [v.reason, v.suggestion_id])).toEqual([
        ['Created', null],
        ['BeforeAi', suggestionId],
        ['AfterAi', suggestionId],
      ]);
      expect(result.versions).toEqual({ before: { id: versions[1]!.id, number: 2 }, after: { id: versions[2]!.id, number: 3 } });
      // The person's edit is in BeforeAi, with them as its editor; AfterAi is the AI's alone.
      expect(versions[1]!.markdown).toContain('(edited)');
      expect(versions[1]!.editor_user_ids).toEqual([editorId]);
      expect(versions[2]!.editor_user_ids).toEqual([]);
      expect(projection.blocks).toHaveLength(3);

      // The same suggestion again, while the document is open: its first result, applied once.
      const again = await json<PatchResponse>(await patch(id, { sectionId: SECTION, suggestionId, mode: 'direct', maxDeletionShare: MAX_DELETION_SHARE, edits: [] }), 200);
      expect(again.applied).toEqual([0]);
      expect(again.versions).toEqual(result.versions);
      // A direct patch that applies nothing records nothing.
      const nothing = await json<PatchResponse>(
        await patch(id, { sectionId: SECTION, suggestionId: randomUUID(), mode: 'direct', maxDeletionShare: MAX_DELETION_SHARE, edits: [{ op: 'delete', block: target.block, baseHash: 'stale' }] }),
        200,
      );
      expect(nothing.applied).toEqual([]);
      expect(nothing.versions).toBeUndefined();
      expect(await versionsOf(db.pool, id)).toHaveLength(3);
    });

    it("supersedes the section's older pending suggestions only when asked", async () => {
      const { id, projection } = await createDocument(svc, db, withSection());
      const a = await open(id);
      const target = sectionBlock(projection);
      const older = randomUUID();
      await json(await patch(id, { sectionId: SECTION, suggestionId: older, mode: 'suggest', edits: [{ op: 'replace', ...target, markdown: 'Starter costs $13.' }] }), 200);
      // Without supersede (assistant, agents, people), the pending suggestion stays and the edit conflicts.
      const other = await json<PatchResponse>(
        await patch(id, { sectionId: SECTION, suggestionId: randomUUID(), mode: 'suggest', edits: [{ op: 'replace', ...target, markdown: 'Starter costs $9.' }] }),
        200,
      );
      expect(other).toMatchObject({ applied: [], superseded: [], conflicts: [{ edit: 0, reason: 'pending-suggestion' }] });
      // A section run names the section's suggestions it supersedes.
      const newer = randomUUID();
      const body = { sectionId: SECTION, suggestionId: newer, mode: 'suggest', supersedeIds: [older], edits: [{ op: 'replace', ...target, markdown: 'Starter costs $14.' }] };
      const second = await json<PatchResponse>(await patch(id, body), 200);
      expect(second.superseded).toEqual([older]);
      expect(second.applied).toEqual([0]);
      await eventually(() => expect(listSuggestions(a.node()).map((s) => s.id)).toEqual([newer]));
      // Re-sent while the document is open: the same result, applied once.
      const again = await json<PatchResponse>(await patch(id, body), 200);
      expect(again).toMatchObject({ applied: [0], superseded: [older] });
      expect(listSuggestions(a.node()).map((s) => s.id)).toEqual([newer]);
      expect((await patch(id, { ...body, supersedeIds: 'yes' })).status).toBe(400);
    });

    it('keeps the older suggestion when none of the run\'s edits apply', async () => {
      const { id, projection } = await createDocument(svc, db, withSection());
      const a = await open(id);
      const target = sectionBlock(projection);
      const older = randomUUID();
      await json(await patch(id, { sectionId: SECTION, suggestionId: older, mode: 'suggest', edits: [{ op: 'replace', ...target, markdown: 'Starter costs $13.' }] }), 200);
      const refused = randomUUID();
      for (const mode of ['suggest', 'direct']) {
        const nothing = await json<PatchResponse>(
          await patch(id, { sectionId: SECTION, suggestionId: refused, mode, maxDeletionShare: MAX_DELETION_SHARE, supersedeIds: [older], edits: [{ op: 'delete', block: target.block, baseHash: 'stale' }] }),
          200,
        );
        expect(nothing).toMatchObject({ applied: [], superseded: [], conflicts: [{ edit: 0 }] });
      }
      expect(listSuggestions(a.node()).map((s) => s.id)).toEqual([older]);
    });

    it('refuses a suggestion again once its document is closed: 409 already-applied', async () => {
      const { id, projection } = await createDocument(svc, db, withSection());
      const target = sectionBlock(projection);
      for (const mode of ['suggest', 'direct']) {
        const body = { sectionId: SECTION, suggestionId: randomUUID(), mode, maxDeletionShare: MAX_DELETION_SHARE, edits: [{ op: 'insert_after', block: target.block, markdown: `Added (${mode}).` }] };
        await json(await patch(id, body), 200);
        expect((await json<{ type: string }>(await patch(id, body), 409)).type).toBe('already-applied');
      }
      const blocks = (await projectionOf(svc, id)).blocks.map((b) => b.text);
      expect(blocks.filter((t) => t === 'Added (direct).')).toHaveLength(1);
    });

    it('caps patches as C8 does: 40 edits, 64 KiB per edit, a 512 KiB body', async () => {
      const { id, projection } = await createDocument(svc, db, withSection());
      const target = sectionBlock(projection);
      const edit = (markdown: string) => ({ op: 'insert_after', block: target.block, markdown });
      const send = (edits: unknown[]) => patch(id, { sectionId: SECTION, suggestionId: randomUUID(), mode: 'suggest', edits });
      expect((await send(Array.from({ length: 40 }, (_, i) => edit(`Item ${i}`)))).status).toBe(200);
      expect((await send(Array.from({ length: 41 }, (_, i) => edit(`Item ${i}`)))).status).toBe(413);
      expect((await send([edit('x'.repeat(64 * 1024))])).status).toBe(200);
      expect((await send([edit('x'.repeat(64 * 1024 + 1))])).status).toBe(413);
      expect((await send(Array.from({ length: 9 }, () => edit('y'.repeat(60 * 1024))))).status).toBe(413);
    });

    it('validates patches', async () => {
      const { id } = await createDocument(svc, db, withSection());
      for (const body of [
        { sectionId: SECTION, suggestionId: randomUUID(), mode: 'later', edits: [] },
        { sectionId: 'x', suggestionId: randomUUID(), mode: 'suggest', edits: [] },
        { sectionId: SECTION, suggestionId: randomUUID(), mode: 'suggest', edits: [{ op: 'rewrite', block: 'b' }] },
        { sectionId: SECTION, suggestionId: randomUUID(), mode: 'suggest', edits: [{ op: 'replace', block: 'b', markdown: 'x' }] },
        { sectionId: SECTION, suggestionId: randomUUID(), mode: 'suggest', edits: [{ op: 'insert_after', block: 'b' }] },
        { sectionId: SECTION, suggestionId: randomUUID(), mode: 'suggest', edits: 'all' },
        // A direct patch carries the API's threshold, a share from 0 to 1.
        { sectionId: SECTION, suggestionId: randomUUID(), mode: 'direct', edits: [] },
        { sectionId: SECTION, suggestionId: randomUUID(), mode: 'direct', maxDeletionShare: null, edits: [] },
        { sectionId: SECTION, suggestionId: randomUUID(), mode: 'direct', maxDeletionShare: '0.4', edits: [] },
        { sectionId: SECTION, suggestionId: randomUUID(), mode: 'direct', maxDeletionShare: -0.1, edits: [] },
        { sectionId: SECTION, suggestionId: randomUUID(), mode: 'direct', maxDeletionShare: 1.5, edits: [] },
        { sectionId: SECTION, suggestionId: randomUUID(), mode: 'suggest', maxDeletionShare: 2, edits: [] },
      ]) {
        expect((await json<{ type: string }>(await patch(id, body), 400)).type).toBe('invalid-request');
      }
      expect((await patch(randomUUID(), { sectionId: SECTION, suggestionId: randomUUID(), mode: 'suggest', edits: [] })).status).toBe(404);
      expect((await svc.internal('GET', `/internal/documents/${id}/patch`)).status).toBe(405);
      expect((await svc.internal('POST', `/internal/documents/not-a-uuid/patch`, {})).status).toBe(404);
    });
  });

  describe('large deletions in direct mode (C7 large-deletion, C8 LargeDeletion)', () => {
    const OLD = 'The Starter plan costs fifteen dollars for five seats and includes email support.';
    const words = OLD.replace('.', '').split(' ');
    const conflictOf = async (res: Response) =>
      json<{ type: string; reason?: string; deletedShare?: number; maxDeletionShare?: number; detail: string }>(res, 409);
    const appliedRows = async (id: string, suggestionId: string) =>
      (await db.pool.query('SELECT mode FROM document_applied_changes WHERE document_id = $1 AND change_id = $2', [id, suggestionId])).rows;
    const replaceWith = (target: { block: string; baseHash: string }, markdown: string, extra: Record<string, unknown> = {}) => ({
      sectionId: SECTION,
      suggestionId: randomUUID(),
      mode: 'direct',
      maxDeletionShare: MAX_DELETION_SHARE,
      supersedeIds: [],
      edits: [{ op: 'replace', ...target, markdown }],
      ...extra,
    });

    // Each keeps the old words in the Markdown, where a reader of the document doesn't see them.
    it.each([
      ['a link title', `[Plans](https://x.example "${OLD}")`],
      ['a reference definition', `Plans [a].\n\n[a]: https://x.example "${OLD}"`],
      ['a reference definition in a list item', `- Plans\n- [a]: # "${OLD}"`],
      ['a reference definition whose label spans lines', `Plans.\n\n[${words.slice(0, 7).join(' ')}\n${words.slice(7).join(' ')}]: #`],
      ['table cells past the header row', `| Plans |\n| --- |\n| Soon | ${OLD} |`],
      ['table cells past the header row, in a list', `- | Plans |\n  | --- |\n  | Soon | ${OLD} |`],
      ['a Mermaid comment', '```mermaid\ngraph TD\n%% ' + OLD + '\nA[Plans]\n```'],
      ['a quote reference inside a definition title', `Plans [a].\n\n[a]: # "Soon &#34; ${OLD}"`],
      ['a pipe reference inside an extra cell', `| Plans |\n| --- |\n| Soon | Soon &#124; ${OLD} |`],
      ['a bracket reference inside a label', `Plans.\n\n[a&#93; ${OLD}]: #`],
      ['struck-through text', `~~${OLD}~~`],
    ])('refuses words moved into %s: 409 large-deletion, nothing applied', async (_name, markdown) => {
      const { id, projection } = await createDocument(svc, db, withSection(OLD));
      const body = replaceWith(sectionBlock(projection), markdown);
      const refusal = await conflictOf(await patch(id, body));
      expect(refusal).toMatchObject({ type: 'conflict', reason: 'large-deletion', maxDeletionShare: MAX_DELETION_SHARE });
      expect(refusal.deletedShare).toBeGreaterThan(0.9);
      const after = await projectionOf(svc, id);
      expect(after.stateHash).toBe(projection.stateHash);
      expect((await versionsOf(db.pool, id)).map((v) => v.reason)).toEqual(['Created']);
      expect(await appliedRows(id, body.suggestionId)).toEqual([]);
    });

    it('nothing of a refused patch reaches editors, its supersede included; the same suggestion then goes in as one', async () => {
      const { id, projection } = await createDocument(svc, db, withSection(OLD));
      const a = await open(id);
      const target = sectionBlock(projection);
      // An older pending suggestion of the section, which a section run's patch supersedes.
      const older = randomUUID();
      await json(await patch(id, { sectionId: SECTION, suggestionId: older, mode: 'suggest', edits: [{ op: 'insert_after', block: target.block, markdown: 'An older row.' }] }), 200);
      await eventually(() => expect(listSuggestions(a.node()).map((s) => s.id)).toEqual([older]));

      const body = replaceWith(target, `[Plans](https://x.example "${OLD}")`, { supersedeIds: [older] });
      expect((await conflictOf(await patch(id, body))).reason).toBe('large-deletion');
      expect((await projectionOf(svc, id)).suggestions.map((s) => s.id)).toEqual([older]);
      await new Promise((r) => setTimeout(r, 300));
      expect(listSuggestions(a.node()).map((s) => s.id)).toEqual([older]);
      expect(a.node().textContent).toContain(OLD);

      // Nothing was stored, so the API sends the same suggestion id again, in suggest mode.
      const suggested = await json<PatchResponse>(await patch(id, { ...body, mode: 'suggest' }), 200);
      expect(suggested).toMatchObject({ applied: [0], conflicts: [], superseded: [older] });
      expect(suggested.projection.suggestions.map((s) => s.id)).toEqual([body.suggestionId]);
      await eventually(() => expect(listSuggestions(a.node()).map((s) => s.id)).toEqual([body.suggestionId]));
      expect(await appliedRows(id, body.suggestionId)).toEqual([{ mode: 'suggest' }]);
      expect((await versionsOf(db.pool, id)).map((v) => v.reason)).toEqual(['Created']);
    });

    it('applies what keeps enough of the text, against the threshold the request carries', async () => {
      const { id, projection } = await createDocument(svc, db, withSection(OLD));
      const target = sectionBlock(projection);
      // Four of the thirteen words go: 0.31.
      const trimmed = 'The Starter plan costs fifteen dollars for five seats.';
      expect((await conflictOf(await patch(id, replaceWith(target, trimmed, { maxDeletionShare: 0.3 })))).deletedShare).toBe(0.308);
      const applied = await json<PatchResponse>(await patch(id, replaceWith(target, trimmed)), 200);
      expect(applied.applied).toEqual([0]);
      expect(applied.versions).toBeDefined();
      const now = sectionBlock(applied.projection);
      // A rewording that keeps every word, formatting and order aside, removes nothing.
      const reworded = await json<PatchResponse>(await patch(id, replaceWith(now, 'For five seats, the **Starter** plan costs fifteen dollars.', { maxDeletionShare: 0 })), 200);
      expect(reworded.applied).toEqual([0]);
      // Text that only moves within the section is kept: a delete with an insert of the same words.
      const moved = await json<PatchResponse>(
        await patch(id, {
          ...replaceWith(sectionBlock(reworded.projection), ''),
          maxDeletionShare: 0,
          edits: [
            { op: 'insert_before', block: sectionBlock(reworded.projection).block, markdown: '- For five seats, the Starter plan costs fifteen dollars.' },
            { op: 'delete', ...sectionBlock(reworded.projection) },
          ],
        }),
        200,
      );
      expect(moved.applied).toEqual([0, 1]);
    });

    it('leaves placeholder paragraphs out of both sides', async () => {
      const { id, projection } = await createDocument(svc, db, `## Pricing\n\n<!-- live:${SECTION} -->\n\n## Plans\n\n_Arxtic fills this in._\n\n<!-- /live -->\n`);
      const [heading, placeholder] = projection.sections[0]!.blocks.map((b) => ({ block: b, baseHash: projection.blocks.find((x) => x.id === b)!.hash }));
      // Filling it and deleting the heading removes all the section had.
      const fill = { op: 'replace', ...placeholder!, markdown: OLD };
      const both = await conflictOf(await patch(id, { ...replaceWith(placeholder!, OLD), edits: [fill, { op: 'delete', ...heading! }] }));
      expect(both).toMatchObject({ reason: 'large-deletion', deletedShare: 1 });
      // Filling it removes nothing anyone wrote.
      expect((await json<PatchResponse>(await patch(id, { ...replaceWith(placeholder!, OLD), maxDeletionShare: 0 }), 200)).applied).toEqual([0]);
    });

    it('measures only direct patches: a suggestion that removes the section is the person\'s to review', async () => {
      const { id, projection } = await createDocument(svc, db, withSection(OLD));
      const body = { ...replaceWith(sectionBlock(projection), 'Soon.'), mode: 'suggest' };
      expect((await json<PatchResponse>(await patch(id, body), 200)).applied).toEqual([0]);
    });
  });

  describe('live sections', () => {
    it('wraps adjacent top-level blocks, or inserts a new section after a block', async () => {
      const { id, projection } = await createDocument(svc, db, '# Title\n\nOne\n\nTwo\n\nThree');
      const [, one, two, three] = projection.blocks.map((b) => b.id);
      const section = randomUUID();
      const wrapped = await json<{ projection: Projection }>(
        await svc.internal('POST', `/internal/documents/${id}/live-sections`, { sectionId: section, wrapBlocks: [two, one] }),
        200,
      );
      expect(wrapped.projection.sections).toEqual([{ sectionId: section, block: expect.any(String), blocks: [one, two] }]);
      expect(wrapped.projection.blocks.map((b) => b.sectionId)).toEqual([null, section, section, null]);

      const another = randomUUID();
      const inserted = await json<{ projection: Projection }>(
        await svc.internal('POST', `/internal/documents/${id}/live-sections`, { sectionId: another, afterBlock: one, markdown: '- a\n- b' }),
        200,
      );
      // After a block inside a section, the new section goes after that section.
      expect(inserted.projection.sections.map((s) => s.sectionId)).toEqual([section, another]);
      expect(inserted.projection.blocks.find((b) => b.sectionId === another)!.type).toBe('bulletList');
      const atEnd = randomUUID();
      const last = await json<{ projection: Projection }>(await svc.internal('POST', `/internal/documents/${id}/live-sections`, { sectionId: atEnd }), 200);
      expect(last.projection.sections.at(-1)!.sectionId).toBe(atEnd);

      const conflict = async (body: unknown, status = 409) =>
        expect((await svc.internal('POST', `/internal/documents/${id}/live-sections`, body)).status).toBe(status);
      await conflict({ sectionId: section, wrapBlocks: [three] });
      await conflict({ sectionId: randomUUID(), wrapBlocks: [one] });
      await conflict({ sectionId: randomUUID(), afterBlock: 'missing' });
      await conflict({ sectionId: randomUUID(), wrapBlocks: [projection.blocks[0]!.id, three] }, 400);
      await conflict({ sectionId: randomUUID(), wrapBlocks: [three], markdown: 'x' }, 400);
      await conflict({ sectionId: randomUUID(), markdown: `<!-- live:${randomUUID()} -->\nx\n<!-- /live -->` }, 422);
    });
  });

  describe('live values (C42.8)', () => {
    const values = (id: string, body: unknown) => svc.internal('POST', `/internal/documents/${id}/values`, body);

    it('writes what a value says now, live in connected clients, without a version', async () => {
      const { id, projection } = await createDocument(svc, db, `Pro costs @[$49](arxtic-value:${SECTION}) a month.`);
      expect(projection.values).toEqual([{ block: projection.blocks[0]!.id, sectionId: SECTION, text: '$49' }]);
      const a = await open(id);
      expect(await json(await values(id, { values: { [SECTION]: '$59', [randomUUID()]: 'elsewhere' } }), 200)).toEqual({ changed: 1 });
      await eventually(() => expect(buildProjection(a.node()).blocks[0]!.text).toBe('Pro costs $59 a month.'));
      expect(await json(await values(id, { values: { [SECTION]: '$59' } }), 200)).toEqual({ changed: 0 });
      const { rows } = await db.pool.query('SELECT reason FROM document_versions WHERE document_id = $1', [id]);
      expect(rows.map((r) => r.reason)).toEqual(['Created']);
    });

    it('refuses what is not a value, and a document in the trash', async () => {
      const { id } = await createDocument(svc, db, 'Text');
      for (const text of ['', ' ', 'x'.repeat(101), 49]) expect((await values(id, { values: { [SECTION]: text } })).status).toBe(400);
      expect((await values(id, { values: { nope: '$59' } })).status).toBe(400);
      await db.pool.query('UPDATE documents SET deleted_at = now() WHERE id = $1', [id]);
      expect((await values(id, { values: { [SECTION]: '$59' } })).status).toBe(409);
    });
  });

  describe('removing a live section', () => {
    it('unwraps it, keeping its content as plain blocks, live in connected clients', async () => {
      const { id, projection } = await createDocument(svc, db, `# Title\n\n<!-- live:${SECTION} -->\n\nOne\n\n- two\n\n<!-- /live -->\n\nAfter`);
      const inside = projection.sections[0]!.blocks;
      const a = await open(id);
      const res = await svc.internal('DELETE', `/internal/documents/${id}/live-sections/${SECTION.toUpperCase()}`);
      const body = await json<{ projection: Projection }>(res, 200);
      expect(body.projection.sections).toEqual([]);
      expect(body.projection.blocks.map((b) => [b.text, b.sectionId])).toEqual([
        ['Title', null],
        ['One', null],
        ['two', null],
        ['After', null],
      ]);
      // The blocks keep their IDs, so suggestions and patches by block ID still find them.
      expect(body.projection.blocks.slice(1, 3).map((b) => b.id)).toEqual(inside);
      await eventually(() => expect(a.node().childCount).toBe(4));
      expect((await projectionOf(svc, id)).sections).toEqual([]);
    });

    it('answers 404 when the section is gone (already removed), and 409 in the trash', async () => {
      const { id } = await createDocument(svc, db, withSection());
      expect((await svc.internal('DELETE', `/internal/documents/${id}/live-sections/${SECTION}`)).status).toBe(200);
      const again = await svc.internal('DELETE', `/internal/documents/${id}/live-sections/${SECTION}`);
      expect((await json<{ type: string }>(again, 404)).type).toBe('not-found');
      expect((await svc.internal('DELETE', `/internal/documents/${id}/live-sections/not-a-uuid`)).status).toBe(404);
      expect((await svc.internal('POST', `/internal/documents/${id}/live-sections/${SECTION}`, {})).status).toBe(405);
      const trashed = await createDocument(svc, db, withSection());
      await db.pool.query('UPDATE documents SET deleted_at = now() WHERE id = $1', [trashed.id]);
      expect((await svc.internal('DELETE', `/internal/documents/${trashed.id}/live-sections/${SECTION}`)).status).toBe(409);
      expect((await svc.internal('DELETE', `/internal/documents/${randomUUID()}/live-sections/${SECTION}`)).status).toBe(404);
    });
  });

  describe('versions and restore', () => {
    it('names a version with the people who edited since the last one', async () => {
      const { id } = await createDocument(svc, db, 'Draft');
      const editor = newUserId();
      const a = await open(id, { sub: editor });
      typeInFirstParagraph(a.ydoc, ' one');
      await eventually(async () => expect((await projectionOf(svc, id)).blocks[0]!.text).toBe('Draft one'));
      const namer = newUserId();
      const ref = await json<{ id: string; number: number }>(
        await svc.internal('POST', `/internal/documents/${id}/versions`, { reason: 'Named', name: '  Before launch ', userId: namer }),
        201,
      );
      const versions = await versionsOf(db.pool, id);
      expect(ref).toEqual({ id: versions[1]!.id, number: 2 });
      expect(versions[1]).toMatchObject({ reason: 'Named', name: 'Before launch', markdown: 'Draft one\n' });
      expect(versions[1]!.editor_user_ids.sort()).toEqual([editor, namer].sort());
      for (const body of [{ name: '', userId: namer }, { name: 'x'.repeat(201), userId: namer }, { name: 'ok', userId: 'nope' }, { reason: 'Auto', name: 'x', userId: namer }]) {
        expect((await svc.internal('POST', `/internal/documents/${id}/versions`, body)).status).toBe(400);
      }
    });

    it('records a report, which says where the document changed since the last one', async () => {
      const { id } = await createDocument(svc, db, '# Prices\n\nPro is $20.\n\n# Team\n\nSix people.');
      const report = async (name: string) => {
        const made = await json<{ id: string; number: number }>(await svc.internal('POST', `/internal/documents/${id}/versions`, { reason: 'Report', name }), 201);
        const { number, reason, name: called, summary } = (await versionsOf(db.pool, id)).find((v) => v.id === made.id)!;
        return [number, reason, called, summary];
      };
      expect(await report('Report of 14 December')).toEqual([2, 'Report', 'Report of 14 December', null]);
      expect((await report('Report of 21 December'))[3]).toBe('Nothing changed since the last report.');

      const a = await open(id, { sub: newUserId() });
      typeInFirstParagraph(a.ydoc, ' Now $25.');
      await eventually(async () => expect((await projectionOf(svc, id)).blocks[1]!.text).toContain('$25'));
      expect((await report('Report of 28 December'))[3]).toBe('Changed since the last report: Prices.');
    });

    it('restores an old version as a new change, live, after saving unversioned edits', async () => {
      const { id } = await createDocument(svc, db, 'Original text');
      const editor = newUserId();
      const a = await open(id, { sub: editor });
      typeInFirstParagraph(a.ydoc, ' changed');
      await eventually(async () => expect((await projectionOf(svc, id)).blocks[0]!.text).toBe('Original text changed'));
      const [v1] = await versionsOf(db.pool, id);
      const userId = newUserId();
      const restored = await json<{ version: { id: string; number: number }; projection: Projection }>(
        await svc.internal('POST', `/internal/documents/${id}/restore`, { versionId: v1!.id, userId }),
        200,
      );
      expect(restored.projection.blocks.map((b) => b.text)).toEqual(['Original text']);
      await eventually(() => expect(a.node().textContent).toBe('Original text'));
      const versions = await versionsOf(db.pool, id);
      expect(versions.map((v) => [v.number, v.reason])).toEqual([
        [1, 'Created'],
        [2, 'Auto'],
        [3, 'Restore'],
      ]);
      expect(versions[1]!.markdown).toBe('Original text changed\n');
      expect(versions[1]!.editor_user_ids).toEqual([editor]);
      expect(versions[2]!.editor_user_ids).toEqual([userId]);
      expect(restored.version).toEqual({ id: versions[2]!.id, number: 3 });
      // History stays linear: restoring the restore's predecessor works too.
      await json(await svc.internal('POST', `/internal/documents/${id}/restore`, { versionId: versions[1]!.id, userId }), 200);
      await eventually(() => expect(a.node().textContent).toBe('Original text changed'));
      expect((await svc.internal('POST', `/internal/documents/${id}/restore`, { versionId: randomUUID(), userId })).status).toBe(404);
      const other = await createDocument(svc, db, 'Other');
      expect((await svc.internal('POST', `/internal/documents/${other.id}/restore`, { versionId: v1!.id, userId })).status).toBe(404);
    });

    it('records a restore once, however often it is asked for', async () => {
      const { id } = await createDocument(svc, db, 'First');
      const a = await open(id);
      typeInFirstParagraph(a.ydoc, ' second');
      await eventually(async () => expect((await projectionOf(svc, id)).blocks[0]!.text).toBe('First second'));
      const [v1] = await versionsOf(db.pool, id);
      const body = { versionId: v1!.id, userId: newUserId() };
      const once = await json<{ version: unknown }>(await svc.internal('POST', `/internal/documents/${id}/restore`, body), 200);
      const again = await json<{ version: unknown; projection: Projection }>(await svc.internal('POST', `/internal/documents/${id}/restore`, body), 200);
      expect(again.version).toEqual(once.version);
      expect(again.projection.blocks.map((b) => b.text)).toEqual(['First']);
      expect((await versionsOf(db.pool, id)).map((v) => v.reason)).toEqual(['Created', 'Auto', 'Restore']);
      // Edited since: a restore of its own again.
      typeInFirstParagraph(a.ydoc, ' third');
      await eventually(async () => expect((await projectionOf(svc, id)).blocks[0]!.text).toBe('First third'));
      await json(await svc.internal('POST', `/internal/documents/${id}/restore`, body), 200);
      expect((await versionsOf(db.pool, id)).map((v) => v.reason)).toEqual(['Created', 'Auto', 'Restore', 'Auto', 'Restore']);
    });
  });

  describe('import and export', () => {
    it('exports the accepted view as Markdown or HTML', async () => {
      const { id, projection } = await createDocument(svc, db, withSection(), { title: 'Price <list>' });
      await json(await patch(id, { sectionId: SECTION, suggestionId: randomUUID(), mode: 'suggest', edits: [{ op: 'replace', ...sectionBlock(projection), markdown: 'Pending text.' }] }), 200);
      const md = await svc.internal('GET', `/internal/documents/${id}/export?format=md`);
      expect(md.headers.get('content-type')).toBe('text/markdown; charset=utf-8');
      const markdown = await md.text();
      expect(markdown).toBe(withSection());
      const html = await svc.internal('GET', `/internal/documents/${id}/export?format=html&fileUrl=${encodeURIComponent('/api/workspaces/acme/files/{id}')}`);
      expect(html.headers.get('content-type')).toBe('text/html; charset=utf-8');
      const page = await html.text();
      expect(page).toContain('<title>Price &lt;list&gt;</title>');
      expect(page).toContain('<h2>Pricing</h2>');
      expect(page).not.toContain('Pending');
      expect((await svc.internal('GET', `/internal/documents/${id}/export`)).headers.get('content-type')).toContain('markdown');
      for (const q of ['format=docx', 'format=pdf', 'format=html&fileUrl=javascript:{id}', 'format=html&fileUrl=/files/']) {
        expect((await svc.internal('GET', `/internal/documents/${id}/export?${q}`)).status, q).toBe(400);
      }
      expect((await svc.internal('GET', `/internal/documents/${randomUUID()}/export`)).status).toBe(404);
    });

    it('imports Markdown and HTML as document JSON', async () => {
      const md = await json<{ json: { type: string; content: { type: string }[] } }>(
        await svc.internal('POST', '/internal/import', { format: 'md', content: '# A\n\n- b' }),
        200,
      );
      expect(md.json.content.map((c) => c.type)).toEqual(['heading', 'bulletList']);
      const html = await json<{ json: { content: { type: string }[] } }>(
        await svc.internal('POST', '/internal/import', { format: 'html', content: '<h2>A</h2><script>x()</script><p>b</p>' }),
        200,
      );
      expect(html.json.content.map((c) => c.type)).toEqual(['heading', 'paragraph']);
      expect(JSON.stringify(html.json)).not.toContain('x()');
      for (const body of [{ format: 'docx', content: '' }, { format: 'md' }, { format: 'rtf', content: 'x' }]) {
        expect((await svc.internal('POST', '/internal/import', body)).status).toBe(400);
      }
    });

    it('imports an archive file with its relative references, and exports Markdown with archive paths (C48)', async () => {
      const imported = await json<{ json: unknown; refs: { ref: string; kind: string; target: string; wiki?: boolean }[] }>(
        await svc.internal('POST', '/internal/import', { format: 'md', content: '[a](a.md) ![b](img/b.png) [[c]]', refs: true }),
        200,
      );
      expect(imported.refs).toEqual([
        { ref: 'arxtic-import:0', kind: 'link', target: 'a.md' },
        { ref: 'arxtic-import:1', kind: 'image', target: 'img/b.png' },
        { ref: 'arxtic-import:2', kind: 'link', target: 'c', wiki: true },
      ]);
      expect((await svc.internal('POST', '/internal/import', { format: 'md', content: 'x', refs: 'yes' })).status).toBe(400);

      const fileId = randomUUID();
      const other = randomUUID();
      const { id } = await createDocument(svc, db, `![c](arxtic-file:${fileId})\n\n[o](arxtic-document:${other})`);
      const exported = await svc.internal('POST', `/internal/documents/${id}/export`, {
        format: 'md',
        paths: { files: { [fileId.toUpperCase()]: 'Doc/c.png' }, documents: { [other]: '../B/O%20P.md' } },
      });
      expect(exported.status).toBe(200);
      expect(await exported.text()).toBe('![c](Doc/c.png)\n\n[o](../B/O%20P.md)\n');
      for (const paths of [[], { files: [] }, { files: { x: 'a' } }, { files: { [fileId]: 'javascript:x' } }, { files: { [fileId]: '//evil/x' } }, { documents: { [other]: 'a b' } }, { documents: { [other]: '' } }]) {
        expect((await svc.internal('POST', `/internal/documents/${id}/export`, { format: 'md', paths })).status, JSON.stringify(paths)).toBe(400);
      }
    });
  });

  describe('disconnect and delete', () => {
    it("closes one user's connections, or everyone's; the clients reconnect with a fresh token", async () => {
      const { id } = await createDocument(svc, db, 'Shared');
      const ada = newUserId();
      const a = await open(id, { sub: ada });
      const b = await open(id);
      expect([a.tokenCalls, b.tokenCalls]).toEqual([1, 1]);
      expect(await svc.internal('POST', `/internal/documents/${id}/disconnect`, { userId: ada }).then((r) => r.status)).toBe(204);
      await eventually(() => expect(a.tokenCalls).toBe(2));
      await eventually(() => expect(a.provider.isSynced).toBe(true));
      expect(b.tokenCalls).toBe(1);
      expect(await svc.internal('POST', `/internal/documents/${id}/disconnect`, {}).then((r) => r.status)).toBe(204);
      await eventually(() => expect([a.tokenCalls, b.tokenCalls]).toEqual([3, 2]));
      // Still editing together afterwards.
      await eventually(() => expect(a.provider.isSynced && b.provider.isSynced).toBe(true));
      typeInFirstParagraph(a.ydoc, ' again');
      await eventually(() => expect(b.node().textContent).toBe('Shared again'));
      expect(await svc.internal('POST', `/internal/documents/${randomUUID()}/disconnect`).then((r) => r.status)).toBe(204);
    });

    it('closes connections and unloads a deleted document without storing it', async () => {
      const { id } = await createDocument(svc, db, 'Doomed');
      const a = await open(id);
      expect(await svc.internal('DELETE', `/internal/documents/${id}`).then((r) => r.status)).toBe(204);
      // The API then deletes the rows; reconnecting is refused from then on.
      await db.pool.query('DELETE FROM documents WHERE id = $1', [id]);
      await eventually(() => expect(a.result.failed).toBe('permission-denied'));
      expect(svc.logs.some((l) => l['message'] === 'storing a document failed; it stays in memory and is retried')).toBe(false);
      expect(await svc.internal('GET', `/internal/documents/${id}/projection`).then((r) => r.status)).toBe(404);
    });
  });
});
