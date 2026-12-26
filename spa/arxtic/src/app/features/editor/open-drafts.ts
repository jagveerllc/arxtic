import { Injectable, computed, signal, type Signal } from '@angular/core';

/** What a whiteboard or a diagram's source box holds before Done or Apply: leaving the page would lose it. */
@Injectable()
export class OpenDrafts {
  private readonly drafts = signal<readonly Signal<boolean>[]>([]);
  readonly any = computed(() => this.drafts().some((open) => open()));

  /** Counts a draft while `open` says so. Returns what stops that. */
  add(open: Signal<boolean>): () => void {
    this.drafts.update((all) => [...all, open]);
    return () => this.drafts.update((all) => all.filter((other) => other !== open));
  }
}
