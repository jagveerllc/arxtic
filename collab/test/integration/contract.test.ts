// The backend's HttpCollabClient contract (backend/Arxtic.Tests/Collab/HttpCollabClientContractTests.cs) against the
// real service: each request is the exact JSON the C# client sends, and each response is read the way
// HttpCollabClient and Projection.FromJson read it (camelCase, Guids, strict numbers, problem types).
import { randomUUID } from 'node:crypto';
import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import { createDocument, SECTION, withSection } from '../support/documents.js';
import { createTestDatabase, describeWithDb, insertDocument, newUserId, type TestDatabase } from '../support/postgres.js';
import { INTERNAL_SECRET, startService, type RunningService } from '../support/service.js';

const GUID = /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/;
// Response bodies are read loosely here, then checked field by field.
// eslint-disable-next-line @typescript-eslint/no-explicit-any
type J = any;

const isInt = (v: unknown) => typeof v === 'number' && Number.isInteger(v);
const strings = (v: unknown) => Array.isArray(v) && v.every((s) => typeof s === 'string');
const guids = (v: unknown) => Array.isArray(v) && v.every((s) => typeof s === 'string' && GUID.test(s));

/** What Projection.FromJson (Arxtic.Domain/Documents/Projection.cs) accepts; it throws on anything else. */
function expectDotNetProjection(p: unknown): void {
  const o = p as J;
  expect(o.v).toBe(1);
  expect(typeof o.stateHash).toBe('string');
  expect(isInt(o.wordCount)).toBe(true);
  for (const item of o.outline as J[]) {
    expect(typeof item.block).toBe('string');
    expect(isInt(item.level)).toBe(true);
    expect(typeof item.text).toBe('string');
  }
  for (const s of o.sections as J[]) {
    expect(s.sectionId).toMatch(GUID);
    expect(typeof s.block).toBe('string');
    expect(strings(s.blocks)).toBe(true);
  }
  for (const b of o.blocks as J[]) {
    for (const key of ['id', 'type', 'text', 'markdown', 'hash']) expect(typeof b[key], key).toBe('string');
    expect(b.sectionId === null || GUID.test(b.sectionId as string)).toBe(true);
    expect(guids(b.pendingSuggestionIds)).toBe(true);
  }
  for (const s of o.suggestions as J[]) {
    expect(s.id).toMatch(GUID);
    expect(strings(s.blocks)).toBe(true);
  }
  expect(guids(o.duplicateSectionIds)).toBe(true);
}

const expectVersionRef = (v: unknown) => {
  expect((v as J).id).toMatch(GUID);
  expect(isInt((v as J).number)).toBe(true);
};

