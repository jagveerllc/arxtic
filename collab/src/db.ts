// PostgreSQL access (CONTRACTS C4). The tables belong to the backend's Documents context (EF Core migrations);
// collab reads `documents` and writes `document_states`, `document_projections`, `document_versions`, and only
// `last_edited_at` / `last_edited_by_user_id` on `documents`.
import { randomUUID } from 'node:crypto';
import pg from 'pg';
import type { Projection } from '@arxtic/doc-core';
import { errorFields, type Logger } from './log.js';
import { tlsOptions, type DatabaseSettings } from './npgsql.js';

export interface DocumentRow {
  id: string;
  workspaceId: string;
  title: string;
  deletedAt: Date | null;
  hasState: boolean;
}

/** What one store writes, in one SQL transaction. */
export interface StoreRecord {
  documentId: string;
  state: Uint8Array;
  /** The C5 projection, as JSON text (built off the event loop for a large document), and its stateHash. */
  projectionJson: string;
  stateHash: string;
  markdown: string;
  plainText: string;
  sectionIds: string[];
  wordCount: number;
  /** The last edit a connected person made since the previous store, if any. */
  lastEdit: { at: Date; userId: string } | null;
}

export type VersionReason = 'Auto' | 'Named' | 'BeforeAi' | 'AfterAi' | 'Restore' | 'Import' | 'Created' | 'Report';

/** A document's content at one moment, as a version stores it. */
export interface Snapshot {
  state: Uint8Array;
  content: unknown;
  /** `content` already as JSON text (from a conversion worker), when it is that. */
  contentJson?: string;
  markdown: string;
}

export interface VersionRecord {
  reason: VersionReason;
  snapshot: Snapshot;
  editors: string[];
  name?: string | null;
  /** What a report says changed. */
  summary?: string | null;
  suggestionId?: string | null;
}

export interface VersionRef {
  id: string;
  number: number;
}

/**
 * A version that belongs to a change and is written in the same SQL transaction as the state that holds the
 * change (C7 "Durable"). Its ID is fixed when it's queued; `ref` is set once it's stored.
 */
export interface PendingVersion {
  id: string;
  record: VersionRecord;
  ref?: VersionRef;
}

/**
 * A server change that was applied (CONTRACTS C4 `document_applied_changes`): every patch, in either mode, by its
 * suggestion ID, every create, by the document ID, every comment thread anchored (C19.3), and every person suggestion
 * collab resolved all of. Stored with the state that holds the change, so a retry can tell it was applied even after
 * people accepted or rejected the suggestion and its marks are gone. Patches and threads, with registered person
 * suggestions and whether they are resolved, are also the IDs clients may write (C20.3, marks.ts).
 */
export interface AppliedChangeRecord {
  changeId: string;
  kind: 'Patch' | 'Create' | 'CommentThread' | 'PersonSuggestionResolved';
  mode: 'suggest' | 'direct' | null;
}

/**
 * A registered ID (C20.3): its kind, the user of a person suggestion, and a patch's mode. A
 * `PersonSuggestionResolved` row says the person suggestion with that ID is resolved.
 */
export interface RegisteredId {
  id: string;
  kind: 'Patch' | 'PersonSuggestion' | 'CommentThread' | 'PersonSuggestionResolved';
  userId: string | null;
  mode: 'suggest' | 'direct' | null;
}

export interface PendingApplied {
  record: AppliedChangeRecord;
  stored?: boolean;
}

/**
 * to_tsvector input is capped: a tsvector over 1 MB fails the whole store (Postgres error 54000). `<` and `>` become
 * spaces first: PostgreSQL's parser reads `<tag>` as an XML tag and indexes nothing of it (the API's search query
 * does the same to its words).
 */
const SEARCH_TEXT_LIMIT = 1_000_000;
const SEARCH_TEXT_FALLBACK = 200_000;
const VERSION_NUMBER_ATTEMPTS = 8;

const PG_UNIQUE_VIOLATION = '23505';
const PG_FOREIGN_KEY_VIOLATION = '23503';
const PG_PROGRAM_LIMIT = '54000';

export const isForeignKeyViolation = (e: unknown) => (e as { code?: string })?.code === PG_FOREIGN_KEY_VIOLATION;

/**
 * Whether a connection is still fit for the pool after a statement failed with `e`: only when the server answered
 * with an error (its statement_timeout included). node-postgres's own read timeout (`query_timeout`) answers the
 * caller but leaves the statement running on the connection, and a lost connection is lost.
 */
const usable = (e: unknown) => e instanceof pg.DatabaseError;

