import { NgTemplateOutlet } from '@angular/common';
import { Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { Subscription, catchError, forkJoin, of } from 'rxjs';
import { DocumentsApiService } from '@/core/services/documents-api';
import { SharedApiService } from '@/core/services/shared-api';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { CreateDocumentDialogComponent } from '@/features/projects/create-document-dialog';
import { AssistantDraftButtonComponent } from '@/features/assistant/draft-dialog';
import { CreateProjectDialogComponent } from '@/features/projects/create-project-dialog';
import { DocumentRowComponent } from '@/features/projects/document-row';
import { ProjectsStore } from '@/features/projects/projects.store';
import { StarButtonComponent } from '@/features/projects/star-button';
import { StarredDocumentsStore } from '@/features/projects/starred.store';
import { SharedDocumentRowComponent } from '@/features/shared/shared-document-row';
import { NeedsReviewComponent } from './needs-review';
import { StartCardComponent } from './start-card';
import { TemplateShelfComponent } from './template-shelf';
import type { DocumentDetail, DocumentSummary } from '@/api/documents';
import type { SharedDocument } from '@/api/sharing';
import type { Project } from '@/api/types';

/** How many documents "Recent documents" shows. */
const RECENT = 8;
/** How many documents of other workspaces it shows. */
const SHARED = 5;

/** Which recent documents home shows: those the person opened last (C12.1), or those anyone edited last. */
export type RecentView = 'opened' | 'edited';

/**
 * A workspace's home (`/w/:slug`): the first question while there are no documents, what needs review, the person's
 * starred documents, the documents they opened last (or anyone edited last), what people in other workspaces shared
 * with them (first while there is nothing else here), and templates.
 */
@Component({
  selector: 'app-home-page',
  standalone: true,
  imports: [
    NgTemplateOutlet,
    RouterLink,
    CreateDocumentDialogComponent,
    AssistantDraftButtonComponent,
    CreateProjectDialogComponent,
    DocumentRowComponent,
    NeedsReviewComponent,
    SharedDocumentRowComponent,
    StarButtonComponent,
    StartCardComponent,
    TemplateShelfComponent,
  ],
  template: `
    <div class="page">
      <div class="page-header">
        <div class="min-w-0">
          <h1 class="page-title truncate">{{ workspaces.current()?.name }}</h1>
          <p class="page-subtitle" data-testid="home-summary">
            @if (workspaces.canEdit()) {
              <ng-container i18n>Open recent documents and review suggested changes.</ng-container>
            } @else {
              <ng-container i18n
                >You're a Viewer here: you can read everything but not change it.</ng-container
              >
            }
          </p>
        </div>
        @if (workspaces.canEdit() && projects.loaded()) {
          <div class="page-actions">
            @if (projects.active().length > 0) {
              <button
                type="button"
                (click)="dialog.set('markdown')"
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
                <ng-container i18n="button: import a document">Import</ng-container>
              </button>
              <app-assistant-draft-button />
              <button
                type="button"
                (click)="dialog.set('blank')"
                class="btn btn-primary"
                data-testid="new-document"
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
                <ng-container i18n>New document</ng-container>
              </button>
            } @else {
              <button
                type="button"
                (click)="dialog.set('project')"
                class="btn btn-primary"
                data-testid="create-project"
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
                <ng-container i18n>Create project</ng-container>
              </button>
            }
          </div>
        }
      </div>

      @if (nothingYet()) {
        <ng-container [ngTemplateOutlet]="sharedDocuments" />
      }
      @if (starting()) {
        <app-start-card [offerSample]="recent().length === 0" (created)="open($event)" />
      }
      @if (workspaces.canEdit() && (!starting() || recent().length > 0)) {
        <app-needs-review />
      }

      @if (starred.documents().length > 0) {
        <section class="section" aria-labelledby="starred-title">
          <div class="section-header">
            <h2 id="starred-title" class="section-title" i18n>Starred</h2>
          </div>
          <div class="card-flush" data-testid="starred-documents">
            @for (document of starred.documents(); track document.id) {
              <app-document-row
                [document]="document"
                [projectName]="projects.nameOf(document.projectId)"
                [link]="['/w', slug(), 'd', document.id]"
              >
                <app-star-button [document]="document" />
              </app-document-row>
            }
          </div>
        </section>
      }

      @if (!starting() || recent().length > 0) {
        <section class="section" aria-labelledby="recent-title">
          <div class="section-header">
            <h2 id="recent-title" class="section-title" i18n>Recent documents</h2>
            @if (opened().length > 0) {
              <div
                class="segmented"
                role="group"
                aria-label="Which recent documents"
                i18n-aria-label
                data-testid="recent-views"
              >
                <button
                  type="button"
                  class="segment"
                  [class.segment-active]="view() === 'opened'"
                  [attr.aria-pressed]="view() === 'opened'"
                  (click)="choose('opened')"
                  data-testid="recent-opened"
                  i18n
                >
                  Opened by you
                </button>
                <button
                  type="button"
                  class="segment"
                  [class.segment-active]="view() === 'edited'"
                  [attr.aria-pressed]="view() === 'edited'"
                  (click)="choose('edited')"
                  data-testid="recent-edited"
                  i18n
                >
                  Edited by anyone
                </button>
              </div>
            }
          </div>
          @if (loading()) {
            <div class="card-flush" aria-busy="true">
              @for (i of [1, 2, 3]; track i) {
                <div class="list-row py-3">
                  <div class="skeleton size-8 rounded-lg"></div>
                  <div class="flex-1">
                    <div class="skeleton mb-2 h-4 w-48"></div>
                    <div class="skeleton h-3 w-32"></div>
                  </div>
                </div>
              }
            </div>
          } @else if (failed()) {
            <p class="notice notice-danger" role="alert" data-testid="recent-error">
              <span i18n>Recent documents couldn’t be loaded.</span>
              <button type="button" class="link" (click)="retry()" i18n>Try again</button>
            </p>
          } @else if (recent().length > 0) {
            <div class="card-flush" data-testid="recent-documents">
              @for (document of recent(); track document.id) {
                <app-document-row
                  [document]="document"
                  [projectName]="projects.nameOf(document.projectId)"
                  [link]="['/w', slug(), 'd', document.id]"
                >
                  <app-star-button [document]="document" />
                </app-document-row>
              }
            </div>
          } @else {
            <div class="panel empty-state" data-testid="recent-empty">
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
              <h3 class="empty-title" i18n>No documents yet</h3>
              <p class="empty-text">
                @if (!workspaces.canEdit()) {
                  <ng-container i18n
                    >Nobody has written a document in this workspace yet.</ng-container
                  >
                } @else if (projects.loaded() && projects.active().length === 0) {
                  <ng-container i18n
                    >Create a project to keep related documents and sources together.</ng-container
                  >
                } @else {
                  <ng-container i18n
                    >Start with a blank document or import a Markdown or Word file.</ng-container
                  >
                }
              </p>
            </div>
          }
        </section>
      }

      @if (!nothingYet()) {
        <ng-container [ngTemplateOutlet]="sharedDocuments" />
      }

      @if (workspaces.canEdit() && projects.active().length > 0) {
        <app-template-shelf />
      }
    </div>

    <ng-template #sharedDocuments>
      @if (shared().length > 0) {
        <section class="section" aria-labelledby="shared-title" data-testid="home-shared">
          <div class="section-header">
            <h2 id="shared-title" class="section-title" i18n>Shared with me</h2>
            @if (shared().length > shownShared) {
              <a class="link text-sm" routerLink="/shared" i18n>See all {{ shared().length }}</a>
            }
          </div>
          <div class="card-flush">
            @for (document of shared().slice(0, shownShared); track document.id) {
              <app-shared-document-row [document]="document" />
            }
          </div>
        </section>
      }
    </ng-template>

    @switch (dialog()) {
      @case ('blank') {
        <app-create-document-dialog (close)="dialog.set(null)" (created)="open($event)" />
      }
      @case ('markdown') {
        <app-create-document-dialog
          [markdown]="true"
          (close)="dialog.set(null)"
          (created)="open($event)"
        />
      }
      @case ('project') {
        <app-create-project-dialog
          (close)="dialog.set(null)"
          (created)="onProjectCreated($event)"
        />
      }
    }
  `,
})
export class HomePageComponent {
  private readonly api = inject(DocumentsApiService);
  private readonly sharedApi = inject(SharedApiService);
  private readonly router = inject(Router);
  readonly workspaces = inject(WorkspaceService);
  readonly projects = inject(ProjectsStore);
  readonly starred = inject(StarredDocumentsStore);

  readonly loading = signal(true);
  readonly failed = signal(false);
  /** Edited by anyone, the latest first. */
  readonly documents = signal<DocumentSummary[]>([]);
  /** Opened by the person, the latest first (C12.1). */
  readonly opened = signal<DocumentSummary[]>([]);
  /** Documents of workspaces the person isn't in. */
  readonly shared = signal<SharedDocument[]>([]);
  readonly shownShared = SHARED;
  /** The person's choice; until they make one, what they opened when there is any. */
  private readonly chosen = signal<RecentView | null>(null);
  readonly view = computed<RecentView>(
    () => this.chosen() ?? (this.opened().length > 0 ? 'opened' : 'edited')
  );
  readonly dialog = signal<'blank' | 'markdown' | 'project' | null>(null);

  readonly recent = computed(() =>
    (this.view() === 'opened' ? this.opened() : this.documents()).slice(0, RECENT)
  );
  readonly slug = computed(() => this.workspaces.current()?.slug ?? '');
  /** The workspace has no document of its own, or only samples. */
  readonly nothingYet = computed(
    () =>
      !this.loading() &&
      !this.failed() &&
      this.documents().every((d) => d.templateKey?.startsWith('sample:'))
  );
  /** The first question (start-card), to someone who can answer it, until there is more. */
  readonly starting = computed(
    () =>
      this.workspaces.canEdit() &&
      this.workspaces.aiAvailable() &&
      this.projects.loaded() &&
      this.nothingYet()
  );
  /** The load in flight: a newer one (another workspace, Try again) cancels it. */
  private request?: Subscription;

  constructor() {
    // Loaded again when the workspace changes (the switcher keeps this page).
    effect(() => {
      if (this.workspaces.current()?.slug) {
        untracked(() => {
          this.projects.ensureLoaded();
          this.starred.ensureLoaded();
          this.load();
        });
      }
    });
  }

  choose(view: RecentView): void {
    this.chosen.set(view);
  }

  open(document: DocumentDetail): void {
    this.dialog.set(null);
    void this.router.navigate(['/w', this.slug(), 'd', document.id]);
  }

  onProjectCreated(project: Project): void {
    this.dialog.set(null);
    this.projects.upsert(project);
    void this.router.navigate(['/w', this.slug(), 'projects', project.id]);
  }

  retry(): void {
    this.load();
  }

  /** The lists; home shows them once all have answered (only what the workspace holds has to load). */
  private load(): void {
    this.request?.unsubscribe();
    const slug = this.slug();
    this.loading.set(true);
    this.failed.set(false);
    this.chosen.set(null);
    this.opened.set([]);
    this.request = forkJoin([
      this.api.list({ limit: RECENT }, { quiet: true }),
      this.api.recent(RECENT).pipe(catchError(() => of<DocumentSummary[]>([]))),
      this.sharedApi.list().pipe(catchError(() => of<SharedDocument[]>([]))),
    ]).subscribe({
      next: ([documents, opened, shared]) => {
        if (slug !== this.slug()) return;
        this.documents.set(documents);
        this.opened.set(opened);
        this.shared.set(shared);
        this.loading.set(false);
      },
      error: () => {
        if (slug !== this.slug()) return;
        this.documents.set([]);
        this.failed.set(true);
        this.loading.set(false);
      },
    });
  }
}
