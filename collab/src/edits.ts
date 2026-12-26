// "Last edited" (CONTRACTS C4): the last change a connected person made, written to documents.last_edited_at and
// last_edited_by_user_id with the next store, so it is debounced like the state.

export interface Edit {
  at: Date;
  userId: string;
}

export class EditLog {
  private readonly pending = new Map<string, Edit>();

  record(documentId: string, userId: string, at = new Date()): void {
    this.pending.set(documentId, { at, userId });
  }

  /** The latest edit since the last store, removed from the log. */
  take(documentId: string): Edit | null {
    const edit = this.pending.get(documentId) ?? null;
    this.pending.delete(documentId);
    return edit;
  }

  /** Puts back an edit whose store failed, unless a newer one arrived meanwhile. */
  restore(documentId: string, edit: Edit): void {
    const current = this.pending.get(documentId);
    if (!current || current.at < edit.at) this.pending.set(documentId, edit);
  }

  forget(documentId: string): void {
    this.pending.delete(documentId);
  }
}
