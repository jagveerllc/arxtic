import { HttpErrorResponse } from '@angular/common/http';
import { Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { finalize, switchMap } from 'rxjs';
import { ToastService, ConfirmDialogComponent } from '@jagveerllc/platform/ui';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { ProjectsStore } from '@/features/projects/projects.store';
import type { DocumentDetail } from '@/api/documents';
import type { TemplateSummary } from '@/api/sections';
import { DocumentsApiService } from '@/core/services/documents-api';
import { SectionsApiService } from '@/core/services/sections-api';
import { templateTimeZone } from '@/features/editor/live-sections/section-state';
import { CreateFromTemplateDialogComponent } from './create-from-template-dialog';
import { TemplateCardComponent } from './template-card';
import { TemplateDetailsDialogComponent } from './template-details-dialog';
import { TemplatesStore, isWorkspaceTemplate } from './templates.store';
import { inSentence } from '@/shared/utils/words';

/**
 * `/w/:slug/templates`: the template gallery. Each template is a document with live sections; using one
 * asks for its sources and opens the new document, whose sections then fill themselves in. Those made in this
 * workspace (C14.1) come first, renamed or deleted by their maker, Owners and Admins. `?template=` opens that
 * template's form (`/templates/:key` leads here in anyone's own workspace).
 */
@Component({
  selector: 'app-templates-page',
  standalone: true,
  imports: [
    TemplateCardComponent,
    CreateFromTemplateDialogComponent,
    TemplateDetailsDialogComponent,
    ConfirmDialogComponent,
  ],
  template: `
    <div class="page">
      <div class="page-header">
        <div>
          <h1 i18n class="page-title">Templates</h1>
          <p i18n class="page-subtitle">
            Choose a starting point for a document, then connect the sources you want to track.
          </p>
        </div>
      </div>

      @if (!workspaces.canEdit()) {
        <div class="notice mb-6" data-testid="templates-viewer">
          <p i18n>
            You're a Viewer here, so you can't create documents. Ask a member to start one from a
            template.
          </p>
        </div>
      }

      @switch (store.status()) {
        @case ('error') {
          <div class="panel empty-state" data-testid="templates-error">
            <h2 i18n class="empty-title">Templates couldn't be loaded</h2>
            <p i18n class="empty-text">Check your connection and try again.</p>
            <button i18n type="button" class="btn btn-secondary mt-6" (click)="store.reload()">
              Try again
            </button>
          </div>
        }
        @case ('ready') {
          @if (sectioned()) {
            <section class="mb-8" aria-labelledby="own-templates-title" data-testid="own-templates">
              <h2 i18n id="own-templates-title" class="section-title mb-3">
                Made in this workspace
              </h2>
              @if (own().length > 0) {
                <div class="grid gap-4 sm:grid-cols-2 lg:grid-cols-3">
                  @for (template of own(); track template.key) {
                    <app-template-card
                      [template]="template"
                      [canUse]="canUse()"
                      [busy]="busy()"
                      [manage]="true"
                      (use)="choose($event)"
                      (rename)="renaming.set($event)"
                      (remove)="deleting.set($event)"
                    />
                  }
                </div>
              } @else {
                <p i18n class="text-sm text-fg-3" data-testid="own-templates-empty">
                  To reuse a document, open its More menu and choose
                  <strong class="font-medium text-fg-2">Save as template…</strong>
                </p>
              }
            </section>
          }
          <section aria-labelledby="builtin-templates-title">
            @if (sectioned()) {
              <h2 i18n id="builtin-templates-title" class="section-title mb-3">Built in</h2>
            }
            @if (builtIn().length === 0) {
              <div class="panel empty-state" data-testid="templates-empty">
                <h2 i18n class="empty-title">No templates</h2>
                <p i18n class="empty-text">This server has no built-in templates.</p>
              </div>
            } @else {
              <div class="grid gap-4 sm:grid-cols-2 lg:grid-cols-3" data-testid="templates">
                @for (template of builtIn(); track template.key) {
                  <!-- An h3 under "Built in", else an h2 under the page's h1. -->
                  <app-template-card
                    [template]="template"
                    [level]="sectioned() ? 3 : 2"
                    [canUse]="canUse()"
                    [busy]="busy()"
                    (use)="choose($event)"
                    (sample)="makeSample($event)"
                  />
                }
              </div>
            }
          </section>
        }
        @default {
          <div class="grid gap-4 sm:grid-cols-2 lg:grid-cols-3" aria-busy="true">
            @for (i of [1, 2, 3]; track i) {
              <div class="card space-y-3">
                <div class="skeleton h-5 w-40"></div>
                <div class="skeleton h-4 w-full"></div>
                <div class="skeleton h-4 w-3/4"></div>
              </div>
            }
          </div>
        }
      }
    </div>

    @if (chosen(); as template) {
      <app-create-from-template-dialog
        [template]="template"
        (close)="chosen.set(null)"
        (created)="open($event)"
      />
    }
    @if (renaming(); as template) {
      <app-template-details-dialog
        [template]="template"
        (close)="renaming.set(null)"
        (saved)="renamed($event)"
      />
    }
    @if (deleting(); as template) {
      <app-confirm-dialog
        i18n-title
        title="Delete “{{ template.name }}”?"
        i18n-message
        message="Nobody can start a document from it anymore. Documents already made from it keep everything they got."
        i18n-confirmLabel
        confirmLabel="Delete template"
        [busy]="removing()"
        (confirmed)="remove(template)"
        (cancelled)="deleting.set(null)"
      />
    }
  `,
})
export class TemplatesPageComponent {
  readonly store = inject(TemplatesStore);
  readonly projects = inject(ProjectsStore);
  readonly workspaces = inject(WorkspaceService);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private readonly toast = inject(ToastService);

  private readonly api = inject(SectionsApiService);
  private readonly documents = inject(DocumentsApiService);

  readonly chosen = signal<TemplateSummary | null>(null);
  /** The workspace template being renamed, or asked about before it's deleted. */
  readonly renaming = signal<TemplateSummary | null>(null);
  readonly deleting = signal<TemplateSummary | null>(null);
  readonly removing = signal(false);
  /** A sample is being made, or the workspace's first project for the form. */
  readonly busy = signal(false);
  readonly own = computed(() => this.store.templates().filter(isWorkspaceTemplate));
  /** Those this server can fill in: one that needs a connector nobody set up here would only be in the way. */
  readonly builtIn = computed(() =>
    this.store.templates().filter((t) => t.available && !isWorkspaceTemplate(t))
  );
  /** The own and built-in sections get headings when the own one shows (it has templates, or the person could save one). */
  readonly sectioned = computed(() => this.own().length > 0 || this.workspaces.canEdit());
  /** The template a link opens, until the gallery and the projects have loaded. */
  private readonly linked = signal<string | null>(null);
  readonly slug = computed(() => this.workspaces.current()?.slug ?? '');
  readonly canUse = computed(() => this.workspaces.canEdit() && this.projects.loaded());

  constructor() {
    this.openFromLink();
    effect(() => {
      const key = this.linked();
      if (!key || this.store.status() !== 'ready' || !this.projects.loaded()) return;
      untracked(() => {
        this.linked.set(null);
        const template = this.store.templates().find((t) => t.key === key);
        if (template && this.canUse()) this.choose(template);
      });
    });
    effect(() => {
      if (this.workspaces.current()?.slug) {
        untracked(() => {
          this.projects.ensureLoaded();
          this.store.ensureLoaded();
        });
      }
    });
  }

  /** A link to a template opens its form. */
  private openFromLink(): void {
    const key = this.route.snapshot.queryParamMap.get('template');
    if (!key) return;
    this.linked.set(key);
    void this.router.navigate([], { relativeTo: this.route, queryParams: {}, replaceUrl: true });
  }

  /** Opens the template's form. It needs a project, so a workspace without one gets its first. */
  choose(template: TemplateSummary): void {
    if (this.busy()) return;
    this.busy.set(true);
    this.projects
      .firstOrNew()
      .pipe(finalize(() => this.busy.set(false)))
      .subscribe({
        next: () => this.chosen.set(template),
        // The error interceptor says why.
        error: () => undefined,
      });
  }

  renamed(template: TemplateSummary): void {
    this.renaming.set(null);
    this.store.upsert(template);
    this.toast.success($localize`Template renamed.`);
  }

  remove(template: TemplateSummary): void {
    if (!template.id || this.removing()) return;
    this.removing.set(true);
    this.api.deleteTemplate(template.id).subscribe({
      next: () => {
        this.removing.set(false);
        this.deleting.set(null);
        this.store.remove(template.key);
        this.toast.success($localize`Template deleted.`);
      },
      // The error interceptor says why; one already gone leaves the gallery too.
      error: (error: unknown) => {
        this.removing.set(false);
        this.deleting.set(null);
        if (error instanceof HttpErrorResponse && error.status === 404)
          this.store.remove(template.key);
      },
    });
  }

  /** Makes the template's sample, which brings its own sources, and opens it. */
  makeSample(template: TemplateSummary): void {
    const { name, sample } = template;
    if (!sample || this.busy()) return;
    this.busy.set(true);
    const zone = templateTimeZone();
    this.projects
      .firstOrNew()
      .pipe(
        switchMap(({ id }) =>
          this.documents.create({
            projectId: id,
            title: $localize`Sample: ${inSentence(name)}:template:`,
            content: { templateKey: sample, ...(zone ? { timezone: zone } : {}) },
          })
        )
      )
      .subscribe({
        next: (document) => this.open(document),
        // The error interceptor says why.
        error: () => this.busy.set(false),
      });
  }

  open(document: DocumentDetail): void {
    this.chosen.set(null);
    void this.router.navigate(['/w', this.slug(), 'd', document.id]);
  }
}
