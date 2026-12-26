// Runs the built service (dist/main.js; `npm test` builds first) as a child process, the way the image runs it.
import { spawn, type ChildProcess } from 'node:child_process';
import { once } from 'node:events';
import { createServer, type AddressInfo } from 'node:net';
import { fileURLToPath } from 'node:url';

export const TOKEN_SECRET = 'test-token-secret-0123456789abcdefghijklmnop';
export const INTERNAL_SECRET = 'test-internal-secret-0123456789abcdefghijklm';
/** The workspace test documents belong to, and test tokens name. */
export const TEST_WORKSPACE = '5f0c1c9e-8f6a-4d8b-9c39-0a7e1c2b3d4e';

const collabDir = fileURLToPath(new URL('../..', import.meta.url));

export interface RunningService {
  port: number;
  internalPort: number;
  /** The public listener: /collab and health checks. */
  url: string;
  /** The internal API's listener. */
  internalUrl: string;
  wsUrl: string;
  /** Every log line so far, parsed. */
  logs: Record<string, unknown>[];
  /** Sends a signal and waits for the exit code. */
  stop(signal?: NodeJS.Signals): Promise<number | null>;
  /** Calls the internal API (on its own port) with the secret. */
  internal(method: string, path: string, body?: unknown, headers?: Record<string, string>): Promise<Response>;
}

/** Two free ports. Both are held until both are known, or the system could name the same one twice. */
async function freePorts(): Promise<[number, number]> {
  const held = await Promise.all(
    [createServer(), createServer()].map(async (server) => {
      server.listen(0, '127.0.0.1');
      await once(server, 'listening');
      return server;
    })
  );
  const [port, internalPort] = held.map((server) => (server.address() as AddressInfo).port);
  await Promise.all(held.map((server) => once(server.close(), 'close')));
  return [port!, internalPort!];
}

export async function startService(connectionString: string, env: Record<string, string> = {}): Promise<RunningService> {
  for (let attempt = 1; ; attempt++) {
    try {
      return await launch(connectionString, env);
    } catch (e) {
      // Something else can take a port between finding it free and the service's start.
      if (attempt === 3 || !String(e).includes('EADDRINUSE')) throw e;
    }
  }
}

async function launch(connectionString: string, env: Record<string, string>): Promise<RunningService> {
  const [port, internalPort] = await freePorts();
  const child: ChildProcess = spawn(process.execPath, ['dist/main.js'], {
    cwd: collabDir,
    env: {
      PATH: process.env['PATH'],
      ConnectionStrings__Database: connectionString,
      Collab__Port: String(port),
      Collab__InternalPort: String(internalPort),
      Collab__TokenSecret: TOKEN_SECRET,
      Collab__InternalSecret: INTERNAL_SECRET,
      Logging__Level: 'Debug',
      ...env,
    },
    stdio: ['ignore', 'pipe', 'pipe'],
  });
  const logs: Record<string, unknown>[] = [];
  const raw: string[] = [];
  let buffer = '';
  child.stdout!.on('data', (chunk: Buffer) => {
    buffer += chunk.toString('utf8');
    let nl;
    while ((nl = buffer.indexOf('\n')) >= 0) {
      const line = buffer.slice(0, nl);
      buffer = buffer.slice(nl + 1);
      raw.push(line);
      try {
        logs.push(JSON.parse(line) as Record<string, unknown>);
      } catch {
        logs.push({ severity: 'raw', message: line });
      }
    }
  });
  child.stderr!.on('data', (chunk: Buffer) => raw.push(`stderr: ${chunk.toString('utf8')}`));
  const exited = new Promise<number | null>((resolve) => child.once('exit', (code) => resolve(code)));

  const deadline = Date.now() + 60_000;
  while (!logs.some((l) => l['message'] === 'listening')) {
    if (child.exitCode !== null || Date.now() > deadline) {
      child.kill('SIGKILL');
      throw new Error(`the service did not start:\n${raw.join('\n')}`);
    }
    await new Promise((r) => setTimeout(r, 50));
  }

  const url = `http://127.0.0.1:${port}`;
  const internalUrl = `http://127.0.0.1:${internalPort}`;
  return {
    port,
    internalPort,
    url,
    internalUrl,
    wsUrl: `ws://127.0.0.1:${port}/collab`,
    logs,
    async stop(signal = 'SIGTERM') {
      if (child.exitCode === null) child.kill(signal);
      return exited;
    },
    internal(method, path, body, headers = {}) {
      return fetch(internalUrl + path, {
        method,
        headers: {
          Authorization: `Bearer ${INTERNAL_SECRET}`,
          ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}),
          ...headers,
        },
        body: body === undefined ? undefined : JSON.stringify(body),
      });
    },
  };
}
