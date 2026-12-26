// The database connection, read the way the backend reads it (CONTRACTS C4): `ConnectionStrings__Database` in
// Npgsql's keyword format, or else the `Database__*` parts. One secret serves both services.
import { readFileSync } from 'node:fs';
import type { ConnectionOptions } from 'node:tls';

/** Npgsql's SSL modes, lower case. `prefer` (Npgsql's default) tries TLS and falls back to plain TCP. */
export type SslMode = 'disable' | 'allow' | 'prefer' | 'require' | 'verify-ca' | 'verify-full';

export interface DatabaseSettings {
  host: string;
  port: number;
  database: string | undefined;
  user: string | undefined;
  password: string | undefined;
  sslMode: SslMode;
  /** PEM CA bundle for verify-ca and verify-full (Npgsql `Root Certificate`), already read from its file. */
  rootCertificate: string | undefined;
  maxPoolSize: number;
  connectTimeoutMs: number;
  commandTimeoutMs: number;
}

export class ConnectionStringError extends Error {}

/** Collab keeps fewer connections than Npgsql's default of 100: one process, short transactions. */
export const DEFAULT_MAX_POOL_SIZE = 10;

const SSL_MODES: Record<string, SslMode> = {
  disable: 'disable',
  allow: 'allow',
  prefer: 'prefer',
  require: 'require',
  verifyca: 'verify-ca',
  verifyfull: 'verify-full',
};

// Npgsql keyword synonyms, compared without case, spaces or underscores.
const KEYS: Record<string, keyof RawKeys> = {
  host: 'host',
  server: 'host',
  port: 'port',
  database: 'database',
  db: 'database',
  username: 'user',
  user: 'user',
  userid: 'user',
  uid: 'user',
  password: 'password',
  psw: 'password',
  pwd: 'password',
  sslmode: 'sslMode',
  rootcertificate: 'rootCertificate',
  maxpoolsize: 'maxPoolSize',
  maximumpoolsize: 'maxPoolSize',
  timeout: 'timeout',
  commandtimeout: 'commandTimeout',
};

interface RawKeys {
  host?: string;
  port?: string;
  database?: string;
  user?: string;
  password?: string;
  sslMode?: string;
  rootCertificate?: string;
  maxPoolSize?: string;
  timeout?: string;
  commandTimeout?: string;
}

const normalizeKey = (key: string) => key.toLowerCase().replace(/[\s_]/g, '');

/**
 * Splits an Npgsql connection string into keys and values: `key=value` pairs separated by `;`, where a value may
 * be quoted with `"` or `'` (a doubled quote inside is one quote) to hold `;` or `=`.
 */
export function parseConnectionString(cs: string): Map<string, string> {
  const out = new Map<string, string>();
  let i = 0;
  while (i < cs.length) {
    const eq = cs.indexOf('=', i);
    if (eq < 0) {
      if (cs.slice(i).trim()) throw new ConnectionStringError('ConnectionStrings:Database has a part without "=".');
      break;
    }
    const key = normalizeKey(cs.slice(i, eq));
    let j = eq + 1;
    while (j < cs.length && (cs[j] === ' ' || cs[j] === '\t')) j++;
    let value = '';
    const quote = cs[j];
    if (quote === '"' || quote === "'") {
      j++;
      for (;;) {
        if (j >= cs.length) throw new ConnectionStringError('ConnectionStrings:Database has an unterminated quoted value.');
        if (cs[j] === quote) {
          if (cs[j + 1] === quote) {
            value += quote;
            j += 2;
            continue;
          }
          j++;
          break;
        }
        value += cs[j];
        j++;
      }
      while (j < cs.length && cs[j] !== ';') {
        if (cs[j] !== ' ' && cs[j] !== '\t') throw new ConnectionStringError('ConnectionStrings:Database has text after a quoted value.');
        j++;
      }
    } else {
      const end = cs.indexOf(';', j);
      value = (end < 0 ? cs.slice(j) : cs.slice(j, end)).trim();
      j = end < 0 ? cs.length : end;
    }
    if (key) out.set(key, value);
    i = j + 1;
  }
  return out;
}

function positiveInt(value: string | undefined, name: string, fallback: number): number {
  if (value === undefined || value.trim() === '') return fallback;
  const n = Number(value);
  if (!Number.isInteger(n) || n < 1) throw new ConnectionStringError(`${name} must be a whole number of 1 or more, not '${value}'.`);
  return n;
}

