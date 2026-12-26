import { HttpErrorResponse } from '@angular/common/http';
import { toSignal } from '@angular/core/rxjs-interop';
import { Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { ApiService } from '@/core/services/api.service';
import { TabDirective, TabListDirective } from '@jagveerllc/platform/ui';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { DocumentsTabComponent } from './tabs/documents-tab';
import { SourcesTabComponent } from './tabs/sources-tab';
import { SettingsTabComponent } from './tabs/settings-tab';
import { ProjectsStore } from './projects.store';
import type { Project } from '@/api/types';

type Tab = 'documents' | 'sources' | 'settings';
const TABS: readonly Tab[] = ['documents', 'sources', 'settings'];

/** A project (`/w/:slug/projects/:id`): its documents, the sources they share, and its settings (`?tab=`). */
@Component({
  selector: 'app-project-detail-page',
  standalone: true,
  imports: [
    RouterLink,
    DocumentsTabComponent,
    SourcesTabComponent,
    SettingsTabComponent,
    TabDirective,
    TabListDirective,
  ],
  template: `
    <div class="page">
      @if (loading()) {
        <div class="flex justify-center py-24">
          <span role="status"
            ><span class="spinner text-accent-fg" aria-hidden="true"></span
            ><span class="sr-only" i18n>Loading</span></span
          >
        </div>
      } @else if (project(); as project) {
        <nav class="breadcrumb" i18n-aria-label aria-label="Breadcrumb">
          <a i18n [routerLink]="['/w', workspaces.current()?.slug, 'projects']">Projects</a>
          <span aria-hidden="true">/</span>
          <span class="truncate text-fg-2">{{ project.name }}</span>
        </nav>
        <div class="page-header mb-6">
          <div class="min-w-0">
            <div class="flex flex-wrap items-center gap-2">
              <h1 class="page-title wrap-anywhere" data-testid="project-name">
                {{ project.name }}
              </h1>
              @if (project.archivedAt) {
                <span i18n class="badge badge-warning">Archived</span>
              }
            </div>
            @if (project.description) {
              <p class="page-subtitle max-w-2xl wrap-anywhere">{{ project.description }}</p>
            }
          </div>
        </div>

        <div class="tabs mb-8" appTabList [attr.aria-label]="project.name">
          @for (tab of tabs; track tab.id) {
            <button
              [id]="'project-tab-' + tab.id"
              [appTab]="activeTab() === tab.id"
              controls="project-panel"
              (click)="selectTab(tab.id)"
              class="tab max-sm:flex-1 max-sm:justify-center max-sm:px-2"
              [class.tab-active]="activeTab() === tab.id"
              [attr.data-testid]="'tab-' + tab.id"
            >
              <svg
                class="max-[24rem]:hidden"
                fill="none"
                viewBox="0 0 24 24"
                stroke="currentColor"
                stroke-width="1.5"
                aria-hidden="true"
              >
                @for (d of tab.icon; track $index) {
                  <path stroke-linecap="round" stroke-linejoin="round" [attr.d]="d" />
                }
              </svg>
              {{ tab.label }}
            </button>
          }
        </div>

        <!-- Keyed by the project, so moving to another project starts its tabs afresh. -->
        @for (current of [project]; track current.id) {
          <div
            role="tabpanel"
            id="project-panel"
            [attr.aria-labelledby]="'project-tab-' + activeTab()"
          >
            @switch (activeTab()) {
              @case ('documents') {
                <app-documents-tab [projectId]="current.id" [projectName]="current.name" />
              }
              @case ('sources') {
                <app-sources-tab [projectId]="current.id" />
              }
              @case ('settings') {
                <app-settings-tab [project]="current" (projectUpdated)="onProjectUpdated($event)" />
              }
            }
          </div>
        }
      } @else if (failed()) {
        <p class="notice notice-danger" role="alert" data-testid="project-error">
          <span i18n>The project couldn’t be loaded.</span>
          <button type="button" class="link" (click)="load(id())" i18n>Try again</button>
        </p>
      } @else {
        <div class="panel empty-state">
          <h2 class="empty-title" i18n>Project not found</h2>
          <p class="empty-text" i18n>It may have been deleted, or you don't have access to it.</p>
          <a
            [routerLink]="['/w', workspaces.current()?.slug, 'projects']"
            class="btn btn-secondary mt-6"
            i18n
            >Back to projects</a
          >
        </div>
      }
    </div>
  `,
})
export class ProjectDetailPageComponent {
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly api = inject(ApiService);
  private readonly store = inject(ProjectsStore);
  readonly workspaces = inject(WorkspaceService);

  /** The `:id` route parameter. */
  readonly id = input.required<string>();

  readonly loading = signal(true);
  /** The last load failed for another reason than the project not being there. */
  readonly failed = signal(false);
  readonly project = signal<Project | null>(null);
  private readonly params = toSignal(this.route.queryParamMap);
  readonly activeTab = computed<Tab>(() => {
    const tab = this.params()?.get('tab');
    return TABS.includes(tab as Tab) ? (tab as Tab) : 'documents';
  });

  readonly tabs: { id: Tab; label: string; icon: string[] }[] = [
    {
      id: 'documents',
      label: $localize`Documents`,
      icon: [
        'M19.5 14.25v-2.625a3.375 3.375 0 00-3.375-3.375h-1.5A1.125 1.125 0 0113.5 7.125v-1.5a3.375 3.375 0 00-3.375-3.375H8.25m0 12.75h7.5m-7.5 3H12M10.5 2.25H5.625c-.621 0-1.125.504-1.125 1.125v17.25c0 .621.504 1.125 1.125 1.125h12.75c.621 0 1.125-.504 1.125-1.125V11.25a9 9 0 00-9-9z',
      ],
    },
    {
      id: 'sources',
      label: $localize`Sources`,
      icon: [
        'M13.19 8.688a4.5 4.5 0 011.242 7.244l-4.5 4.5a4.5 4.5 0 01-6.364-6.364l1.757-1.757m13.35-.622l1.757-1.757a4.5 4.5 0 00-6.364-6.364l-4.5 4.5a4.5 4.5 0 001.242 7.244',
      ],
    },
    {
      id: 'settings',
      label: $localize`Settings`,
      icon: [
        'M9.594 3.94c.09-.542.56-.94 1.11-.94h2.593c.55 0 1.02.398 1.11.94l.213 1.281c.063.374.313.686.645.87.074.04.147.083.22.127.324.196.72.257 1.075.124l1.217-.456a1.125 1.125 0 011.37.49l1.296 2.247a1.125 1.125 0 01-.26 1.431l-1.003.827c-.293.24-.438.613-.431.992a6.759 6.759 0 010 .255c-.007.378.138.75.43.99l1.005.828c.424.35.534.954.26 1.43l-1.298 2.247a1.125 1.125 0 01-1.369.491l-1.217-.456c-.355-.133-.75-.072-1.076.124a6.57 6.57 0 01-.22.128c-.331.183-.581.495-.644.869l-.213 1.28c-.09.543-.56.941-1.11.941h-2.594c-.55 0-1.02-.398-1.11-.94l-.213-1.281c-.062-.374-.312-.686-.644-.87a6.52 6.52 0 01-.22-.127c-.325-.196-.72-.257-1.076-.124l-1.217.456a1.125 1.125 0 01-1.369-.49l-1.297-2.247a1.125 1.125 0 01.26-1.431l1.004-.827c.292-.24.437-.613.43-.992a6.932 6.932 0 010-.255c.007-.378-.138-.75-.43-.99l-1.004-.828a1.125 1.125 0 01-.26-1.43l1.297-2.247a1.125 1.125 0 011.37-.491l1.216.456c.356.133.751.072 1.076-.124.072-.044.146-.087.22-.128.332-.183.582-.495.644-.869l.214-1.281z',
        'M15 12a3 3 0 11-6 0 3 3 0 016 0z',
      ],
    },
  ];

  constructor() {
    effect(() => {
      const id = this.id();
      untracked(() => this.load(id));
    });
  }

  /** Remembered in the URL (`?tab=sources`), so a reload or a shared link opens the same tab. */
  selectTab(tab: Tab): void {
    void this.router.navigate([], {
      relativeTo: this.route,
      queryParams: { tab: tab === 'documents' ? null : tab },
      queryParamsHandling: 'merge',
      replaceUrl: true,
    });
  }

  onProjectUpdated(project: Project): void {
    this.project.set(project);
    this.store.upsert(project);
  }

  load(id: string): void {
    this.loading.set(true);
    this.failed.set(false);
    this.api.getProject(id).subscribe({
      next: (project) => {
        if (id === this.id()) {
          this.project.set(project);
          this.loading.set(false);
        }
      },
      error: (error: unknown) => {
        if (id === this.id()) {
          this.project.set(null);
          this.failed.set(!(error instanceof HttpErrorResponse && error.status === 404));
          this.loading.set(false);
        }
      },
    });
  }
}
