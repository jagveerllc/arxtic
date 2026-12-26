// Structured logs: one JSON object per line on stdout, with `time`, `severity` as log services name it, and `message`,
// like the API's. An operator's alert reads the severity: `error` is something broken that doesn't mend itself, `warn`
// something that failed and is tried again. Never log tokens, secrets or document content.
import { format } from 'node:util';

export type LogLevel = 'debug' | 'info' | 'warn' | 'error';

const RANK: Record<LogLevel, number> = { debug: 10, info: 20, warn: 30, error: 40 };
const SEVERITY: Record<LogLevel, string> = { debug: 'DEBUG', info: 'INFO', warn: 'WARNING', error: 'ERROR' };

export type Fields = Record<string, unknown>;

export interface Logger {
  debug(message: string, fields?: Fields): void;
  info(message: string, fields?: Fields): void;
  warn(message: string, fields?: Fields): void;
  error(message: string, fields?: Fields): void;
}

/** An Error as loggable fields (name, message, code and the stack), never the raw object. */
export function errorFields(e: unknown): Fields {
  if (e instanceof Error) {
    const code = (e as { code?: unknown }).code;
    return { error: { name: e.name, message: e.message, ...(code !== undefined ? { code } : {}), stack: e.stack } };
  }
  return { error: { message: String(e) } };
}

/** One line of the log. A field can't take the place of its time, severity or message. */
export function logLine(level: LogLevel, message: string, fields?: Fields): string {
  const head = { time: new Date().toISOString(), severity: SEVERITY[level] };
  try {
    return JSON.stringify({ ...head, ...fields, ...head, message }) + '\n';
  } catch {
    return JSON.stringify({ ...head, message, note: 'fields could not be serialized' }) + '\n';
  }
}

export function createLogger(level: LogLevel, write: (line: string) => void = (l) => process.stdout.write(l)): Logger {
  const min = RANK[level];
  const emit = (lvl: LogLevel, message: string, fields?: Fields) => {
    if (RANK[lvl] >= min) write(logLine(lvl, message, fields));
  };
  return {
    debug: (m, f) => emit('debug', m, f),
    info: (m, f) => emit('info', m, f),
    warn: (m, f) => emit('warn', m, f),
    error: (m, f) => emit('error', m, f),
  };
}

/**
 * Sends what libraries print with `console.*` (Hocuspocus logs hook and store errors that way) through the
 * logger, so every line on stdout stays JSON.
 */
export function routeConsole(log: Logger): void {
  const forward = (lvl: LogLevel) => (...args: unknown[]) => {
    const error = args.find((a) => a instanceof Error);
    const text = args.filter((a) => a !== error).map((a) => (typeof a === 'string' ? a : format('%o', a))).join(' ');
    log[lvl](text || 'library error', { source: 'console', ...(error ? errorFields(error) : {}) });
  };
  console.log = forward('info');
  console.info = forward('info');
  console.debug = forward('debug');
  console.warn = forward('warn');
  console.error = forward('error');
}
