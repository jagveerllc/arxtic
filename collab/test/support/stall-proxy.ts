// A TCP proxy in front of the test PostgreSQL that can stop passing on what the database sends over the connections
// open so far, as a database that has stopped answering them would (a hung backend, a starved host). Connections
// opened afterwards work.
import { createServer, connect as tcp, type Server, type Socket } from 'node:net';

export interface StallProxy {
  port: number;
  /** Connections opened through the proxy so far. */
  connections(): number;
  /** From now on, what the database sends over the connections open now is dropped (they stay open). */
  stallOpen(): void;
  close(): Promise<void>;
}

export async function startStallProxy(host: string, port: number): Promise<StallProxy> {
  const pairs: { client: Socket; server: Socket; stalled: boolean }[] = [];
  const server: Server = createServer((client) => {
    const upstream = tcp(port, host);
    const pair = { client, server: upstream, stalled: false };
    pairs.push(pair);
    client.on('data', (chunk) => upstream.write(chunk));
    upstream.on('data', (chunk) => {
      if (!pair.stalled) client.write(chunk);
    });
    const end = () => {
      client.destroy();
      upstream.destroy();
    };
    client.on('close', end);
    upstream.on('close', end);
    client.on('error', end);
    upstream.on('error', end);
  });
  await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
  return {
    port: (server.address() as { port: number }).port,
    connections: () => pairs.length,
    stallOpen() {
      for (const p of pairs) p.stalled = true;
    },
    async close() {
      for (const p of pairs) {
        p.client.destroy();
        p.server.destroy();
      }
      await new Promise<void>((resolve) => server.close(() => resolve()));
    },
  };
}