function sslMode(value: string | undefined, name: string): SslMode {
  if (value === undefined || value.trim() === '') return 'prefer';
  const mode = SSL_MODES[normalizeKey(value).replace(/-/g, '')];
  if (!mode) throw new ConnectionStringError(`${name} must be Disable, Allow, Prefer, Require, VerifyCA or VerifyFull, not '${value}'.`);
  return mode;
}

/** `host`, `host:port` or a comma-separated list of hosts (the first is used, as one collab replica needs one). */
function hostAndPort(value: string): { host: string; port?: string } {
  const first = value.split(',')[0]!.trim();
  const m = /^(\[[^\]]+\]|[^:]+)(?::(\d+))?$/.exec(first);
  if (!m) return { host: first };
  return { host: m[1]!.replace(/^\[|\]$/g, ''), port: m[2] };
}

function build(raw: RawKeys, source: string, poolSizeOverride: string | undefined, poolSizeName: string): DatabaseSettings {
  if (!raw.host) throw new ConnectionStringError(`${source} needs a host.`);
  const { host, port: inlinePort } = hostAndPort(raw.host);
  const mode = sslMode(raw.sslMode, `${source} SSL Mode`);
  let rootCertificate: string | undefined;
  if (raw.rootCertificate) {
    try {
      rootCertificate = readFileSync(raw.rootCertificate, 'utf8');
    } catch (e) {
      throw new ConnectionStringError(`${source} Root Certificate '${raw.rootCertificate}' can't be read: ${(e as Error).message}`);
    }
  }
  return {
    host,
    port: positiveInt(raw.port ?? inlinePort, `${source} Port`, 5432),
    database: raw.database || raw.user || undefined,
    user: raw.user || undefined,
    password: raw.password || undefined,
    sslMode: mode,
    rootCertificate,
    maxPoolSize: positiveInt(poolSizeOverride ?? raw.maxPoolSize, poolSizeName, DEFAULT_MAX_POOL_SIZE),
    connectTimeoutMs: positiveInt(raw.timeout, `${source} Timeout`, 15) * 1000,
    commandTimeoutMs: positiveInt(raw.commandTimeout, `${source} Command Timeout`, 30) * 1000,
  };
}

/**
 * The database settings from the environment: `ConnectionStrings__Database` when set (keys the service doesn't
 * use are ignored), else `Database__Host`, `__Port`, `__Name`, `__Username`, `__Password` and `__SslMode`.
 * `Database__MaxPoolSize` applies to both, as in the backend.
 */
export function databaseSettings(env: Record<string, string | undefined>): DatabaseSettings {
  const poolSize = env['Database__MaxPoolSize']?.trim() || undefined;
  const cs = env['ConnectionStrings__Database']?.trim();
  if (cs) {
    const raw: RawKeys = {};
    for (const [key, value] of parseConnectionString(cs)) {
      const name = KEYS[key];
      if (name) raw[name] = value;
    }
    return build(raw, 'ConnectionStrings:Database', poolSize, 'Database:MaxPoolSize');
  }
  if (!env['Database__Host']?.trim()) {
    throw new ConnectionStringError('Set ConnectionStrings__Database, or Database__Host and the other Database__* parts.');
  }
  return build(
    {
      host: env['Database__Host'].trim(),
      port: env['Database__Port'],
      database: env['Database__Name'],
      user: env['Database__Username'],
      password: env['Database__Password'],
      sslMode: env['Database__SslMode'],
    },
    'Database',
    poolSize,
    'Database:MaxPoolSize',
  );
}

/** The node-postgres `ssl` option for a mode; `prefer` starts with TLS (see Db for the fallback). */
export function tlsOptions(settings: DatabaseSettings): false | ConnectionOptions {
  switch (settings.sslMode) {
    case 'disable':
    case 'allow':
      return false;
    case 'prefer':
    case 'require':
      // Npgsql encrypts without validating the certificate in these modes.
      return { rejectUnauthorized: false };
    case 'verify-ca':
      return { rejectUnauthorized: true, ca: settings.rootCertificate, checkServerIdentity: () => undefined };
    case 'verify-full':
      return { rejectUnauthorized: true, ca: settings.rootCertificate };
  }
}
