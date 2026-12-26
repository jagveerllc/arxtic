import { Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import { CreateProjectDialogComponent } from './create-project-dialog';
import { ProjectsStore } from './projects.store';
import type { Project } from '@/api/types';

/** Every project of the workspace (`/w/:slug/projects`), archived ones included. */
@Component({
  selector: 'app-projects-page',
  standalone: true,
  imports: [RouterLink, RelativeTimePipe, CreateProjectDialogComponent],
  template: `
    <div class="page">
      <div class="page-header">
        <div>
          <h1 class="page-title" i18n>Projects</h1>
          <p class="page-subtitle" data-testid="projects-summary">
            <ng-container i18n>A project holds documents and the sources they share.</ng-container>
            @if (projectLimit() !== null) {
              &ngsp;<ng-container i18n
                >{{
                  activeCount() // i18n(ph="active")
                }}
                of
                {{
                  projectLimit() // i18n(ph="limit")
                }}
                active projects.</ng-container
              >
            }
            @if (!workspaces.canEdit()) {
              &ngsp;<ng-container i18n
                >You're a Viewer here: you can read everything but not change it.</ng-container
              >
            }
          </p>
        </div>
        @if (workspaces.canEdit()) {
          <button
            type="button"
            (click)="showCreateDialog.set(true)"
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

      @if (
        store.projects().length === 0 && (store.status() === 'idle' || store.status() === 'loading')
      ) {
        <div class="grid grid-cols-1 gap-4 md:grid-cols-2 lg:grid-cols-3" aria-busy="true">
          @for (i of [1, 2, 3]; track i) {
            <div class="card h-36">
              <div class="skeleton mb-4 h-5 w-32"></div>
              <div class="skeleton mb-2 h-3 w-full"></div>
              <div class="skeleton h-3 w-2/3"></div>
            </div>
          }
        </div>
      } @else if (store.projects().length === 0 && store.status() === 'error') {
        <p class="notice notice-danger" role="alert" data-testid="projects-error">
          <span i18n>Projects couldn’t be loaded.</span>
          <button type="button" class="link" (click)="store.reload()" i18n>Try again</button>
        </p>
      } @else if (store.projects().length > 0) {
        <div class="grid grid-cols-1 gap-4 md:grid-cols-2 lg:grid-cols-3">
          @for (project of store.projects(); track project.id) {
            <a
              [routerLink]="['/w', slug(), 'projects', project.id]"
              class="card card-interactive flex flex-col"
              data-testid="project-card"
            >
              <div class="mb-2 flex items-start justify-between gap-3">
                <h2 class="card-title truncate">{{ project.name }}</h2>
                @if (project.archivedAt) {
                  <span class="badge badge-warning" i18n>Archived</span>
                }
              </div>
              @if (project.description) {
                <p class="mb-5 line-clamp-2 text-sm text-fg-2">{{ project.description }}</p>
              } @else {
                <p class="mb-5 text-sm text-fg-3" i18n>No description</p>
              }
              <p class="mt-auto text-xs text-fg-3" i18n>
                Updated {{ project.updatedAtUtc | relativeTime }}
              </p>
            </a>
          }
        </div>
      } @else {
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
                d="M2.25 12.75V12A2.25 2.25 0 014.5 9.75h15A2.25 2.25 0 0121.75 12v.75m-8.69-6.44l-2.12-2.12a1.5 1.5 0 00-1.061-.44H4.5A2.25 2.25 0 002.25 6v12a2.25 2.25 0 002.25 2.25h15A2.25 2.25 0 0021.75 18V9a2.25 2.25 0 00-2.25-2.25h-5.379a1.5 1.5 0 01-1.06-.44z"
              />
            </svg>
          </div>
          <h2 class="empty-title" i18n>No projects yet</h2>
          <p class="empty-text">
            @if (workspaces.canEdit()) {
              <ng-container i18n
                >A project holds your documents and the sources that keep them
                current.</ng-container
              >
            } @else {
              <ng-container i18n
                >Ask a Member, Admin or Owner to create the first one.</ng-container
              >
            }
          </p>
          @if (workspaces.canEdit()) {
            <button
              type="button"
              (click)="showCreateDialog.set(true)"
              class="btn btn-primary mt-6"
              i18n
            >
              Create your first project
            </button>
          }
        </div>
      }
    </div>

    @if (showCreateDialog()) {
      <app-create-project-dialog
        (close)="showCreateDialog.set(false)"
        (created)="onProjectCreated($event)"
      />
    }
  `,
})
export class ProjectsPageComponent {
  private readonly router = inject(Router);
  readonly store = inject(ProjectsStore);
  readonly workspaces = inject(WorkspaceService);

  readonly showCreateDialog = signal(false);
  readonly projectLimit = computed(() => this.workspaces.limit('projects'));
  readonly activeCount = computed(() => this.store.projects().filter((p) => !p.archivedAt).length);
  readonly slug = computed(() => this.workspaces.current()?.slug ?? '');

  constructor() {
    // The list may have changed elsewhere (another member, another tab): refresh it on every visit.
    effect(() => {
      if (this.workspaces.current()?.slug) {
        untracked(() => this.store.reload());
      }
    });
  }

  onProjectCreated(project: Project): void {
    this.showCreateDialog.set(false);
    this.store.upsert(project);
    void this.router.navigate(['/w', this.slug(), 'projects', project.id]);
  }
}