export class Db {
  private pool: pg.Pool;
  private fellBackToPlain = false;

  constructor(
    private readonly settings: DatabaseSettings,
    private readonly log: Logger,
  ) {
    this.pool = this.createPool(tlsOptions(settings));
  }

  private createPool(ssl: ReturnType<typeof tlsOptions>): pg.Pool {
    const s = this.settings;
    const pool = new pg.Pool({
      host: s.host,
      port: s.port,
      database: s.database,
      user: s.user,
      password: s.password,
      ssl,
      max: s.maxPoolSize,
      connectionTimeoutMillis: s.connectTimeoutMs,
      statement_timeout: s.commandTimeoutMs,
      query_timeout: s.commandTimeoutMs + 5000,
      idleTimeoutMillis: 30_000,
      application_name: 'arxtic-collab',
    });
    // An idle client losing its connection must not take the process down.
    pool.on('error', (e) => this.log.warn('database connection lost', errorFields(e)));
    return pool;
  }

  /**
   * Npgsql's SSL Mode Prefer: TLS when the server offers it, plain TCP when it doesn't. Decided once, at startup, with
   * one connection, so the service's first requests don't each find out. Returns what it chose,
   * or null when the database didn't answer within `timeoutMs` (the first connection that reaches it decides then).
   */
  async decideTls(timeoutMs = 5000): Promise<'tls' | 'plain' | null> {
    if (this.settings.sslMode !== 'prefer') return this.settings.sslMode === 'disable' || this.settings.sslMode === 'allow' ? 'plain' : 'tls';
    let timer: NodeJS.Timeout | undefined;
    const timeout = new Promise<'timeout'>((r) => (timer = setTimeout(() => r('timeout'), timeoutMs)));
    try {
      const outcome = await Promise.race([this.connect().then((c) => (c.release(), 'connected' as const)), timeout]);
      if (outcome === 'timeout') return null;
      return this.fellBackToPlain ? 'plain' : 'tls';
    } catch (e) {
      this.log.warn('the database did not answer at startup; it is tried again on the first request', errorFields(e));
      return null;
    } finally {
      clearTimeout(timer);
    }
  }

  private async connect(): Promise<pg.PoolClient> {
    try {
      return await this.pool.connect();
    } catch (e) {
      // SSL Mode Prefer and a server without TLS. decideTls normally finds out at startup; when it couldn't (the
      // database was down), the first connection does. Only the switch happens once; every connection refused that
      // way (several can be in flight) is retried on the plain pool.
      if (this.settings.sslMode === 'prefer' && /does not support SSL/i.test((e as Error).message)) {
        if (!this.fellBackToPlain) {
          this.fellBackToPlain = true;
          this.log.info('the database does not offer TLS; connecting without it (SSL Mode Prefer)');
          const old = this.pool;
          this.pool = this.createPool(false);
          void old.end().catch(() => undefined);
        }
        return this.pool.connect();
      }
      throw e;
    }
  }

  /**
   * One statement. A connection whose statement failed other than with the server's error (a read timeout, a lost
   * connection) is closed rather than pooled again: node-postgres leaves a statement that timed out running, so the
   * next one on that connection would wait behind it (see usable).
   */
  async query<R extends pg.QueryResultRow>(text: string, values?: unknown[], timeoutMs?: number): Promise<pg.QueryResult<R>> {
    const client = await this.connect();
    let broken = false;
    try {
      if (timeoutMs === undefined) return await client.query<R>(text, values);
      // node-postgres reads query_timeout per statement too, though its types only have it on the client.
      return await client.query<R>({ text, values, query_timeout: timeoutMs } as pg.QueryConfig);
    } catch (e) {
      broken = !usable(e);
      throw e;
    } finally {
      client.release(broken);
    }
  }

  /**
   * `fn` in one SQL transaction. After the server's error it is rolled back; after anything else (a read timeout, a
   * lost connection) a ROLLBACK would only wait behind the statement still in flight, so the connection is closed
   * instead, and the server rolls back with it. Either way it never goes back to the pool inside a transaction.
   */
  async transaction<T>(fn: (client: pg.PoolClient) => Promise<T>): Promise<T> {
    const client = await this.connect();
    let broken = false;
    try {
      await client.query('BEGIN');
      const result = await fn(client);
      await client.query('COMMIT');
      return result;
    } catch (e) {
      if (!usable(e)) broken = true;
      else await client.query('ROLLBACK').catch(() => (broken = true));
      throw e;
    } finally {
      client.release(broken);
    }
  }

