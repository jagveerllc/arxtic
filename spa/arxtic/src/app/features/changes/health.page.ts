import { Component, DestroyRef, computed, effect, inject, signal, untracked } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { NgTemplateOutlet } from '@angular/common';
import { RouterLink } from '@angular/router';
import { EMPTY, type Observable, catchError, finalize, ignoreElements, switchMap } from 'rxjs';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import { ToastService } from '@jagveerllc/platform/ui';
import type { DocumentSummary } from '@/api/documents';
import type { Health } from '@/api/sections';
import { SectionsApiService } from '@/core/services/sections-api';
import { SourcesApiService } from '@/core/services/sources-api';
import { JobStreams } from '@/core/services/job-streams';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { ProjectsStore } from '@/features/projects/projects.store';
import { ReviewBadgeComponent } from '@/features/reviews/review-badge';
import { checkMessage } from '@/features/sources/source-display';
import { SourceIconComponent } from '@/features/sources/source-icon';
import { ReviewHeaderComponent } from './review-header';
import { ReviewStore } from './review.store';

type Source = Health['sources'][number];
type Section = Health['sections'][number];

/**
 * `/w/:slug/review/health`: what keeps the workspace's documents from staying current, each with what fixes it. A check
 * or an update asked for here is followed, and the page reads again when it ends.
 */
