import { Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { DocumentsApiService } from '@/core/services/documents-api';
import { ToastService, ConfirmDialogComponent } from '@jagveerllc/platform/ui';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { DocumentRowComponent } from '@/features/projects/document-row';
import { ProjectsStore } from '@/features/projects/projects.store';
import { StarredDocumentsStore } from '@/features/projects/starred.store';
import type { DocumentSummary } from '@/api/documents';
import type { Subscription } from 'rxjs';

/**
 * Deleted documents (`/w/:slug/trash`), most recently deleted first. Members and above restore them or delete them
 * for good; Viewers only see the list.
 */
@Component({
  selector: 'app-trash-page',
  standalone: true,
  imports: [ConfirmDialogComponent, DocumentRowComponent],
  template: `
    <div class="page">
      <div class="page-header">
        <div>
          <h1 class="page-title" i18n>Trash</h1>
          <p class="page-subtitle">
            <ng-container i18n
              >You can restore a deleted document for 30 days. Then it is deleted for
              good.</ng-container
            >
            @if (!workspaces.canEdit()) {
              &ngsp;<ng-container i18n
                >You're a Viewer here, so you can't restore them.</ng-container
              >
            }
          </p>
        </div>
      </div>

      @if (loading()) {
        <div class="card-flush" aria-busy="true">
          @for (i of [1, 2]; track i) {
            <div class="list-row py-3">
              <div class="skeleton size-8 rounded-lg"></div>
              <div class="flex-1">
                <div class="skeleton mb-2 h-4 w-48"></div>
                <div class="skeleton h-3 w-28"></div>
              </div>
            </div>
          }
        </div>
      } @else if (failed()) {
        <p class="notice notice-danger" role="alert" data-testid="trash-error">
          <span i18n>The trash couldn’t be loaded.</span>
          <button type="button" class="link" (click)="retry()" i18n>Try again</button>
        </p>
      } @else if (documents().length > 0) {
        <div class="card-flush" data-testid="trash">
          @for (document of documents(); track document.id) {
            <app-document-row
              [document]="document"
              [projectName]="projects.nameOf(document.projectId)"
              meta="deleted"
            >
              @if (workspaces.canEdit()) {
                <button
                  type="button"
                  (click)="restore(document)"
                  [disabled]="busyId() === document.id"
                  class="btn btn-secondary btn-sm"
                  [attr.aria-label]="restoreLabel(document)"
                  data-testid="restore"
                >
                  @if (busyId() === document.id) {
                    <span class="spinner spinner-sm"></span>
                  } @else {
                    <svg
                      class="sm:hidden"
                      fill="none"
                      viewBox="0 0 24 24"
                      stroke="currentColor"
                      stroke-width="1.6"
                      aria-hidden="true"
                    >
                      <path
                        stroke-linecap="round"
                        stroke-linejoin="round"
                        d="M9 15L3 9m0 0l6-6M3 9h12a6 6 0 010 12h-3"
                      />
                    </svg>
                  }
                  <span class="hidden sm:inline" i18n>Restore</span>
                </button>
                <button
                  type="button"
                  (click)="deleting.set(document)"
                  [disabled]="busyId() === document.id"
                  class="btn btn-ghost btn-icon btn-sm hover:enabled:text-danger-fg"
                  [attr.aria-label]="deleteLabel(document)"
                  [title]="text.deleteForGood"
                  data-testid="delete-forever"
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
                      d="M14.74 9l-.346 9m-4.788 0L9.26 9m9.968-3.21c.342.052.682.107 1.022.166m-1.022-.165L18.16 19.673a2.25 2.25 0 01-2.244 2.077H8.084a2.25 2.25 0 01-2.244-2.077L4.772 5.79m14.456 0a48.108 48.108 0 00-3.478-.397m-12 .562c.34-.059.68-.114 1.022-.165m0 0a48.11 48.11 0 013.478-.397m7.5 0v-.916c0-1.18-.91-2.164-2.09-2.201a51.964 51.964 0 00-3.32 0c-1.18.037-2.09 1.022-2.09 2.201v.916m7.5 0a48.667 48.667 0 00-7.5 0"
                    />
                  </svg>
                </button>
              }
            </app-document-row>
          }
        </div>
      } @else {
        <div class="panel empty-state" data-testid="trash-empty">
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
                d="M14.74 9l-.346 9m-4.788 0L9.26 9m9.968-3.21c.342.052.682.107 1.022.166m-1.022-.165L18.16 19.673a2.25 2.25 0 01-2.244 2.077H8.084a2.25 2.25 0 01-2.244-2.077L4.772 5.79m14.456 0a48.108 48.108 0 00-3.478-.397m-12 .562c.34-.059.68-.114 1.022-.165m0 0a48.11 48.11 0 013.478-.397m7.5 0v-.916c0-1.18-.91-2.164-2.09-2.201a51.964 51.964 0 00-3.32 0c-1.18.037-2.09 1.022-2.09 2.201v.916m7.5 0a48.667 48.667 0 00-7.5 0"
              />
            </svg>
          </div>
          <h2 class="empty-title" i18n>The trash is empty</h2>
          <p class="empty-text" i18n>
            Documents you move to the trash show up here, and can be restored.
          </p>
        </div>
      }
    </div>

    @if (deleting(); as document) {
      <app-confirm-dialog
        [title]="text.deleteTitle"
        [message]="deleteMessage(document)"
        [confirmLabel]="text.deleteForGood"
        [cancelLabel]="text.cancel"
        (confirmed)="deletePermanently(document)"
        (cancelled)="deleting.set(null)"
      />
    }
  `,
})
export class TrashPageComponent {
  private readonly api = inject(DocumentsApiService);
  private readonly toast = inject(ToastService);
  readonly workspaces = inject(WorkspaceService);
  readonly projects = inject(ProjectsStore);
  private readonly starred = inject(StarredDocumentsStore);

  readonly text = {
    deleteForGood: $localize`Delete for good`,
    deleteTitle: $localize`Delete for good?`,
    cancel: $localize`Cancel`,
  };

  readonly loading = signal(true);
  readonly failed = signal(false);
  private readonly trashed = signal<DocumentSummary[]>([]);
  readonly busyId = signal<string | null>(null);
  private request?: Subscription;
  readonly deleting = signal<DocumentSummary | null>(null);

  /** The API lists the trash by last edit; here the most recently deleted come first. */
  readonly documents = computed(() => [...this.trashed()].sort(byDeletedAt));

  constructor() {
    effect(() => {
      if (this.workspaces.current()?.slug) {
        untracked(() => {
          this.projects.ensureLoaded();
          this.load();
        });
      }
    });
  }

  restoreLabel(document: DocumentSummary): string {
    return $localize`Restore ${titleOf(document)}:title:`;
  }

  deleteLabel(document: DocumentSummary): string {
    return $localize`Delete ${titleOf(document)}:title: for good`;
  }

  deleteMessage(document: DocumentSummary): string {
    return $localize`${titleOf(document)}:title: is deleted with its history and files. This can't be undone.`;
  }

  restore(document: DocumentSummary): void {
    this.busyId.set(document.id);
    this.api.restoreFromTrash(document.id).subscribe({
      next: () => {
        this.busyId.set(null);
        this.remove(document.id);
        // A star it had is back with it.
        this.starred.reload();
        this.toast.success($localize`${titleOf(document)}:title: is back in its project.`);
      },
      error: () => this.busyId.set(null),
    });
  }

  deletePermanently(document: DocumentSummary): void {
    this.deleting.set(null);
    this.busyId.set(document.id);
    this.api.deletePermanently(document.id).subscribe({
      next: () => {
        this.busyId.set(null);
        this.remove(document.id);
        this.toast.success($localize`Deleted for good.`);
      },
      error: () => this.busyId.set(null),
    });
  }

  private remove(id: string): void {
    this.trashed.update((list) => list.filter((d) => d.id !== id));
  }

  retry(): void {
    this.load();
  }

  /** A newer load (another workspace, Try again) cancels the one in flight, so a late answer can't replace it. */
  private load(): void {
    this.request?.unsubscribe();
    this.loading.set(true);
    this.failed.set(false);
    this.request = this.api.list({ deleted: true }, { quiet: true }).subscribe({
      next: (documents) => {
        this.trashed.set(documents);
        this.loading.set(false);
      },
      error: () => {
        this.trashed.set([]);
        this.failed.set(true);
        this.loading.set(false);
      },
    });
  }
}

const titleOf = (document: DocumentSummary): string => document.title || $localize`Untitled`;

/** Most recently deleted first. */
function byDeletedAt(a: DocumentSummary, b: DocumentSummary): number {
  const deleted = (d: DocumentSummary) => (d.deletedAt ? Date.parse(d.deletedAt) : 0);
  return deleted(b) - deleted(a);
}