  /**
   * Ready: the database answers and the collab tables exist as this version uses them (the API's migrations have run,
   * `document_applied_changes.user_id` included, C20.3). In one round trip, given at most `timeoutMs`: a probe that
   * has given up doesn't keep a connection waiting on a database that doesn't answer (it is closed, see query).
   */
  async ping(timeoutMs?: number): Promise<void> {
    await this.query(
      'SELECT 1 FROM document_states, document_versions LIMIT 0; SELECT user_id FROM document_applied_changes LIMIT 0',
      undefined,
      timeoutMs,
    );
  }

  async getDocument(id: string): Promise<DocumentRow | null> {
    const { rows } = await this.query<{ id: string; workspace_id: string; title: string; deleted_at: Date | null; has_state: boolean }>(
      `SELECT d.id, d.workspace_id, d.title, d.deleted_at,
              EXISTS (SELECT 1 FROM document_states s WHERE s.document_id = d.id) AS has_state
         FROM documents d WHERE d.id = $1`,
      [id],
    );
    const r = rows[0];
    return r ? { id: r.id, workspaceId: r.workspace_id, title: r.title, deletedAt: r.deleted_at, hasState: r.has_state } : null;
  }

  async getState(id: string): Promise<Uint8Array | null> {
    const { rows } = await this.query<{ state: Buffer }>('SELECT state FROM document_states WHERE document_id = $1', [id]);
    return rows[0] ? new Uint8Array(rows[0].state) : null;
  }

  /** The stored accepted Markdown (C4 `document_projections.markdown`). */
  async getStoredMarkdown(id: string): Promise<string | null> {
    const { rows } = await this.query<{ markdown: string }>('SELECT markdown FROM document_projections WHERE document_id = $1', [id]);
    return rows[0]?.markdown ?? null;
  }

  async getProjection(id: string): Promise<Projection | null> {
    const { rows } = await this.query<{ projection: Projection }>('SELECT projection FROM document_projections WHERE document_id = $1', [id]);
    return rows[0]?.projection ?? null;
  }

  /**
   * The state, its projection, the last edit and the change's pending versions, in one transaction: a change and
   * its versions are stored together or not at all. Returns the versions' numbers, in order.
   */
  async store(r: StoreRecord, versions: PendingVersion[] = [], applied: AppliedChangeRecord[] = []): Promise<VersionRef[]> {
    return this.transaction(async (c) => {
      await c.query(
        `INSERT INTO document_states (document_id, state, updated_at) VALUES ($1, $2, now())
         ON CONFLICT (document_id) DO UPDATE SET state = EXCLUDED.state, updated_at = EXCLUDED.updated_at`,
        [r.documentId, Buffer.from(r.state)],
      );
      const upsertProjection = (limit: number) =>
        c.query(
          `INSERT INTO document_projections
             (document_id, state_hash, projection, markdown, plain_text, search_vector, section_ids, word_count, updated_at)
           VALUES ($1, $2, $3::jsonb, $4, $5, to_tsvector('simple', translate(left($5, $8), '<>', '  ')), $6::uuid[], $7, now())
           ON CONFLICT (document_id) DO UPDATE SET
             state_hash = EXCLUDED.state_hash, projection = EXCLUDED.projection, markdown = EXCLUDED.markdown,
             plain_text = EXCLUDED.plain_text, search_vector = EXCLUDED.search_vector,
             section_ids = EXCLUDED.section_ids, word_count = EXCLUDED.word_count, updated_at = EXCLUDED.updated_at`,
          [r.documentId, r.stateHash, r.projectionJson, r.markdown, r.plainText, r.sectionIds, r.wordCount, limit],
        );
      await c.query('SAVEPOINT projection');
      try {
        await upsertProjection(SEARCH_TEXT_LIMIT);
      } catch (e) {
        if ((e as { code?: string }).code !== PG_PROGRAM_LIMIT) throw e;
        // A very long document with many distinct words: index its beginning only.
        await c.query('ROLLBACK TO SAVEPOINT projection');
        this.log.warn('search index limited to the start of a long document', { documentId: r.documentId });
        await upsertProjection(SEARCH_TEXT_FALLBACK);
      }
      if (r.lastEdit) {
        await c.query(
          `UPDATE documents SET last_edited_at = $2, last_edited_by_user_id = $3
            WHERE id = $1 AND (last_edited_at IS NULL OR last_edited_at <= $2)`,
          [r.documentId, r.lastEdit.at, r.lastEdit.userId],
        );
      }
      const refs: VersionRef[] = [];
      for (const v of versions) refs.push({ id: v.id, number: await this.insertVersion(c, r.documentId, v.id, v.record) });
      for (const a of applied) {
        await c.query(
          `INSERT INTO document_applied_changes (document_id, change_id, kind, mode, applied_at)
           VALUES ($1, $2, $3, $4, now()) ON CONFLICT DO NOTHING`,
          [r.documentId, a.changeId, a.kind, a.mode],
        );
      }
      return refs;
    });
  }

