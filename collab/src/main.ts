// Entry point: read the settings, start the service, stop gracefully on SIGTERM or SIGINT.
import { createRequire } from 'node:module';
import { ConversionPool } from './convert/pool.js';
import { Db } from './db.js';
import { handleInternalHttp, handlePublicHttp } from './internal.js';
import { createLogger, errorFields, logLine, routeConsole } from './log.js';
import { CollabService } from './service.js';
import { loadSettings, SettingsError } from './settings.js';
import { CollabMetrics, startTelemetry } from './telemetry.js';

let settings;
try {
  settings = loadSettings(process.env);
} catch (e) {
  if (!(e instanceof SettingsError)) throw e;
  process.stdout.write(logLine('error', `invalid configuration: ${e.message}`));
  process.exit(1);
}

const log = createLogger(settings.logLevel);
routeConsole(log);

process.on('unhandledRejection', (reason) => log.error('unhandled promise rejection', errorFields(reason)));
process.on('uncaughtException', (e) => {
  log.error('uncaught exception; exiting', errorFields(e));
  process.exit(1);
});

const db = new Db(settings.database, log);
// TLS or plain (SSL Mode Prefer), decided once before anything connects; a database that is down doesn't hold up
// the start (readiness waits for it).
const tls = await db.decideTls();
if (tls) log.info('database connection', { tls: tls === 'tls' });
const pool = new ConversionPool({
  script: new URL('./convert/worker.js', import.meta.url),
  size: settings.conversionThreads,
  timeoutMs: settings.conversionTimeoutMs,
  log,
});
// Before the service makes its instruments: they record into the meter provider registered here.
const { version } = createRequire(import.meta.url)('../package.json') as { version: string };
const telemetry = startTelemetry(settings.telemetry, version);
if (settings.telemetry.endpoint) log.info('exporting metrics', { protocol: settings.telemetry.protocol, serviceName: settings.telemetry.serviceName });
const service = new CollabService(settings, db, pool, log, handlePublicHttp, handleInternalHttp, new CollabMetrics());

for (const signal of ['SIGTERM', 'SIGINT'] as const) {
  process.once(signal, () => {
    service
      .shutdown(signal)
      .then(() => telemetry.shutdown().catch((e: unknown) => log.warn('exporting the last metrics failed', errorFields(e))))
      .then(
        () => process.exit(0),
        (e) => {
          log.error('shutdown failed', errorFields(e));
          process.exit(1);
        },
      );
  });
}

const { port, internalPort } = await service.listen();
log.info('listening', {
  port,
  internalPort,
  version,
  node: process.version,
  saveDebounceMs: settings.saveDebounceMs,
  saveMaxDebounceMs: settings.saveMaxDebounceMs,
  database: `${settings.database.host}:${settings.database.port}/${settings.database.database ?? ''}`,
});
