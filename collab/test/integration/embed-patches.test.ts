// No patch can add an embedded section (C42.1, C3): only a person in the editor inserts a `sectionEmbed`. A section run's
// patch, and an agent's or the assistant's in document scope, that writes the embed marker gets `invalid-markdown`
// for that edit, in both modes, against a real PostgreSQL; the stored projection lists no embed afterwards, and the
// marker isn't left behind as text either.
import { randomUUID } from 'node:crypto';
import { afterAll, beforeAll, expect, it } from 'vitest';
import type { Projection } from '@arxtic/doc-core';
import { createDocument, MAX_DELETION_SHARE, projectionOf, SECTION, sectionBlock, withSection } from '../support/documents.js';
import { createTestDatabase, describeWithDb, type TestDatabase } from '../support/postgres.js';
import { startService, type RunningService } from '../support/service.js';

const EMBEDDED = '6f1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d';

describeWithDb('patches never add an embedded section (C42.1)', () => {
  let db: TestDatabase;
  let svc: RunningService;

  beforeAll(async () => {
    db = await createTestDatabase();
    svc = await startService(db.connectionString, { Collab__SaveDebounceMs: '200', Collab__SaveMaxDebounceMs: '1000' });
  });
  afterAll(async () => {
    await svc.stop();
    await db.drop();
  });

  const patch = async (id: string, body: Record<string, unknown>) => {
    const res = await svc.internal('POST', `/internal/documents/${id}/patch`, body);
    expect(res.status, await res.clone().text()).toBe(200);
    return (await res.json()) as { applied: number[]; conflicts: { edit: number; reason: string }[]; projection: Projection };
  };

  it.each([
    ['a section run, as a suggestion', 'section', 'suggest'],
    ['a section run, applied directly', 'section', 'direct'],
    ['an agent or the assistant in document scope, as a suggestion', 'document', 'suggest'],
    ['an agent or the assistant in document scope, applied directly', 'document', 'direct'],
  ] as const)('%s: the marker is invalid-markdown, and nothing else of the patch is lost', async (_name, scope, mode) => {
    const { id, projection } = await createDocument(svc, db, `${withSection('Starter costs $12.')}\nOutside.\n`);
    const inSection = sectionBlock(projection);
    const outside = projection.blocks.find((b) => b.text === 'Outside.')!;
    const anchor = scope === 'section' ? inSection.block : outside.id;
    const marker = `<!-- arxtic:embed ${EMBEDDED} -->`;

    const result = await patch(id, {
      sectionId: scope === 'section' ? SECTION : null,
      suggestionId: randomUUID(),
      mode,
      ...(mode === 'direct' ? { maxDeletionShare: MAX_DELETION_SHARE } : {}),
      edits: [
        { op: 'insert_after', block: anchor, markdown: marker },
        { op: 'insert_after', block: anchor, markdown: `Before it.\n\n${marker}` },
        { op: 'insert_after', block: anchor, markdown: 'Plain words.' },
      ],
    });

    expect(result.conflicts).toEqual([
      { edit: 0, reason: 'invalid-markdown' },
      { edit: 1, reason: 'invalid-markdown' },
    ]);
    expect(result.applied).toEqual([2]);
    expect(result.projection.embeds).toEqual([]);
    const stored = await projectionOf(svc, id);
    expect(stored.embeds).toEqual([]);
    expect(stored.blocks.some((b) => b.type === 'sectionEmbed')).toBe(false);
    expect(JSON.stringify(stored)).not.toContain('arxtic:embed');
  });
});
