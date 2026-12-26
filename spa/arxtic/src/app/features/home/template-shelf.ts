import { Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { CreateFromTemplateDialogComponent } from '@/features/templates/create-from-template-dialog';
import { TemplateCardComponent } from '@/features/templates/template-card';
import { TemplatesStore, isWorkspaceTemplate } from '@/features/templates/templates.store';
import type { DocumentDetail } from '@/api/documents';
import type { TemplateSummary } from '@/api/sections';

/** How many templates home shows. */
const SHELF = 4;

/**
 * Home's templates, for people who can use one: the first few this server can fill, the workspace's own first, and a
 * link to the gallery.
 */
@Component({
  selector: 'app-template-shelf',
  standalone: true,
  imports: [RouterLink, TemplateCardComponent, CreateFromTemplateDialogComponent],
  // The host is the page's section, so the page's spacing between sections applies to it.
  host: { class: 'section block', role: 'region', 'aria-labelledby': 'templates-title' },
  template: `
    <div class="section-header">
      <h2 id="templates-title" class="section-title" i18n>Start from a template</h2>
      <a
        [routerLink]="['/w', slug(), 'templates']"
        class="link text-[13px]"
        data-testid="all-templates"
        i18n
        >All templates</a
      >
    </div>
    @switch (store.status()) {
      @case ('ready') {
        @if (shown().length > 0) {
          <div class="grid gap-3 sm:grid-cols-2 lg:grid-cols-4" data-testid="template-shelf">
            @for (template of shown(); track template.key) {
              <app-template-card
                [template]="template"
                [compact]="true"
                [canUse]="true"
                (use)="chosen.set($event)"
              />
            }
          </div>
        } @else {
          <p class="text-sm text-fg-3" data-testid="template-shelf-empty" i18n>
            This server has no templates.
          </p>
        }
      }
      @case ('error') {
        <div class="notice" data-testid="template-shelf-error">
          <p>
            <ng-container i18n>Templates couldn't be loaded.</ng-container>
            <button type="button" class="link" (click)="store.reload()" i18n>Try again</button>
          </p>
        </div>
      }
      @default {
        <div class="grid gap-3 sm:grid-cols-2 lg:grid-cols-4" aria-busy="true">
          @for (i of [1, 2]; track i) {
            <div class="card space-y-2">
              <div class="skeleton h-4 w-32"></div>
              <div class="skeleton h-3 w-full"></div>
            </div>
          }
        </div>
      }
    }
    @if (chosen(); as template) {
      <app-create-from-template-dialog
        [template]="template"
        (close)="chosen.set(null)"
        (created)="open($event)"
      />
    }
  `,
})
export class TemplateShelfComponent {
  readonly store = inject(TemplatesStore);
  private readonly workspaces = inject(WorkspaceService);
  private readonly router = inject(Router);

  readonly chosen = signal<TemplateSummary | null>(null);
  readonly slug = computed(() => this.workspaces.current()?.slug ?? '');
  readonly shown = computed(() => {
    const usable = this.store.templates().filter((t) => t.available);
    const own = usable.filter(isWorkspaceTemplate);
    return [...own, ...usable.filter((t) => !own.includes(t))].slice(0, SHELF);
  });

  constructor() {
    effect(() => {
      if (this.slug()) untracked(() => this.store.ensureLoaded());
    });
  }

  open(document: DocumentDetail): void {
    this.chosen.set(null);
    void this.router.navigate(['/w', this.slug(), 'd', document.id]);
  }
}
