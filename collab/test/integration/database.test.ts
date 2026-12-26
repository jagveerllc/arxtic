// The database pool when a statement never gets its answer (a database too busy to reply, as under heavy load):
// node-postgres's read timeout answers the caller but leaves the statement running on its connection. That connection
// must not go back to the pool, where the next statement would wait behind the stuck one, or, inside a transaction,
// run in a transaction nobody will finish.
import { afterAll, afterEach, beforeAll, expect, it } from 'vitest';
import { Db } from '../../src/db.js';
import { createLogger } from '../../src/log.js';
import { databaseSettings } from '../../src/npgsql.js';
import { createTestDatabase, describeWithDb, type TestDatabase } from '../support/postgres.js';
import { startStallProxy, type StallProxy } from '../support/stall-proxy.js';

/** Command Timeout 1 s: the server cancels a statement after 1 s, node-postgres stops waiting after 6 s. */
const READ_TIMEOUT_MS = 6000;

describeWithDb('the database pool after a statement times out', () => {
  let db: TestDatabase;
  let proxy: StallProxy;
  let collabDb: Db;

  beforeAll(async () => {
    db = await createTestDatabase();
    await db.pool.query('CREATE TABLE probe (n integer)');
  });
  afterAll(async () => {
    await db.drop();
  });
  afterEach(async () => {
    await collabDb.end().catch(() => undefined);
    await proxy.close();
  });

  /** Collab's Db through the proxy: one connection at most, so a stuck one would hold up the next statement. */
  const connect = async () => {
    const base = databaseSettings({ ConnectionStrings__Database: db.connectionString });
    proxy = await startStallProxy(base.host, base.port);
    collabDb = new Db({ ...base, host: '127.0.0.1', port: proxy.port, sslMode: 'disable', maxPoolSize: 1, commandTimeoutMs: 1000 }, createLogger('error', () => undefined));
  };
  const pid = async () => (await collabDb.query<{ pid: number }>('SELECT pg_backend_pid() AS pid')).rows[0]!.pid;
  const collabSessions = async (state: string) =>
    Number(
      (await db.pool.query<{ n: string }>("SELECT count(*) AS n FROM pg_stat_activity WHERE application_name = 'arxtic-collab' AND state = $1", [state]))
        .rows[0]!.n,
    );

  it('closes the connection, so the next statement gets a new one at once', async () => {
    await connect();
    const first = await pid();
    proxy.stallOpen();
    await expect(collabDb.query('SELECT 1')).rejects.toThrow('Query read timeout');
    const started = Date.now();
    const second = await pid();
    expect(Date.now() - started).toBeLessThan(READ_TIMEOUT_MS / 2);
    expect(second).not.toBe(first);
    expect(proxy.connections()).toBe(2);
  }, 30_000);

  it('never pools a connection inside a transaction: the server rolls it back', async () => {
    await connect();
    await pid();
    await expect(
      collabDb.transaction(async (c) => {
        await c.query('INSERT INTO probe VALUES (1)');
        proxy.stallOpen();
        await c.query('SELECT 1');
      }),
    ).rejects.toThrow('Query read timeout');
    // The connection was closed rather than rolled back over (a ROLLBACK would wait behind the stuck statement).
    for (let k = 0; (await collabSessions('idle in transaction')) > 0 && k < 50; k++) await new Promise((r) => setTimeout(r, 100));
    expect(await collabSessions('idle in transaction')).toBe(0);
    expect((await db.pool.query('SELECT n FROM probe')).rows).toEqual([]);
    // And the pool goes on with a new connection.
    const started = Date.now();
    await collabDb.transaction((c) => c.query('INSERT INTO probe VALUES (2)'));
    expect(Date.now() - started).toBeLessThan(READ_TIMEOUT_MS / 2);
    expect((await db.pool.query('SELECT n FROM probe')).rows).toEqual([{ n: 2 }]);
  }, 30_000);

  it('gives the readiness ping only its own timeout, and closes its connection after it', async () => {
    await connect();
    const first = await pid();
    proxy.stallOpen();
    const started = Date.now();
    await expect(collabDb.ping(500)).rejects.toThrow('Query read timeout');
    expect(Date.now() - started).toBeLessThan(READ_TIMEOUT_MS / 2);
    await collabDb.ping(500);
    expect(await pid()).not.toBe(first);
  }, 30_000);

  it('keeps a connection after the server\'s own error, rolled back', async () => {
    await connect();
    const first = await pid();
    await expect(collabDb.query('SELECT 1/0')).rejects.toThrow('division by zero');
    await expect(
      collabDb.transaction(async (c) => {
        await c.query('INSERT INTO probe VALUES (3)');
        await c.query('SELECT pg_sleep(2)'); // past statement_timeout: the server cancels it
      }),
    ).rejects.toThrow(/statement timeout/);
    expect(await pid()).toBe(first);
    expect(proxy.connections()).toBe(1);
    expect((await db.pool.query('SELECT n FROM probe WHERE n = 3')).rows).toEqual([]);
  }, 30_000);
});