@Component({
  selector: 'app-health-page',
  standalone: true,
  imports: [
    NgTemplateOutlet,
    RelativeTimePipe,
    ReviewBadgeComponent,
    ReviewHeaderComponent,
    RouterLink,
    SourceIconComponent,
  ],
  template: `
    <div class="page page-narrow">
      <app-review-header>
        <h1 class="page-title" i18n>Health</h1>
        <p class="page-subtitle" i18n>What keeps documents here from staying current.</p>
      </app-review-header>

      @if (!workspaces.canEdit()) {
        <div class="panel empty-state">
          <h2 class="empty-title" i18n>Members look after this</h2>
          <p class="empty-text" i18n>
            People who can edit see which sources and live sections need them.
          </p>
        </div>
      } @else if (failed()) {
        <p class="notice notice-danger" role="alert" data-testid="health-error">
          <span i18n>This page couldn't be loaded.</span>
          <button type="button" class="link" (click)="load()" i18n>Try again</button>
        </p>
      } @else {
        @if (health(); as health) {
          @if (health.sources.length > 0) {
            <section class="section" aria-labelledby="health-sources">
              <div class="section-header">
                <h2 class="section-title" id="health-sources" i18n>Sources that can't be read</h2>
              </div>
              <ul class="card-flush">
                @for (source of health.sources; track source.id) {
                  <li class="list-row flex-wrap items-start gap-y-2" data-testid="health-source">
                    <app-source-icon [type]="source.type" />
                    <div class="min-w-0 flex-1 basis-60">
                      <a
                        class="text-sm font-medium text-fg hover:underline"
                        [routerLink]="to('projects', source.projectId)"
                        [queryParams]="{ tab: 'sources' }"
                        >{{ source.name }}</a
                      >
                      <p class="text-sm wrap-anywhere text-fg-2">
                        {{ source.reason }}
                        @if (source.lastReadAt; as read) {
                          <ng-container i18n>Last read {{ read | relativeTime }}.</ng-container>
                        }
                      </p>
                      @if (source.readBy.length > 0) {
                        <p class="mt-1 text-xs text-fg-3">
                          <ng-container i18n="before the live sections that read a source"
                            >Read by</ng-container
                          >&ngsp;
                          @for (reader of source.readBy; track reader.section.id) {
                            <a
                              class="link"
                              [routerLink]="to('d', reader.document.id)"
                              [queryParams]="{ section: reader.section.id }"
                              >{{ reader.section.title }}</a>{{ $last ? '' : ', ' }}
                          }
                        </p>
                      }
                    </div>
                    @if (source.readBy.length > 0) {
                      <ng-container
                        [ngTemplateOutlet]="action"
                        [ngTemplateOutletContext]="{
                          $implicit: text.check,
                          id: source.id,
                          run: check(source),
                        }"
                      />
                    }
                  </li>
                }
              </ul>
            </section>
          }
          @if (health.sections.length > 0) {
            <section class="section" aria-labelledby="health-sections">
              <div class="section-header">
                <h2 class="section-title" id="health-sections" i18n>
                  Live sections that need someone
                </h2>
              </div>
              <ul class="card-flush">
                @for (item of health.sections; track item.section.id) {
                  <li class="list-row flex-wrap items-start gap-y-2" data-testid="health-section">
                    <div class="min-w-0 flex-1 basis-60">
                      <p class="flex flex-wrap items-center gap-2">
                        <a
                          class="text-sm font-medium text-fg hover:underline"
                          [routerLink]="to('d', item.document.id)"
                          [queryParams]="{ section: item.section.id }"
                          >{{ item.section.title }}</a
                        >
                        <span
                          class="badge"
                          [class.badge-danger]="item.state === 'Failing'"
                          [class.badge-warning]="item.state !== 'Failing'"
                          >{{ text[item.state].label }}</span
                        >
                      </p>
                      <p class="text-sm wrap-anywhere text-fg-2">
                        {{ item.reason ?? text.empty }}
                      </p>
                      <p class="mt-1 truncate text-xs text-fg-3">
                        {{ item.document.title || text.untitled }} ·
                        {{ projects.nameOf(item.document.projectId) }}
                      </p>
                    </div>
                    @if (item.state === 'CannotCheck') {
                      <a
                        class="btn btn-secondary btn-sm"
                        [routerLink]="to('d', item.document.id)"
                        [queryParams]="{ section: item.section.id }"
                        >{{ text.CannotCheck.fix }}</a
                      >
                    } @else {
                      @if (workspaces.aiAvailable()) {
                        <ng-container
                          [ngTemplateOutlet]="action"
                          [ngTemplateOutletContext]="{
                            $implicit: text[item.state].fix,
                            id: item.section.id,
                            run: update(item),
                          }"
                        />
                      }
                      @if (item.state === 'Stale' && !busy().has(item.section.id)) {
                        <button
                          type="button"
                          class="btn btn-ghost btn-sm"
                          (click)="keep(item)"
                          data-testid="health-keep"
                          i18n
                        >
                          Keep as it is
                        </button>
                      }
                    }
                  </li>
                }
              </ul>
            </section>
          }
          @if (health.documents.length > 0) {
            <section class="section" aria-labelledby="health-documents">
              <div class="section-header">
                <h2 class="section-title" id="health-documents" i18n>
                  Documents that need a review
                </h2>
              </div>
              <ul class="card-flush">
                @for (document of health.documents; track document.id) {
                  <li class="list-row flex-wrap items-start gap-y-2" data-testid="health-document">
                    <div class="min-w-0 flex-1 basis-60">
                      <p class="flex flex-wrap items-center gap-2">
                        <a
                          class="text-sm font-medium text-fg hover:underline"
                          [routerLink]="to('d', document.id)"
                          >{{ document.title || text.untitled }}</a
                        >
                        <app-review-badge [review]="document.review" [compact]="true" />
                      </p>
                      <p class="text-sm text-fg-2">{{ looksAfter(document) }}</p>
                      <p class="mt-1 truncate text-xs text-fg-3">
                        {{ projects.nameOf(document.projectId) }}
                      </p>
                    </div>
                    <a
                      class="btn btn-secondary btn-sm"
                      [routerLink]="to('d', document.id)"
                      [queryParams]="{ review: 'open' }"
                      data-testid="health-review"
                    >
                      @if (document.review?.owner) {
                        <ng-container i18n>Review it</ng-container>
                      } @else {
                        <ng-container i18n>Choose a reviewer</ng-container>
                      }
                    </a>
                  </li>
                }
              </ul>
            </section>
          }
          @if (inOrder()) {
            <div class="panel empty-state" data-testid="health-empty">
              <h2 class="empty-title" i18n>Everything is in order</h2>
              <p class="empty-text" i18n>
                Every source can be read, every live section is filled in, and somebody reviews each
                document that has one.
              </p>
            </div>
          }
        } @else {
          <div class="space-y-3" aria-busy="true">
            @for (i of [1, 2, 3]; track i) {
              <div class="skeleton h-20 w-full"></div>
            }
          </div>
        }
      }

      <ng-template #action let-label let-id="id" let-run="run">
        <button
          type="button"
          class="btn btn-secondary btn-sm"
          [disabled]="busy().has(id)"
          (click)="run()"
          data-testid="health-fix"
        >
          {{ busy().has(id) ? text.busy : label }}
        </button>
      </ng-template>
    </div>
  `,
})
export class HealthPageComponent {
  private readonly api = inject(SectionsApiService);
  private readonly sources = inject(SourcesApiService);
  private readonly jobs = inject(JobStreams);
  private readonly toast = inject(ToastService);
  private readonly review = inject(ReviewStore);
  private readonly destroyRef = inject(DestroyRef);
  readonly workspaces = inject(WorkspaceService);
  readonly projects = inject(ProjectsStore);

