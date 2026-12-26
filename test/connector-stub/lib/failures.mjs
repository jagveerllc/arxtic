// @ts-check
// Failure injection (CONTRACTS C41.3): the next `times` matching calls fail as asked.

/**
 * @typedef {{ provider: string, path?: string, status: number, times: number, retryAfter?: number,
 *   delayMs?: number, body?: unknown }} Failure
 */

export function createFailures() {
  /** @type {Failure[]} */
  const pending = [];
  return {
    /** @param {Failure} failure */
    add(failure) {
      pending.push({ ...failure, times: Math.max(1, Math.floor(failure.times ?? 1)) });
    },
    /**
     * The failure for a call, used up by one; null when none matches. A failure's `path` matches the call's path,
     * whole (`/google/api/...`) or under its provider (`/api/...`), as a prefix.
     * @param {string} provider
     * @param {string} fullPath
     * @param {string} path
     */
    take(provider, fullPath, path) {
      const index = pending.findIndex(
        (f) => f.provider === provider && (!f.path || fullPath.startsWith(f.path) || path.startsWith(f.path)),
      );
      if (index < 0) return null;
      const failure = /** @type {Failure} */ (pending[index]);
      failure.times -= 1;
      if (failure.times <= 0) pending.splice(index, 1);
      return failure;
    },
    /** @param {string} [provider] */
    clear(provider) {
      for (let i = pending.length - 1; i >= 0; i--) if (!provider || pending[i]?.provider === provider) pending.splice(i, 1);
    },
  };
}
