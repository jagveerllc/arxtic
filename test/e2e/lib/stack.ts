// The compose stack's containers, for what a browser can't do: read the database, stop and start the collab service.
import { execFileSync } from 'node:child_process';
import { PROJECT } from './env.ts';

const container = (service: string) => `${PROJECT}-${service}-1`;
const docker = (...args: string[]) => execFileSync('docker', args, { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });

/** One SQL query's rows (psql -tA), as the stored state the API and collab service wrote. */
export function psql(sql: string): string {
  return docker('exec', container('postgres'), 'psql', '-U', 'arxtic', '-d', 'arxtic', '-tAc', sql).trim();
}

/** The Markdown projection the collab service stored for a document ('' before the first store). */
export const storedMarkdown = (documentId: string) =>
  /^[0-9a-f-]{36}$/.test(documentId) ? psql(`select markdown from document_projections where document_id = '${documentId}'`) : '';

/** Stops a service's container (the collab service stores every open document first). */
export function stopService(service: string): void {
  docker('stop', '-t', '30', container(service));
}

/** Starts a stopped service's container and waits until Docker reports it healthy. */
export async function startService(service: string, timeoutMs = 90_000): Promise<void> {
  docker('start', container(service));
  const until = Date.now() + timeoutMs;
  while (Date.now() < until) {
    if (docker('inspect', '-f', '{{.State.Health.Status}}', container(service)).trim() === 'healthy') return;
    await new Promise((r) => setTimeout(r, 1000));
  }
  throw new Error(`${container(service)} is not healthy after ${timeoutMs} ms`);
}
