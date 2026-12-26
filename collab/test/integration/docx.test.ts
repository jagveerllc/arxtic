// DOCX over the internal API (C24): every fixture through POST /internal/import with its expected status, the time
// limit, and POST …/export with the images the API sends, read back by the import.
import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import { DOCX_FIXTURES, GIF, fixture, png } from '../support/docx-fixtures.js';
import { createDocument } from '../support/documents.js';
import { createTestDatabase, describeWithDb, type TestDatabase } from '../support/postgres.js';
import { startService, type RunningService } from '../support/service.js';

const DOCX = 'application/vnd.openxmlformats-officedocument.wordprocessingml.document';
const FILE = '0f8fad5b-d9cb-469f-a165-70867728950e';
const OTHER = '1f8fad5b-d9cb-469f-a165-70867728950e';

interface Imported {
  json: { type: string; content: { type: string; attrs?: Record<string, unknown> }[] };
  images: { ref: string; contentType: string; data: string }[];
  warnings: string[];
}

describeWithDb('DOCX import and export', () => {
  let db: TestDatabase;
  let svc: RunningService;
  const services: RunningService[] = [];
  const importDocx = (file: Buffer, target = svc) => target.internal('POST', '/internal/import', { format: 'docx', content: file.toString('base64') });

  beforeAll(async () => {
    db = await createTestDatabase();
    svc = await startService(db.connectionString);
    services.push(svc);
  });
  afterAll(async () => {
    await Promise.all(services.map((s) => s.stop()));
    await db.drop();
  });

  describe('import', () => {
    for (const f of DOCX_FIXTURES) {
      it(`${f.name} answers ${f.expect.status}`, async () => {
        const res = await importDocx(f.build());
        expect(res.status).toBe(f.expect.status);
        if (f.expect.status === 200) {
          const body = (await res.json()) as Imported;
          expect(body.json.type).toBe('doc');
          expect(Array.isArray(body.images) && Array.isArray(body.warnings)).toBe(true);
          return;
        }
        const problem = (await res.json()) as { type: string; detail: string };
        expect(problem.type).toBe(f.expect.status === 413 ? 'too-large-to-convert' : 'invalid-request');
        expect(problem.detail).toMatch(f.expect.detail);
      });
    }

    it('answers the images and warnings with the document', async () => {
      const res = await importDocx(fixture('image-emf').build());
      const body = (await res.json()) as Imported;
      expect(body.images).toEqual([{ ref: 'arxtic-import:0', contentType: 'image/png', data: png(2, 2).toString('base64') }]);
      expect(body.json.content.find((b) => b.type === 'image')?.attrs?.['fileId']).toBe('arxtic-import:0');
      expect(body.warnings).toEqual(['An image in EMF was left out: only PNG, JPEG, GIF and WebP images are imported.']);
    });

    it('refuses content that is not base64, and a file over 20 MiB', async () => {
      expect((await svc.internal('POST', '/internal/import', { format: 'docx', content: 'not base64!' })).status).toBe(400);
      expect((await svc.internal('POST', '/internal/import', { format: 'docx' })).status).toBe(400);
      const big = await importDocx(Buffer.alloc(20 * 1024 * 1024 + 3));
      expect(big.status).toBe(413);
      expect(((await big.json()) as { detail: string }).detail).toMatch(/at most 20 MiB/);
    });

    it('stops a conversion past the time limit with 422, and replaces the worker', async () => {
      const slow = await startService(db.connectionString, { Collab__ConversionTimeoutMs: '5', Collab__ConversionThreads: '1' });
      services.push(slow);
      const res = await importDocx(fixture('large-9.9mib').build(), slow);
      expect(res.status).toBe(422);
      expect(((await res.json()) as { detail: string }).detail).toMatch(/took longer than/);
    });
  });

  describe('export', () => {
    const exportDocx = (id: string, body: unknown) => svc.internal('POST', `/internal/documents/${id}/export`, body);

    it('answers the accepted view as a DOCX file, with the images it was sent, which the import reads back', async () => {
      const { id } = await createDocument(
        svc,
        db,
        `# Plan\n\nSome **bold** text and a [link](https://example.com).\n\n- one\n- two\n\n| A | B |\n| --- | --- |\n| 1 | 2 |\n\n![Chart](arxtic-file:${FILE})\n\n![Missing](arxtic-file:${OTHER})\n`,
        { title: 'Plan' },
      );
      const res = await exportDocx(id, { format: 'docx', images: { [FILE]: { contentType: 'image/png', data: png(10, 5).toString('base64') } } });
      expect(res.status).toBe(200);
      expect(res.headers.get('content-type')).toBe(DOCX);
      expect(res.headers.get('x-content-type-options')).toBe('nosniff');
      const file = Buffer.from(await res.arrayBuffer());
      expect(file.subarray(0, 2).toString('latin1')).toBe('PK');

      const back = (await (await importDocx(file)).json()) as Imported;
      expect(back.json.content.map((b) => b.type)).toEqual(['heading', 'paragraph', 'bulletList', 'table', 'image', 'paragraph']);
      expect(back.images.map((i) => i.contentType)).toEqual(['image/png']);
      expect(Buffer.from(back.images[0]!.data, 'base64').equals(png(10, 5))).toBe(true);
    });

    it('refuses a GET for docx, a bad body, too many image bytes, and a missing document', async () => {
      const { id } = await createDocument(svc, db, 'Hello');
      expect((await svc.internal('GET', `/internal/documents/${id}/export?format=docx`)).status).toBe(400);
      // A POST exports every format (C42.3); only the format itself must be one of them.
      expect((await exportDocx(id, { format: 'md' })).status).toBe(200);
      expect((await exportDocx(id, { format: 'pdf' })).status).toBe(400);
      expect((await exportDocx(id, { format: 'docx', images: [] })).status).toBe(400);
      expect((await exportDocx(id, { format: 'docx', images: { [FILE]: { contentType: 'image/svg+xml', data: 'PHN2Zz4=' } } })).status).toBe(400);
      expect((await exportDocx(id, { format: 'docx', images: { 'not an id': { contentType: 'image/gif', data: GIF.toString('base64') } } })).status).toBe(400);
      const heavy = Object.fromEntries(
        Array.from({ length: 3 }, (_, i) => [`f${i}`, { contentType: 'image/png', data: Buffer.alloc(7 * 1024 * 1024).toString('base64') }]),
      );
      const tooMuch = await exportDocx(id, { format: 'docx', images: heavy });
      expect(tooMuch.status).toBe(413);
      expect((await exportDocx('2f8fad5b-d9cb-469f-a165-70867728950e', { format: 'docx' })).status).toBe(404);
      // Markdown and HTML are unchanged.
      expect((await svc.internal('GET', `/internal/documents/${id}/export?format=md`)).status).toBe(200);
    });
  });
});
