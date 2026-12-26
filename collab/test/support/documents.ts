import { expect } from 'vitest';
import type { Projection } from '@arxtic/doc-core';
import { insertDocument, type TestDatabase } from './postgres.js';
import type { RunningService } from './service.js';

/** A document as the API creates one: the row first, then its content through POST /internal/documents. */
export async function createDocument(
  svc: RunningService,
  db: TestDatabase,
  markdown: string,
  opts: { title?: string } = {},
): Promise<{ id: string; projection: Projection }> {
  const id = await insertDocument(db.pool, opts);
  const res = await svc.internal('POST', '/internal/documents', { documentId: id, content: { markdown }, reason: 'Created' });
  expect(res.status).toBe(201);
  const body = (await res.json()) as { projection: Projection };
  return { id, projection: body.projection };
}

export async function projectionOf(svc: RunningService, id: string): Promise<Projection> {
  const res = await svc.internal('GET', `/internal/documents/${id}/projection`);
  expect(res.status).toBe(200);
  return ((await res.json()) as { projection: Projection }).projection;
}

export const SECTION = '7c9e6679-7425-40de-944b-e07fc1f90ae7';

/** What the API sends with a direct patch (LiveSections:AutoDeleteThreshold's default; C7). */
export const MAX_DELETION_SHARE = 0.4;

/** The blocks that hold a pending suggestion, for a resolve (which always names its blocks; C7). */
export async function suggestionBlocks(svc: RunningService, id: string, suggestionId: string): Promise<string[]> {
  return (await projectionOf(svc, id)).suggestions.find((s) => s.id === suggestionId)!.blocks;
}

/** A document with a heading, a paragraph, and a live section holding one paragraph. */
export const withSection = (text = 'Starter costs $12 per month.') =>
  `## Pricing\n\nIntro outside the section.\n\n<!-- live:${SECTION} -->\n\n${text}\n\n<!-- /live -->\n`;

/** The section's first block and its hash, for a patch. */
export function sectionBlock(projection: Projection): { block: string; baseHash: string } {
  const id = projection.sections.find((s) => s.sectionId === SECTION)!.blocks[0]!;
  return { block: id, baseHash: projection.blocks.find((b) => b.id === id)!.hash };
}