  /**
   * The IDs clients may write into the document's marks (C20.3): its patches, person suggestions (and which of those
   * are resolved) and threads.
   */
  async registeredIds(documentId: string): Promise<RegisteredId[]> {
    const { rows } = await this.query<{ change_id: string; kind: RegisteredId['kind']; user_id: string | null; mode: RegisteredId['mode'] }>(
      `SELECT change_id, kind, user_id, mode FROM document_applied_changes
        WHERE document_id = $1 AND kind IN ('Patch', 'PersonSuggestion', 'CommentThread', 'PersonSuggestionResolved')`,
      [documentId],
    );
    return rows.map((r) => ({ id: r.change_id, kind: r.kind, userId: r.user_id, mode: r.mode }));
  }

  /**
   * Registers a person's suggestion (C20.3): `document_applied_changes (document, suggestion, PersonSuggestion,
   * user_id)`. Returns whose it is now: `userId` when it is new or already theirs; another user, or the kind already
   * registered under that ID (a patch or a thread), when it isn't theirs to register.
   */
  async registerPersonSuggestion(
    documentId: string,
    suggestionId: string,
    userId: string,
  ): Promise<{ owner: string | null; kind: Exclude<RegisteredId['kind'], 'PersonSuggestionResolved'> }> {
    return this.transaction(async (c) => {
      // One registration per ID and document, whatever its kind: serialized per document.
      await c.query("SELECT pg_advisory_xact_lock(hashtextextended('arxtic-register:' || $1::text, 0))", [documentId]);
      const { rows } = await c.query<{ kind: Exclude<RegisteredId['kind'], 'PersonSuggestionResolved'>; user_id: string | null }>(
        `SELECT kind, user_id FROM document_applied_changes
          WHERE document_id = $1 AND change_id = $2 AND kind IN ('Patch', 'PersonSuggestion', 'CommentThread')`,
        [documentId, suggestionId],
      );
      const existing = rows[0];
      if (existing) return { owner: existing.user_id, kind: existing.kind };
      await c.query(
        `INSERT INTO document_applied_changes (document_id, change_id, kind, mode, applied_at, user_id)
         VALUES ($1, $2, 'PersonSuggestion', NULL, now(), $3)`,
        [documentId, suggestionId, userId],
      );
      return { owner: userId, kind: 'PersonSuggestion' };
    });
  }

  /** Records an applied change on its own (one that needed no state change), unless it is recorded already. */
  async recordAppliedChange(documentId: string, a: AppliedChangeRecord): Promise<void> {
    await this.query(
      `INSERT INTO document_applied_changes (document_id, change_id, kind, mode, applied_at)
       VALUES ($1, $2, $3, $4, now()) ON CONFLICT DO NOTHING`,
      [documentId, a.changeId, a.kind, a.mode],
    );
  }

  /** Removes a change's row: it was taken back. */
  async forgetAppliedChange(documentId: string, changeId: string, kind: AppliedChangeRecord['kind']): Promise<void> {
    await this.query('DELETE FROM document_applied_changes WHERE document_id = $1 AND change_id = $2 AND kind = $3', [documentId, changeId, kind]);
  }

  /** Whether a change was applied and stored (C4 `document_applied_changes`). */
  async hasAppliedChange(documentId: string, changeId: string, kind: AppliedChangeRecord['kind']): Promise<boolean> {
    const { rows } = await this.query(
      'SELECT 1 FROM document_applied_changes WHERE document_id = $1 AND change_id = $2 AND kind = $3',
      [documentId, changeId, kind],
    );
    return rows.length > 0;
  }

