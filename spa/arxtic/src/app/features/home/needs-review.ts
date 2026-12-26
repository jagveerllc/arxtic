import { Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { RouterLink } from '@angular/router';
import { SectionsApiService } from '@/core/services/sections-api';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { ReviewStore } from '@/features/changes/review.store';
import { DocumentRowComponent } from '@/features/projects/document-row';
import { ProjectsStore } from '@/features/projects/projects.store';
import type { DocumentSummary } from '@/api/documents';

/**
 * Home's "Needs review": documents with suggestions waiting or stale live sections, and those the person owns that
 * are due for review (C12.2), from `GET needs-review`. Read again when the workspace changes. A failure says so here, without a toast.
 */
@Component({
  selector: 'app-needs-review',
  standalone: true,
  imports: [DocumentRowComponent, RouterLink],
  // The host is the page's section, so the page's spacing between sections applies to it.
  host: { class: 'section block', role: 'region', 'aria-labelledby': 'needs-review-title' },
  template: `
    <div class="section-header">
      <h2 id="needs-review-title" class="section-title" i18n>Needs review</h2>
      @if (review.waiting(); as count) {
        <a
          class="link text-sm"
          [routerLink]="['/w', slug(), 'review']"
          data-testid="review-changes"
        >
          @if (count === 1) {
            <ng-container i18n>Review 1 change</ng-container>
          } @else {
            <ng-container i18n>Review {{ count }} changes</ng-container>
          }
        </a>
      }
    </div>
    @switch (status()) {
      @case ('loading') {
        <div class="card-flush" aria-busy="true">
          <div class="list-row py-3">
            <div class="skeleton size-8 rounded-lg"></div>
            <div class="flex-1">
              <div class="skeleton mb-2 h-4 w-48"></div>
              <div class="skeleton h-3 w-32"></div>
            </div>
          </div>
        </div>
      }
      @case ('error') {
        <div class="notice" data-testid="needs-review-error">
          <p>
            <ng-container i18n>What needs review couldn't be loaded.</ng-container>
            <button type="button" class="link" (click)="load()" i18n>Try again</button>
          </p>
        </div>
      }
      @default {
        @if (documents().length > 0) {
          <div class="card-flush" data-testid="needs-review">
            @for (document of documents().slice(0, shown); track document.id) {
              <app-document-row
                [document]="document"
                [projectName]="projects.nameOf(document.projectId)"
                [link]="['/w', slug(), 'd', document.id]"
              />
            }
          </div>
        } @else {
          <div class="notice" data-testid="needs-review-empty">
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
                d="M9 12.75L11.25 15 15 9.75M21 12a9 9 0 11-18 0 9 9 0 0118 0z"
              />
            </svg>
            <p i18n>No pending changes or reviews.</p>
          </div>
        }
      }
    }
  `,
})
export class NeedsReviewComponent {
  readonly projects = inject(ProjectsStore);
  readonly review = inject(ReviewStore);
  private readonly api = inject(SectionsApiService);
  private readonly workspaces = inject(WorkspaceService);

  /** Home keeps to a few: the review page has every change. */
  readonly shown = 5;
  readonly documents = signal<DocumentSummary[]>([]);
  readonly status = signal<'loading' | 'ready' | 'error'>('loading');
  readonly slug = computed(() => this.workspaces.current()?.slug ?? '');

  constructor() {
    effect(() => {
      if (this.slug()) untracked(() => this.load());
    });
  }

  load(): void {
    const slug = this.slug();
    this.status.set('loading');
    this.api.needsReview({ quiet: true }).subscribe({
      next: (documents) => {
        if (slug !== this.slug()) return;
        this.documents.set(documents);
        this.status.set('ready');
      },
      error: () => {
        if (slug === this.slug()) this.status.set('error');
      },
    });
  }
}
