import type { DeviceDrafts } from '@jagveerllc/platform/auth';

export interface DraftEntry<T> {
  name: string;
  value: T;
}

/**
 * Each write gets its own name. A tab can retire what it sent without reading or replacing any
 * other tab's data, even when closing offline (the last write must be synchronous).
 *
 * DeviceDrafts owns the account and instance scope, expiry and sign-out. It doesn't expose a list
 * operation, so discover candidate names by the editor's suffix only. Values are read exclusively
 * through DeviceDrafts, including when a candidate belongs to a different account.
 */
export class DraftEntries {
  constructor(
    private readonly drafts: DeviceDrafts,
    private readonly keys: () => string[] = () => Object.keys(window.localStorage)
  ) {}

  list<T>(base: string): DraftEntry<T>[] {
    // A previous version kept one value at the base name. Leave it there until handled.
    const names = new Set([base]);
    const prefix = base + '.entry.';
    try {
      for (const key of this.keys()) {
        const start = key.length - prefix.length - 32;
        if (start >= 0 && key.startsWith(prefix, start) && /^[a-f0-9]{32}$/.test(key.slice(-32)))
          names.add(key.slice(start));
      }
    } catch {
      // Browsers may deny access to local storage.
    }
    const entries: DraftEntry<T>[] = [];
    for (const name of names) {
      const entry = this.drafts.read<T>(name);
      if (entry) entries.push({ name, value: entry.value });
    }
    return entries;
  }

  append<T>(base: string, value: T): DraftEntry<T> | null {
    const id = Array.from(crypto.getRandomValues(new Uint8Array(16)), (v) =>
      v.toString(16).padStart(2, '0')
    ).join('');
    const name = base + '.entry.' + id;
    this.drafts.write(name, value);
    // Storage can refuse the write. Never discard the previous copy before verifying this one.
    return this.drafts.read(name) ? { name, value } : null;
  }
}
