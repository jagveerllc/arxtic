// @ts-check
// Determinism (CONTRACTS C41.3): IDs, SHAs, versions, timestamps and Slack-style `ts` values come from counters and a
// fixed clock base, so two runs of the same scenario see the same values. Expiry of OAuth tokens uses real time.
import { createHash } from 'node:crypto';

/** 2026-01-01T00:00:00Z: every stub timestamp counts from here. */
export const CLOCK_BASE_MS = Date.UTC(2026, 0, 1);

export function createClock() {
  let ticks = 0;
  /** @type {Map<string, number>} */
  const counters = new Map();
  return {
    /** The next timestamp, one second after the previous one, in milliseconds. */
    nextMs() {
      ticks += 1;
      return CLOCK_BASE_MS + ticks * 1000;
    },
    /** The next timestamp as ISO 8601. */
    nextIso() {
      return new Date(this.nextMs()).toISOString();
    },
    /** The next timestamp as Slack writes `ts`: seconds, a dot, six digits. */
    nextTs() {
      const ms = this.nextMs();
      return `${Math.floor(ms / 1000)}.${String(ms % 1000).padStart(3, '0')}000`;
    },
    /**
     * The next ID with a prefix: `prefix1`, `prefix2`, ...
     * @param {string} prefix
     */
    nextId(prefix) {
      const n = (counters.get(prefix) ?? 0) + 1;
      counters.set(prefix, n);
      return `${prefix}${n}`;
    },
    /**
     * A 40-character hex SHA, as git writes them, for a seed and the next counter value.
     * @param {string} seed
     */
    nextSha(seed) {
      return createHash('sha1').update(`${seed}:${this.nextId(`sha:${seed}:`)}`).digest('hex');
    },
    reset() {
      ticks = 0;
      counters.clear();
    },
  };
}

/** @typedef {ReturnType<typeof createClock>} Clock */
