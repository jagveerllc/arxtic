import { Component, DestroyRef, computed, effect, inject, signal, untracked } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { SourcesApiService } from '@/core/services/sources-api';
import { ToastService } from '@jagveerllc/platform/ui';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import type { LiveSection } from '@/api/sections';
import type { Source } from '@/api/types';
import { SourceHealthComponent } from '@/features/sources/source-health';
import { SourceIconComponent } from '@/features/sources/source-icon';
import {
  checkMessage,
  connectorLabel,
  hasCheckInterval,
  sourceTarget,
} from '@/features/sources/source-display';
import { LiveSectionsStore } from '../live-sections/live-sections.store';
import { headerStatus, untilLabel, type HeaderStatus } from '../live-sections/section-state';
import { counted } from '@/shared/utils/words';

/** How often the project's sources are read again while the tab is open. */
export const SOURCES_REFRESH_MS = 60_000;
/** A check asked for here is read back this long after (a check takes a few seconds). */
export const AFTER_CHECK_MS = 8_000;

/** One section reading a source (or an upstream section), with what its header says. */
export interface ReaderLine {
  section: LiveSection;
  status: HeaderStatus;
  /** The input is switched off in this section's settings. */
  off: boolean;
}

/** A source the document's sections read, with the project's record of it (null when it's gone from the project). */
export interface SourceLine {
  id: string;
  name: string;
  source: Source | null;
  readers: ReaderLine[];
  /** 3 failing or unreadable, 2 stale or unchecked, 1 changes waiting, 0 fine: the list is sorted by it. */
  attention: number;
}

/** An upstream section some of the document's sections read. */
export interface UpstreamLine {
  id: string;
  name: string;
  readers: ReaderLine[];
}

/**
 * When a source is checked next: "in 2 hours", "Due now", or why it isn't on a schedule. Notes and uploads change only
 * when someone edits them; a Manual interval only when someone asks.
 */
export function nextCheckLabel(source: Source, now: number = Date.now()): string {
  if (!hasCheckInterval(source.connectorType)) return $localize`When edited`;
  if (source.checkInterval === 'Manual') return $localize`Only when asked`;
  if (!source.nextCheckAt) return $localize`Not scheduled`;
  const until = untilLabel(source.nextCheckAt, now);
  return until ? until[0].toLocaleUpperCase() + until.slice(1) : $localize`Due now`;
}

function healthAttention(source: Source | null): number {
  if (!source) return 2;
  return source.healthStatus === 'Unhealthy' ? 3 : 0;
}

function readerAttention(status: HeaderStatus): number {
  switch (status.state) {
    case 'failing':
      return 3;
    case 'stale':
    case 'cannotCheck':
      return 2;
    case 'waiting':
      return 1;
    default:
      return 0;
  }
}

/**
 * The Sources tab: what the document's live sections read and how fresh it is. One entry per source, those needing
 * attention first (a failing or stale section, a source that can't be read): its health, when it was last checked and last
 * changed, when it's checked next, its hook, and the sections reading it (a click goes to the section). Members who
 * can edit ask for a check with Check now. Upstream sections other sections read are listed after the sources.
 */