  /**
   * One version, numbered max(number)+1 (CONTRACTS C4). A concurrent insert that took the number first (unique
   * violation) is retried inside the caller's transaction, from a savepoint, with the number read again. A version that
   * is there already keeps its number: the store before this one was committed, and only its answer was lost.
   */
  private async insertVersion(c: pg.PoolClient, documentId: string, id: string, v: VersionRecord): Promise<number> {
    for (let attempt = 1; ; attempt++) {
      await c.query('SAVEPOINT version');
      try {
        const { rows } = await c.query<{ number: number }>(
          `INSERT INTO document_versions
             (id, document_id, number, state, content, markdown, reason, name, summary, editor_user_ids, suggestion_id, created_at)
           SELECT $1, $2, COALESCE(MAX(number), 0) + 1, $3, $4::jsonb, $5, $6, $7, $8, $9::uuid[], $10, clock_timestamp()
             FROM document_versions WHERE document_id = $2
           ON CONFLICT (id) DO NOTHING
           RETURNING number`,
          [
            id,
            documentId,
            Buffer.from(v.snapshot.state),
            v.snapshot.contentJson ?? JSON.stringify(v.snapshot.content),
            v.snapshot.markdown,
            v.reason,
            v.name ?? null,
            v.summary ?? null,
            [...new Set(v.editors)],
            v.suggestionId ?? null,
          ],
        );
        await c.query('RELEASE SAVEPOINT version');
        if (rows[0]) return rows[0].number;
        const stored = await c.query<{ number: number }>('SELECT number FROM document_versions WHERE id = $1 AND document_id = $2', [id, documentId]);
        if (!stored.rows[0]) throw new Error('Another document has a version with this ID.');
        return stored.rows[0].number;
      } catch (e) {
        await c.query('ROLLBACK TO SAVEPOINT version');
        if ((e as { code?: string }).code !== PG_UNIQUE_VIOLATION || attempt >= VERSION_NUMBER_ATTEMPTS) throw e;
        await new Promise((r) => setTimeout(r, 5 * attempt + Math.random() * 20));
      }
    }
  }

  /**
   * Records versions in order, numbered max(number)+1 in one transaction; a concurrent insert that took a number
   * first (unique violation) makes the whole transaction retry (CONTRACTS C4).
   */
  async insertVersions(documentId: string, versions: VersionRecord[]): Promise<VersionRef[]> {
    return this.transaction(async (c) => {
      const refs: VersionRef[] = [];
      for (const v of versions) {
        const id = randomUUID();
        refs.push({ id, number: await this.insertVersion(c, documentId, id, v) });
      }
      return refs;
    });
  }

  async latestVersion(documentId: string): Promise<(VersionRef & { reason: string; content: unknown }) | null> {
    const { rows } = await this.query<{ id: string; number: number; reason: string; content: unknown }>(
      'SELECT id, number, reason, content FROM document_versions WHERE document_id = $1 ORDER BY number DESC LIMIT 1',
      [documentId],
    );
    return rows[0] ?? null;
  }

  async getVersionContent(documentId: string, versionId: string): Promise<unknown | null> {
    const { rows } = await this.query<{ content: unknown }>(
      'SELECT content FROM document_versions WHERE id = $1 AND document_id = $2',
      [versionId, documentId],
    );
    return rows[0]?.content ?? null;
  }

  /** What the document said in its latest report. */
  async latestReport(documentId: string): Promise<unknown | null> {
    const { rows } = await this.query<{ content: unknown }>(
      "SELECT content FROM document_versions WHERE document_id = $1 AND reason = 'Report' ORDER BY number DESC LIMIT 1",
      [documentId],
    );
    return rows[0]?.content ?? null;
  }

  /** The latest BeforeAi/AfterAi pair recorded for a suggestion, if any. */
  async latestAiPair(documentId: string, suggestionId: string): Promise<{ before: VersionRef; after: VersionRef } | null> {
    const { rows } = await this.query<{ id: string; number: number; reason: VersionReason }>(
      `SELECT id, number, reason FROM document_versions
        WHERE document_id = $1 AND suggestion_id = $2 AND reason IN ('BeforeAi', 'AfterAi')
        ORDER BY number DESC LIMIT 2`,
      [documentId, suggestionId],
    );
    const [after, before] = rows;
    if (after?.reason !== 'AfterAi' || before?.reason !== 'BeforeAi') return null;
    return { before: { id: before.id, number: before.number }, after: { id: after.id, number: after.number } };
  }

  /** Whether the document has its first version (Created or Import): its create is done. */
  async hasCreationVersion(documentId: string): Promise<boolean> {
    const { rows } = await this.query("SELECT 1 FROM document_versions WHERE document_id = $1 AND reason IN ('Created', 'Import') LIMIT 1", [documentId]);
    return rows.length > 0;
  }

  async hasVersionForSuggestion(documentId: string, suggestionId: string, reason: VersionReason): Promise<boolean> {
    const { rows } = await this.query(
      'SELECT 1 FROM document_versions WHERE document_id = $1 AND suggestion_id = $2 AND reason = $3 LIMIT 1',
      [documentId, suggestionId, reason],
    );
    return rows.length > 0;
  }

  async end(): Promise<void> {
    await this.pool.end();
  }
}