  readonly health = signal<Health | null>(null);
  readonly failed = signal(false);
  /** The sources being checked and the sections being updated, from here. */
  readonly busy = signal<ReadonlySet<string>>(new Set());
  readonly inOrder = computed(() => {
    const health = this.health();
    return (
      !!health && !health.sources.length && !health.sections.length && !health.documents.length
    );
  });

  readonly text = {
    untitled: $localize`Untitled`,
    check: $localize`Check now`,
    busy: $localize`Working…`,
    empty: $localize`It still holds only its placeholder.`,
    Failing: { label: $localize`Failing`, fix: $localize`Try again` },
    Stale: { label: $localize`Stale`, fix: $localize`Suggest an update` },
    NotFilled: { label: $localize`Not filled yet`, fix: $localize`Fill it in` },
    CannotCheck: { label: $localize`Can't be checked`, fix: $localize`Choose a source` },
  };

  constructor() {
    effect(() => {
      if (!this.workspaces.current()?.slug || !this.workspaces.canEdit()) return;
      untracked(() => {
        this.projects.ensureLoaded();
        this.health.set(null);
        this.load();
      });
    });
  }

  load(): void {
    this.failed.set(false);
    this.api
      .health({ quiet: true })
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: (health) => this.health.set(health),
        error: () => this.failed.set(true),
      });
    void this.review.refreshCount();
  }

  to(...path: string[]): string[] {
    return ['/w', this.workspaces.current()?.slug ?? '', ...path];
  }

  looksAfter({ review }: DocumentSummary): string {
    return review?.owner
      ? $localize`${review.owner.name}:name: hasn't reviewed it for a while.`
      : $localize`Nobody is asked to review it.`;
  }

  check(source: Source): () => void {
    return () =>
      this.follow(
        source.id,
        this.sources.requestCheck(source.projectId, source.id).pipe(
          switchMap(({ outcome, jobId }) => {
            if (!jobId) this.toast.info(checkMessage(outcome));
            return this.untilDone(jobId);
          })
        )
      );
  }

  update({ section }: Section): () => void {
    return () =>
      this.follow(
        section.id,
        this.api.run(section.id).pipe(switchMap(({ jobId }) => this.untilDone(jobId)))
      );
  }

  keep({ section }: Section): void {
    this.follow(section.id, this.api.keep(section.id));
  }

  /** Nothing, until the job ended or can't be followed: the page reads again then. */
  private untilDone(jobId: string | null): Observable<never> {
    if (!jobId) return EMPTY;
    return this.jobs.follow(jobId).pipe(
      ignoreElements(),
      catchError(() => EMPTY)
    );
  }

  private follow(id: string, work: Observable<unknown>): void {
    if (this.busy().has(id)) return;
    this.busy.update((busy) => new Set(busy).add(id));
    work
      .pipe(
        finalize(() => this.busy.update((busy) => new Set([...busy].filter((b) => b !== id)))),
        takeUntilDestroyed(this.destroyRef)
      )
      // The interceptor says why something was refused.
      .subscribe({ complete: () => this.load(), error: () => undefined });
  }
}