@Component({
  selector: 'app-sources-panel',
  standalone: true,
  imports: [RelativeTimePipe, SourceHealthComponent, SourceIconComponent],
  template: `
    @if (!store) {
      <div class="empty-state px-6 py-10">
        <h3 i18n class="empty-title">Sources</h3>
        <p i18n class="empty-text">
          The sources this document's live sections read, and how fresh they are, show up here.
        </p>
      </div>
    } @else if (store.sectionIds().length === 0) {
      <div class="empty-state px-6 py-10" data-testid="sources-empty">
        <h3 i18n class="empty-title">No live sections yet</h3>
        <p i18n class="empty-text">
          Make part of this document live (select it and choose Keep this current, or type /live)
          and the sources it reads show up here, with when they last changed.
        </p>
      </div>
    } @else if (loading()) {
      <div class="space-y-3 p-4" aria-busy="true">
        <div class="skeleton h-4 w-40"></div>
        <div class="skeleton h-20 w-full"></div>
        <div class="skeleton h-20 w-full"></div>
      </div>
    } @else if (failed()) {
      <div class="empty-state px-6 py-10" data-testid="sources-error">
        <h3 i18n class="empty-title">The sources couldn't be loaded</h3>
        <p i18n class="empty-text">Check your connection and try again.</p>
        <button i18n type="button" class="btn btn-secondary btn-sm mt-4" (click)="reload()">
          Try again
        </button>
      </div>
    } @else {
      <div class="live-sources" data-testid="sources-panel">
        <p
          class="live-sources-summary"
          [attr.data-tone]="summary().tone"
          data-testid="sources-summary"
        >
          {{ summary().text }}
        </p>
        @for (line of lines(); track line.id) {
          <section
            class="live-source"
            [attr.aria-label]="line.name"
            [attr.data-source]="line.id"
            data-testid="source-line"
          >
            <header class="live-source-head">
              @if (line.source; as source) {
                <app-source-icon [type]="source.connectorType" />
              }
              <div class="min-w-0 flex-1">
                <h3 class="live-source-name" [title]="line.name">{{ line.name }}</h3>
                @if (line.source; as source) {
                  <p class="live-source-target">
                    {{ connectorLabel(source.connectorType) }}
                    @if (target(source); as target) {
                      <span aria-hidden="true">&middot;</span>
                      <span [title]="target">{{ target }}</span>
                    }
                  </p>
                }
              </div>
              @if (line.source && canCheck(line.source)) {
                <button
                  type="button"
                  class="btn btn-secondary btn-sm shrink-0"
                  [disabled]="checking().has(line.id)"
                  [attr.aria-label]="text.check(line.name)"
                  (click)="check(line.source)"
                  data-testid="source-check"
                >
                  @if (checking().has(line.id)) {
                    <span class="spinner" aria-hidden="true"></span>
                  }
                  <ng-container i18n>Check now</ng-container>
                </button>
              }
            </header>
            @if (line.source; as source) {
              <dl class="live-source-facts">
                <div>
                  <dt i18n>Health</dt>
                  <dd data-testid="source-health"><app-source-health [source]="source" /></dd>
                </div>
                <div>
                  <dt i18n>Checked</dt>
                  <dd data-testid="source-checked">
                    {{
                      source.lastFetchedAtUtc
                        ? (source.lastFetchedAtUtc | relativeTime)
                        : text.notYet
                    }}
                  </dd>
                </div>
                <div>
                  <dt i18n>Changed</dt>
                  <dd data-testid="source-changed">
                    {{ source.lastChangedAt ? (source.lastChangedAt | relativeTime) : text.notYet }}
                  </dd>
                </div>
                <div>
                  <dt i18n>Next check</dt>
                  <dd data-testid="source-next">{{ nextCheck(source) }}</dd>
                </div>
                @if (source.hook; as hook) {
                  <div>
                    <dt i18n>Hook</dt>
                    <dd data-testid="source-hook">
                      @if (!hook.enabled) {
                        <ng-container i18n>Off</ng-container>
                      } @else if (hook.lastReceivedAt) {
                        <ng-container i18n
                          >On, last {{ hook.lastReceivedAt | relativeTime }}</ng-container
                        >
                      } @else {
                        <ng-container i18n>On, nothing received yet</ng-container>
                      }
                    </dd>
                  </div>
                }
              </dl>
            } @else {
              <p i18n class="live-source-gone" data-testid="source-gone">
                This source is no longer in the project. Sections reading it skip it until it's
                replaced in their settings.
              </p>
            }
            <ul class="live-source-readers" [attr.aria-label]="text.readers(line.name)">
              @for (reader of line.readers; track reader.section.id) {
                <li>
                  <button
                    type="button"
                    class="live-source-reader"
                    (click)="reveal(reader.section.id)"
                    data-testid="source-reader"
                  >
                    {{ reader.section.title || text.untitled }}
                  </button>
                  @if (reader.off) {
                    <span i18n class="live-source-reader-state">Switched off</span>
                  } @else {
                    <span class="live-source-reader-state" [attr.data-tone]="reader.status.tone">{{
                      reader.status.label
                    }}</span>
                  }
                </li>
              }
            </ul>
          </section>
        }
        @if (upstream().length > 0) {
          <section
            class="live-source"
            i18n-aria-label
            aria-label="Sections other sections read"
            data-testid="upstream"
          >
            <header class="live-source-head">
              <h3 i18n class="live-source-name">Sections other sections read</h3>
            </header>
            <ul class="live-source-readers">
              @for (line of upstream(); track line.id) {
                <li>
                  <span class="truncate">{{ line.name }}</span>
                  <span i18n class="live-source-reader-state">read by {{ readerNames(line) }}</span>
                </li>
              }
            </ul>
          </section>
        }
        @if (lines().length === 0 && upstream().length === 0) {
          <p i18n class="empty-text px-2" data-testid="sources-none">
            This document's live sections don't read any sources yet.
          </p>
        }
      </div>
    }
  `,
})
export class SourcesPanelComponent {
  /** Words the template chooses between. */
  readonly text = {
    notYet: $localize`Not yet`,
    untitled: $localize`Untitled section`,
    check: (source: string) => $localize`Check ${source}:source: now`,
    readers: (source: string) => $localize`Sections reading ${source}:source:`,
  };
  protected readonly store = inject(LiveSectionsStore, { optional: true });
  private readonly sourcesApi = inject(SourcesApiService);
  private readonly toast = inject(ToastService);
  private readonly workspaces = inject(WorkspaceService);

