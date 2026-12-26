import {
  Component,
  DestroyRef,
  computed,
  effect,
  inject,
  input,
  signal,
  untracked,
} from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';
import { APP_CONFIG } from '@/core/config';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { Subscription } from 'rxjs';
import { ApiService } from '@/core/services/api.service';
import { DocumentsApiService } from '@/core/services/documents-api';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import { Palette, isApplePlatform } from '@jagveerllc/platform/palette';
import { ProjectsStore } from '@/features/projects/projects.store';
import { snippetParts, type SearchFilters, type SearchHit } from '@/api/documents';

/** How long typing pauses before the search runs. */
const DEBOUNCE_MS = 250;

/** How many documents that say something similar are shown under the ones with the words. */
const MAX_RELATED = 5;

/** The spans of time to choose from, and how many days back each starts. */
const PERIOD_DAYS: Record<string, number> = { week: 7, month: 30, year: 365 };

/**
 * Search (`/w/:slug/search?q=&project=&by=&since=&waiting=`). The URL holds the query and what narrows it, so a search
 * can be shared and Back returns to it. Where the plan has AI, documents that say it in other words follow (C43.5).
 * Snippets come from the server with `<mark>` around matches; they're rendered as text runs, never as HTML.
 */
@Component({
  selector: 'app-search-page',
  standalone: true,
  imports: [NgTemplateOutlet, RouterLink, RelativeTimePipe],
  template: `
    <div class="page">
      <div class="page-header mb-6">
        <h1 class="page-title" i18n>Search</h1>
      </div>

      <form role="search" (submit)="$event.preventDefault(); runNow()">
        <div class="relative">
          <svg
            class="pointer-events-none absolute top-1/2 left-3 size-4 -translate-y-1/2 text-fg-3"
            fill="none"
            viewBox="0 0 24 24"
            stroke="currentColor"
            stroke-width="1.8"
            aria-hidden="true"
          >
            <path
              stroke-linecap="round"
              stroke-linejoin="round"
              d="M21 21l-5.197-5.197m0 0A7.5 7.5 0 105.196 5.196a7.5 7.5 0 0010.607 10.607z"
            />
          </svg>
          <label class="sr-only" for="search-query" i18n>Search documents</label>
          <input
            id="search-query"
            type="search"
            class="input h-11 pl-9 text-[15px]"
            placeholder="Search documents"
            i18n-placeholder
            autocomplete="off"
            maxlength="200"
            autofocus
            [value]="draft()"
            (input)="onType($any($event.target).value)"
            data-testid="search-input"
          />
        </div>
        <div class="mt-3 flex flex-wrap items-center gap-2">
          <label class="sr-only" for="search-project" i18n>Project</label>
          <select
            id="search-project"
            class="select h-8 w-auto max-w-56 py-0 text-[13px]"
            (change)="updateUrl({ project: $any($event.target).value })"
            data-testid="search-project"
          >
            <option value="" [selected]="!projectFilter()" i18n>All projects</option>
            @for (p of projects.projects(); track p.id) {
              <option [value]="p.id" [selected]="p.id === projectFilter()">{{ p.name }}</option>
            }
          </select>
          <label class="sr-only" for="search-person" i18n>Last edited by</label>
          <select
            id="search-person"
            class="select h-8 w-auto max-w-56 py-0 text-[13px]"
            (change)="updateUrl({ by: $any($event.target).value })"
            data-testid="search-person"
          >
            <option value="" [selected]="!by()" i18n>Edited by anyone</option>
            @for (person of people(); track person.id) {
              <option [value]="person.id" [selected]="person.id === by()">{{ person.name }}</option>
            }
          </select>
          <label class="sr-only" for="search-since" i18n>Last edited</label>
          <select
            id="search-since"
            class="select h-8 w-auto py-0 text-[13px]"
            (change)="updateUrl({ since: $any($event.target).value })"
            data-testid="search-since"
          >
            @for (period of periods; track period.key) {
              <option [value]="period.key" [selected]="period.key === (since() ?? '')">
                {{ period.label }}
              </option>
            }
          </select>
          @if (workspaces.canEdit()) {
            <label class="flex h-8 cursor-pointer items-center gap-2 px-1 text-[13px] text-fg-2">
              <input
                type="checkbox"
                class="checkbox"
                [checked]="waiting() === '1'"
                (change)="updateUrl({ waiting: $any($event.target).checked ? '1' : null })"
                data-testid="search-waiting"
              />
              <ng-container i18n>With changes to review</ng-container>
            </label>
          }
        </div>
      </form>

      @if (canAsk() && query()) {
        <div
          class="mt-4 flex flex-wrap items-center gap-3 rounded-xl border border-line px-4 py-3"
          data-testid="search-ask"
        >
          <p class="min-w-0 flex-1 basis-60 text-sm text-fg-2" i18n>
            Want an answer rather than a list? Ask your workspace, and it reads the documents for
            you.
          </p>
          <a
            [routerLink]="['/w', slug(), 'ask']"
            [queryParams]="askParams()"
            class="btn btn-secondary btn-sm max-w-full sm:max-w-80"
            data-testid="search-ask-link"
          >
            <span class="truncate" i18n
              >Ask “{{
                query()  // i18n(ph="query")
              }}”</span
            >
          </a>
        </div>
      }

      <div class="mt-8" aria-live="polite">
        @if (!query()) {
          <div class="panel empty-state" data-testid="search-idle">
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
                  d="M21 21l-5.197-5.197m0 0A7.5 7.5 0 105.196 5.196a7.5 7.5 0 0010.607 10.607z"
                />
              </svg>
            </div>
            <h2 class="empty-title" i18n>Find a document</h2>
            <p class="empty-text" i18n>
              Search every document in
              {{
                workspaces.current()?.name  // i18n(ph="workspace")
              }}, or one project's.
            </p>
            <p class="empty-text mt-3 text-xs">
              <ng-container i18n
                >Press
                <kbd class="kbd">{{
                  paletteKey // i18n(ph="key")
                }}</kbd>
                anywhere to jump to a document, a project or a page.</ng-container
              >
              <button
                type="button"
                class="link"
                (click)="palette.showShortcuts()"
                data-testid="search-shortcuts"
                i18n
              >
                Keyboard shortcuts
              </button>
            </p>
          </div>
        } @else if (searching() || (relating() && hits().length === 0)) {
          <div class="flex justify-center py-16">
            <span role="status"
              ><span class="spinner text-accent-fg" aria-hidden="true"></span
              ><span class="sr-only" i18n>Loading</span></span
            >
          </div>
        } @else if (failed()) {
          <p class="notice notice-danger" role="alert" data-testid="search-error">
            <span i18n>The search couldn’t be run.</span>
            <button type="button" class="link" (click)="retry()" i18n>Try again</button>
          </p>
        } @else if (hits().length === 0 && related().length === 0) {
          <div class="panel empty-state" data-testid="search-empty">
            <h2 class="empty-title" i18n>
              Nothing matches “{{
                query()  // i18n(ph="query")
              }}”
            </h2>
            <p class="empty-text">
              @if (narrowed()) {
                <ng-container i18n
                  >Try fewer or different words, or search everything.</ng-container
                >
                <button
                  type="button"
                  class="link"
                  (click)="widen()"
                  data-testid="search-widen"
                  i18n
                >
                  Clear the filters
                </button>
              } @else {
                <ng-container i18n>Try fewer or different words.</ng-container>
              }
            </p>
          </div>
        } @else {
          @if (corrected(); as words) {
            <p class="mb-3 text-sm text-fg-2" data-testid="search-corrected" i18n>
              Nothing matches “{{
                query()  // i18n(ph="query")
              }}”. These match “{{
                words  // i18n(ph="corrected")
              }}”.
            </p>
          }
          @if (hits().length > 0) {
            <p class="mb-3 text-xs text-fg-3" data-testid="search-count">
              {{ countLabel() }}
            </p>
            <ul class="card-flush" data-testid="search-results">
              <ng-container
                [ngTemplateOutlet]="rows"
                [ngTemplateOutletContext]="{ $implicit: results() }"
              />
            </ul>
          } @else {
            <p class="text-sm text-fg-2" i18n>
              Nothing matches “{{
                query()  // i18n(ph="query")
              }}”
            </p>
          }
          @if (related().length > 0) {
            <h2 class="mt-8 text-sm font-medium text-fg" i18n>Related documents</h2>
            <p class="mt-0.5 mb-3 text-xs text-fg-3" i18n>
              They say something similar in other words.
            </p>
            <ul class="card-flush" data-testid="search-related">
              <ng-container
                [ngTemplateOutlet]="rows"
                [ngTemplateOutletContext]="{ $implicit: related() }"
              />
            </ul>
          }
        }
      </div>
    </div>

    <ng-template #rows let-found>
      @for (hit of found; track hit.documentId) {
        <li
          class="list-row relative transition-colors has-[a:hover]:bg-surface-2/60"
          data-testid="search-hit"
        >
          <div class="min-w-0 flex-1">
            <div class="flex items-baseline justify-between gap-3">
              <a
                [routerLink]="['/w', slug(), 'd', hit.documentId]"
                class="min-w-0 truncate text-sm font-medium text-fg after:absolute after:inset-0 after:content-['']"
                >{{ hit.title || text.untitled }}</a
              >
              <span class="shrink-0 text-xs text-fg-3">{{ hit.updatedAt | relativeTime }}</span>
            </div>
            @if (projectName(hit.projectId); as name) {
              <p class="mt-0.5 truncate text-xs text-fg-3">{{ name }}</p>
            }
            @if (hit.parts.length > 0) {
              <p class="mt-1.5 line-clamp-2 text-[13px] text-fg-2" data-testid="search-snippet">
                @for (part of hit.parts; track $index) {
                  @if (part.mark) {
                    <mark class="rounded-sm bg-accent-soft px-0.5 text-fg">{{ part.text }}</mark>
                  } @else {
                    {{ part.text }}
                  }
                }
              </p>
            }
          </div>
        </li>
      }
    </ng-template>
  `,
})
export class SearchPageComponent {
  private readonly api = inject(DocumentsApiService);
  private readonly workspacesApi = inject(ApiService);
  readonly workspaces = inject(WorkspaceService);
  readonly projects = inject(ProjectsStore);
  readonly palette = inject(Palette);
  private readonly settings = inject(APP_CONFIG).settings;
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);

  /** `?q=`, bound by the router. */
  readonly q = input<string | undefined>();
  /** `?project=`, bound by the router. */
  readonly project = input<string | undefined>();
  /** `?by=`, who edited last (a user id). */
  readonly by = input<string | undefined>();
  /** `?since=`, one of {@link PERIOD_DAYS}. */
  readonly since = input<string | undefined>();
  /** `?waiting=1`, only documents with changes to review. */
  readonly waiting = input<string | undefined>();

  readonly text = { untitled: $localize`Untitled` };
  readonly periods = [
    { key: '', label: $localize`Edited any time` },
    { key: 'week', label: $localize`Edited in the past week` },
    { key: 'month', label: $localize`Edited in the past month` },
    { key: 'year', label: $localize`Edited in the past year` },
  ];
  readonly query = computed(() => (this.q() ?? '').trim());
  readonly projectFilter = computed(() => this.project() || '');
  /** What's in the box, ahead of the URL while typing. */
  readonly draft = signal('');
  readonly searching = signal(false);
  readonly failed = signal(false);
  readonly hits = signal<SearchHit[]>([]);
  /** What was searched for instead, when the words asked for are in no document. */
  readonly corrected = signal<string | null>(null);
  /** Documents that say something similar in other words, without those among the hits. */
  readonly related = signal<ReturnType<typeof withParts>>([]);
  readonly relating = signal(false);
  readonly people = signal<{ id: string; name: string }[]>([]);
  readonly filters = computed<SearchFilters>(() => ({
    projectId: this.projectFilter() || undefined,
    editedBy: this.by() || undefined,
    editedAfter: daysAgo(PERIOD_DAYS[this.since() ?? '']),
    waiting: this.workspaces.canEdit() && this.waiting() === '1' ? true : undefined,
  }));
  readonly narrowed = computed(() => Object.values(this.filters()).some((v) => v !== undefined));
  readonly results = computed(() => withParts(this.hits()));
  readonly countLabel = computed(() => {
    const n = this.hits().length;
    return n === 1 ? $localize`1 document` : $localize`${n}:count: documents`;
  });
  readonly slug = computed(() => this.workspaces.current()?.slug ?? '');
  /** Ask your workspace (C49.7): the server's on, the plan has `ai`, the person isn't a Viewer. */
  readonly canAsk = computed(
    () => this.settings.answers && this.workspaces.aiAvailable() && this.workspaces.canEdit()
  );
  /** The query asked at once, in the project searched. */
  readonly askParams = computed(() => ({
    q: this.query(),
    ask: '1',
    ...(this.projectFilter() ? { project: this.projectFilter() } : {}),
  }));
  readonly paletteKey = isApplePlatform() ? '⌘K' : 'Ctrl+K';

  private timer: ReturnType<typeof setTimeout> | null = null;
  private request: Subscription | null = null;

  constructor() {
    effect(() => {
      const slug = this.slug();
      if (slug) {
        untracked(() => {
          this.projects.ensureLoaded();
          this.loadPeople(slug);
        });
      }
    });
    // A reused route can keep the query when the workspace changes.
    let previousSlug: string | undefined;
    effect(() => {
      const slug = this.slug();
      const query = this.query();
      const filters = this.filters();
      untracked(() => {
        if (slug !== previousSlug) {
          previousSlug = slug;
          this.clearTimer();
          this.hits.set([]);
          this.related.set([]);
        }
        // Back and Forward change the URL under the box; typing doesn't wait for it.
        if (this.timer === null && query !== this.draft().trim()) {
          this.draft.set(this.q() ?? '');
        }
        this.search(slug ? query : '', filters);
      });
    });
    inject(DestroyRef).onDestroy(() => {
      this.clearTimer();
      this.request?.unsubscribe();
    });
  }

  projectName(projectId: string): string | null {
    return this.projects.nameOf(projectId);
  }

  onType(value: string): void {
    this.draft.set(value);
    this.clearTimer();
    this.timer = setTimeout(() => {
      this.timer = null;
      this.updateUrl({ q: value.trim() });
    }, DEBOUNCE_MS);
  }

  runNow(): void {
    this.clearTimer();
    this.updateUrl({ q: this.draft().trim() });
  }

  widen(): void {
    this.updateUrl({ project: null, by: null, since: null, waiting: null });
  }

  updateUrl(
    params: Partial<Record<'q' | 'project' | 'by' | 'since' | 'waiting', string | null>>
  ): void {
    void this.router.navigate([], {
      relativeTo: this.route,
      queryParams: Object.fromEntries(Object.entries(params).map(([key, v]) => [key, v || null])),
      queryParamsHandling: 'merge',
      replaceUrl: true,
    });
  }

  retry(): void {
    this.search(this.slug() ? this.query() : '', this.filters());
  }

  private loadPeople(slug: string): void {
    this.people.set([]);
    this.workspacesApi.getWorkspaceDetail(slug, { quiet: true }).subscribe({
      next: ({ members }) => {
        if (slug !== this.slug()) return;
        this.people.set(
          members
            .map((m) => ({ id: m.userId, name: m.name || $localize`Unnamed member` }))
            .sort((a, b) => a.name.localeCompare(b.name))
        );
      },
      // Searching works without the list of people.
      error: () => undefined,
    });
  }

  private search(query: string, filters: SearchFilters): void {
    this.request?.unsubscribe();
    this.failed.set(false);
    this.corrected.set(null);
    this.relating.set(false);
    if (!query) {
      this.related.set([]);
      this.hits.set([]);
      this.searching.set(false);
      return;
    }
    this.searching.set(true);
    this.request = this.api.search(query, filters).subscribe({
      next: ({ hits, corrected }) => {
        this.hits.set(hits);
        this.corrected.set(corrected);
        this.searching.set(false);
        this.searchRelated(query, filters);
      },
      error: () => {
        this.hits.set([]);
        this.related.set([]);
        this.failed.set(true);
        this.searching.set(false);
      },
    });
  }

  /** After the words, because it takes longer; quiet, because the page is useful without it. */
  private searchRelated(query: string, filters: SearchFilters): void {
    this.related.set([]);
    if (!this.workspaces.aiAvailable()) return;
    this.relating.set(true);
    this.request = this.api.search(query, filters, { related: true, quiet: true }).subscribe({
      next: ({ hits }) => {
        const shown = new Set(this.hits().map((hit) => hit.documentId));
        const others = hits.filter((hit) => !shown.has(hit.documentId));
        this.related.set(withParts(others.slice(0, MAX_RELATED)));
        this.relating.set(false);
      },
      error: () => this.relating.set(false),
    });
  }

  private clearTimer(): void {
    if (this.timer !== null) {
      clearTimeout(this.timer);
      this.timer = null;
    }
  }
}

function withParts(hits: SearchHit[]) {
  return hits.map((hit) => ({ ...hit, parts: snippetParts(hit.snippetHtml) }));
}

/** Midnight that many days ago, so the same search asks for the same documents all day. */
function daysAgo(days: number | undefined): string | undefined {
  if (!days) return undefined;
  const day = new Date();
  day.setHours(0, 0, 0, 0);
  day.setDate(day.getDate() - days);
  return day.toISOString();
}
