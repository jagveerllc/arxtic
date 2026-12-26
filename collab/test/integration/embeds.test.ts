// Section renders (C42.2) and exports with embeds (C42.3) against a real PostgreSQL, and what a host document's readers
// receive (C42.1). Document A gets an AI suggestion through /patch, a person's suggestion written by their editor and
// a comment through /comments, all inside its section, each holding a canary or an ID. Every answer is parsed (JSON
// into schema nodes, Markdown with doc-core, HTML and DOCX through collab's own import) and walked for the leak
// checklist: never a canary, a suggestion or comment mark, a `suggestion` attribute, or a suggestion's or thread's ID.
import { randomUUID } from 'node:crypto';
import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import * as Y from 'yjs';
import type { JSONContent } from '@tiptap/core';
import type { Node as PMNode } from '@tiptap/pm/model';
import { EMBED_UNAVAILABLE_TEXT, getArxticSchema, markdownToDoc, readerView, sectionRender, sha256Hex, type Projection } from '@arxtic/doc-core';
import { collabToken, connect, eventually, type Client } from '../support/clients.js';
import { createDocument, MAX_DELETION_SHARE, projectionOf, SECTION, sectionBlock, suggestionBlocks, withSection } from '../support/documents.js';
import { createTestDatabase, describeWithDb, newUserId, type TestDatabase } from '../support/postgres.js';
import { startService, type RunningService } from '../support/service.js';

const schema = getArxticSchema();
const CANARY = 'zebracanary';
const PERSON_CANARY = 'okapicanary';
const MARKS = ['suggestionInsert', 'suggestionDelete', 'comment'];
const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));

/** What of the leak checklist parsed content holds, walked node by node. */
function leaks(content: JSONContent[] | JSONContent, ids: string[]): string[] {
  const out: string[] = [];
  const visit = (n: JSONContent) => {
    if (n.attrs?.['suggestion'] != null) out.push(`${n.type} suggestion attribute`);
    for (const m of n.marks ?? []) if (MARKS.includes(m.type)) out.push(`${m.type} mark`);
    for (const v of [...Object.values(n.attrs ?? {}), ...(n.marks ?? []).flatMap((m) => Object.values(m.attrs ?? {}))]) {
      if (ids.includes(String(v))) out.push(`ID ${String(v)}`);
    }
    if (n.type === 'text') for (const c of [CANARY, PERSON_CANARY]) if (n.text?.includes(c)) out.push(c);
    n.content?.forEach(visit);
  };
  (Array.isArray(content) ? content : [content]).forEach(visit);
  return out;
}

const textOf = (n: JSONContent): string => (n.type === 'text' ? (n.text ?? '') : (n.content ?? []).map(textOf).join(' '));

/** Render JSON as schema nodes: each must fit. */
const asNodes = (content: JSONContent[]): PMNode[] =>
  content.map((json) => {
    const node = schema.nodeFromJSON(json);
    node.check();
    return node;
  });

/** The live section's first paragraph's text in a Y.Doc, for a person typing there. */
function sectionText(ydoc: Y.Doc): Y.XmlText {
  const section = ydoc.getXmlFragment('default').toArray().find((c) => c instanceof Y.XmlElement && c.nodeName === 'liveSection') as Y.XmlElement;
  const p = section.toArray().find((c) => c instanceof Y.XmlElement && c.nodeName === 'paragraph') as Y.XmlElement;
  return p.toArray().find((c) => c instanceof Y.XmlText) as Y.XmlText;
}

