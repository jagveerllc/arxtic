import {
  Injectable,
  InjectionToken,
  computed,
  effect,
  inject,
  signal,
  untracked,
} from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { problemCode } from '@jagveerllc/platform/http';
import type { SuggestionChange } from '@arxtic/doc-core';
import { SectionsApiService } from '@/core/services/sections-api';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { SECTION_PROBLEMS, type RejectReason, type WaitingChange } from '@/api/sections';
import type { Decision } from './suggestion';

/** The most changes the page lists at once, as the API allows. */
export const REVIEW_LIMIT = 100;

/** How often the sidebar asks how many changes wait, while the page is visible. */
export const REVIEW_POLL_MS = new InjectionToken<number>('REVIEW_POLL_MS', {
  providedIn: 'root',
  factory: () => 60_000,
});

/** A change on the review page, with what was just decided about it here (all of it, or its last part). */
export interface ReviewItem extends WaitingChange {
  decided: { action: Decision['action']; blocks: string[] } | null;
}

/**
 * The changes that wait in the current workspace, for people who can edit: how many (the sidebar's number, read again
 * every minute) and, for the review page, the changes themselves. A change that is accepted or rejected stays listed
 * with what was decided, so it can be taken back.
 */
@Injectable({ providedIn: 'root' })
export class ReviewStore {
  private readonly api = inject(SectionsApiService);
  private readonly workspaces = inject(WorkspaceService);
  private readonly slug = computed(() =>
    this.workspaces.canEdit() && this.workspaces.included()
      ? (this.workspaces.current()?.slug ?? null)
      : null
  );

  private readonly _waiting = signal(0);
  private readonly _items = signal<ReviewItem[]>([]);
  private readonly _status = signal<'loading' | 'ready' | 'error'>('loading');
  private readonly deciding = signal<ReadonlySet<string>>(new Set());

  /** How many changes wait in the workspace. */
  readonly waiting = this._waiting.asReadonly();
  readonly items = this._items.asReadonly();
  readonly status = this._status.asReadonly();
  /** How many wait that the page doesn't list and could: they came since, or didn't fit before. */
  readonly more = computed(() => {
    const listed = this.items().filter(isWaiting).length;
    return listed < REVIEW_LIMIT ? Math.max(0, this.waiting() - listed) : 0;
  });

  constructor() {
    // Another workspace: the sidebar and the page read its own.
    effect(() => {
      this.slug();
      untracked(() => {
        this._waiting.set(0);
        this._items.set([]);
        this._status.set('loading');
      });
    });
  }

  /** Reads the number again. A failed read keeps the last one. */
  async refreshCount(): Promise<void> {
    await this.read(0);
  }

  /** Something was decided elsewhere on this page (the editor): the number follows at once. */
  adjust(by: number): void {
    this._waiting.update((n) => Math.max(0, n + by));
  }

  async load(): Promise<void> {
    this._status.set('loading');
    const page = await this.read(REVIEW_LIMIT);
    if (page === 'stale') return;
    if (page) this._items.set(page.changes.map((change) => ({ ...change, decided: null })));
    this._status.set(page ? 'ready' : 'error');
  }

  isDeciding(item: ReviewItem): boolean {
    return this.deciding().has(item.suggestion.id);
  }

  async decide(item: ReviewItem, { action, blocks }: Decision): Promise<boolean> {
    const { id } = item.suggestion;
    return this.during(item, async () => {
      const decided = { action, blocks: blocks ?? item.suggestion.blocks };
      const suggestion = await firstValueFrom(
        action === 'accept' ? this.api.accept(id, blocks) : this.api.reject(id, blocks)
      );
      this.put({ ...item, suggestion, decided });
    });
  }

  /** Takes back what was just decided about it. */
  async undo(item: ReviewItem): Promise<boolean> {
    const { decided } = item;
    if (!decided) return false;
    return this.during(item, async () => {
      const suggestion = await firstValueFrom(this.api.undo(item.suggestion.id, decided.blocks));
      this.put({ ...item, suggestion, decided: null });
    });
  }

  async explain(item: ReviewItem, reason: RejectReason): Promise<void> {
    await this.during(item, async () => {
      const suggestion = await firstValueFrom(this.api.explainReject(item.suggestion.id, reason));
      this.put({ ...item, suggestion });
    });
  }

  /** One request about a change at a time. The error interceptor says what went wrong. */
  private async during(item: ReviewItem, request: () => Promise<void>): Promise<boolean> {
    const { id } = item.suggestion;
    if (this.deciding().has(id)) return false;
    this.deciding.update((set) => new Set(set).add(id));
    try {
      await request();
      return true;
    } catch (error) {
      const code = problemCode(error);
      // Someone else decided first, so the list is out of date.
      if (code === SECTION_PROBLEMS.resolved) void this.load();
      else if (code === SECTION_PROBLEMS.undoExpired)
        this.put({ ...item, decided: item.decided && { ...item.decided, blocks: [] } });
      return false;
    } finally {
      this.deciding.update((set) => new Set([...set].filter((other) => other !== id)));
    }
  }

  private put(item: ReviewItem): void {
    const before = this._items().find((i) => i.suggestion.id === item.suggestion.id);
    if (!before) return;
    this._items.update((list) => list.map((i) => (i === before ? item : i)));
    this.adjust(Number(isWaiting(item)) - Number(isWaiting(before)));
  }

  /** Null when it can't be read, and `stale` when the workspace changed meanwhile. */
  private async read(limit: number) {
    const slug = this.slug();
    if (!slug) return null;
    try {
      const page = await firstValueFrom(this.api.waiting(limit));
      if (slug !== this.slug()) return 'stale';
      this._waiting.set(page.total);
      return page;
    } catch {
      return slug === this.slug() ? null : 'stale';
    }
  }
}

export function isWaiting(item: WaitingChange): boolean {
  return item.suggestion.status === 'Pending';
}

/** What of it still waits. */
export function waitingChanges(item: WaitingChange): SuggestionChange[] {
  return item.changes.filter((change) => item.suggestion.blocks.includes(change.block));
}
