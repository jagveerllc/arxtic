// The collab service's settings (CONTRACTS C13), from environment variables named like the backend's
// configuration keys (`Section__Key`). Every one is documented in docs/configuration.md.
import { ConnectionStringError, databaseSettings, type DatabaseSettings } from './npgsql.js';
import type { LogLevel } from './log.js';
import type { TelemetryProtocol, TelemetrySettings } from './telemetry.js';

export interface Settings {
  /** WebSockets (`/collab`) and health checks. */
  port: number;
  /** The internal API, on its own port so a NetworkPolicy can admit only the API and the worker (C7). */
  internalPort: number;
  host: string;
  database: DatabaseSettings;
  /** HS256 key for collab tokens: the UTF-8 bytes of `Collab__TokenSecret`, as the API signs with. */
  tokenSecret: Uint8Array;
  internalSecret: string;
  saveDebounceMs: number;
  saveMaxDebounceMs: number;
  versionIdleMs: number;
  versionMaxIntervalMs: number;
  maxConnectionMs: number;
  /** Open WebSocket connections one user may have, in all and to one document. */
  maxConnectionsPerUser: number;
  maxConnectionsPerUserPerDocument: number;
  /** Above this share of the heap, no more documents are loaded and documents don't grow (0 to 1). */
  heapGuard: number;
  conversionTimeoutMs: number;
  conversionThreads: number;
  /** A reader document is refreshed this long after its full document stops changing, and at most this long
   *  after the first change waiting (C18.3). */
  readerDebounceMs: number;
  readerMaxWaitMs: number;
  /** Public renders kept in memory (C21). */
  renderCacheEntries: number;
  logLevel: LogLevel;
  /** Metrics over OTLP (Telemetry:*, as the API's): off without an endpoint. */
  telemetry: TelemetrySettings;
  /**
   * Faults the integration tests inject (`ARXTIC_COLLAB_TEST_FAULTS`, comma-separated: `reader-refresh`). Not a
   * setting: ignored when NODE_ENV is production, as in the image.
   */
  testFaults: ReadonlySet<string>;
}

export class SettingsError extends Error {}

/** HS256 wants a key at least as long as its hash; the API enforces the same (CollabOptions.MinSecretBytes). */
export const MIN_SECRET_BYTES = 32;

const LOG_LEVELS: Record<string, LogLevel> = {
  trace: 'debug',
  debug: 'debug',
  information: 'info',
  info: 'info',
  warning: 'warn',
  warn: 'warn',
  error: 'error',
  critical: 'error',
};

type Env = Record<string, string | undefined>;

function number(env: Env, key: string, fallback: number, opts: { integer?: boolean; min?: number; max?: number } = {}): number {
  const raw = env[key]?.trim();
  if (!raw) return fallback;
  const n = Number(raw);
  const min = opts.min ?? 0;
  if (!Number.isFinite(n) || (opts.integer && !Number.isInteger(n)) || n <= 0 || n < min || (opts.max !== undefined && n > opts.max)) {
    const kind = opts.integer ? 'a whole number' : 'a number';
    const range = opts.max !== undefined ? `between ${Math.max(min, 1)} and ${opts.max}` : `greater than ${min}`;
    throw new SettingsError(`${key.replace(/__/g, ':')} must be ${kind} ${range}, not '${raw}'.`);
  }
  return n;
}

function secret(env: Env, key: string): string {
  const value = env[key] ?? '';
  const name = key.replace(/__/g, ':');
  if (!value.trim()) throw new SettingsError(`${name} is required: the same value the API has.`);
  if (Buffer.byteLength(value, 'utf8') < MIN_SECRET_BYTES) throw new SettingsError(`${name} must be at least ${MIN_SECRET_BYTES} bytes long.`);
  return value;
}

const PROTOCOLS: Record<string, TelemetryProtocol> = { grpc: 'Grpc', httpprotobuf: 'HttpProtobuf' };

/** Telemetry:* with the API's rules (TelemetryOptionsValidator); the service is `arxtic-collab` unless named. */
function telemetry(env: Env): TelemetrySettings {
  const raw = env['Telemetry__OtlpEndpoint']?.trim() ?? '';
  let endpoint: string | null = null;
  if (raw) {
    let url: URL | null = null;
    try {
      url = new URL(raw);
    } catch {
      // Reported below.
    }
    if (!url || (url.protocol !== 'http:' && url.protocol !== 'https:') || url.username || url.password) {
      throw new SettingsError('Telemetry:OtlpEndpoint must be an absolute http or https URL without credentials, such as http://otel-collector:4317.');
    }
    endpoint = raw;
  }
  const protocolRaw = env['Telemetry__OtlpProtocol']?.trim() || 'Grpc';
  const protocol = PROTOCOLS[protocolRaw.toLowerCase()];
  if (!protocol) throw new SettingsError(`Telemetry:OtlpProtocol must be Grpc or HttpProtobuf, not '${protocolRaw}'.`);
  const serviceName = env['Telemetry__ServiceName']?.trim() || 'arxtic-collab';
  if (serviceName.length > 100) throw new SettingsError('Telemetry:ServiceName must be at most 100 characters.');
  return { endpoint, protocol, serviceName };
}