describeWithDb("HttpCollabClient's contract, as the backend sends and reads it", () => {
  let db: TestDatabase;
  let svc: RunningService;
  const user = newUserId();

  beforeAll(async () => {
    db = await createTestDatabase();
    svc = await startService(db.connectionString, { Collab__SaveDebounceMs: '200', Collab__SaveMaxDebounceMs: '1000' });
  });
  afterAll(async () => {
    await svc.stop();
    await db.drop();
  });

  /** As HttpCollabClient.SendRawAsync sends it: bearer secret, camelCase JSON. */
  const send = (method: string, path: string, body?: string) =>
    fetch(svc.internalUrl + path, {
      method,
      redirect: 'manual',
      headers: { Authorization: `Bearer ${INTERNAL_SECRET}`, ...(body !== undefined ? { 'Content-Type': 'application/json; charset=utf-8' } : {}) },
      body,
    });
  const ok = async (res: Response, status = 200) => {
    const text = await res.text();
    expect(res.status, text).toBe(status);
    return text ? (JSON.parse(text) as J) : {};
  };

  it('CreateDocument: posts the content and reason, and reads the projection', async () => {
    const id = await insertDocument(db.pool);
    const body = await ok(await send('POST', '/internal/documents', `{"documentId":"${id}","content":{"markdown":"## Pricing"},"reason":"Created"}`), 201);
    expectDotNetProjection(body.projection);
    expect((body.projection as J).outline).toEqual([{ block: expect.any(String), level: 2, text: 'Pricing' }]);
  });

  it('CreateDocument: without content sends null, and an import sends JSON', async () => {
    const blank = await insertDocument(db.pool);
    expectDotNetProjection((await ok(await send('POST', '/internal/documents', `{"documentId":"${blank}","content":null,"reason":"Created"}`), 201)).projection);
    const imported = await insertDocument(db.pool);
    expectDotNetProjection(
      (await ok(await send('POST', '/internal/documents', `{"documentId":"${imported}","content":{"json":{"type":"doc"}},"reason":"Import"}`), 201)).projection,
    );
  });

  it('GetProjection: gets it', async () => {
    const { id } = await createDocument(svc, db, 'one word');
    const body = await ok(await send('GET', `/internal/documents/${id}/projection`));
    expectDotNetProjection(body.projection);
    expect((body.projection as J).wordCount).toBe(2);
  });

  it('Patch: sends edits with base hashes, and reads applied, conflicts and versions', async () => {
    const { id, projection } = await createDocument(svc, db, withSection());
    const [p2] = projection.sections[0]!.blocks;
    const hash = projection.blocks.find((b) => b.id === p2)!.hash;
    const suggestion = randomUUID();
    const body = await ok(
      await send(
        'POST',
        `/internal/documents/${id}/patch`,
        `{"sectionId":"${SECTION}","suggestionId":"${suggestion}","mode":"direct","edits":[{"op":"replace","block":"${p2}","markdown":"Starter costs $15 per month.","baseHash":"${hash}"},{"op":"delete","block":"p3","baseHash":"c3d4"},{"op":"insert_after","block":"${p2}","markdown":"- Team $40"}],"maxDeletionShare":0.4}`,
      ),
    );
    expect(body.applied).toEqual([0, 2]);
    expect(body.conflicts).toEqual([{ edit: 1, reason: 'missing-block' }]);
    // One list of blocks per edit (C3): the replaced block, none for the conflict, the inserted list.
    const editBlocks = body.editBlocks as string[][];
    expect(editBlocks).toHaveLength(3);
    expect(editBlocks[0]).toEqual([p2]);
    expect(editBlocks[1]).toEqual([]);
    expect(editBlocks[2]).toHaveLength(1);
    expectDotNetProjection(body.projection);
    expectVersionRef((body.versions as J).before);
    expectVersionRef((body.versions as J).after);
    expect(((body.versions as J).after as J).number).toBe(((body.versions as J).before as J).number as number + 1);
    // In suggest mode there is no versions pair (null or absent both read as null).
    const suggested = await ok(
      await send('POST', `/internal/documents/${id}/patch`, `{"sectionId":"${SECTION}","suggestionId":"${randomUUID()}","mode":"suggest","edits":[]}`),
    );
    expect(suggested.versions ?? null).toBeNull();
  });

  it('ResolveSuggestion: sends the action, blocks and user', async () => {
    const { id, projection } = await createDocument(svc, db, withSection());
    const [p2] = projection.sections[0]!.blocks;
    const hash = projection.blocks.find((b) => b.id === p2)!.hash;
    const suggestion = randomUUID();
    await ok(
      await send(
        'POST',
        `/internal/documents/${id}/patch`,
        `{"sectionId":"${SECTION}","suggestionId":"${suggestion}","mode":"suggest","edits":[{"op":"replace","block":"${p2}","markdown":"Starter $15","baseHash":"${hash}"}]}`,
      ),
    );
    const accepted = await ok(await send('POST', `/internal/documents/${id}/suggestions/${suggestion}/resolve`, `{"action":"accept","blocks":["${p2}"],"userId":"${user}"}`));
    expect(accepted.remainingBlocks).toEqual([]);
    expect(accepted.resolvedBlocks).toEqual([p2]);
    expectDotNetProjection(accepted.projection);
    expectVersionRef((accepted.versions as J).before);
    const rejected = await ok(await send('POST', `/internal/documents/${id}/suggestions/${suggestion}/resolve`, `{"action":"reject","blocks":["${p2}"],"userId":"${user}"}`));
    expect(strings(rejected.remainingBlocks)).toBe(true);
    expect(rejected.resolvedBlocks).toEqual([]);
    expect(rejected.versions ?? null).toBeNull();
  });

  it('AddLiveSection: sends only the placement given', async () => {
    const { id, projection } = await createDocument(svc, db, '# H\n\nOne\n\nTwo');
    const [h1, p1, p2] = projection.blocks.map((b) => b.id);
    const wrapped = await ok(await send('POST', `/internal/documents/${id}/live-sections`, `{"sectionId":"${randomUUID()}","wrapBlocks":["${p1}","${p2}"]}`));
    expectDotNetProjection(wrapped.projection);
    const inserted = await ok(await send('POST', `/internal/documents/${id}/live-sections`, `{"sectionId":"${randomUUID()}","afterBlock":"${h1}","markdown":"- item"}`));
    expectDotNetProjection(inserted.projection);
    expect((inserted.projection as J).sections).toHaveLength(2);
  });

  it('NameVersion and Restore', async () => {
    const { id } = await createDocument(svc, db, 'Before launch text');
    const named = await ok(await send('POST', `/internal/documents/${id}/versions`, `{"reason":"Named","name":"Before launch","userId":"${user}"}`), 201);
    expectVersionRef(named);
    const restored = await ok(await send('POST', `/internal/documents/${id}/restore`, `{"versionId":"${named.id}","userId":"${user}"}`));
    expectVersionRef(restored.version);
    expectDotNetProjection(restored.projection);
  });

  it('Export: returns the file with its type', async () => {
    const { id } = await createDocument(svc, db, '## Pricing');
    const md = await send('GET', `/internal/documents/${id}/export?format=md`);
    expect(md.status).toBe(200);
    expect(md.headers.get('content-type')).toMatch(/^text\/markdown/);
    expect(await md.text()).toBe('## Pricing\n');
    const html = await send('GET', `/internal/documents/${id}/export?format=html`);
    expect(html.headers.get('content-type')).toMatch(/^text\/html/);
    expect(await html.text()).toContain('<h2>Pricing</h2>');
  });

  it('Import: sends format and content, and returns the JSON', async () => {
    const body = await ok(await send('POST', '/internal/import', '{"format":"html","content":"<p>Hi</p>"}'));
    expect((body.json as J).type).toBe('doc');
  });

  it('Disconnect and Delete', async () => {
    const { id } = await createDocument(svc, db, 'x');
    expect((await send('POST', `/internal/documents/${id}/disconnect`, `{"userId":"${user}"}`)).status).toBe(204);
    expect((await send('POST', `/internal/documents/${id}/disconnect`, '{}')).status).toBe(204);
    expect((await send('DELETE', `/internal/documents/${id}`)).status).toBe(204);
  });

  it('DisconnectWorkspaceUser: sends the user', async () => {
    expect((await send('POST', '/internal/workspaces/5f0c1c9e-8f6a-4d8b-9c39-0a7e1c2b3d4e/disconnect', `{"userId":"${user}"}`)).status).toBe(204);
  });

  it('RemoveLiveSection: DELETE, then 404 when it is gone', async () => {
    const { id } = await createDocument(svc, db, withSection());
    const removed = await ok(await send('DELETE', `/internal/documents/${id}/live-sections/${SECTION}`));
    expectDotNetProjection(removed.projection);
    expect((await send('DELETE', `/internal/documents/${id}/live-sections/${SECTION}`)).status).toBe(404);
  });

  describe('errors', () => {
    const problem = async (res: Response, status: number, type: string) => {
      expect(res.status).toBe(status);
      expect(res.headers.get('content-type')).toMatch(/^application\/problem\+json/);
      const body = (await res.json()) as J;
      expect(body).toMatchObject({ type, status });
      expect(typeof body.detail).toBe('string');
    };

    it('not-found, invalid-request and conflict are problems the client maps to CollabRequestException', async () => {
      await problem(await send('GET', `/internal/documents/${randomUUID()}/projection`), 404, 'not-found');
      await problem(await send('POST', '/internal/import', '{"format":"rtf","content":"x"}'), 400, 'invalid-request');
      const { id } = await createDocument(svc, db, withSection());
      await problem(await send('POST', `/internal/documents/${id}/live-sections`, `{"sectionId":"${SECTION}"}`), 409, 'conflict');
      await problem(await send('POST', '/internal/import', `{"format":"md","content":"${'x'.repeat(2 * 1024 * 1024 + 1)}"}`), 413, 'invalid-request');
    });

    it('a wrong secret is 401, which the client reports as unavailable', async () => {
      const res = await fetch(`${svc.internalUrl}/internal/documents/${randomUUID()}/projection`, { headers: { Authorization: 'Bearer a-different-internal-secret-0123456789ab' } });
      await problem(res, 401, 'unauthorized');
    });

    it('never redirects', async () => {
      const res = await send('GET', '/internal/documents/');
      expect(res.status).toBe(404);
      expect(res.headers.get('location')).toBeNull();
    });
  });
});
