// When an automatic version is due (CONTRACTS C7): after Collab:VersionIdleMinutes without edits, and at least
// every Collab:VersionMaxIntervalMinutes while people keep editing. Only people's edits count; the other reasons
// (Named, BeforeAi/AfterAi, Restore, Import, Created) are recorded where they happen, and take the pending
// editors with them.

interface Pending {
  editors: Set<string>;
  idle: NodeJS.Timeout | null;
  max: NodeJS.Timeout | null;
}

export class VersionPolicy {
  private readonly pending = new Map<string, Pending>();

  constructor(
    private readonly idleMs: number,
    private readonly maxIntervalMs: number,
    /** Called when a document's automatic version is due; it takes the editors with takeEditors. */
    private readonly onDue: (documentId: string) => void,
  ) {}

  /** A person changed the document. */
  noteEdit(documentId: string, userId: string): void {
    let p = this.pending.get(documentId);
    if (!p) {
      p = { editors: new Set(), idle: null, max: null };
      this.pending.set(documentId, p);
    }
    p.editors.add(userId);
    if (p.idle) clearTimeout(p.idle);
    p.idle = setTimeout(() => this.due(documentId), this.idleMs);
    p.idle.unref();
    if (!p.max) {
      p.max = setTimeout(() => this.due(documentId), this.maxIntervalMs);
      p.max.unref();
    }
  }

  /** The people who edited since the last version; the next version holds their edits, so the window closes. */
  takeEditors(documentId: string): string[] {
    const p = this.pending.get(documentId);
    if (!p) return [];
    this.clearTimers(p);
    this.pending.delete(documentId);
    return [...p.editors];
  }

  /**
   * Gives back the editors a version took but couldn't record (the database didn't answer): the window opens again
   * with them, so the next version is due after the idle time (or with the next edits) and holds their edits.
   */
  restoreEditors(documentId: string, editors: string[]): void {
    for (const userId of editors) this.noteEdit(documentId, userId);
  }

  /** Documents with edits no version holds yet (for the flush on shutdown). */
  documents(): string[] {
    return [...this.pending.keys()];
  }

  /** Drops a document's pending window (it was deleted). */
  forget(documentId: string): void {
    const p = this.pending.get(documentId);
    if (p) this.clearTimers(p);
    this.pending.delete(documentId);
  }

  /** Stops every timer; pending windows stay for documents() to flush. */
  stop(): void {
    for (const p of this.pending.values()) this.clearTimers(p);
  }

  private due(documentId: string): void {
    const p = this.pending.get(documentId);
    if (!p) return;
    this.clearTimers(p);
    this.onDue(documentId);
  }

  private clearTimers(p: Pending): void {
    if (p.idle) clearTimeout(p.idle);
    if (p.max) clearTimeout(p.max);
    p.idle = null;
    p.max = null;
  }
}
