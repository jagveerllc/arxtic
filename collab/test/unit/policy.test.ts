// Small guards: the heap guard's window, the mark policy's repair count and registry load (C20.3), and the full-state
// encoding cache.
import { describe, expect, it } from 'vitest';
import * as Y from 'yjs';
import { encodedState } from '../../src/encoding.js';
import { HEAP_WINDOW_MS, HeapGauge } from '../../src/guards.js';
import { MAX_REPAIRS_PER_MINUTE, Registry, RepairCount } from '../../src/marks.js';
import { markName } from '../../src/updates.js';

describe('the heap guard (C7)', () => {
  const gauge = (samples: number[]) => {
    let t = 0;
    let i = 0;
    const g = new HeapGauge(() => samples[Math.min(i++, samples.length - 1)]!, () => t);
    return { g, tick: (ms: number) => (t += ms) };
  };

  it('averages over a short window: a moment of garbage past the guard refuses nothing', () => {
    const { g, tick } = gauge([0.5, 0.5, 0.5, 0.75, 0.5]);
    for (let k = 0; k < 3; k++) {
      expect(g.over(0.7, 0.85).over).toBe(false);
      tick(200);
    }
    expect(g.over(0.7, 0.85).over).toBe(false); // 0.75 for an instant
    tick(200);
    expect(g.over(0.7, 0.85).over).toBe(false);
  });

  it('refuses once the heap stays past the guard, and frees again when it falls', () => {
    const { g, tick } = gauge([0.5, 0.8, 0.8, 0.8, 0.8, 0.8, 0.8, 0.8, 0.8, 0.8, 0.8, 0.8, 0.5]);
    const seen: boolean[] = [];
    for (let k = 0; k < 12; k++) {
      seen.push(g.over(0.7, 0.85).over);
      tick(200);
    }
    expect(seen[1]).toBe(false);
    expect(seen.at(-1)).toBe(true);
    // The next reading is 0.5 (a collection ran): free at once, though the window's mean is still past the guard.
    expect(g.over(0.7, 0.85).over).toBe(false);
  });

  it('refuses at once past the ceiling, and forgets samples older than the window', () => {
    const { g, tick } = gauge([0.5, 0.9, 0.5]);
    expect(g.over(0.7, 0.85).over).toBe(false);
    tick(150);
    expect(g.over(0.7, 0.85)).toEqual({ over: true, share: 0.9 });
    // Old samples leave the window: a heap back to normal frees at once.
    tick(HEAP_WINDOW_MS * 2);
    expect(g.over(0.7, 0.95).over).toBe(false);
  });
});

describe('the mark policy: repairs per connection, the registry (C20.3)', () => {
  it(`closes past ${MAX_REPAIRS_PER_MINUTE} a minute, and forgets older ones`, () => {
    let t = 0;
    const count = new RepairCount(() => t);
    for (let k = 0; k < MAX_REPAIRS_PER_MINUTE; k++) {
      expect(count.note()).toBe(false);
      t += 1000;
    }
    expect(count.note()).toBe(true);
    t += 61_000;
    expect(count.note()).toBe(false);
  });

  it("loads a person suggestion's stored resolution, so only its author may write it after a reload", () => {
    const [ada, mine, open, stray] = ['a', 'b', 'c', 'd'].map((c) => `${c.repeat(8)}-0000-4000-8000-000000000000`) as [string, string, string, string];
    const registry = Registry.load(
      [
        { id: mine, kind: 'PersonSuggestionResolved', userId: null, mode: null },
        { id: mine, kind: 'PersonSuggestion', userId: ada, mode: null },
        { id: open, kind: 'PersonSuggestion', userId: ada, mode: null },
        // A resolution with no registration (a row from elsewhere) registers nothing.
        { id: stray, kind: 'PersonSuggestionResolved', userId: null, mode: null },
      ],
      new Y.Doc(),
    );
    expect(registry.personOf(mine)).toBe(ada);
    expect(registry.isResolvedPerson(mine)).toBe(true);
    expect(registry.isResolvedPerson(open)).toBe(false);
    expect(registry.personOf(stray)).toBeUndefined();
    expect(registry.isResolvedPerson(stray)).toBe(false);
    expect(registry.isPendingPatch(stray)).toBe(false);
  });

  it('reads mark names as doc-core does', () => {
    expect(markName('comment--AbCdEf12')).toBe('comment');
    expect(markName('suggestionInsert--abcdefgh')).toBe('suggestionInsert');
    expect(markName('suggestionInsert')).toBe('suggestionInsert');
    expect(markName('comment--short')).toBe('comment--short');
  });
});

describe('the full-state encoding cache', () => {
  it('encodes once until the document changes, never inside a transaction, and after any transaction again', () => {
    const doc = new Y.Doc();
    doc.getText('t').insert(0, 'hello');
    const first = encodedState(doc);
    expect(encodedState(doc)).toBe(first);
    doc.transact(() => {
      doc.getText('t').insert(5, ' world');
      expect(encodedState(doc)).not.toBe(first);
      expect(Y.decodeUpdate(encodedState(doc)).structs.length).toBeGreaterThan(0);
    });
    const second = encodedState(doc);
    expect(second).not.toBe(first);
    const copy = new Y.Doc();
    Y.applyUpdate(copy, second);
    expect(copy.getText('t').toString()).toBe('hello world');
    // An update waiting for a missing dependency changes the encoding (it is included) without an `update` event.
    const other = new Y.Doc();
    other.getText('t').insert(0, 'a');
    const sv = Y.encodeStateVector(other);
    other.getText('t').insert(1, 'b');
    const later = Y.encodeStateAsUpdate(other, sv);
    const before = encodedState(doc);
    Y.applyUpdate(doc, later);
    expect(encodedState(doc)).not.toBe(before);
    expect(encodedState(doc).byteLength).toBeGreaterThan(before.byteLength);
  });
});
