import { Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { Router } from '@angular/router';
import { DocumentsApiService } from '@/core/services/documents-api';
import { ToastService, ConfirmDialogComponent } from '@jagveerllc/platform/ui';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { DocumentRowComponent } from '../document-row';
import { CreateDocumentDialogComponent } from '../create-document-dialog';
import { DuplicateDocumentDialogComponent } from '../duplicate-document-dialog';
import { StarButtonComponent } from '../star-button';
import { StarredDocumentsStore } from '../starred.store';
import { AssistantDraftButtonComponent } from '@/features/assistant/draft-dialog';
import { ImportGoogleDocDialogComponent } from '@/features/sources/google/import-google-doc-dialog';
import { APP_CONFIG } from '@/core/config';
import { ExportArchiveDialogComponent } from '@/features/archives/export-archive-dialog';
import { ImportArchiveDialogComponent } from '@/features/archives/import-archive-dialog';
import type { DocumentDetail, DocumentSummary } from '@/api/documents';

/** Due or overdue for review (C12.2). */
const isDue = (document: DocumentSummary) =>
  !!document.review && document.review.state !== 'Verified';

/**
 * A project's documents, most recently edited first: open, star, create (blank, from Markdown or Word, from a zip of
 * them, or from a Google Doc when the server has Google Drive), duplicate, move to the trash, and export them all as a
 * zip (C48). While some are due for review, a filter shows only those.
 */
@Component({
  selector: 'app-documents-tab',
  standalone: true,
  imports: [
    DocumentRowComponent,
    CreateDocumentDialogComponent,
    ConfirmDialogComponent,
    DuplicateDocumentDialogComponent,
    StarButtonComponent,
    AssistantDraftButtonComponent,
    ImportGoogleDocDialogComponent,
    ExportArchiveDialogComponent,
    ImportArchiveDialogComponent,
  ],
  template: `
    <div class="section-header">
      <h2 class="section-title">
        <ng-container i18n>Documents</ng-container>&ngsp;
        @if (!loading()) {
          <span class="font-normal text-fg-3">{{ documents().length }}</span>
        }
      </h2>
      <div class="page-actions">
        @if (!loading() && documents().length > 0) {
          <button
            type="button"
            (click)="showExport.set(true)"
            class="btn btn-secondary"
            data-testid="export-project"
          >
            <svg
              fill="none"
              viewBox="0 0 24 24"
              stroke="currentColor"
              stroke-width="1.6"
              aria-hidden="true"
            >
              <path
                stroke-linecap="round"
                stroke-linejoin="round"
                d="M3 16.5v2.25A2.25 2.25 0 005.25 21h13.5A2.25 2.25 0 0021 18.75V16.5M16.5 12L12 16.5m0 0L7.5 12m4.5 4.5V3"
              />
            </svg>
            <ng-container i18n>Export</ng-container>
          </button>
        }
        @if (workspaces.canEdit()) {
          <button
            type="button"
            (click)="showImport.set(true)"
            class="btn btn-secondary"
            data-testid="import-markdown"
          >
            <svg
              fill="none"
              viewBox="0 0 24 24"
              stroke="currentColor"
              stroke-width="1.6"
              aria-hidden="true"
            >
              <path
                stroke-linecap="round"
                stroke-linejoin="round"
                d="M3 16.5v2.25A2.25 2.25 0 005.25 21h13.5A2.25 2.25 0 0021 18.75V16.5m-13.5-9L12 3m0 0l4.5 4.5M12 3v13.5"
              />
            </svg>
            <ng-container i18n>Import</ng-container>
          </button>
          @if (googleDocs) {
            <button
              i18n
              type="button"
              (click)="showGoogleImport.set(true)"
              class="btn btn-secondary"
              data-testid="import-google-doc"
            >
              From Google Docs
            </button>
          }
          <app-assistant-draft-button [projectId]="projectId()" />
          <button
            type="button"
            (click)="createBlank()"
            [disabled]="creating()"
            class="btn btn-primary"
            data-testid="new-document"
          >
            @if (creating()) {
              <span class="spinner spinner-sm"></span>
            } @else {
              <svg
                fill="none"
                viewBox="0 0 24 24"
                stroke="currentColor"
                stroke-width="2"
                aria-hidden="true"
              >
                <path stroke-linecap="round" stroke-linejoin="round" d="M12 4.5v15m7.5-7.5h-15" />
              </svg>
            }
            <ng-container i18n>New document</ng-container>
          </button>
        }
      </div>
    </div>

    @if (loading()) {
      <div class="card-flush" aria-busy="true">
        @for (i of [1, 2, 3]; track i) {
          <div class="list-row py-3">
            <div class="skeleton size-8 rounded-lg"></div>
            <div class="flex-1">
              <div class="skeleton mb-2 h-4 w-48"></div>
              <div class="skeleton h-3 w-28"></div>
            </div>
          </div>
        }
      </div>
    } @else if (documents().length > 0) {
      @if (dueCount() > 0 || filter() === 'due') {
        <div
          class="segmented mb-3"
          role="group"
          i18n-aria-label
          aria-label="Which documents"
          data-testid="documents-filter"
        >
          <button
            i18n
            type="button"
            class="segment"
            [class.segment-active]="filter() === 'all'"
            [attr.aria-pressed]="filter() === 'all'"
            (click)="filter.set('all')"
            data-testid="documents-filter-all"
          >
            All
          </button>
          <button
            i18n
            type="button"
            class="segment"
            [class.segment-active]="filter() === 'due'"
            [attr.aria-pressed]="filter() === 'due'"
            (click)="filter.set('due')"
            data-testid="documents-filter-due"
          >
            Due for review <span class="text-fg-3">{{ dueCount() }}</span>
          </button>
        </div>
      }
      @if (shown().length === 0) {
        <p i18n class="notice" data-testid="documents-none-due">
          Nothing in this project is due for review.
        </p>
      }
      <div class="card-flush empty:hidden" data-testid="documents">
        @for (document of shown(); track document.id) {
          <app-document-row [document]="document" [link]="['/w', slug(), 'd', document.id]">
            <app-star-button [document]="document" />
            @if (workspaces.canEdit()) {
              <button
                type="button"
                (click)="duplicating.set(document)"
                class="btn btn-ghost btn-icon btn-sm"
                [attr.aria-label]="text.duplicate(document.title || text.untitled)"
                i18n-title
                title="Duplicate"
                data-testid="duplicate-document"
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
                    d="M15.75 17.25v3.375c0 .621-.504 1.125-1.125 1.125h-9.75a1.125 1.125 0 01-1.125-1.125V7.875c0-.621.504-1.125 1.125-1.125H6.75a9.06 9.06 0 011.5.124m7.5 10.376h3.375c.621 0 1.125-.504 1.125-1.125V11.25c0-4.46-3.243-8.161-7.5-8.876a9.06 9.06 0 00-1.5-.124H9.375c-.621 0-1.125.504-1.125 1.125v3.5m7.5 10.375H9.375a1.125 1.125 0 01-1.125-1.125v-9.25m12 6.625v-1.875a3.375 3.375 0 00-3.375-3.375h-1.5a1.125 1.125 0 01-1.125-1.125v-1.5a3.375 3.375 0 00-3.375-3.375H9.75"
                  />
                </svg>
              </button>
              <button
                type="button"
                (click)="trashing.set(document)"
                [disabled]="busyId() === document.id"
                class="btn btn-ghost btn-icon btn-sm hover:enabled:text-danger-fg"
                [attr.aria-label]="text.trash(document.title || text.untitled)"
                i18n-title
                title="Move to trash"
                data-testid="trash-document"
              >
                @if (busyId() === document.id) {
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
            }
          </app-document-row>
        }
      </div>
    } @else if (failed()) {
      <p class="notice notice-danger" role="alert" data-testid="documents-error">
        <span i18n>Documents couldn’t be loaded.</span>
        <button type="button" class="link" (click)="load(projectId())" i18n>Try again</button>
      </p>
    } @else {
      <div class="panel empty-state" data-testid="documents-empty">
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
              d="M19.5 14.25v-2.625a3.375 3.375 0 00-3.375-3.375h-1.5A1.125 1.125 0 0113.5 7.125v-1.5a3.375 3.375 0 00-3.375-3.375H8.25m0 12.75h7.5m-7.5 3H12M10.5 2.25H5.625c-.621 0-1.125.504-1.125 1.125v17.25c0 .621.504 1.125 1.125 1.125h12.75c.621 0 1.125-.504 1.125-1.125V11.25a9 9 0 00-9-9z"
            />
          </svg>
        </div>
        <h3 i18n class="empty-title">No documents yet</h3>
        <p class="empty-text">
          @if (workspaces.canEdit()) {
            <ng-container i18n
              >Start a blank document, or import one you already have in Markdown.</ng-container
            >
          } @else {
            <ng-container i18n>Nobody has written a document in this project yet.</ng-container>
          }
        </p>
      </div>
    }

    @if (showImport()) {
      <app-create-document-dialog
        [projectId]="projectId()"
        [markdown]="true"
        [zip]="true"
        (close)="showImport.set(false)"
        (created)="open($event)"
        (zipChosen)="importZip($event)"
      />
    }

    @if (zipFile(); as file) {
      <app-import-archive-dialog
        [projectId]="projectId()"
        [projectName]="projectName()"
        [initialFile]="file"
        (close)="zipFile.set(null)"
        (imported)="load(projectId())"
      />
    }

    @if (showExport()) {
      <app-export-archive-dialog
        [projectId]="projectId()"
        [name]="projectName()"
        (close)="showExport.set(false)"
      />
    }

    @if (showGoogleImport()) {
      <app-import-google-doc-dialog
        [projectId]="projectId()"
        (closed)="showGoogleImport.set(false)"
        (created)="open($event)"
      />
    }

    @if (duplicating(); as document) {
      <app-duplicate-document-dialog
        [document]="document"
        (close)="duplicating.set(null)"
        (created)="onDuplicated($event)"
      />
    }

    @if (trashing(); as document) {
      <app-confirm-dialog
        i18n-title
        title="Move to the trash?"
        i18n-message
        message="{{
          document.title || text.untitled
        }} moves to the trash. You can restore it from there."
        i18n-confirmLabel
        confirmLabel="Move to trash"
        (confirmed)="moveToTrash(document)"
        (cancelled)="trashing.set(null)"
      />
    }
  `,
})
export class DocumentsTabComponent {
  readonly text = {
    untitled: $localize`Untitled`,
    duplicate: (title: string) => $localize`Duplicate ${title}:title:`,
    trash: (title: string) => $localize`Move ${title}:title: to the trash`,
  };
  private readonly api = inject(DocumentsApiService);
  private readonly router = inject(Router);
  private readonly toast = inject(ToastService);
  private readonly starred = inject(StarredDocumentsStore);
  readonly workspaces = inject(WorkspaceService);

  readonly projectId = input.required<string>();
  /** For the zip dialogs' subtitles. */
  readonly projectName = input<string>('this project');

  readonly loading = signal(true);
  readonly failed = signal(false);
  readonly documents = signal<DocumentSummary[]>([]);
  readonly creating = signal(false);
  readonly showImport = signal(false);
  readonly showGoogleImport = signal(false);
  readonly showExport = signal(false);
  /** A zip chosen in the import dialog: imported as a whole project's worth of files (C48.2). */
  readonly zipFile = signal<File | null>(null);
  /** This server has Google Drive set up (`features.connectors.available`), so a Google Doc can be imported. */
  readonly googleDocs = inject(APP_CONFIG).settings.connectors.available.includes('GoogleDrive');
  readonly trashing = signal<DocumentSummary | null>(null);
  readonly duplicating = signal<DocumentSummary | null>(null);
  /** All documents, or only those due or overdue for review (C12.2). */
  readonly filter = signal<'all' | 'due'>('all');
  readonly dueCount = computed(() => this.documents().filter(isDue).length);
  readonly shown = computed(() =>
    this.filter() === 'due' ? this.documents().filter(isDue) : this.documents()
  );
  readonly busyId = signal<string | null>(null);

  readonly slug = () => this.workspaces.current()?.slug ?? '';

  constructor() {
    effect(() => {
      const projectId = this.projectId();
      untracked(() => {
        this.starred.ensureLoaded();
        this.load(projectId);
      });
    });
  }

  /** Creates an untitled document and opens it; the editor names it. */
  createBlank(): void {
    if (this.creating()) {
      return;
    }
    this.creating.set(true);
    this.api.create({ projectId: this.projectId(), title: $localize`Untitled` }).subscribe({
      next: (document) => {
        this.creating.set(false);
        this.open(document);
      },
      error: () => this.creating.set(false),
    });
  }

  open(document: DocumentDetail): void {
    this.showImport.set(false);
    this.showGoogleImport.set(false);
    void this.router.navigate(['/w', this.slug(), 'd', document.id]);
  }

  importZip(file: File): void {
    this.showImport.set(false);
    this.zipFile.set(file);
  }

  /** The copy opens, wherever it went. */
  onDuplicated(copy: DocumentDetail): void {
    this.duplicating.set(null);
    this.open(copy);
  }

  moveToTrash(document: DocumentSummary): void {
    this.trashing.set(null);
    this.busyId.set(document.id);
    this.api.moveToTrash(document.id).subscribe({
      next: () => {
        this.busyId.set(null);
        this.documents.update((list) => list.filter((d) => d.id !== document.id));
        this.starred.forget(document.id);
        this.toast.success($localize`Moved to the trash.`);
      },
      error: () => this.busyId.set(null),
    });
  }

  load(projectId: string): void {
    this.loading.set(true);
    this.failed.set(false);
    this.filter.set('all');
    this.api.list({ projectId }, { quiet: true }).subscribe({
      next: (documents) => {
        if (projectId === this.projectId()) {
          this.documents.set(documents);
          this.loading.set(false);
        }
      },
      error: () => {
        if (projectId !== this.projectId()) return;
        this.failed.set(true);
        this.loading.set(false);
      },
    });
  }
}
