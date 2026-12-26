// Large documents off the event loop, TLS decided at startup, and text no editor writes (a lone surrogate) refused
// before it applies. The search vector's handling of < and > is in sync.test.ts.
import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import * as Y from 'yjs';
import { buildProjection, docHash, docToMarkdown, publicView, renderHash, yDocToNode, type Projection } from '@arxtic/doc-core';
import { collabToken, connect, eventually, typeInFirstParagraph, type Client } from '../support/clients.js';
import { createDocument } from '../support/documents.js';
import { createTestDatabase, describeWithDb, insertDocument, type TestDatabase } from '../support/postgres.js';
import { appendParagraph, openRaw, type RawClient } from '../support/raw-client.js';
import { startService, type RunningService } from '../support/service.js';

const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));

/** The longest the service took to answer /health/live while `run` ran: how long its event loop was stalled. */
async function longestStall<T>(svc: RunningService, run: () => Promise<T>): Promise<{ value: T; stallMs: number }> {
  let stallMs = 0;
  let sampling = true;
  const sampler = (async () => {
    while (sampling) {
      const t = performance.now();
      await fetch(`${svc.url}/health/live`).catch(() => undefined);
      stallMs = Math.max(stallMs, performance.now() - t);
      await sleep(20);
    }
  })();
  try {
    return { value: await run(), stallMs };
  } finally {
    sampling = false;
    await sampler;
  }
}

/** About `chars` characters of ordinary Markdown: a heading and long paragraphs, far under the block cap. */
function longMarkdown(chars: number): string {
  const sentence = 'The quick brown fox jumps over the lazy dog, and the price is twelve dollars a month for the team. ';
  const unit = `## A heading\n\n${sentence.repeat(10)}\n\n${sentence.repeat(8)}\n\n`;
  return unit.repeat(Math.ceil(chars / unit.length));
}

