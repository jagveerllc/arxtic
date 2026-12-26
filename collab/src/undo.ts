// Accepts and rejects people can still take back (C7): the blocks each changed, kept in memory for a few minutes. After a
// restart, or once they have made room for others, an undo is refused and the version history remains.
import type { ResolvedBlock } from '@arxtic/doc-core';

export const UNDO_MS = 5 * 60_000;
const MAX_RESOLVES = 200;

interface Resolve {
  documentId: string;
  suggestionId: string;
  userId: string;
  at: number;
  blocks: ResolvedBlock[];
}

export class UndoMemory {
  /** Newest first. */
  private resolves: Resolve[] = [];

  remember(resolve: Omit<Resolve, 'at'>, now = Date.now()): void {
    if (!resolve.blocks.length) return;
    this.resolves = [{ ...resolve, at: now }, ...this.recent(now)].slice(0, MAX_RESOLVES);
  }

  /** What `userId` did to these blocks of a suggestion, newest first, where nobody resolved them after that. */
  recall(documentId: string, suggestionId: string, userId: string, blocks: readonly string[], now = Date.now()): ResolvedBlock[] {
    const wanted = new Set(blocks);
    const found: ResolvedBlock[] = [];
    for (const resolve of this.recent(now)) {
      if (resolve.documentId !== documentId || resolve.suggestionId !== suggestionId) continue;
      const last = resolve.blocks.filter((block) => wanted.delete(block.id));
      if (resolve.userId === userId) found.push(...last);
    }
    return found;
  }

  private recent(now: number): Resolve[] {
    return this.resolves.filter((resolve) => now - resolve.at < UNDO_MS);
  }
}