/** Reads and checks the settings; throws SettingsError with a message naming the setting. */
export function loadSettings(env: Env): Settings {
  const tokenSecret = secret(env, 'Collab__TokenSecret');
  const internalSecret = secret(env, 'Collab__InternalSecret');
  if (tokenSecret === internalSecret) {
    throw new SettingsError('Collab:InternalSecret and Collab:TokenSecret must be different values.');
  }

  let database: DatabaseSettings;
  try {
    database = databaseSettings(env);
  } catch (e) {
    if (e instanceof ConnectionStringError) throw new SettingsError(e.message);
    throw e;
  }

  const levelRaw = env['Logging__Level']?.trim();
  const logLevel = levelRaw ? LOG_LEVELS[levelRaw.toLowerCase()] : 'info';
  if (!logLevel) throw new SettingsError(`Logging:Level must be Debug, Information, Warning or Error, not '${levelRaw}'.`);

  const saveDebounceMs = number(env, 'Collab__SaveDebounceMs', 2000, { integer: true });
  const saveMaxDebounceMs = number(env, 'Collab__SaveMaxDebounceMs', 10_000, { integer: true });
  if (saveMaxDebounceMs < saveDebounceMs) {
    throw new SettingsError('Collab:SaveMaxDebounceMs must be at least Collab:SaveDebounceMs.');
  }
  const minute = 60_000;

  const maxConnectionsPerUser = number(env, 'Collab__MaxConnectionsPerUser', 50, { integer: true, max: 10_000 });
  const maxConnectionsPerUserPerDocument = number(env, 'Collab__MaxConnectionsPerUserPerDocument', 10, { integer: true, max: 10_000 });
  const heapGuardPercent = number(env, 'Collab__HeapGuardPercent', 70, { max: 95 });

  const readerDebounceMs = number(env, 'Collab__ReaderDebounceMs', 300, { integer: true, max: 60_000 });
  const readerMaxWaitMs = number(env, 'Collab__ReaderMaxWaitMs', 2000, { integer: true, max: 600_000 });
  if (readerMaxWaitMs < readerDebounceMs) throw new SettingsError('Collab:ReaderMaxWaitMs must be at least Collab:ReaderDebounceMs.');

  const port = number(env, 'Collab__Port', 8080, { integer: true, max: 65535 });
  const internalPort = number(env, 'Collab__InternalPort', 8081, { integer: true, max: 65535 });
  if (port === internalPort) throw new SettingsError('Collab:InternalPort must differ from Collab:Port.');

  return {
    port,
    internalPort,
    host: '0.0.0.0',
    database,
    tokenSecret: new TextEncoder().encode(tokenSecret),
    internalSecret,
    saveDebounceMs,
    saveMaxDebounceMs,
    versionIdleMs: Math.round(number(env, 'Collab__VersionIdleMinutes', 5) * minute),
    versionMaxIntervalMs: Math.round(number(env, 'Collab__VersionMaxIntervalMinutes', 30) * minute),
    maxConnectionMs: Math.round(number(env, 'Collab__MaxConnectionMinutes', 60) * minute),
    maxConnectionsPerUser,
    maxConnectionsPerUserPerDocument,
    heapGuard: heapGuardPercent / 100,
    conversionTimeoutMs: number(env, 'Collab__ConversionTimeoutMs', 10_000, { integer: true }),
    conversionThreads: number(env, 'Collab__ConversionThreads', 2, { integer: true, max: 16 }),
    readerDebounceMs,
    readerMaxWaitMs,
    renderCacheEntries: number(env, 'Collab__RenderCacheEntries', 200, { integer: true, max: 100_000 }),
    logLevel,
    telemetry: telemetry(env),
    testFaults:
      env['NODE_ENV'] === 'production'
        ? new Set()
        : new Set((env['ARXTIC_COLLAB_TEST_FAULTS'] ?? '').split(',').map((f) => f.trim()).filter(Boolean)),
  };
}
