import { Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { RouterLink } from '@angular/router';
import { ApiService } from '@/core/services/api.service';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import { SourceHealthComponent } from './source-health';
import { SourceIconComponent } from './source-icon';
import { connectorLabel, hasCheckInterval, intervalLabel, sourceTarget } from './source-display';
import type { WorkspaceSourceRow } from '@/api/types';

/**
 * The workspace's sources across its projects (`/w/:slug/sources`): what each reads, its health, how often it's
 * checked and when it last changed. Sources are added and changed in their project.
 */
@Component({
  selector: 'app-sources-page',
  standalone: true,
  imports: [RouterLink, RelativeTimePipe, SourceHealthComponent, SourceIconComponent],
  template: `
    <div class="page">
      <div class="page-header">
        <div>
          <h1 i18n class="page-title">Sources</h1>
          <p i18n class="page-subtitle">
            Browse sources across projects in {{ workspaces.current()?.name }}. Open a project to
            manage its sources.
          </p>
        </div>
        @if (rows().length > 0) {
          <div class="w-full sm:w-64">
            <label i18n class="sr-only" for="source-filter">Filter sources</label>
            <input
              id="source-filter"
              type="search"
              class="input"
              i18n-placeholder
              placeholder="Filter sources"
              [value]="filter()"
              (input)="filter.set($any($event.target).value)"
              data-testid="source-filter"
            />
          </div>
        }
      </div>

      @if (loading()) {
        <div class="card-flush" aria-busy="true">
          @for (i of [1, 2, 3]; track i) {
            <div class="list-row">
              <div class="skeleton size-9 rounded-lg"></div>
              <div class="flex-1">
                <div class="skeleton mb-2 h-4 w-40"></div>
                <div class="skeleton h-3 w-64 max-w-full"></div>
              </div>
            </div>
          }
        </div>
      } @else if (failed()) {
        <p class="notice notice-danger" data-testid="sources-error">
          <ng-container i18n>Sources couldn't be loaded.</ng-container>&ngsp;
          <button i18n type="button" class="link" (click)="retry()">Try again</button>
        </p>
      } @else if (rows().length === 0) {
        <div class="panel empty-state" data-testid="sources-empty">
          <div class="empty-icon">
            <svg
              fill="none"
              viewBox="0 0 24 24"
              stroke="currentColor"
              stroke-width="1.5"
              aria-hidden="true"
            >
              <path
                stroke-linecap="round"
                stroke-linejoin="round"
                d="M13.19 8.688a4.5 4.5 0 011.242 7.244l-4.5 4.5a4.5 4.5 0 01-6.364-6.364l1.757-1.757m13.35-.622l1.757-1.757a4.5 4.5 0 00-6.364-6.364l-4.5 4.5a4.5 4.5 0 001.242 7.244"
              />
            </svg>
          </div>
          <h2 i18n class="empty-title">No sources yet</h2>
          <p i18n class="empty-text">
            Connect a web page, repository or feed to a project so its documents can track changes.
          </p>
          <a i18n [routerLink]="['/w', slug(), 'projects']" class="btn btn-secondary mt-6"
            >Go to projects</a
          >
        </div>
      } @else if (visible().length === 0) {
        <div class="panel empty-state">
          <h2 i18n class="empty-title">No sources match “{{ filter() }}”</h2>
          <button i18n type="button" class="btn btn-secondary mt-6" (click)="filter.set('')">
            Clear the filter
          </button>
        </div>
      } @else {
        <div class="card-flush" data-testid="library">
          @for (row of visible(); track row.source.id) {
            <div
              class="list-row relative flex-wrap gap-y-2 transition-colors has-[a:hover]:bg-surface-2/60"
              data-testid="library-row"
            >
              <div class="flex min-w-0 flex-1 basis-72 items-center gap-4">
                <app-source-icon [type]="row.source.connectorType" />
                <div class="min-w-0">
                  <a
                    [routerLink]="['/w', slug(), 'projects', row.project.id]"
                    [queryParams]="{ tab: 'sources' }"
                    class="block truncate text-sm font-medium text-fg after:absolute after:inset-0 after:content-['']"
                    >{{ row.source.name }}</a
                  >
                  <p class="mt-0.5 flex min-w-0 items-center gap-2 text-xs text-fg-3">
                    <span class="shrink-0">{{ connectorLabel(row.source.connectorType) }}</span>
                    @if (target(row.source); as target) {
                      <span class="text-fg-4" aria-hidden="true">&middot;</span>
                      <span class="truncate" [title]="target">{{ target }}</span>
                    }
                  </p>
                  <p class="mt-0.5 truncate text-xs text-fg-3">
                    {{ row.project.name }}
                    @if (row.project.archivedAt) {
                      &ngsp;<ng-container i18n>(archived)</ng-container>
                    }
                  </p>
                </div>
              </div>
              <dl
                class="grid w-full grid-cols-3 gap-x-4 pl-13 text-xs sm:w-auto sm:min-w-[24rem] sm:shrink-0 sm:gap-x-6 sm:pl-0"
              >
                <div>
                  <dt i18n class="text-fg-3">Health</dt>
                  <dd class="mt-0.5"><app-source-health [source]="row.source" /></dd>
                </div>
                <div>
                  <dt i18n class="text-fg-3">Last change</dt>
                  <dd class="mt-0.5 text-fg-2">
                    @if (row.source.lastChangedAt) {
                      {{ row.source.lastChangedAt | relativeTime }}
                    } @else {
                      <span i18n class="text-fg-3">None yet</span>
                    }
                  </dd>
                </div>
                <div>
                  <dt i18n class="text-fg-3">Checked</dt>
                  <dd class="mt-0.5 text-fg-2">
                    @if (hasCheckInterval(row.source.connectorType)) {
                      {{ intervalLabel(row.source.checkInterval) }}
                    } @else {
                      <span i18n class="text-fg-3">When edited</span>
                    }
                  </dd>
                </div>
              </dl>
            </div>
          }
        </div>
        <p i18n class="mt-3 text-xs text-fg-3">
          {{ visible().length }} of {{ rows().length }} sources, most recently changed first.
        </p>
      }
    </div>
  `,
})
export class SourcesPageComponent {
  private readonly api = inject(ApiService);
  readonly workspaces = inject(WorkspaceService);

  readonly rows = signal<WorkspaceSourceRow[]>([]);
  /** Until the workspace's sources are in, or the request failed (the interceptor said why). */
  readonly loading = signal(true);
  readonly failed = signal(false);
  readonly filter = signal('');
  /** Raised by Try again: the request runs again. */
  private readonly attempt = signal(0);

  readonly slug = computed(() => this.workspaces.current()?.slug ?? '');

  readonly visible = computed(() => {
    const words = this.filter().trim().toLowerCase().split(/\s+/).filter(Boolean);
    if (words.length === 0) {
      return this.rows();
    }
    return this.rows().filter((row) => {
      const haystack = [
        row.source.name,
        sourceTarget(row.source) ?? '',
        row.project.name,
        connectorLabel(row.source.connectorType),
      ]
        .join(' ')
        .toLowerCase();
      return words.every((w) => haystack.includes(w));
    });
  });

  readonly connectorLabel = connectorLabel;
  readonly hasCheckInterval = hasCheckInterval;
  readonly intervalLabel = intervalLabel;
  readonly target = sourceTarget;

  constructor() {
    // The workspace's sources in one request, again after a switch. The previous workspace's never show under this
    // one's name, and an answer for a workspace switched away from is dropped (the subscription ends with the effect).
    effect((onCleanup) => {
      const slug = this.workspaces.current()?.slug;
      this.attempt();
      if (!slug) {
        return;
      }
      untracked(() => {
        this.rows.set([]);
        this.loading.set(true);
        this.failed.set(false);
      });
      const request = this.api.getWorkspaceSources(slug).subscribe({
        next: (rows) => {
          this.rows.set([...rows].sort(byLastChange));
          this.loading.set(false);
        },
        error: () => {
          this.loading.set(false);
          this.failed.set(true);
        },
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  retry(): void {
    this.attempt.update((n) => n + 1);
  }
}

/** Most recently changed first; sources that never changed after those, by name. */
function byLastChange(a: WorkspaceSourceRow, b: WorkspaceSourceRow): number {
  const changed = (row: WorkspaceSourceRow) =>
    row.source.lastChangedAt ? Date.parse(row.source.lastChangedAt) : 0;
  return changed(b) - changed(a) || a.source.name.localeCompare(b.source.name);
}
