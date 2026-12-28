// Patch changes (C25.1, C25.3) against a real PostgreSQL: supersede by explicit IDs, document scope
// (sectionId: null), and the deletion count a direct patch answers.
import { randomUUID } from 'node:crypto';
import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import * as Y from 'yjs';
import { listSuggestions, sectionDeletion, type Projection } from '@arxtic/doc-core';
import { collabToken, connect, eventually, type Client } from '../support/clients.js';
import { createDocument, MAX_DELETION_SHARE, projectionOf, SECTION } from '../support/documents.js';
import { createTestDatabase, describeWithDb, newUserId, type TestDatabase } from '../support/postgres.js';
import { startService, type RunningService } from '../support/service.js';

interface PatchResponse {
  applied: number[];
  conflicts: { edit: number; reason: string }[];
  superseded: string[];
  deletion?: { removedWords: number; totalWords: number };
  projection: Projection;
}

/** Two paragraphs in the live section, one paragraph outside it. */
const markdown = `Outside the section, eight words long here.\n\n<!-- live:${SECTION} -->\n\nFirst paragraph in the section.\n\nSecond paragraph in the section.\n\n<!-- /live -->\n`;

describeWithDb('patches (C25)', () => {
  let db: TestDatabase;
  let svc: RunningService;
  const clients: Client[] = [];

  beforeAll(async () => {
    db = await createTestDatabase();
    svc = await startService(db.connectionString, { Collab__SaveDebounceMs: '200', Collab__SaveMaxDebounceMs: '1000' });
  });
  afterAll(async () => {
    for (const c of clients) c.close();
    await svc.stop();
    await db.drop();
  });

  const patch = async (id: string, body: Record<string, unknown>, status = 200) => {
    const res = await svc.internal('POST', `/internal/documents/${id}/patch`, body);
    const text = await res.text();
    expect(res.status, text).toBe(status);
    return JSON.parse(text) as PatchResponse;
  };
  const blocksOf = (p: Projection) => {
    const section = p.sections.find((s) => s.sectionId === SECTION)!.blocks;
    const outside = p.blocks.find((b) => b.sectionId === null)!;
    const hash = (id: string) => p.blocks.find((b) => b.id === id)!.hash;
    return { first: { block: section[0]!, baseHash: hash(section[0]!) }, second: { block: section[1]!, baseHash: hash(section[1]!) }, outside: { block: outside.id, baseHash: outside.hash } };
  };

  describe('supersedeIds (C25.1)', () => {
    it("rejects exactly the listed suggestions, and leaves a person's suggestion in the section alone", async () => {
      const { id, projection } = await createDocument(svc, db, markdown);
      const { first, second } = blocksOf(projection);
      const older = randomUUID();
      await patch(id, { sectionId: SECTION, suggestionId: older, mode: 'suggest', edits: [{ op: 'replace', ...first, markdown: 'First paragraph, older run.' }] });
      // A person's suggestion in the section's second paragraph, registered and written by their editor.
      const ada = newUserId();
      const person = randomUUID();
      expect((await svc.internal('POST', `/internal/documents/${id}/suggestions/register`, { suggestionId: person, userId: ada })).status).toBe(204);
      const editor = await connect(svc.wsUrl, id, () => collabToken({ doc: id, sub: ada }));
      clients.push(editor);
      editor.ydoc.transact(() => {
        const section = editor.ydoc.getXmlFragment('default').toArray().find((c) => c instanceof Y.XmlElement && c.nodeName === 'liveSection') as Y.XmlElement;
        const p = section.toArray()[1] as Y.XmlElement;
        const t = p.toArray().find((c) => c instanceof Y.XmlText) as Y.XmlText;
        t.insert(t.length, ' Ada adds this.', { suggestionInsert: { suggestionId: person } });
      });
      await eventually(async () => {
        const res = await svc.internal('GET', `/internal/documents/${id}/projection`);
        expect(((await res.json()) as { projection: Projection }).projection.suggestions.map((s) => s.id).sort()).toEqual([older, person].sort());
      });

      const newer = randomUUID();
      const r = await patch(id, {
        sectionId: SECTION,
        suggestionId: newer,
        mode: 'suggest',
        supersedeIds: [older, randomUUID()],
        edits: [{ op: 'replace', ...first, markdown: 'First paragraph, newer run.' }],
      });
      expect(r.superseded).toEqual([older]);
      expect(r.applied).toEqual([0]);
      expect(r.projection.suggestions.map((s) => s.id).sort()).toEqual([newer, person].sort());
      // A patch on the person's block is still a conflict (C3); supersedeIds names Section suggestions only.
      const blocked = await patch(id, { sectionId: SECTION, suggestionId: randomUUID(), mode: 'suggest', supersedeIds: [newer], edits: [{ op: 'replace', ...second, markdown: 'Second, replaced.' }] });
      expect(blocked.conflicts).toEqual([{ edit: 0, reason: 'pending-suggestion' }]);
      // Nothing was written, so nothing is replaced: the section's own suggestion stays for review.
      expect(blocked.superseded).toEqual([]);
      expect(listSuggestions(editor.node()).map((s) => s.id).sort()).toEqual([newer, person].sort());
    });

    it('patches and removes the section of the document, not one that is itself a pending insertion', async () => {
      const { id, projection } = await createDocument(svc, db, markdown);
      const { first, second } = blocksOf(projection);
      const older = randomUUID();
      await patch(id, { sectionId: SECTION, suggestionId: older, mode: 'suggest', edits: [{ op: 'replace', ...first, markdown: 'First paragraph, older run.' }] });
      const ada = newUserId();
      const person = randomUUID();
      expect((await svc.internal('POST', `/internal/documents/${id}/suggestions/register`, { suggestionId: person, userId: ada })).status).toBe(204);
      const editor = await connect(svc.wsUrl, id, () => collabToken({ doc: id, sub: ada }));
      clients.push(editor);
      const fragment = editor.ydoc.getXmlFragment('default');
      editor.ydoc.transact(() => {
        const copy = new Y.XmlElement('liveSection');
        copy.setAttribute('sectionId', SECTION);
        copy.setAttribute('suggestion', { id: person, op: 'insert' } as unknown as string);
        const p = new Y.XmlElement('paragraph');
        p.insert(0, [new Y.XmlText('Another section.')]);
        copy.insert(0, [p]);
        fragment.insert(0, [copy]);
      });
      await eventually(async () => {
        const res = await svc.internal('GET', `/internal/documents/${id}/projection`);
        expect(((await res.json()) as { projection: Projection }).projection.suggestions.map((s) => s.id).sort()).toEqual([older, person].sort());
      });

      const r = await patch(id, { sectionId: SECTION, suggestionId: randomUUID(), mode: 'direct', maxDeletionShare: MAX_DELETION_SHARE, supersedeIds: [older], edits: [{ op: 'insert_after', block: second.block, markdown: 'Third paragraph in the section.' }] });
      expect(r).toMatchObject({ applied: [0], conflicts: [], superseded: [older] });
      expect(r.projection.sections).toHaveLength(1);
      expect(r.projection.blocks.filter((b) => b.sectionId === SECTION).map((b) => b.text)).toEqual(['First paragraph in the section.', 'Second paragraph in the section.', 'Third paragraph in the section.']);

      expect((await svc.internal('DELETE', `/internal/documents/${id}/live-sections/${SECTION}`)).status).toBe(200);
      await eventually(() => expect(editor.node().children.map((n) => n.type.name)).toEqual(['liveSection', 'paragraph', 'paragraph', 'paragraph', 'paragraph']));
      expect((await svc.internal('DELETE', `/internal/documents/${id}/live-sections/${SECTION}`)).status).toBe(404);
    });

    it('refuses the older supersede: true (400, nothing applied), both at once, or a malformed list', async () => {
      const { id, projection } = await createDocument(svc, db, markdown);
      const { first } = blocksOf(projection);
      const older = randomUUID();
      await patch(id, { sectionId: SECTION, suggestionId: older, mode: 'suggest', edits: [{ op: 'replace', ...first, markdown: 'Older.' }] });
      for (const supersede of [true, false]) {
        const refused = await svc.internal('POST', `/internal/documents/${id}/patch`, {
          sectionId: SECTION, suggestionId: randomUUID(), mode: 'suggest', supersede, edits: [{ op: 'replace', ...first, markdown: 'Newer.' }],
        });
        expect(refused.status).toBe(400);
        expect(((await refused.json()) as { detail: string }).detail).toContain('supersedeIds');
      }
      expect((await projectionOf(svc, id)).suggestions.map((s) => s.id)).toEqual([older]);
      for (const body of [
        { supersede: true, supersedeIds: [randomUUID()] },
        { supersedeIds: ['nope'] },
        { supersedeIds: 'nope' },
        { sectionId: null, supersedeIds: [randomUUID()] },
      ]) {
        await patch(id, { sectionId: SECTION, suggestionId: randomUUID(), mode: 'suggest', edits: [{ op: 'insert_after', block: first.block, markdown: 'x' }], ...body }, 400);
      }
    });
  });

  describe('document scope (sectionId: null, C3)', () => {
    it('changes the blocks outside live sections; a block inside one is outside-section, and the section node is section-node', async () => {
      const { id, projection } = await createDocument(svc, db, markdown);
      const { first, outside } = blocksOf(projection);
      const sectionNode = projection.sections[0]!.block;
      const suggestionId = randomUUID();
      const r = await patch(id, {
        sectionId: null,
        suggestionId,
        mode: 'suggest',
        edits: [
          { op: 'replace', ...outside, markdown: 'Outside the section, rewritten by an agent.' },
          { op: 'replace', ...first, markdown: 'Not the agent’s to change.' },
          { op: 'delete', block: sectionNode, baseHash: 'whatever' },
        ],
      });
      expect(r.applied).toEqual([0]);
      expect(r.conflicts).toEqual([
        { edit: 1, reason: 'outside-section' },
        { edit: 2, reason: 'section-node' },
      ]);
      expect(r.projection.suggestions.map((s) => s.id)).toEqual([suggestionId]);
      expect(r.deletion).toBeUndefined();
    });

    it('answers deletion in direct mode, as sectionDeletion counts it, in a section or the document', async () => {
      const { id, projection } = await createDocument(svc, db, markdown);
      const { first, outside } = blocksOf(projection);
      const watcher = await connect(svc.wsUrl, id, () => collabToken({ doc: id, acc: 'comment' }));
      clients.push(watcher);
      for (const [sectionId, edit] of [
        [SECTION, { op: 'replace', ...first, markdown: 'First paragraph.' }],
        [null, { op: 'replace', ...outside, markdown: 'Outside the section, eight words.' }],
      ] as const) {
        const before = watcher.node();
        const r = await patch(id, { sectionId, suggestionId: randomUUID(), mode: 'direct', maxDeletionShare: MAX_DELETION_SHARE, edits: [edit] });
        expect(r.applied).toEqual([0]);
        await eventually(() => expect(watcher.node().eq(before)).toBe(false));
        const { removed, total } = sectionDeletion(before, watcher.node(), sectionId);
        expect(removed).toBeGreaterThan(0);
        expect(r.deletion).toEqual({ removedWords: removed, totalWords: total });
      }
      // Past maxDeletionShare in document scope too: 409 large-deletion, nothing applied.
      const p = (await (await svc.internal('GET', `/internal/documents/${id}/projection`)).json()) as { projection: Projection };
      const out = blocksOf(p.projection).outside;
      const res = await svc.internal('POST', `/internal/documents/${id}/patch`, { sectionId: null, suggestionId: randomUUID(), mode: 'direct', maxDeletionShare: MAX_DELETION_SHARE, edits: [{ op: 'delete', ...out }] });
      expect(res.status).toBe(409);
      expect(((await res.json()) as { reason: string }).reason).toBe('large-deletion');
    });
  });
});
