import { Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { ArchivesApiService } from '@/core/services/archives-api';
import { ToastService } from '@jagveerllc/platform/ui';
import { ArchiveProgressComponent } from './archive-progress';
import { isFinished, type ArchiveView } from '@/api/archives';
import { formatDate } from '@jagveerllc/platform/i18n';
import { counted } from '@/shared/utils/words';

/**
 * The person's own exports and imports here (CONTRACTS C48.5), newest first: a project's (`projectId`) or the whole
 * workspace's (`scope="Workspace"`). A finished export downloads until it expires; each can be opened for its report or
 * removed.
 */
@Component({
  selector: 'app-archive-history',
  standalone: true,
  imports: [ArchiveProgressComponent],
  template: `
    @if (loadFailed()) {
      <p class="text-sm text-fg-3" data-testid="archive-history-failed">
        <ng-container i18n>Your recent exports and imports couldn't be loaded.</ng-container>&ngsp;
        <button i18n type="button" class="link" (click)="reload()">Try again</button>
      </p>
    } @else if (items().length) {
      <ul class="divide-y divide-line rounded-lg border border-line" data-testid="archive-history">
        @for (archive of items(); track archive.id) {
          <li class="px-3 py-2.5">
            <div class="flex flex-wrap items-center gap-x-3 gap-y-1">
              <span class="badge" [class.badge-accent]="archive.kind === 'Export'">{{
                archive.kind === 'Export' ? text.export : text.import
              }}</span>
              <span class="min-w-0 flex-1 truncate text-sm text-fg" [title]="archive.fileName">{{
                archive.fileName
              }}</span>
              <span class="text-xs text-fg-3">{{ when(archive) }}</span>
            </div>
            <div class="mt-1.5 flex flex-wrap items-center gap-2 text-sm">
              <span [class]="statusClass(archive)" data-testid="archive-status">{{
                statusText(archive)
              }}</span>
              <span class="flex-1"></span>
              @if (archive.downloadUrl) {
                <a
                  i18n
                  [href]="archive.downloadUrl"
                  [attr.download]="archive.fileName"
                  class="btn btn-secondary btn-sm"
                  >Download</a
                >
              }
              <button
                type="button"
                class="btn btn-ghost btn-sm"
                (click)="toggle(archive.id)"
                [attr.aria-expanded]="openId() === archive.id"
                [attr.aria-controls]="'archive-' + archive.id"
              >
                {{
                  openId() === archive.id
                    ? text.hide
                    : isFinished(archive)
                      ? text.details
                      : text.progress
                }}
              </button>
              @if (isFinished(archive)) {
                <button
                  i18n
                  type="button"
                  class="btn btn-ghost btn-sm hover:enabled:text-danger-fg"
                  [disabled]="removingId() === archive.id"
                  (click)="remove(archive)"
                  [attr.aria-label]="text.remove(archive.fileName)"
                  data-testid="archive-remove"
                >
                  Remove
                </button>
              }
            </div>
            @if (openId() === archive.id) {
              <div class="mt-3" [id]="'archive-' + archive.id">
                <app-archive-progress [archive]="archive" (finished)="replace($event)" />
              </div>
            }
          </li>
        }
      </ul>
    } @else if (loaded()) {
      <p i18n class="text-sm text-fg-3" data-testid="archive-history-empty">Nothing yet.</p>
    }
  `,
})
export class ArchiveHistoryComponent {
  /** Words the template chooses between. */
  readonly text = {
    export: $localize`Export`,
    import: $localize`Import`,
    hide: $localize`Hide`,
    details: $localize`Details`,
    progress: $localize`Progress`,
    remove: (file: string) => $localize`Remove ${file}:file: from the list`,
  };
  private readonly workspaces = inject(WorkspaceService);
  private readonly slug = computed(() => this.workspaces.current()?.slug);
  private loadGeneration = 0;
  private readonly api = inject(ArchivesApiService);
  private readonly toast = inject(ToastService);

  /** Only this project's; null with scope Workspace for the workspace exports. */
  readonly projectId = input<string | null>(null);
  readonly scope = input<'Project' | 'Workspace'>('Project');

  readonly archives = signal<ArchiveView[]>([]);
  readonly loaded = signal(false);
  readonly loadFailed = signal(false);
  readonly openId = signal<string | null>(null);
  readonly removingId = signal<string | null>(null);

  readonly items = computed(() =>
    this.archives().filter((archive) =>
      this.scope() === 'Workspace'
        ? archive.scope === 'Workspace'
        : archive.projectId === this.projectId()
    )
  );

  readonly isFinished = isFinished;

  constructor() {
    // A reused settings route must drop the previous workspace's download links.
    effect(() => {
      const current = this.slug();
      this.archives.set([]);
      this.openId.set(null);
      this.removingId.set(null);
      this.loaded.set(false);
      this.loadFailed.set(false);
      if (current) untracked(() => this.reload());
    });
  }

  reload(): void {
    const slug = this.slug();
    if (!slug) return;
    const generation = ++this.loadGeneration;
    const current = () => generation === this.loadGeneration && this.slug() === slug;
    this.loadFailed.set(false);
    this.api.list().subscribe({
      next: (archives) => {
        if (!current()) return;
        this.archives.set(archives);
        this.loaded.set(true);
      },
      error: () => {
        if (current()) this.loadFailed.set(true);
      },
    });
  }

  toggle(id: string): void {
    this.openId.update((open) => (open === id ? null : id));
  }

  replace(archive: ArchiveView): void {
    this.archives.update((list) => list.map((item) => (item.id === archive.id ? archive : item)));
  }

  remove(archive: ArchiveView): void {
    const slug = this.slug();
    this.removingId.set(archive.id);
    this.api.delete(archive.id).subscribe({
      next: () => {
        if (this.slug() !== slug) return;
        this.removingId.set(null);
        this.archives.update((list) => list.filter((item) => item.id !== archive.id));
        this.toast.success(
          archive.kind === 'Export'
            ? $localize`Export removed.`
            : $localize`Import removed from the list.`
        );
      },
      error: () => {
        if (this.slug() === slug) this.removingId.set(null);
      },
    });
  }

  statusText(archive: ArchiveView): string {
    switch (archive.status) {
      case 'Queued':
        return $localize`Waiting to start`;
      case 'Running':
        return archive.itemsTotal
          ? $localize`Running: ${archive.itemsDone}:itemsDone: of ${archive.itemsTotal}:itemsTotal:`
          : $localize`Running`;
      case 'Failed':
        return $localize`Failed`;
      default: {
        const documents = counted.documents(archive.report?.documents ?? 0);
        return archive.kind === 'Export'
          ? archive.downloadUrl
            ? documents
            : $localize`Expired`
          : $localize`${documents}:documents: imported`;
      }
    }
  }

  statusClass(archive: ArchiveView): string {
    return archive.status === 'Failed' ? 'text-danger-fg' : 'text-fg-2';
  }

  when(archive: ArchiveView): string {
    return formatDate(archive.createdAt, 'dateTime');
  }
}