describeWithDb('large documents, search and startup', () => {
  let db: TestDatabase;
  let svc: RunningService;
  const clients: Client[] = [];
  const raws: RawClient[] = [];

  beforeAll(async () => {
    db = await createTestDatabase();
    svc = await startService(db.connectionString, {
      NODE_OPTIONS: '--max-old-space-size=512',
      Collab__SaveDebounceMs: '200',
      Collab__SaveMaxDebounceMs: '1000',
      Collab__ConversionTimeoutMs: '30000',
    });
  });
  afterAll(async () => {
    for (const c of clients) c.close();
    for (const r of raws) r.destroy();
    await svc.stop();
    await db.drop();
  });

  const storedRow = async (id: string) =>
    (
      await db.pool.query<{ state: Buffer; projection: Projection; markdown: string }>(
        'SELECT s.state, p.projection, p.markdown FROM document_states s JOIN document_projections p USING (document_id) WHERE document_id = $1',
        [id],
      )
    ).rows[0]!;

  describe('off the event loop', () => {
    it('creates a 1,000,000-character document while /health/live keeps answering within 200 ms', async () => {
      // The event loop's own latency now, on this (shared) machine: the bound allows for it.
      const { stallMs: idle } = await longestStall(svc, () => sleep(2000));
      const id = await insertDocument(db.pool);
      const markdown = longMarkdown(1_000_000);
      expect(markdown.length).toBeGreaterThanOrEqual(1_000_000);
      const { value: res, stallMs } = await longestStall(svc, () =>
        svc.internal('POST', '/internal/documents', { documentId: id, content: { markdown }, reason: 'Import' }),
      );
      expect(res.status, await res.clone().text()).toBe(201);
      process.stdout.write(`1M-character create: longest /health/live ${Math.round(stallMs)} ms (idle ${Math.round(idle)} ms)\n`);
      expect(stallMs).toBeLessThan(Math.max(200, idle * 4));
      // What it stored is what the document holds.
      const row = await storedRow(id);
      const ydoc = new Y.Doc();
      Y.applyUpdate(ydoc, new Uint8Array(row.state));
      const node = yDocToNode(ydoc);
      expect(row.projection).toEqual(JSON.parse(JSON.stringify(buildProjection(node))));
      expect(row.markdown).toBe(docToMarkdown(node));
      expect(((await res.json()) as { projection: Projection }).projection.stateHash).toBe(row.projection.stateHash);
      const { rows } = await db.pool.query("SELECT reason FROM document_versions WHERE document_id = $1", [id]);
      expect(rows).toEqual([{ reason: 'Import' }]);
    }, 180_000);

    it('stores, projects and renders a large live document off the event loop, the same as on it', async () => {
      const { id } = await createDocument(svc, db, longMarkdown(300_000));
      const editor = await connect(svc.wsUrl, id, () => collabToken({ doc: id }));
      clients.push(editor);
      expect(Y.encodeStateAsUpdate(editor.ydoc).byteLength).toBeGreaterThan(128 * 1024);
      typeInFirstParagraph(editor.ydoc, ' edited');
      await eventually(async () => expect((await storedRow(id)).markdown).toContain('edited'), 30_000);
      const row = await storedRow(id);
      const ydoc = new Y.Doc();
      Y.applyUpdate(ydoc, new Uint8Array(row.state));
      const node = yDocToNode(ydoc);
      expect(row.projection).toEqual(JSON.parse(JSON.stringify(buildProjection(node))));
      // The live projection and render, from the pool.
      const live = ((await (await svc.internal('GET', `/internal/documents/${id}/projection`)).json()) as { projection: Projection }).projection;
      expect(live).toEqual(JSON.parse(JSON.stringify(buildProjection(editor.node()))));
      const render = ((await (await svc.internal('GET', `/internal/documents/${id}/render?view=public`)).json()) as { render: { renderHash: string; stateHash: string; content: unknown } }).render;
      expect(render.stateHash).toBe(docHash(editor.node()));
      expect(render.renderHash).toBe(renderHash(editor.node()));
      expect(render.content).toEqual(publicView(editor.node()).toJSON());
      // A named version of it, snapshotted in the pool too.
      const named = await svc.internal('POST', `/internal/documents/${id}/versions`, { reason: 'Named', name: 'Large', userId: '00000000-0000-4000-8000-000000000001' });
      expect(named.status).toBe(201);
      const { rows } = await db.pool.query('SELECT content, markdown FROM document_versions WHERE document_id = $1 AND reason = $2', [id, 'Named']);
      expect(rows[0].content).toEqual(editor.node().toJSON());
      expect(rows[0].markdown).toBe(docToMarkdown(editor.node()));
    }, 120_000);
  });

  it.each(['lone surrogate', 'NUL'])('refuses, unapplied, an update holding a %s (4429 malformed-text)', async (kind) => {
    const { id } = await createDocument(svc, db, 'Seed');
    const r = await openRaw(svc.port, id, await collabToken({ doc: id }));
    raws.push(r);
    // Text travels as UTF-8 (a lone surrogate arrives as U+FFFD); a formatting value travels as JSON, which keeps one.
    const before = Y.encodeStateVector(r.ydoc);
    r.ydoc.transact(() => {
      const t = (r.ydoc.getXmlFragment('default').get(0) as Y.XmlElement).get(0) as Y.XmlText;
      if (kind === 'NUL') t.insert(4, '\u0000');
      else t.format(0, 4, { link: { href: 'https://example.com/\uD800' } });
    });
    r.sendUpdate(Y.encodeStateAsUpdate(r.ydoc, before));
    await eventually(() => expect(r.closeCode).toBe(4429));
    await eventually(() => expect(svc.logs.find((l) => l['message'] === 'refusing an update' && l['documentId'] === id)).toMatchObject({ reason: 'malformed-text' }));
    const { rows } = await db.pool.query('SELECT plain_text FROM document_projections WHERE document_id = $1', [id]);
    expect(rows[0].plain_text).toBe('Seed');
    // A pair is fine.
    const ok = await openRaw(svc.port, id, await collabToken({ doc: id }));
    raws.push(ok);
    ok.sendUpdate(appendParagraph(ok.ydoc, 'a pair 😀 here'));
    await eventually(async () => {
      const { rows: again } = await db.pool.query('SELECT plain_text FROM document_projections WHERE document_id = $1', [id]);
      expect(again[0].plain_text).toBe('Seed\na pair 😀 here');
    });
  });

  it('refuses NUL in document JSON before writing a version and accepts the literal escape', async () => {
    const id = await insertDocument(db.pool);
    const create = (text: string) => svc.internal('POST', '/internal/documents', {
      documentId: id,
      content: { json: { type: 'doc', content: [{ type: 'paragraph', content: [{ type: 'text', text }] }] } },
    });
    const result = await create('A\u0000B');
    expect(result.status).toBe(400);
    expect(await result.json()).toMatchObject({ type: 'invalid-request' });
    expect((await create('A\\u0000B 😀')).status).toBe(201);
    expect((await storedRow(id)).projection.blocks[0]!.text).toBe('A\\u0000B 😀');
  });

  it('decides TLS or plain once, at startup', () => {
    const at = (msg: string) => svc.logs.findIndex((l) => l['message'] === msg);
    expect(svc.logs.filter((l) => l['message'] === 'the database does not offer TLS; connecting without it (SSL Mode Prefer)')).toHaveLength(1);
    expect(svc.logs.find((l) => l['message'] === 'database connection')).toMatchObject({ tls: false });
    expect(at('database connection')).toBeLessThan(at('listening'));
    expect(svc.logs.some((l) => l['message'] === 'database connection lost')).toBe(false);
  });
});
