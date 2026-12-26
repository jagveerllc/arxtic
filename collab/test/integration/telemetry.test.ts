// Metrics over OTLP (Telemetry:*): the built service exports its meter to a collector, here a stand-in that keeps
// every OTLP/HTTP request it gets. Its metrics carry no document or user IDs.
import { randomUUID } from 'node:crypto';
import { createServer, type Server } from 'node:http';
import { afterAll, beforeAll, expect, it } from 'vitest';
import { collabToken, connect, eventually, typeInFirstParagraph, type Client } from '../support/clients.js';
import { createDocument } from '../support/documents.js';
import { createTestDatabase, describeWithDb, type TestDatabase } from '../support/postgres.js';
import { startService, type RunningService } from '../support/service.js';

describeWithDb('telemetry', () => {
  let db: TestDatabase;
  let svc: RunningService;
  let collector: Server;
  const received: { path: string; type: string; body: Buffer }[] = [];
  const clients: Client[] = [];

  beforeAll(async () => {
    db = await createTestDatabase();
    collector = createServer((req, res) => {
      const chunks: Buffer[] = [];
      req.on('data', (c: Buffer) => chunks.push(c));
      req.on('end', () => {
        received.push({ path: req.url ?? '', type: String(req.headers['content-type']), body: Buffer.concat(chunks) });
        res.writeHead(200, { 'Content-Type': 'application/x-protobuf' }).end();
      });
    });
    await new Promise<void>((resolve) => collector.listen(0, '127.0.0.1', resolve));
    const { port } = collector.address() as { port: number };
    svc = await startService(db.connectionString, {
      Telemetry__OtlpEndpoint: `http://127.0.0.1:${port}/`,
      Telemetry__OtlpProtocol: 'HttpProtobuf',
      OTEL_METRIC_EXPORT_INTERVAL: '1000',
      Collab__SaveDebounceMs: '100',
      Collab__SaveMaxDebounceMs: '300',
    });
  });
  afterAll(async () => {
    for (const c of clients) c.close();
    await svc.stop();
    await new Promise((resolve) => collector.close(resolve));
    await db.drop();
  });

  it('exports its documents, connections, stores and refusals to the collector, without IDs', async () => {
    const { id } = await createDocument(svc, db, 'Starter costs $12 per month.');
    const userId = randomUUID();
    const client = await connect(svc.wsUrl, id, await collabToken({ doc: id, sub: userId }));
    clients.push(client);
    typeInFirstParagraph(client.ydoc, 'Now ');
    const refused = await connect(svc.wsUrl, id, await collabToken({ doc: id, secret: 'not-the-token-secret-0123456789abcdefgh' }));
    clients.push(refused);
    expect(refused.result.failed).toBeTruthy();

    const exported = await eventually(() => {
      const text = received.map((r) => r.body.toString('latin1')).join('\n');
      for (const name of [
        'arxtic.collab.documents',
        'arxtic.collab.connections',
        'arxtic.collab.stores',
        'arxtic.collab.store.duration',
        'arxtic.collab.closes',
        'permission-denied',
      ]) {
        expect(text).toContain(name);
      }
      return text;
    }, 20_000);

    expect(received.every((r) => r.path === '/v1/metrics' && r.type === 'application/x-protobuf')).toBe(true);
    expect(exported).toContain('arxtic-collab');
    expect(exported).not.toContain(id);
    expect(exported).not.toContain(userId);
    expect(svc.logs.some((l) => l['message'] === 'exporting metrics' && l['protocol'] === 'HttpProtobuf')).toBe(true);
  });
});
