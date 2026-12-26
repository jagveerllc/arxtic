import { Component, ElementRef, computed, effect, inject, signal, untracked } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { SingleKeys } from '@jagveerllc/platform/palette';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { ProjectsStore } from '@/features/projects/projects.store';
import { RejectReasonsComponent } from './reject-reasons';
import { ReviewHeaderComponent } from './review-header';
import { ReviewStore, isWaiting, waitingChanges, type ReviewItem } from './review.store';
import { SuggestionComponent, type Decision } from './suggestion';
import { resolvedLabel } from './suggestion-text';

interface DocumentGroup {
  document: ReviewItem['document'];
  items: ReviewItem[];
}

/**
 * `/w/:slug/review`: every change that waits in the workspace, by document, with its sources. People accept or reject
 * each one here, with the buttons or, with a change in focus, the keys of {@link onKey}. A decided change stays in its
 * place with Undo until the page is left.
 */
@Component({
  selector: 'app-review-page',
  standalone: true,
  imports: [RejectReasonsComponent, ReviewHeaderComponent, RouterLink, SuggestionComponent],
  template: `
    <div class="page page-narrow">
      <app-review-header>
        <h1 class="page-title" i18n>Review</h1>
        <p class="page-subtitle" i18n>
          Changes suggested for this workspace's documents. Nothing changes until someone accepts.
        </p>
      </app-review-header>
      <p class="sr-only" role="status" data-testid="review-said">{{ said() }}</p>

      @if (!workspaces.canEdit()) {
        <div class="panel empty-state" data-testid="review-viewer">
          <h2 class="empty-title" i18n>Members review changes</h2>
          <p class="empty-text" i18n>
            You can read everything here. Suggested changes wait for people who can edit.
          </p>
        </div>
      } @else if (store.status() === 'error') {
        <p class="notice notice-danger" role="alert" data-testid="review-error">
          <span i18n>The changes couldn't be loaded.</span>
          <button type="button" class="link" (click)="store.load()" i18n>Try again</button>
        </p>
      } @else if (store.status() === 'loading' && store.items().length === 0) {
        <div class="space-y-3" aria-busy="true">
          @for (i of [1, 2, 3]; track i) {
            <div class="skeleton h-28 w-full"></div>
          }
        </div>
      } @else if (store.items().length === 0) {
        <div class="panel empty-state" data-testid="review-empty">
          <h2 class="empty-title" i18n>Nothing is waiting</h2>
          <p class="empty-text" i18n>
            When a source changes, the live sections that read it suggest an update here.
          </p>
        </div>
      } @else {
        @if (keys.on()) {
          <p class="mb-4 hidden text-xs text-fg-3 sm:block" data-testid="review-keys" i18n>
            With a change in focus: <kbd class="kbd">J</kbd> and <kbd class="kbd">K</kbd> go to the
            next and the one before, <kbd class="kbd">A</kbd> accepts,
            <kbd class="kbd">R</kbd> rejects, <kbd class="kbd">U</kbd> undoes and
            <kbd class="kbd">O</kbd> opens the document.
          </p>
        }
        @for (group of groups(); track group.document.id) {
          <section class="section" [attr.aria-labelledby]="'review-' + group.document.id">
            <div class="section-header">
              <h2 class="section-title min-w-0 truncate" [id]="'review-' + group.document.id">
                <a
                  class="hover:underline"
                  [routerLink]="documentLink(group.document.id)"
                  data-testid="review-document"
                  >{{ group.document.title || text.untitled }}</a
                >
              </h2>
              <span class="truncate text-xs text-fg-3">{{
                projects.nameOf(group.document.projectId)
              }}</span>
            </div>
            <ul class="review-list">
              @for (item of group.items; track item.suggestion.id) {
                <li
                  class="review-item"
                  tabindex="0"
                  [attr.data-review]="item.suggestion.id"
                  (keydown)="onKey($event, item)"
                  data-testid="review-item"
                >
                  @if (isWaiting(item)) {
                    <app-suggestion
                      [suggestion]="item.suggestion"
                      [changes]="waitingChanges(item)"
                      [sectionTitle]="item.section?.title ?? null"
                      [canResolve]="true"
                      [busy]="store.isDeciding(item)"
                      [withSources]="true"
                      [nothing]="text.unread"
                      (decide)="decide(item, $event)"
                      (show)="open(item, $event)"
                    />
                  }
                  @if (item.decided; as decided) {
                    <div class="review-decided" data-testid="review-decided">
                      <strong>{{ outcome(item) }}</strong>
                      @if (!isWaiting(item)) {
                        <span class="min-w-0 truncate">{{ item.suggestion.summary }}</span>
                      }
                      @if (decided.blocks.length > 0) {
                        <button
                          type="button"
                          class="btn btn-ghost btn-sm ml-auto"
                          [disabled]="store.isDeciding(item)"
                          (click)="undo(item)"
                          data-testid="review-undo"
                          i18n
                        >
                          Undo
                        </button>
                      }
                      @if (
                        decided.action === 'reject' && item.suggestion.author.kind === 'Section'
                      ) {
                        <app-reject-reasons
                          class="basis-full"
                          [chosen]="item.suggestion.rejectReason ?? null"
                          (choose)="store.explain(item, $event)"
                        />
                      }
                    </div>
                  }
                </li>
              }
            </ul>
          </section>
        }
        @if (store.more(); as count) {
          <button
            type="button"
            class="btn btn-secondary mt-6"
            (click)="store.load()"
            data-testid="review-more"
          >
            @if (count === 1) {
              <ng-container i18n>Show 1 more change</ng-container>
            } @else {
              <ng-container i18n>Show {{ count }} more changes</ng-container>
            }
          </button>
        }
      }
    </div>
  `,
})
export class ReviewPageComponent {
  readonly store = inject(ReviewStore);
  readonly workspaces = inject(WorkspaceService);
  readonly projects = inject(ProjectsStore);
  readonly keys = inject(SingleKeys);
  private readonly router = inject(Router);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);

  /** What was just decided, for screen readers. */
  readonly said = signal('');
  /** The change decided last: deciding one moves the focus on, and U still takes it back. */
  private lastDecided = '';
  readonly groups = computed(() => {
    const groups = new Map<string, DocumentGroup>();
    for (const item of this.store.items()) {
      const group = groups.get(item.document.id) ?? { document: item.document, items: [] };
      group.items.push(item);
      groups.set(item.document.id, group);
    }
    return [...groups.values()];
  });

  readonly isWaiting = isWaiting;
  readonly waitingChanges = waitingChanges;
  readonly text = {
    untitled: $localize`Untitled`,
    unread: $localize`Open the document to see what it changes.`,
  };

  constructor() {
    // Read afresh each time the page is opened, and when the workspace changes.
    effect(() => {
      if (!this.workspaces.current()?.slug || !this.workspaces.canEdit()) return;
      untracked(() => {
        this.projects.ensureLoaded();
        void this.store.load();
      });
    });
  }

  documentLink(id: string): string[] {
    return ['/w', this.workspaces.current()?.slug ?? '', 'd', id];
  }

  outcome(item: ReviewItem): string {
    return resolvedLabel(item.suggestion, item.decided!.action);
  }

  /** Opens the document with its Changes tab at this change. */
  open(item: ReviewItem, block?: string): void {
    void this.router.navigate(this.documentLink(item.document.id), {
      queryParams: { panel: 'changes', suggestion: item.suggestion.id, block },
    });
  }

  async decide(item: ReviewItem, decision: Decision): Promise<void> {
    if (!isWaiting(item) || !(await this.store.decide(item, decision))) return;
    this.lastDecided = item.suggestion.id;
    const now = this.store.items().find((i) => i.suggestion.id === item.suggestion.id)!;
    this.said.set(`${this.outcome(now)}: ${now.suggestion.summary}`);
    if (!isWaiting(now)) this.focus(this.nextWaiting(now) ?? now);
  }

  async undo(item: ReviewItem): Promise<void> {
    if (!(await this.store.undo(item))) return;
    this.said.set($localize`Waiting again: ${item.suggestion.summary}:summary:`);
    this.focus(item);
  }

  /** The keys of a change in focus. Only then, so that they never take a letter meant for something else. */
  onKey(event: KeyboardEvent, item: ReviewItem): void {
    const key = this.keys.pressed(event);
    if (!key) return;
    const items = this.groups().flatMap((group) => group.items);
    const index = items.findIndex((i) => i.suggestion.id === item.suggestion.id);
    const last = items.find((i) => i.suggestion.id === this.lastDecided);
    const actions: Record<string, () => void> = {
      j: () => this.focus(items[index + 1]),
      k: () => this.focus(items[index - 1]),
      a: () => void this.decide(item, { action: 'accept' }),
      r: () => void this.decide(item, { action: 'reject' }),
      u: () => void this.undo(item.decided ? item : (last ?? item)),
      o: () => this.open(item),
    };
    const act = actions[key];
    if (!act) return;
    event.preventDefault();
    act();
  }

  /** The next change that still waits, or else the last one before. */
  private nextWaiting(item: ReviewItem): ReviewItem | undefined {
    const items = this.groups().flatMap((group) => group.items);
    const index = items.findIndex((i) => i.suggestion.id === item.suggestion.id);
    return items.slice(index).find(isWaiting) ?? items.slice(0, index).filter(isWaiting).at(-1);
  }

  private focus(item: ReviewItem | undefined): void {
    if (!item) return;
    const id = CSS.escape(item.suggestion.id);
    this.host.nativeElement.querySelector<HTMLElement>(`[data-review="${id}"]`)?.focus();
  }
}
