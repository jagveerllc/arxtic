import type { ResolvedBlock } from '@arxtic/doc-core';
import { describe, expect, it } from 'vitest';
import { UNDO_MS, UndoMemory } from '../../src/undo.js';

const block = (id: string, text = id) => ({ id, before: text }) as unknown as ResolvedBlock;
const resolve = (userId: string, ...blocks: ResolvedBlock[]) => ({ documentId: 'd', suggestionId: 's', userId, blocks });

describe('UndoMemory', () => {
  it('answers with the last resolve of each block, newest first', () => {
    const memory = new UndoMemory();
    memory.remember(resolve('ann', block('a', 'old'), block('b')), 1);
    memory.remember(resolve('ann', block('a', 'new'), block('c')), 2);
    expect(memory.recall('d', 's', 'ann', ['a', 'b'], 3)).toEqual([block('a', 'new'), block('b')]);
    expect(memory.recall('d', 's', 'ann', ['a', 'x'], 3)).toEqual([block('a', 'new')]);
    expect(memory.recall('other', 's', 'ann', ['a'], 3)).toEqual([]);
  });

  it('leaves out what someone else resolved last, and what is too old', () => {
    const memory = new UndoMemory();
    memory.remember(resolve('ann', block('a'), block('b')), 1);
    memory.remember(resolve('ben', block('a')), 2);
    expect(memory.recall('d', 's', 'ann', ['a', 'b'], 3)).toEqual([block('b')]);
    expect(memory.recall('d', 's', 'ann', ['b'], UNDO_MS + 1)).toEqual([]);
  });

  it('keeps a limited number', () => {
    const memory = new UndoMemory();
    for (let i = 0; i <= 200; i++) memory.remember(resolve('ann', block(`b${i}`)), 1);
    expect(memory.recall('d', 's', 'ann', ['b0'], 1)).toEqual([]);
    expect(memory.recall('d', 's', 'ann', ['b1'], 1)).toHaveLength(1);
  });
});
