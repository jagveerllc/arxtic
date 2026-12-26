// Timing-driven behaviour, with the timings shortened: automatic versions, the connection lifetime, and
// conversions that are too large or too slow.
import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import { collabToken, connect, eventually, typeInFirstParagraph, type Client } from '../support/clients.js';
import { createDocument } from '../support/documents.js';
import { createTestDatabase, describeWithDb, insertDocument, newUserId, versionsOf, type TestDatabase } from '../support/postgres.js';
import { startService, type RunningService } from '../support/service.js';

describeWithDb('lifecycle', () => {
  let db: TestDatabase;
  const clients: Client[] = [];
  const services: RunningService[] = [];
  const start = async (env: Record<string, string>) => {
    const svc = await startService(db.connectionString, { Collab__SaveDebounceMs: '200', Collab__SaveMaxDebounceMs: '1000', ...env });
    services.push(svc);
    return svc;
  };
  const open = async (svc: RunningService, id: string, sub = newUserId()) => {
    const c = await connect(svc.wsUrl, id, () => collabToken({ doc: id, sub }));
    clients.push(c);
    return c;
  };

  beforeAll(async () => {
    db = await createTestDatabase();
  });
  afterAll(async () => {
    for (const c of clients) c.close();
    await Promise.all(services.map((s) => s.stop()));
    await db.drop();
  });

  describe('automatic versions', () => {
    it('records one after the idle time, with the editors, and none when nothing changed', async () => {
      // Idle 1.2 s; the interval is long enough not to interfere.
      const svc = await start({ Collab__VersionIdleMinutes: '0.02', Collab__VersionMaxIntervalMinutes: '10' });
      const { id } = await createDocument(svc, db, 'Start');
      const ada = newUserId();
      const grace = newUserId();
      const a = await open(svc, id, ada);
      const b = await open(svc, id, grace);
      typeInFirstParagraph(a.ydoc, ' a');
      typeInFirstParagraph(b.ydoc, ' b');
      const auto = await eventually(async () => {
        const v = (await versionsOf(db.pool, id)).filter((x) => x.reason === 'Auto');
        expect(v).toHaveLength(1);
        return v[0]!;
      });
      expect(auto.editor_user_ids.sort()).toEqual([ada, grace].sort());
      expect(auto.markdown).toMatch(/^Start( a| b){2}\n$/);
      expect(auto.number).toBe(2);

      // An edit that is undone leaves the content as the last version: no new version.
      typeInFirstParagraph(a.ydoc, 'x');
      const fragment = a.ydoc.getXmlFragment('default');
      a.ydoc.transact(() => {
        const text = (fragment.get(0) as import('yjs').XmlElement).get(0) as import('yjs').XmlText;
        text.delete(text.length - 1, 1);
      });
      await new Promise((r) => setTimeout(r, 2500));
      expect((await versionsOf(db.pool, id)).filter((x) => x.reason === 'Auto')).toHaveLength(1);
    });

    it('records one at the interval while people keep editing', async () => {
      // Idle 6 s (never reached while typing every 300 ms), interval 2.4 s.
      const svc = await start({ Collab__VersionIdleMinutes: '0.1', Collab__VersionMaxIntervalMinutes: '0.04' });
      const { id } = await createDocument(svc, db, 'Typing');
      const a = await open(svc, id);
      const started = Date.now();
      while (Date.now() - started < 4000) {
        typeInFirstParagraph(a.ydoc, '.');
        await new Promise((r) => setTimeout(r, 300));
      }
      // Recording is asynchronous; on a busy machine the version may land just after the typing stops.
      const autos = await eventually(async () => {
        const v = (await versionsOf(db.pool, id)).filter((x) => x.reason === 'Auto');
        expect(v.length).toBeGreaterThanOrEqual(1);
        return v;
      });
      expect(autos.length).toBeLessThanOrEqual(2);
    });

    it('records pending ones on shutdown, after the documents are stored', async () => {
      const svc = await start({ Collab__VersionIdleMinutes: '30', Collab__SaveDebounceMs: '60000', Collab__SaveMaxDebounceMs: '60000' });
      const { id } = await createDocument(svc, db, 'Unsaved');
      const ada = newUserId();
      const a = await open(svc, id, ada);
      typeInFirstParagraph(a.ydoc, ' work');
      await eventually(() => expect(svc.logs.some((l) => l['message'] === 'connected')).toBe(true));
      await new Promise((r) => setTimeout(r, 200));
      expect(await svc.stop('SIGTERM')).toBe(0);
      a.close();
      const versions = await versionsOf(db.pool, id);
      expect(versions.map((v) => v.reason)).toEqual(['Created', 'Auto']);
      expect(versions[1]!.markdown).toBe('Unsaved work\n');
      expect(versions[1]!.editor_user_ids).toEqual([ada]);
      const { rows } = await db.pool.query('SELECT plain_text, d.last_edited_by_user_id FROM document_projections p JOIN documents d ON d.id = p.document_id WHERE p.document_id = $1', [id]);
      expect(rows[0]).toEqual({ plain_text: 'Unsaved work', last_edited_by_user_id: ada });
    });
  });

  it('closes a connection after Collab:MaxConnectionMinutes; the client reconnects with a new token', async () => {
    const svc = await start({ Collab__MaxConnectionMinutes: '0.03' });
    const { id } = await createDocument(svc, db, 'Long session');
    const a = await open(svc, id);
    expect(a.tokenCalls).toBe(1);
    await eventually(() => expect(a.tokenCalls).toBeGreaterThanOrEqual(2), 10_000);
    await eventually(() => expect(a.provider.isSynced).toBe(true));
    expect(svc.logs.some((l) => l['message'] === 'connection lifetime reached; closing it')).toBe(true);
    typeInFirstParagraph(a.ydoc, ' still works');
    await eventually(async () => {
      const { rows } = await db.pool.query('SELECT plain_text FROM document_projections WHERE document_id = $1', [id]);
      expect(rows[0].plain_text).toBe('Long session still works');
    });
  });

  describe('conversion limits', () => {
    // About 1.9 MiB of Markdown in 19,000 blocks: under the 2 MiB and 20,000-block caps, and a second or more to convert.
    const big = Array.from({ length: 19_000 }, (_, i) => `Paragraph ${i} has **bold** text, a [link](https://example.com/${i}), \`code\` and more words.`).join('\n\n');

    it('refuses a document past 20,000 blocks (list items and table rows count) with 413 too-large-to-convert', async () => {
      const svc = await start({});
      const problem = async (res: Response) => {
        expect(res.status).toBe(413);
        return ((await res.json()) as { type: string }).type;
      };
      // Counted exactly after converting: 20,001 list items.
      const items = Array.from({ length: 20_001 }, (_, i) => `- item ${i}`).join('\n');
      expect(await problem(await svc.internal('POST', '/internal/import', { format: 'md', content: items }))).toBe('too-large-to-convert');
      // Refused before parsing: a 1.9 MiB list of tiny items, or as many table rows, which would exhaust a worker's memory.
      const tiny = '- a\n'.repeat(480_000);
      const rows = '| a | b |\n| - | - |\n' + '| 1 | 2 |\n'.repeat(190_000);
      for (const content of [tiny, rows]) {
        const started = Date.now();
        expect(await problem(await svc.internal('POST', '/internal/import', { format: 'md', content }))).toBe('too-large-to-convert');
        expect(Date.now() - started).toBeLessThan(5000);
      }
      const html = '<ul>' + '<li>a</li>'.repeat(100_000) + '</ul>';
      expect(await problem(await svc.internal('POST', '/internal/import', { format: 'html', content: html }))).toBe('too-large-to-convert');
      // Creating a document from such Markdown or JSON is refused the same way, and creates nothing.
      const doc = await insertDocument(db.pool);
      expect(await problem(await svc.internal('POST', '/internal/documents', { documentId: doc, content: { markdown: items }, reason: 'Created' }))).toBe(
        'too-large-to-convert',
      );
      const json = { type: 'doc', content: Array.from({ length: 20_001 }, () => ({ type: 'paragraph' })) };
      expect(await problem(await svc.internal('POST', '/internal/documents', { documentId: doc, content: { json }, reason: 'Import' }))).toBe(
        'too-large-to-convert',
      );
      expect((await db.pool.query('SELECT 1 FROM document_states WHERE document_id = $1', [doc])).rowCount).toBe(0);
      // At the cap (19,999 items and their list), it converts.
      const ok = await svc.internal('POST', '/internal/import', { format: 'md', content: Array.from({ length: 19_999 }, (_, i) => `- item ${i}`).join('\n') });
      expect(ok.status).toBe(200);
    });

    it('refuses an import over 2 MiB', async () => {
      const svc = await start({});
      const res = await svc.internal('POST', '/internal/import', { format: 'md', content: 'x'.repeat(2 * 1024 * 1024 + 1) });
      expect(res.status).toBe(413);
      expect(((await res.json()) as { type: string }).type).toBe('invalid-request');
    });

    it('converts on a worker thread: everyone else is served while a large import converts', async () => {
      expect(Buffer.byteLength(big)).toBeLessThan(2 * 1024 * 1024);
      // A limit no machine reaches, so the import succeeds however busy the machine is.
      const svc = await start({ Collab__ConversionTimeoutMs: '120000', Collab__ConversionThreads: '1' });
      const { id } = await createDocument(svc, db, 'Busy elsewhere');
      const a = await open(svc, id);
      const b = await open(svc, id);

      let settled = false;
      const slow = svc.internal('POST', '/internal/import', { format: 'md', content: big }).then(async (r) => {
        settled = true;
        return { status: r.status, body: (await r.json()) as { json: { content: unknown[] } } };
      });
      // While it converts (seconds even on a fast machine), the event loop serves health checks and live edits.
      const health = await fetch(`${svc.url}/health/live`);
      expect(health.status).toBe(200);
      typeInFirstParagraph(a.ydoc, ' meanwhile');
      await eventually(() => expect(b.node().textContent).toBe('Busy elsewhere meanwhile'));
      expect(settled).toBe(false);

      const result = await slow;
      expect(result.status).toBe(200);
      expect(result.body.json.content.length).toBe(19_000);
    });

    it('refuses an import or a create past the time limit, and replaces the stopped worker', async () => {
      const svc = await start({ Collab__ConversionTimeoutMs: '100', Collab__ConversionThreads: '1' });
      const res = await svc.internal('POST', '/internal/import', { format: 'md', content: big });
      expect(res.status).toBe(422);
      const body = (await res.json()) as { type: string; detail: string };
      expect(body.type).toBe('invalid-request');
      expect(body.detail).toMatch(/took longer than 0.1 s/);

      // A create from Markdown has the same limit, and creates nothing.
      const doc = await insertDocument(db.pool);
      const create = await svc.internal('POST', '/internal/documents', { documentId: doc, content: { markdown: big }, reason: 'Created' });
      expect(create.status).toBe(422);
      expect((await db.pool.query('SELECT 1 FROM document_states WHERE document_id = $1', [doc])).rowCount).toBe(0);

      // The stopped worker was replaced: small conversions still work.
      const small = await svc.internal('POST', '/internal/import', { format: 'md', content: '# fine' });
      expect(small.status).toBe(200);
      expect(svc.logs.some((l) => l['message'] === 'a conversion took too long; its worker was stopped')).toBe(true);
    });
  });
});