  private readonly sources = signal<Source[] | null>(null);
  private readonly loadState = signal<'loading' | 'ready' | 'error'>('loading');
  readonly checking = signal<ReadonlySet<string>>(new Set());
  /** The time "next check" is counted from, moved on with every read. */
  private readonly now = signal(Date.now());

  private projectId: string | null = null;
  private refreshTimer: ReturnType<typeof setInterval> | null = null;
  private readonly afterCheckTimers = new Set<ReturnType<typeof setTimeout>>();
  private generation = 0;
  private inFlight = false;

  readonly connectorLabel = connectorLabel;

  readonly loading = computed(
    () =>
      (this.loadState() === 'loading' && this.sources() === null) ||
      (this.store?.sectionsState() === 'loading' && !this.store.sections().length)
  );
  readonly failed = computed(() => this.loadState() === 'error' && this.sources() === null);

  readonly lines = computed<SourceLine[]>(() => {
    const store = this.store;
    if (!store) return [];
    const known = new Map((this.sources() ?? []).map((s) => [s.id, s]));
    const lines = new Map<string, SourceLine>();
    for (const section of store.sections()) {
      const status = headerStatus(section, true, store.progress(section.id));
      for (const input of section.inputs) {
        if (input.kind !== 'Source' || !input.sourceId) continue;
        let line = lines.get(input.sourceId);
        if (!line) {
          const source = known.get(input.sourceId) ?? null;
          line = {
            id: input.sourceId,
            name: source?.name ?? input.name,
            source,
            readers: [],
            attention: 0,
          };
          lines.set(input.sourceId, line);
        }
        if (line.readers.some((r) => r.section.id === section.id)) continue;
        line.readers.push({ section, status, off: !input.enabled });
      }
    }
    const listed = this.sources() !== null;
    const result = [...lines.values()].map((line) => ({
      ...line,
      attention: Math.max(
        listed ? healthAttention(line.source) : 0,
        ...line.readers.filter((r) => !r.off).map((r) => readerAttention(r.status))
      ),
    }));
    // Stable: equal attention keeps document order.
    return result.sort((a, b) => b.attention - a.attention);
  });

  readonly upstream = computed<UpstreamLine[]>(() => {
    const store = this.store;
    if (!store) return [];
    const lines = new Map<string, UpstreamLine>();
    for (const section of store.sections()) {
      for (const input of section.inputs) {
        if (input.kind !== 'Section' || !input.sectionId) continue;
        const line = lines.get(input.sectionId) ?? {
          id: input.sectionId,
          name: input.name,
          readers: [],
        };
        if (!line.readers.some((r) => r.section.id === section.id)) {
          line.readers.push({
            section,
            status: headerStatus(section, true, null),
            off: !input.enabled,
          });
        }
        lines.set(input.sectionId, line);
      }
    }
    return [...lines.values()];
  });