describeWithDb('section renders and exports with embeds (C42)', () => {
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

  const editor = async (id: string, sub = newUserId()) => {
    const c = await connect(svc.wsUrl, id, () => collabToken({ doc: id, sub, acc: 'edit' }));
    clients.push(c);
    return c;
  };
  const reader = async (id: string) => {
    const c = await connect(svc.wsUrl, id, () => collabToken({ doc: id, acc: 'view' }), { name: `view:${id}` });
    clients.push(c);
    return c;
  };
  const render = async (id: string, query: string) => {
    const res = await svc.internal('GET', `/internal/documents/${id}/render?${query}`);
    const text = await res.text();
    return { status: res.status, body: JSON.parse(text) as { render: { content: JSONContent[]; renderHash: string; stateHash: string }; type?: string } };
  };
  const ok = async (id: string, query: string) => {
    const r = await render(id, query);
    expect(r.status, JSON.stringify(r.body)).toBe(200);
    return r.body.render;
  };
  const patch = async (id: string, body: Record<string, unknown>) => {
    const res = await svc.internal('POST', `/internal/documents/${id}/patch`, body);
    expect(res.status, await res.clone().text()).toBe(200);
    return (await res.json()) as { applied: number[]; projection: Projection };
  };
  const cachedFor = (id: string, section: string | null) =>
    svc.logs.filter((l) => l['message'] === 'rendered a view' && l['documentId'] === id && (l['sectionId'] ?? null) === section).map((l) => l['cached']);

  /** Document A: its section holds an AI suggestion, a person's suggestion and a comment; returns their IDs. */
  async function documentA(): Promise<{ id: string; ids: string[]; full: Client }> {
    const { id, projection } = await createDocument(svc, db, `${withSection('Starter costs twelve dollars a month.')}\nAfter the section.\n`);
    const ai = randomUUID();
    expect((await patch(id, { sectionId: SECTION, suggestionId: ai, mode: 'suggest', edits: [{ op: 'replace', ...sectionBlock(projection), markdown: `Starter costs ${CANARY} dollars a month.` }] })).applied).toEqual([0]);
    const ada = newUserId();
    const full = await editor(id, ada);
    const person = randomUUID();
    expect((await svc.internal('POST', `/internal/documents/${id}/suggestions/register`, { suggestionId: person, userId: ada })).status).toBe(204);
    full.ydoc.transact(() => {
      const t = sectionText(full.ydoc);
      t.insert(t.length, ` ${PERSON_CANARY}`, { suggestionInsert: { suggestionId: person } });
    });
    await eventually(async () => expect(JSON.stringify((await projectionOf(svc, id)).suggestions)).toContain(person));
    const block = sectionBlock(await projectionOf(svc, id)).block;
    const thread = randomUUID();
    const anchored = await svc.internal('POST', `/internal/documents/${id}/comments`, { action: 'add', threadId: thread, start: { block, offset: 0 }, end: { block, offset: 7 }, quote: 'Starter' });
    expect(anchored.status, await anchored.clone().text()).toBe(200);
    return { id, ids: [ai, person, thread], full };
  }

  describe('the section render (C42.2)', () => {
    it('holds the section\'s accepted children and none of the leak checklist, in both views, as doc-core cuts them', async () => {
      const a = await documentA();
      // The checks find them where they are: in the full document.
      expect(leaks(a.full.node().toJSON() as JSONContent, a.ids).length).toBeGreaterThan(4);
      for (const view of ['reader', 'public'] as const) {
        const r = await ok(a.id, `view=${view}&section=${SECTION}`);
        expect(leaks(r.content, a.ids), view).toEqual([]);
        const nodes = asNodes(r.content);
        expect(nodes.map((n) => n.textContent)).toEqual(['Starter costs twelve dollars a month.']);
        expect(JSON.stringify(r.content)).not.toContain('After the section');
        expect(r.renderHash).toBe(sha256Hex(canonical(r.content)));
        await eventually(async () => expect((await ok(a.id, `view=${view}&section=${SECTION}`)).content).toEqual(sectionRender(a.full.node(), SECTION, view)!.content));
      }
    });

    it('answers a second request from memory; an edit outside the section and a pending suggestion keep the hash, an accept changes it', async () => {
      const { id, projection } = await createDocument(svc, db, `${withSection('Starter costs $12.')}\nOutside.\n`);
      const first = await ok(id, `view=reader&section=${SECTION}`);
      expect(await ok(id, `view=reader&section=${SECTION}`)).toEqual(first);
      await eventually(() => expect(cachedFor(id, SECTION)).toEqual([false, true]));

      // Outside the section, in document scope.
      const outside = projection.blocks.find((b) => b.text === 'Outside.')!;
      await patch(id, { sectionId: null, suggestionId: randomUUID(), mode: 'direct', maxDeletionShare: MAX_DELETION_SHARE, edits: [{ op: 'insert_after', block: outside.id, markdown: 'More outside.' }] });
      expect((await ok(id, `view=reader&section=${SECTION}`)).renderHash).toBe(first.renderHash);
      expect((await ok(id, `view=reader&section=${SECTION}`)).stateHash).not.toBe(first.stateHash);
      // A pending suggestion inside it.
      const pending = randomUUID();
      await patch(id, { sectionId: SECTION, suggestionId: pending, mode: 'suggest', edits: [{ op: 'replace', ...sectionBlock(projection), markdown: 'Starter costs $99.' }] });
      expect((await ok(id, `view=public&section=${SECTION}`)).content).toEqual((await ok(id, `view=public&section=${SECTION}`)).content);
      expect((await ok(id, `view=reader&section=${SECTION}`)).renderHash).toBe(first.renderHash);
      // Accepted: what a reader sees changed.
      const res = await svc.internal('POST', `/internal/documents/${id}/suggestions/${pending}/resolve`, { action: 'accept', blocks: await suggestionBlocks(svc, id, pending), userId: newUserId() });
      expect(res.status).toBe(200);
      const accepted = await ok(id, `view=reader&section=${SECTION}`);
      expect(accepted.renderHash).not.toBe(first.renderHash);
      expect(textOf({ type: 'doc', content: accepted.content })).toContain('$99');
    });

    it('renders the same from the stored state as from the live document', async () => {
      const { id } = await createDocument(svc, db, withSection('Stored or live.'));
      const stored = await ok(id, `view=reader&section=${SECTION}`);
      const full = await editor(id);
      expect(await ok(id, `view=reader&section=${SECTION}`)).toEqual(stored);
      expect(full.result.authenticated).toBe('read-write');
    });

    it('answers 404 section-not-found for an unknown section and a detached one; 400 for a bad view or section', async () => {
      const { id } = await createDocument(svc, db, withSection());
      const unknown = await render(id, `view=reader&section=${randomUUID()}`);
      expect(unknown.status).toBe(404);
      expect(unknown.body.type).toBe('section-not-found');
      expect((await svc.internal('DELETE', `/internal/documents/${id}/live-sections/${SECTION}`)).status).toBe(200);
      const detached = await render(id, `view=public&section=${SECTION}`);
      expect([detached.status, detached.body.type]).toEqual([404, 'section-not-found']);
      for (const query of ['', 'view=full', `section=${SECTION}`, 'view=reader&section=not-a-uuid']) expect((await render(id, query)).status, query).toBe(400);
      expect((await render(randomUUID(), `view=reader&section=${SECTION}`)).status).toBe(404);
      // An upper-case section ID is the same section.
      const other = await createDocument(svc, db, withSection());
      expect((await render(other.id, `view=reader&section=${SECTION.toUpperCase()}`)).status).toBe(200);
    });

    it('still renders a document in the trash (the API answers source-in-trash without asking), and 404s a deleted one', async () => {
      const a = await documentA();
      await db.pool.query('UPDATE documents SET deleted_at = now() WHERE id = $1', [a.id]);
      const trashed = await ok(a.id, `view=reader&section=${SECTION}`);
      expect(leaks(trashed.content, a.ids)).toEqual([]);
      // Deleted: the API unloads it, then deletes the rows.
      expect((await svc.internal('DELETE', `/internal/documents/${a.id}`)).status).toBe(204);
      await db.pool.query('DELETE FROM documents WHERE id = $1', [a.id]);
      const gone = await render(a.id, `view=reader&section=${SECTION}`);
      expect([gone.status, gone.body.type]).toEqual([404, 'not-found']);
    });

    it('renders the whole document as the reader view with view=reader', async () => {
      const a = await documentA();
      const r = (await ok(a.id, 'view=reader')) as unknown as { content: JSONContent; renderHash: string };
      expect(leaks(r.content, a.ids)).toEqual([]);
      await eventually(async () => {
        const again = (await ok(a.id, 'view=reader')) as unknown as { content: JSONContent; renderHash: string };
        expect(again.content).toEqual(readerView(a.full.node()).toJSON());
        expect(again.renderHash).toBe(sha256Hex(canonical(again.content)));
      });
    });
  });

  describe('exports with embeds (C42.3)', () => {
    const B = (a: string, b: string) => `# B\n\n<!-- arxtic:embed ${a} -->\n\nMiddle.\n\n<!-- arxtic:embed ${b} -->\n`;
    const post = (id: string, body: unknown) => svc.internal('POST', `/internal/documents/${id}/export`, body);
    const importJson = async (format: 'md' | 'html' | 'docx', content: string) => {
      const res = await svc.internal('POST', '/internal/import', { format, content });
      expect(res.status, await res.clone().text()).toBe(200);
      return ((await res.json()) as { json: JSONContent }).json;
    };

    it('substitutes the section\'s render in md, html and docx, the placeholder for the rest; a GET gives the placeholder', async () => {
      const a = await documentA();
      const section = await ok(a.id, `view=reader&section=${SECTION}`);
      const missing = randomUUID();
      const { id } = await createDocument(svc, db, B(SECTION, missing), { title: 'B' });
      const embeds = { [SECTION]: { content: section.content }, [missing]: { unavailable: true } };

      const md = await post(id, { format: 'md', embeds });
      expect(md.status).toBe(200);
      expect(md.headers.get('content-type')).toBe('text/markdown; charset=utf-8');
      const mdText = await md.text();
      expect(mdText).not.toContain('arxtic:embed');
      const fromMd = markdownToDoc(mdText);
      expect(leaks(fromMd, a.ids)).toEqual([]);
      expect((fromMd.content ?? []).map(textOf)).toEqual(['B', 'Starter costs twelve dollars a month.', 'Middle.', EMBED_UNAVAILABLE_TEXT]);

      const html = await post(id, { format: 'html', fileUrl: '/files/{id}', embeds });
      expect(html.status).toBe(200);
      const fromHtml = await importJson('html', await html.text());
      expect(leaks(fromHtml, a.ids)).toEqual([]);
      expect(textOf(fromHtml)).toContain('Starter costs twelve dollars a month.');

      const docx = await post(id, { format: 'docx', images: {}, embeds });
      expect(docx.status).toBe(200);
      const fromDocx = await importJson('docx', Buffer.from(await docx.arrayBuffer()).toString('base64'));
      expect(leaks(fromDocx, a.ids)).toEqual([]);
      expect((fromDocx.content ?? []).map(textOf)).toEqual(['B', 'Starter costs twelve dollars a month.', 'Middle.', EMBED_UNAVAILABLE_TEXT]);

      // No embeds given (a GET, or a POST without them): both are the placeholder.
      for (const res of [await svc.internal('GET', `/internal/documents/${id}/export?format=md`), await post(id, { format: 'md' })]) {
        const back = markdownToDoc(await res.text());
        expect((back.content ?? []).filter((c) => textOf(c) === EMBED_UNAVAILABLE_TEXT)).toHaveLength(2);
      }
    });

    it('refuses a malformed embeds map (400), too many embeds (413), and content holding a section or an embed (422)', async () => {
      const { id } = await createDocument(svc, db, B(SECTION, randomUUID()));
      const p = [{ type: 'paragraph', content: [{ type: 'text', text: 'x' }] }];
      for (const embeds of [[], 'x', { 'not-a-uuid': { content: p } }, { [SECTION]: {} }, { [SECTION]: { content: p, unavailable: true } }, { [SECTION]: { unavailable: false } }, { [SECTION]: { unavailable: true, content: 'x' } }, { [SECTION]: { content: 'x' } }, { [SECTION]: null }, { [SECTION]: { content: p }, [SECTION.toUpperCase()]: { content: p } }]) {
        expect((await post(id, { format: 'md', embeds })).status, JSON.stringify(embeds)).toBe(400);
      }
      expect((await post(id, { format: 'pdf' })).status).toBe(400);
      expect((await post(id, { format: 'html', fileUrl: 'javascript:{id}' })).status).toBe(400);
      expect((await post(id, { format: 'docx', images: [] })).status).toBe(400);
      // What another format reads is ignored, and so are an entry's other fields (a render's renderHash, a reason).
      expect((await post(id, { format: 'md', images: { f1: { contentType: 'image/png', data: '' } }, fileUrl: 'javascript:{id}' })).status).toBe(200);
      expect((await post(id, { format: 'docx', fileUrl: 'javascript:{id}' })).status).toBe(200);
      const lenient = await post(id, { format: 'md', embeds: { [SECTION]: { content: p, renderHash: 'abc', title: 'A' }, [randomUUID()]: { unavailable: true, reason: 'not-available' } } });
      expect(lenient.status).toBe(200);
      expect(await lenient.text()).toContain('x');
      const many = Object.fromEntries(Array.from({ length: 1001 }, () => [randomUUID(), { unavailable: true }]));
      expect((await post(id, { format: 'md', embeds: many })).status).toBe(413);
      for (const content of [[{ type: 'sectionEmbed', attrs: { sectionId: randomUUID() } }], [{ type: 'liveSection', attrs: { sectionId: randomUUID() }, content: p }], [{ type: 'callout', content: [{ type: 'sectionEmbed', attrs: { sectionId: SECTION } }] }]]) {
        for (const format of ['md', 'docx']) {
          const res = await post(id, { format, embeds: { [SECTION]: { content } } });
          expect(res.status, `${format} ${JSON.stringify(content)}`).toBe(422);
        }
      }
      expect((await post(randomUUID(), { format: 'md', embeds: {} })).status).toBe(404);
    });
  });

  describe('the host document (C42.1)', () => {
    it('gives readers only the embed\'s IDs: no pending embed, nothing an editor forged onto one', async () => {
      const embedded = randomUUID();
      const { id } = await createDocument(svc, db, `Intro.\n\n<!-- arxtic:embed ${embedded} -->\n\nOutro.\n`);
      const ada = newUserId();
      const full = await editor(id, ada);
      const person = randomUUID();
      expect((await svc.internal('POST', `/internal/documents/${id}/suggestions/register`, { suggestionId: person, userId: ada })).status).toBe(204);
      const pendingSection = randomUUID();
      full.ydoc.transact(() => {
        const fragment = full.ydoc.getXmlFragment('default');
        const node = fragment.toArray().find((c) => c instanceof Y.XmlElement && c.nodeName === 'sectionEmbed') as Y.XmlElement;
        node.setAttribute('content', CANARY);
        node.insert(0, [new Y.XmlText(PERSON_CANARY)]);
        // A person suggesting an embed: pending until accepted.
        const suggested = new Y.XmlElement('sectionEmbed');
        suggested.setAttribute('id', randomUUID());
        suggested.setAttribute('sectionId', pendingSection);
        suggested.setAttribute('suggestion', { id: person, op: 'insert' } as unknown as string);
        fragment.insert(fragment.length, [suggested]);
      });
      await eventually(async () => expect((await projectionOf(svc, id)).suggestions.map((s) => s.id)).toContain(person));
      const view = await reader(id);
      await sleep(500);
      await eventually(() => expect(view.node().toJSON()).toEqual(readerView(full.node()).toJSON()), 10_000);
      const embeds: Record<string, unknown>[] = [];
      view.node().forEach((n) => (n.type.name === 'sectionEmbed' ? embeds.push(n.attrs) : undefined));
      expect(embeds).toEqual([{ id: expect.any(String) as string, sectionId: embedded, suggestion: null }]);
      const binary = Buffer.from(Y.encodeStateAsUpdate(view.ydoc));
      const decoded = view.ydoc.getXmlFragment('default').toString();
      for (const s of [CANARY, PERSON_CANARY, pendingSection, person, 'suggestion']) {
        expect(binary.includes(Buffer.from(s, 'utf8')) || decoded.includes(s), s).toBe(false);
      }
      const projection = await projectionOf(svc, id);
      expect(projection.embeds).toEqual([{ block: expect.any(String) as string, sectionId: embedded }]);
    });

    it('refuses to wrap an embed into a live section (409)', async () => {
      const { id, projection } = await createDocument(svc, db, `Intro.\n\n<!-- arxtic:embed ${randomUUID()} -->\n`);
      const res = await svc.internal('POST', `/internal/documents/${id}/live-sections`, { sectionId: randomUUID(), wrapBlocks: projection.blocks.map((b) => b.id) });
      expect(res.status).toBe(409);
      expect(((await res.json()) as { detail: string }).detail).toMatch(/embedded section/);
      expect((await projectionOf(svc, id)).sections).toEqual([]);
    });
  });
});

/** Canonical JSON (sorted keys), as doc-core hashes renders. */
function canonical(value: unknown): string {
  if (Array.isArray(value)) return `[${value.map(canonical).join(',')}]`;
  if (value && typeof value === 'object') {
    const entries = Object.entries(value as Record<string, unknown>).filter(([, v]) => v !== undefined).sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0));
    return `{${entries.map(([k, v]) => `${JSON.stringify(k)}:${canonical(v)}`).join(',')}}`;
  }
  return JSON.stringify(value);
}
