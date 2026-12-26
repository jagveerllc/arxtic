import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { KeyedLock } from '../../src/locks.js';
import { VersionPolicy } from '../../src/versions.js';
import { EditLog } from '../../src/edits.js';

describe('automatic version policy', () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  const minute = 60_000;

  it('is due after the idle time without edits, with everyone who edited', () => {
    const due: string[] = [];
    const policy = new VersionPolicy(5 * minute, 30 * minute, (id) => due.push(id));
    policy.noteEdit('d1', 'ada');
    vi.advanceTimersByTime(4 * minute);
    policy.noteEdit('d1', 'grace');
    vi.advanceTimersByTime(4 * minute);
    expect(due).toEqual([]);
    vi.advanceTimersByTime(minute);
    expect(due).toEqual(['d1']);
    expect(policy.takeEditors('d1').sort()).toEqual(['ada', 'grace']);
    expect(policy.takeEditors('d1')).toEqual([]);
  });

  it('takes editors back that a version could not record, and is due again after the idle time', () => {
    const due: string[] = [];
    const policy = new VersionPolicy(5 * minute, 30 * minute, (id) => due.push(id));
    policy.noteEdit('d1', 'ada');
    vi.advanceTimersByTime(5 * minute);
    expect(due).toEqual(['d1']);
    const editors = policy.takeEditors('d1');
    // Recording it failed: they go back, and the next one holds their edits.
    policy.restoreEditors('d1', editors);
    vi.advanceTimersByTime(5 * minute - 1);
    expect(due).toEqual(['d1']);
    vi.advanceTimersByTime(1);
    expect(due).toEqual(['d1', 'd1']);
    expect(policy.takeEditors('d1')).toEqual(['ada']);
  });

  it('is due at the interval while editing never pauses, then starts a new window', () => {
    const due: string[] = [];
    const policy = new VersionPolicy(5 * minute, 30 * minute, (id) => {
      due.push(id);
      policy.takeEditors(id);
    });
    for (let t = 0; t < 29; t++) {
      policy.noteEdit('d1', 'ada');
      vi.advanceTimersByTime(minute);
    }
    expect(due).toEqual([]);
    policy.noteEdit('d1', 'ada');
    vi.advanceTimersByTime(minute);
    expect(due).toEqual(['d1']);
    // Editing goes on: the next one is due at most 30 minutes later.
    for (let t = 0; t < 30; t++) {
      policy.noteEdit('d1', 'ada');
      vi.advanceTimersByTime(minute);
    }
    expect(due).toEqual(['d1', 'd1']);
  });

  it('closes the window when another version takes the editors', () => {
    const due: string[] = [];
    const policy = new VersionPolicy(5 * minute, 30 * minute, (id) => due.push(id));
    policy.noteEdit('d1', 'ada');
    expect(policy.takeEditors('d1')).toEqual(['ada']);
    vi.advanceTimersByTime(60 * minute);
    expect(due).toEqual([]);
    expect(policy.takeEditors('d1')).toEqual([]);
  });

  it('keeps windows per document, forgets deleted ones, and lists pending ones on shutdown', () => {
    const due: string[] = [];
    const policy = new VersionPolicy(5 * minute, 30 * minute, (id) => due.push(id));
    policy.noteEdit('d1', 'ada');
    policy.noteEdit('d2', 'ada');
    policy.forget('d2');
    policy.stop();
    vi.advanceTimersByTime(60 * minute);
    expect(due).toEqual([]);
    expect(policy.documents()).toEqual(['d1']);
  });
});

describe('edit log', () => {
  it('keeps the latest edit until a store takes it, and puts back a failed one unless a newer arrived', () => {
    const log = new EditLog();
    log.record('d1', 'ada', new Date(1000));
    log.record('d1', 'grace', new Date(2000));
    const taken = log.take('d1');
    expect(taken).toEqual({ userId: 'grace', at: new Date(2000) });
    expect(log.take('d1')).toBeNull();
    log.restore('d1', taken!);
    expect(log.take('d1')).toEqual(taken);
    log.record('d1', 'ada', new Date(3000));
    log.restore('d1', taken!);
    expect(log.take('d1')!.userId).toBe('ada');
  });
});

describe('keyed lock', () => {
  it('runs one operation per key at a time, in order, and survives failures', async () => {
    const lock = new KeyedLock();
    const order: string[] = [];
    const op = (name: string, ms: number, fail = false) => async () => {
      order.push(`${name}:start`);
      await new Promise((r) => setTimeout(r, ms));
      order.push(`${name}:end`);
      if (fail) throw new Error(name);
      return name;
    };
    const a = lock.run('k', op('a', 30, true));
    const b = lock.run('k', op('b', 5));
    const c = lock.run('other', op('c', 1));
    await expect(a).rejects.toThrow('a');
    await expect(b).resolves.toBe('b');
    await expect(c).resolves.toBe('c');
    expect(order.indexOf('a:end')).toBeLessThan(order.indexOf('b:start'));
    expect(order.indexOf('c:start')).toBeLessThan(order.indexOf('a:end'));
    await lock.idle();
  });
});