  /** One line over the list: what needs attention, or that everything is current. */
  readonly summary = computed<{ text: string; tone: string }>(() => {
    const sections = this.store?.sections() ?? [];
    const states = sections.map(
      (s) => headerStatus(s, true, this.store?.progress(s.id) ?? null).state
    );
    const count = (state: string) => states.filter((s) => s === state).length;
    const failing = count('failing');
    const stale = count('stale');
    const unchecked = count('cannotCheck');
    const due = count('due');
    const waiting = sections
      .filter((s) => s.state === 'ChangesWaiting')
      .reduce((n, s) => n + Math.max(1, s.pendingSuggestionIds.length), 0);
    const unhealthy = this.lines().filter(
      (l) => l.source && l.source.healthStatus === 'Unhealthy'
    ).length;
    const parts = [
      failing ? $localize`${counted.sections(failing)}:sections: failing` : '',
      unhealthy ? $localize`${counted.sources(unhealthy)}:sources: unreadable` : '',
      stale ? $localize`${stale}:count: stale` : '',
      unchecked ? $localize`${unchecked}:count: can’t be checked` : '',
      waiting ? counted.changesWaiting(waiting) : '',
      due ? $localize`${due}:count: due an update` : '',
    ].filter(Boolean);
    const sources = this.lines().length;
    const head = `${counted.liveSections(sections.length)}, ${counted.sources(sources)}`;
    if (parts.length === 0)
      return states.every((s) => s === 'upToDate')
        ? { text: $localize`${head}:counts:. Everything is up to date.`, tone: 'success' }
        : { text: `${head}.`, tone: 'neutral' };
    return {
      text: `${head}. ${parts.join(', ')}.`,
      tone: failing || unhealthy ? 'danger' : stale || unchecked ? 'warning' : 'accent',
    };
  });

  constructor() {
    // The project's sources, read once the document has a live section, and again when it moves to another project.
    effect(() => {
      const projectId = this.store?.document()?.projectId ?? null;
      const live = (this.store?.sectionIds().length ?? 0) > 0;
      untracked(() => {
        if (projectId !== this.projectId) {
          this.projectId = projectId;
          this.sources.set(null);
          this.loadState.set('loading');
        }
        if (live && this.sources() === null && this.loadState() === 'loading' && !this.inFlight)
          void this.reload();
      });
    });
    this.refreshTimer = setInterval(() => {
      if (globalThis.document?.visibilityState !== 'hidden' && this.sources() !== null)
        void this.reload();
    }, SOURCES_REFRESH_MS);
    inject(DestroyRef).onDestroy(() => {
      this.generation++;
      if (this.refreshTimer) clearInterval(this.refreshTimer);
      for (const timer of this.afterCheckTimers) clearTimeout(timer);
    });
  }

  /** `GET projects/{id}/sources`. What's shown stays when a refresh fails. */
  async reload(): Promise<void> {
    const projectId = this.projectId;
    if (!projectId) return;
    const generation = ++this.generation;
    if (this.sources() === null) this.loadState.set('loading');
    this.inFlight = true;
    try {
      const sources = await firstValueFrom(this.sourcesApi.list(projectId, { quiet: true }));
      if (generation !== this.generation) return;
      this.now.set(Date.now());
      this.sources.set(sources);
      this.loadState.set('ready');
    } catch {
      if (generation !== this.generation) return;
      this.loadState.set('error');
    } finally {
      if (generation === this.generation) this.inFlight = false;
    }
  }

  target(source: Source): string | null {
    return sourceTarget(source);
  }

  nextCheck(source: Source): string {
    return nextCheckLabel(source, this.now());
  }

  /** Check now: editors, for sources a schedule or a person checks (notes and uploads only change when edited). */
  canCheck(source: Source): boolean {
    return (
      this.workspaces.canEdit() &&
      hasCheckInterval(source.connectorType) &&
      !this.store?.document()?.deletedAt
    );
  }

  check(source: Source): void {
    const projectId = this.projectId;
    if (!projectId || this.checking().has(source.id)) return;
    this.setChecking(source.id, true);
    this.sourcesApi.requestCheck(projectId, source.id).subscribe({
      next: (result) => {
        this.setChecking(source.id, false);
        this.toast.info(checkMessage(result.outcome));
        const timer = setTimeout(() => {
          this.afterCheckTimers.delete(timer);
          void this.reload();
          void this.store?.loadSections();
        }, AFTER_CHECK_MS);
        this.afterCheckTimers.add(timer);
      },
      // The error interceptor says what went wrong (a 429 included).
      error: () => this.setChecking(source.id, false),
    });
  }

  /** Brings the section into view and marks it for a moment, as a notification's link does. */
  reveal(sectionId: string): void {
    this.store?.reveal(sectionId);
  }

  readerNames(line: UpstreamLine): string {
    return line.readers.map((r) => r.section.title || $localize`Untitled section`).join(', ');
  }

  private setChecking(id: string, on: boolean): void {
    this.checking.update((set) => {
      const next = new Set(set);
      if (on) next.add(id);
      else next.delete(id);
      return next;
    });
  }
}
