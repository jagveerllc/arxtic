// A throwaway database per test file on the PostgreSQL in ARXTIC_TEST_POSTGRES (Npgsql format, as the backend's
// tests use; the user must be allowed to create databases). Without it, the integration tests are skipped.
import { randomBytes, randomUUID } from 'node:crypto';
import { readFileSync } from 'node:fs';
import pg from 'pg';
import { describe } from 'vitest';
import { databaseSettings } from '../../src/npgsql.js';
import { TEST_WORKSPACE } from './service.js';

export const TEST_POSTGRES = process.env['ARXTIC_TEST_POSTGRES']?.trim() || '';

/** describe, or describe.skip when no test PostgreSQL is configured. */
export const describeWithDb = TEST_POSTGRES ? describe : describe.skip;

const schemaSql = readFileSync(new URL('./schema.sql', import.meta.url), 'utf8');

function poolFor(connectionString: string): pg.Pool {
  const s = databaseSettings({ ConnectionStrings__Database: connectionString });
  const pool = new pg.Pool({ host: s.host, port: s.port, user: s.user, password: s.password, database: s.database, max: 4 });
  // DROP DATABASE … WITH (FORCE) terminates connections that are still closing; that's expected at teardown.
  pool.on('error', () => undefined);
  return pool;
}

export interface TestDatabase {
  /** Npgsql connection string for the service (ConnectionStrings__Database). */
  connectionString: string;
  pool: pg.Pool;
  drop(): Promise<void>;
}

export async function createTestDatabase(): Promise<TestDatabase> {
  const name = `arxtic_collab_test_${randomBytes(4).toString('hex')}`;
  const admin = poolFor(`${TEST_POSTGRES};Database=postgres`);
  await admin.query(`CREATE DATABASE ${name}`);
  const connectionString = `${TEST_POSTGRES};Database=${name}`;
  const pool = poolFor(connectionString);
  await pool.query(schemaSql);
  return {
    connectionString,
    pool,
    async drop() {
      await pool.end();
      await admin.query(`DROP DATABASE IF EXISTS ${name} WITH (FORCE)`);
      await admin.end();
    },
  };
}

/** A documents row, as the API saves it before asking collab for the content. */
export async function insertDocument(
  pool: pg.Pool,
  opts: { id?: string; title?: string; trashed?: boolean; workspaceId?: string } = {},
): Promise<string> {
  const id = opts.id ?? randomUUID();
  await pool.query(
    `INSERT INTO documents (id, workspace_id, project_id, title, created_by_user_id, created_at, updated_at, deleted_at)
     VALUES ($1, $2, $3, $4, $5, now(), now(), $6)`,
    [id, opts.workspaceId ?? TEST_WORKSPACE, randomUUID(), opts.title ?? 'Test document', randomUUID(), opts.trashed ? new Date() : null],
  );
  return id;
}

export async function versionsOf(pool: pg.Pool, documentId: string) {
  const { rows } = await pool.query<{
    id: string;
    number: number;
    reason: string;
    name: string | null;
    summary: string | null;
    editor_user_ids: string[];
    suggestion_id: string | null;
    markdown: string;
    content: unknown;
  }>(
    `SELECT id, number, reason, name, summary, editor_user_ids, suggestion_id, markdown, content
       FROM document_versions WHERE document_id = $1 ORDER BY number`,
    [documentId],
  );
  return rows;
}

export const newUserId = () => randomUUID();
