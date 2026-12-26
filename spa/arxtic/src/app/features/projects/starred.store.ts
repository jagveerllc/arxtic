import { Injectable, computed, inject, signal } from '@angular/core';
import type { Observable } from 'rxjs';
import { DocumentsApiService } from '@/core/services/documents-api';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import type { DocumentSummary } from '@/api/documents';

type ListChange = (documents: DocumentSummary[]) => DocumentSummary[];

interface StarWrites {
  confirmed: ListChange;
  pending: { request: Observable<unknown>; apply: ListChange }[];
}

/**
 * The documents the person starred in the current workspace (CONTRACTS C12.1), loaded once per workspace and shared by
 * the sidebar, home and the editor's star. A star or unstar shows at once and is put back if the API refuses it.
 */
@Injectable({ providedIn: 'root' })
export class StarredDocumentsStore {
  private readonly api = inject(DocumentsApiService);
  private readonly workspaces = inject(WorkspaceService);

  private readonly _documents = signal<DocumentSummary[]>([]);
  private readonly _status = signal<'idle' | 'loading' | 'ready' | 'error'>('idle');
  /** The workspace the list belongs to (or is loading for). */
  private slug: string | null = null;
  /** Changes made during the latest read, replayed on its result. Its identity also distinguishes overlapping reads. */
  private duringLoad: ListChange[] | null = null;
  private readonly writes = new Map<string, StarWrites>();

  /** The latest star first. */
  readonly documents = this._documents.asReadonly();
  readonly loaded = computed(() => this._status() === 'ready');
  private readonly ids = computed(() => new Set(this._documents().map((d) => d.id)));

  isStarred(id: string): boolean {
    return this.ids().has(id);
  }

  /** Loads the current workspace's list unless it's loaded or loading already (nothing without a workspace). */
  ensureLoaded(): void {
    const slug = this.workspaces.current()?.slug ?? null;
    if (!slug || !this.workspaces.included()) {
      return;
    }
    if (slug === this.slug && this._status() !== 'error' && this._status() !== 'idle') {
      return;
    }
    this.load(slug);
  }

  /** Loads the list again (a document came back from the trash, and its star with it). */
  reload(): void {
    if (this.slug !== null && this.slug === (this.workspaces.current()?.slug ?? null)) {
      this.load(this.slug);
    }
  }

  /** Stars the document. */
  star(document: DocumentSummary): void {
    if (this.isStarred(document.id)) {
      return;
    }
    this.toggle(
      document.id,
      this.api.star(document.id),
      (list) => [document, ...list.filter((d) => d.id !== document.id)],
      (list) => list.filter((d) => d.id !== document.id)
    );
  }

  /** Takes the star away. */
  unstar(id: string): void {
    const index = this._documents().findIndex((d) => d.id === id);
    if (index < 0) {
      return;
    }
    const removed = this._documents()[index];
    this.toggle(
      id,
      this.api.unstar(id),
      (list) => list.filter((d) => d.id !== id),
      (list) =>
        list.some((d) => d.id === id)
          ? list
          : [...list.slice(0, index), removed, ...list.slice(index)]
    );
  }

  /** Show each click at once, but send changes to one document in order. The API URL is captured at click time. */
  private toggle(
    id: string,
    request: Observable<unknown>,
    apply: ListChange,
    undo: ListChange
  ): void {
    const writes: StarWrites = this.writes.get(id) ?? { confirmed: undo, pending: [] };
    this.writes.set(id, writes);
    writes.pending.push({ request, apply });
    this.change(apply);
    if (writes.pending.length === 1) this.send(id, writes);
  }

  private send(id: string, writes: StarWrites): void {
    const { request, apply } = writes.pending[0];
    const finish = (saved: boolean) => {
      if (saved) writes.confirmed = apply;
      writes.pending.shift();
      if (writes.pending.length) return this.send(id, writes);
      // A workspace switch or trashing the document detaches the old queue from the displayed list.
      if (this.writes.get(id) !== writes) return;
      this.writes.delete(id);
      if (!saved) this.change(writes.confirmed);
    };
    request.subscribe({ next: () => finish(true), error: () => finish(false) });
  }

  /** A document that went to the trash leaves the list (the API's list leaves it out too); its star stays. */
  forget(id: string): void {
    this.writes.delete(id);
    if (this.duringLoad || this.isStarred(id))
      this.change((list) => list.filter((d) => d.id !== id));
  }

  /** Keeps a starred document's title and counts current after it changed elsewhere. */
  update(document: DocumentSummary): void {
    if (this.duringLoad || this.isStarred(document.id))
      this.change((list) => list.map((d) => (d.id === document.id ? { ...d, ...document } : d)));
  }

  private change(update: ListChange): void {
    this.duringLoad?.push(update);
    this._documents.update(update);
  }

  private load(slug: string): void {
    if (slug !== this.slug) {
      this.writes.clear();
      this._documents.set([]);
    }
    this.slug = slug;
    this._status.set('loading');
    const changes = Array.from(this.writes.values(), (writes) => writes.pending.at(-1)!.apply);
    this.duringLoad = changes;
    this.api.starred().subscribe({
      next: (documents) => {
        if (this.duringLoad !== changes) return;
        this.duringLoad = null;
        // A union with the local list would bring back documents just unstarred or moved to the trash.
        this._documents.set(changes.reduce((list, change) => change(list), documents));
        this._status.set('ready');
      },
      error: () => {
        if (this.duringLoad !== changes) return;
        this.duringLoad = null;
        this._status.set('error');
      },
    });
  }
}
