import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterAll, describe, expect, it } from 'vitest';
import { databaseSettings, parseConnectionString, tlsOptions } from '../../src/npgsql.js';
import { loadSettings } from '../../src/settings.js';

const TOKEN = 'token-secret-0123456789abcdefghijklmnopqr';
const INTERNAL = 'internal-secret-0123456789abcdefghijklmn';
const base = {
  Collab__TokenSecret: TOKEN,
  Collab__InternalSecret: INTERNAL,
  ConnectionStrings__Database: 'Host=postgres;Database=arxtic;Username=arxtic;Password=secret',
};

describe('Npgsql connection strings', () => {
  it('reads keys in any case and with Npgsql synonyms', () => {
    const s = databaseSettings({
      ConnectionStrings__Database: 'Server=db.internal;PORT=6543;DB=docs;User ID=app;PWD=pw;SSL Mode=VerifyFull;Maximum Pool Size=7;Timeout=3;Command Timeout=9',
    });
    expect(s).toMatchObject({
      host: 'db.internal',
      port: 6543,
      database: 'docs',
      user: 'app',
      password: 'pw',
      sslMode: 'verify-full',
      maxPoolSize: 7,
      connectTimeoutMs: 3000,
      commandTimeoutMs: 9000,
    });
  });

  it('reads quoted values holding ; and = and doubled quotes', () => {
    const parts = parseConnectionString(`Host=h;Password="a;b=c""d";Username='o''k'; Database = docs `);
    expect(parts.get('password')).toBe('a;b=c"d');
    expect(parts.get('username')).toBe("o'k");
    expect(parts.get('database')).toBe('docs');
  });

  it('refuses malformed strings', () => {
    expect(() => parseConnectionString('Host=h;Password="open')).toThrow(/unterminated/);
    expect(() => parseConnectionString('Host=h;oops')).toThrow(/without "="/);
    expect(() => databaseSettings({ ConnectionStrings__Database: 'Host=h;Port=abc' })).toThrow(/Port/);
    expect(() => databaseSettings({ ConnectionStrings__Database: 'Host=h;SslMode=Sometimes' })).toThrow(/SSL Mode/);
    expect(() => databaseSettings({ ConnectionStrings__Database: 'Database=x' })).toThrow(/host/);
  });

  it('takes the first of several hosts and a port written with the host', () => {
    expect(databaseSettings({ ConnectionStrings__Database: 'Host=a:5433,b;Username=u' })).toMatchObject({ host: 'a', port: 5433, database: 'u' });
  });

  it('falls back to the Database__* parts, with MaxPoolSize applying to both', () => {
    const parts = databaseSettings({
      Database__Host: 'postgres',
      Database__Port: '5432',
      Database__Name: 'arxtic',
      Database__Username: 'arxtic',
      Database__Password: 'pw',
      Database__SslMode: 'Disable',
      Database__MaxPoolSize: '4',
    });
    expect(parts).toMatchObject({ host: 'postgres', database: 'arxtic', user: 'arxtic', password: 'pw', sslMode: 'disable', maxPoolSize: 4 });
    expect(databaseSettings({ ...base, Database__MaxPoolSize: '3' }).maxPoolSize).toBe(3);
    expect(() => databaseSettings({})).toThrow(/ConnectionStrings__Database/);
  });

  it('maps SSL modes as Npgsql does', () => {
    const mode = (m: string) => tlsOptions(databaseSettings({ ConnectionStrings__Database: `Host=h;SSL Mode=${m}` }));
    expect(mode('Disable')).toBe(false);
    expect(mode('Allow')).toBe(false);
    expect(mode('Prefer')).toEqual({ rejectUnauthorized: false });
    expect(mode('Require')).toEqual({ rejectUnauthorized: false });
    expect(mode('VerifyFull')).toMatchObject({ rejectUnauthorized: true });
    expect(mode('verify-ca')).toMatchObject({ rejectUnauthorized: true });
  });

  const dir = mkdtempSync(join(tmpdir(), 'arxtic-collab-certs-'));
  afterAll(() => rmSync(dir, { recursive: true, force: true }));

  it('reads the root certificate file', () => {
    const file = join(dir, 'ca.pem');
    writeFileSync(file, '-----BEGIN CERTIFICATE-----\nabc\n-----END CERTIFICATE-----\n');
    const s = databaseSettings({ ConnectionStrings__Database: `Host=h;SSL Mode=VerifyCA;Root Certificate=${file}` });
    expect(tlsOptions(s)).toMatchObject({ ca: expect.stringContaining('BEGIN CERTIFICATE') });
    expect(() => databaseSettings({ ConnectionStrings__Database: `Host=h;Root Certificate=${join(dir, 'missing.pem')}` })).toThrow(/can't be read/);
  });
});

describe('settings', () => {
  it('has the contract defaults', () => {
    const s = loadSettings(base);
    expect(s).toMatchObject({
      port: 8080,
      saveDebounceMs: 2000,
      saveMaxDebounceMs: 10_000,
      versionIdleMs: 5 * 60_000,
      versionMaxIntervalMs: 30 * 60_000,
      maxConnectionMs: 60 * 60_000,
      maxConnectionsPerUser: 50,
      maxConnectionsPerUserPerDocument: 10,
      heapGuard: 0.7,
      conversionTimeoutMs: 10_000,
      conversionThreads: 2,
      readerDebounceMs: 300,
      readerMaxWaitMs: 2000,
      renderCacheEntries: 200,
      logLevel: 'info',
      internalSecret: INTERNAL,
    });
    expect(s.testFaults.size).toBe(0);
    expect(new TextDecoder().decode(s.tokenSecret)).toBe(TOKEN);
  });

  it('reads every setting', () => {
    const s = loadSettings({
      ...base,
      Collab__Port: '9000',
      Collab__SaveDebounceMs: '500',
      Collab__SaveMaxDebounceMs: '3000',
      Collab__VersionIdleMinutes: '0.5',
      Collab__VersionMaxIntervalMinutes: '10',
      Collab__MaxConnectionMinutes: '15',
      Collab__MaxConnectionsPerUser: '20',
      Collab__MaxConnectionsPerUserPerDocument: '4',
      Collab__HeapGuardPercent: '60',
      Collab__ConversionTimeoutMs: '2500',
      Collab__ConversionThreads: '1',
      Collab__ReaderDebounceMs: '100',
      Collab__ReaderMaxWaitMs: '500',
      Collab__RenderCacheEntries: '20',
      Logging__Level: 'Warning',
    });
    expect(s).toMatchObject({
      port: 9000,
      saveDebounceMs: 500,
      saveMaxDebounceMs: 3000,
      versionIdleMs: 30_000,
      versionMaxIntervalMs: 600_000,
      maxConnectionMs: 900_000,
      maxConnectionsPerUser: 20,
      maxConnectionsPerUserPerDocument: 4,
      heapGuard: 0.6,
      conversionTimeoutMs: 2500,
      conversionThreads: 1,
      readerDebounceMs: 100,
      readerMaxWaitMs: 500,
      renderCacheEntries: 20,
      logLevel: 'warn',
    });
  });

  it('takes test faults only outside production', () => {
    expect([...loadSettings({ ...base, ARXTIC_COLLAB_TEST_FAULTS: 'reader-refresh, other' }).testFaults]).toEqual(['reader-refresh', 'other']);
    expect(loadSettings({ ...base, ARXTIC_COLLAB_TEST_FAULTS: 'reader-refresh', NODE_ENV: 'production' }).testFaults.size).toBe(0);
  });

  it.each([
    [{ Collab__TokenSecret: '' }, /Collab:TokenSecret is required/],
    [{ Collab__InternalSecret: undefined }, /Collab:InternalSecret is required/],
    [{ Collab__TokenSecret: 'short' }, /at least 32 bytes/],
    [{ Collab__InternalSecret: TOKEN }, /must be different/],
    [{ Collab__SaveDebounceMs: '0' }, /Collab:SaveDebounceMs/],
    [{ Collab__SaveDebounceMs: '20000' }, /SaveMaxDebounceMs must be at least/],
    [{ Collab__VersionIdleMinutes: 'soon' }, /Collab:VersionIdleMinutes/],
    [{ Collab__Port: '70000' }, /Collab:Port/],
    [{ Collab__ConversionThreads: '1.5' }, /Collab:ConversionThreads/],
    [{ Collab__MaxConnectionsPerUser: '0' }, /Collab:MaxConnectionsPerUser/],
    [{ Collab__MaxConnectionsPerUserPerDocument: 'many' }, /Collab:MaxConnectionsPerUserPerDocument/],
    [{ Collab__HeapGuardPercent: '99' }, /Collab:HeapGuardPercent/],
    [{ Collab__ReaderDebounceMs: '0' }, /Collab:ReaderDebounceMs/],
    [{ Collab__ReaderDebounceMs: '3000' }, /ReaderMaxWaitMs must be at least/],
    [{ Collab__RenderCacheEntries: 'lots' }, /Collab:RenderCacheEntries/],
    [{ Logging__Level: 'Loud' }, /Logging:Level/],
    [{ ConnectionStrings__Database: 'Host=h;Port=x' }, /Port/],
  ])('refuses %o', (override, message) => {
    expect(() => loadSettings({ ...base, ...override })).toThrow(message);
  });
});
