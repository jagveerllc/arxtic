import { Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { catchError, of } from 'rxjs';
import { ToastService, ConfirmDialogComponent } from '@jagveerllc/platform/ui';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import { AddSourceFormComponent } from '../add-source-form';
import { SourceHealthComponent } from '@/features/sources/source-health';
import { SourceIconComponent } from '@/features/sources/source-icon';
import { ConnectedAccountsComponent } from '@/features/sources/accounts/connected-accounts';
import {
  SourceSettingsDialogComponent,
  type SourceSettingsTab,
} from '@/features/sources/source-settings-dialog';
import {
  CHECK_INTERVALS,
  connectorLabel,
  hasCheckInterval,
  intervalAllowed,
  intervalLabel,
  sourceTarget,
} from '@/features/sources/source-display';
import type { CheckInterval, Source, SourceHookSummary } from '@/api/types';
import { SourcesApiService } from '@/core/services/sources-api';
import { inSentence } from '@/shared/utils/words';

/**
 * A project's sources: what they read, their health, how often they're checked and when they last changed; their
 * hooks; and the accounts the project's sources read through.
 */
@Component({
  selector: 'app-sources-tab',
  standalone: true,
  imports: [
    AddSourceFormComponent,
    ConfirmDialogComponent,
    ConnectedAccountsComponent,
    RelativeTimePipe,
    SourceHealthComponent,
    SourceIconComponent,
    SourceSettingsDialogComponent,
  ],
  template: `
    <app-connected-accounts [projectId]="projectId()" />

    @if (loading()) {
      <div class="card-flush" aria-busy="true">
        @for (i of [1, 2]; track i) {
          <div class="list-row">
            <div class="skeleton size-9 rounded-lg"></div>
            <div class="flex-1">
              <div class="skeleton mb-2 h-4 w-32"></div>
              <div class="skeleton h-3 w-20"></div>
            </div>
          </div>
        }
      </div>
    } @else {
      <div class="section-header">
        <h2 i18n class="section-title">
          Sources <span class="font-normal text-fg-3">{{ sources().length }}</span>
        </h2>
        @if (workspaces.canEdit() && !showAddForm()) {
          <button
            type="button"
            (click)="showAddForm.set(true)"
            class="btn btn-primary"
            data-testid="add-source"
          >
            <svg
              fill="none"
              viewBox="0 0 24 24"
              stroke="currentColor"
              stroke-width="2"
              aria-hidden="true"
            >
              <path stroke-linecap="round" stroke-linejoin="round" d="M12 4.5v15m7.5-7.5h-15" />
            </svg>
            <ng-container i18n>Add source</ng-container>
          </button>
        }
      </div>

      @if (showAddForm()) {
        <div class="mb-8">
          <app-add-source-form
            [projectId]="projectId()"
            (created)="onSourceCreated($event)"
            (cancel)="showAddForm.set(false)"
          />
        </div>
      }

      @if (failed()) {
        <p class="notice notice-danger mb-4" role="alert" data-testid="sources-error">
          <span i18n>Sources couldn’t be loaded.</span>
          <button type="button" class="link" (click)="loadSources(projectId())" i18n>
            Try again
          </button>
        </p>
      }
      @if (sources().length === 0 && !showAddForm() && !failed()) {
        <div class="panel empty-state">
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
          <h3 i18n class="empty-title">No sources yet</h3>
          <p i18n class="empty-text">
            Sources are what this project's documents keep up with: a web page, a GitHub repository,
            an RSS feed, an API, a file or your own notes.
          </p>
          @if (workspaces.canEdit()) {
            <button i18n type="button" (click)="showAddForm.set(true)" class="btn btn-primary mt-6">
              Add source
            </button>
          }
        </div>
      } @else if (sources().length > 0) {
        <div class="card-flush" data-testid="sources">
          @for (source of sources(); track source.id) {
            <div class="list-row flex-wrap gap-y-3" data-testid="source-row">
              <div class="flex min-w-0 flex-1 basis-64 items-center gap-4">
                <app-source-icon [type]="source.connectorType" />
                <div class="min-w-0">
                  <h3 class="truncate text-sm font-medium text-fg">{{ source.name }}</h3>
                  <p class="mt-0.5 flex min-w-0 items-center gap-2 text-xs text-fg-3">
                    <span class="shrink-0">{{ connectorLabel(source.connectorType) }}</span>
                    @if (target(source); as target) {
                      <span class="text-fg-4" aria-hidden="true">&middot;</span>
                      <span class="truncate" [title]="target">{{ target }}</span>
                    }
                  </p>
                  <p class="mt-0.5 flex flex-wrap items-center gap-x-2 text-xs text-fg-3">
                    <app-source-health [source]="source" />
                    @if (source.lastChangedAt) {
                      <span class="text-fg-4" aria-hidden="true">&middot;</span>
                      <span i18n>Changed {{ source.lastChangedAt | relativeTime }}</span>
                    } @else if (source.lastFetchedAtUtc) {
                      <span class="text-fg-4" aria-hidden="true">&middot;</span>
                      <span i18n>Read {{ source.lastFetchedAtUtc | relativeTime }}</span>
                    }
                    @if (!workspaces.canEdit() && hasCheckInterval(source.connectorType)) {
                      <span class="text-fg-4" aria-hidden="true">&middot;</span>
                      <span i18n
                        >Checked {{ inSentence(intervalLabel(source.checkInterval)) }}</span
                      >
                    }
                    @if (source.hook; as hook) {
                      <span class="text-fg-4" aria-hidden="true">&middot;</span>
                      @if (workspaces.canEdit()) {
                        <button
                          type="button"
                          class="link text-xs"
                          (click)="openSettings(source, 'hook')"
                          [attr.aria-label]="text.hook(source.name, hookLine(hook))"
                          data-testid="source-hook"
                        >
                          {{ hookLine(hook) }}
                        </button>
                      } @else {
                        <span data-testid="source-hook">{{ hookLine(hook) }}</span>
                      }
                    }
                  </p>
                </div>
              </div>
              @if (workspaces.canEdit()) {
                <div class="ml-auto flex items-center gap-1">
                  @if (hasCheckInterval(source.connectorType)) {
                    <label i18n class="sr-only" [for]="'interval-' + source.id"
                      >How often {{ source.name }} is checked</label
                    >
                    <select
                      [id]="'interval-' + source.id"
                      class="select h-8 w-auto py-0 text-[13px]"
                      (change)="changeInterval(source, $any($event.target))"
                      [disabled]="savingInterval() === source.id"
                      data-testid="source-interval"
                    >
                      @for (option of intervals; track option.value) {
                        <option
                          [value]="option.value"
                          [selected]="option.value === source.checkInterval"
                          [disabled]="!allowed(option.value)"
                        >
                          {{ option.label }}
                        </option>
                      }
                    </select>
                  }
                  <button
                    type="button"
                    (click)="openSettings(source, 'settings')"
                    class="btn btn-ghost btn-icon btn-sm"
                    i18n-title
                    title="Edit {{ source.name }}"
                    [attr.aria-label]="text.edit(source.name)"
                    data-testid="source-edit"
                  >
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
                        d="M16.862 4.487l1.687-1.688a1.875 1.875 0 112.652 2.652L6.832 19.82a4.5 4.5 0 01-1.897 1.13l-2.685.8.8-2.685a4.5 4.5 0 011.13-1.897L16.863 4.487zm0 0L19.5 7.125"
                      />
                    </svg>
                  </button>
                  <button
                    type="button"
                    (click)="askDelete(source)"
                    [disabled]="deletingSourceId() === source.id"
                    class="btn btn-ghost btn-icon btn-sm hover:enabled:text-danger-fg"
                    i18n-title
                    title="Delete source"
                    i18n-aria-label
                    aria-label="Delete source"
                  >
                    @if (deletingSourceId() === source.id) {
                      <span class="spinner spinner-sm"></span>
                    } @else {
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
                          d="M14.74 9l-.346 9m-4.788 0L9.26 9m9.968-3.21c.342.052.682.107 1.022.166m-1.022-.165L18.16 19.673a2.25 2.25 0 01-2.244 2.077H8.084a2.25 2.25 0 01-2.244-2.077L4.772 5.79m14.456 0a48.108 48.108 0 00-3.478-.397m-12 .562c.34-.059.68-.114 1.022-.165m0 0a48.11 48.11 0 013.478-.397m7.5 0v-.916c0-1.18-.91-2.164-2.09-2.201a51.964 51.964 0 00-3.32 0c-1.18.037-2.09 1.022-2.09 2.201v.916m7.5 0a48.667 48.667 0 00-7.5 0"
                        />
                      </svg>
                    }
                  </button>
                </div>
              }
            </div>
          }
        </div>
      }
    }

    @if (editing(); as edit) {
      <app-source-settings-dialog
        [projectId]="projectId()"
        [source]="edit.source"
        [initialTab]="edit.tab"
        (saved)="onSourceSaved($event)"
        (hookChanged)="onHookChanged(edit.source.id, $event)"
        (inboundAddressChanged)="onInboundAddressChanged(edit.source.id, $event)"
        (closed)="editing.set(null)"
      />
    }

    @if (pendingDelete(); as source) {
      <app-confirm-dialog
        i18n-title
        title="Delete this source?"
        [message]="deleteMessage(source)"
        i18n-confirmLabel
        confirmLabel="Delete source"
        (confirmed)="deleteSource(source)"
        (cancelled)="pendingDelete.set(null)"
      />
    }
  `,
})
export class SourcesTabComponent {
  readonly text = {
    edit: (source: string) => $localize`Edit ${source}:source:`,
    hook: (source: string, state: string) => $localize`Hook of ${source}:source:: ${state}:state:`,
  };
  readonly workspaces = inject(WorkspaceService);
  private readonly sourcesApi = inject(SourcesApiService);
  private readonly relative = new RelativeTimePipe();
  private readonly toast = inject(ToastService);

  readonly projectId = input.required<string>();
  readonly loading = signal(true);
  readonly failed = signal(false);
  readonly sources = signal<Source[]>([]);
  readonly showAddForm = signal(false);
  readonly deletingSourceId = signal<string | null>(null);
  readonly savingInterval = signal<string | null>(null);
  readonly pendingDelete = signal<Source | null>(null);
  readonly editing = signal<{ source: Source; tab: SourceSettingsTab } | null>(null);

  readonly intervals = CHECK_INTERVALS;
  /** The plan's shortest check interval, in minutes. */
  readonly floor = computed(() => this.workspaces.limit('min_check_interval'));

  readonly connectorLabel = connectorLabel;
  readonly hasCheckInterval = hasCheckInterval;
  readonly intervalLabel = intervalLabel;
  readonly inSentence = inSentence;
  readonly target = sourceTarget;

  constructor() {
    effect(() => {
      const projectId = this.projectId();
      untracked(() => this.loadSources(projectId));
    });
  }

  allowed(interval: CheckInterval): boolean {
    return intervalAllowed(interval, this.floor());
  }

  /**
   * Saves a new check interval. The connection settings go back as the API gave them (secrets left out keep their
   * stored values). If the server refuses (a floor shorter than the plan's: 422 `check-interval-too-short`, shown by
   * the error interceptor), the select goes back to the saved interval.
   */
  changeInterval(source: Source, select: HTMLSelectElement): void {
    const previous = source.checkInterval;
    const checkInterval = select.value as CheckInterval;
    if (checkInterval === previous) {
      return;
    }
    this.savingInterval.set(source.id);
    this.sourcesApi
      .update(this.projectId(), source.id, {
        name: source.name,
        connectionConfig: source.connectionConfig,
        checkInterval,
      })
      .subscribe({
        next: (updated) => {
          this.savingInterval.set(null);
          this.replace(updated);
          this.toast.success(
            $localize`${updated.name}:source: is now checked ${inSentence(intervalLabel(updated.checkInterval))}:interval:.`
          );
        },
        error: () => {
          this.savingInterval.set(null);
          select.value = previous;
        },
      });
  }

  /** Asks first which live sections read it, so the question can name them. */
  askDelete(source: Source): void {
    this.sourcesApi
      .get(this.projectId(), source.id)
      .pipe(catchError(() => of(source)))
      .subscribe((read) => {
        if (read.projectId === this.projectId()) this.pendingDelete.set(read);
      });
  }

  deleteMessage({ name, readBy = [] }: Source): string {
    const removed = $localize`${name}:source: is removed from the project, with everything read from it. Documents keep their text.`;
    if (!readBy.length) return removed;
    const sections = readBy
      .slice(0, 5)
      .map((r) => `${r.section.title} (${r.document.title || $localize`Untitled`})`)
      .concat(readBy.length > 5 ? [$localize`${readBy.length - 5}:count: more`] : [])
      .join(', ');
    return $localize`${removed}:removed: These live sections read it and need another source: ${sections}:sections:.`;
  }

  deleteSource(source: Source): void {
    this.pendingDelete.set(null);
    this.deletingSourceId.set(source.id);
    this.sourcesApi.remove(this.projectId(), source.id).subscribe({
      next: () => {
        this.sources.update((list) => list.filter((s) => s.id !== source.id));
        this.deletingSourceId.set(null);
        this.toast.success($localize`Source deleted.`);
      },
      error: () => this.deletingSourceId.set(null),
    });
  }

  openSettings(source: Source, tab: SourceSettingsTab): void {
    this.editing.set({ source, tab });
  }

  onSourceSaved(source: Source): void {
    this.editing.set(null);
    this.replace(source);
  }

  /** The hook changed in the settings dialog: the row's line follows, and the dialog keeps the same source. */
  onHookChanged(sourceId: string, hook: SourceHookSummary | null): void {
    this.sources.update((list) => list.map((s) => (s.id === sourceId ? { ...s, hook } : s)));
  }

  onInboundAddressChanged(sourceId: string, inboundAddress: string): void {
    this.sources.update((list) =>
      list.map((s) => (s.id === sourceId ? { ...s, inboundAddress } : s))
    );
  }

  /** "Hook on · last request 3 minutes ago", for the row. */
  hookLine(hook: SourceHookSummary): string {
    if (!hook.enabled) return $localize`Hook off`;
    return hook.lastReceivedAt
      ? $localize`Hook on · last request ${this.relative.transform(hook.lastReceivedAt)}:date:`
      : $localize`Hook on`;
  }

  onSourceCreated(source: Source): void {
    this.showAddForm.set(false);
    this.sources.update((list) => [source, ...list]);
    // An inbound email source is only useful once its new address is copied somewhere: show it at once.
    if (source.connectorType === 'InboundEmail' && source.inboundAddress) {
      this.openSettings(source, 'settings');
    }
  }

  /** The project `sources` belongs to. */
  private loadedProjectId: string | null = null;

  private replace(updated: Source): void {
    this.sources.update((list) => list.map((s) => (s.id === updated.id ? updated : s)));
  }

  loadSources(projectId: string): void {
    // Another project's sources never show under this one while it loads.
    if (projectId !== this.loadedProjectId) this.sources.set([]);
    this.loading.set(true);
    this.failed.set(false);
    this.sourcesApi.list(projectId, { quiet: true }).subscribe({
      next: (sources) => {
        // The answer for a project the page moved away from arrives too late to show.
        if (projectId !== this.projectId()) return;
        this.loadedProjectId = projectId;
        this.sources.set(sources);
        this.loading.set(false);
      },
      error: () => {
        if (projectId !== this.projectId()) return;
        this.failed.set(true);
        this.loading.set(false);
      },
    });
  }
}
