import { Component, computed, inject, input, output } from '@angular/core';
import { APP_CONFIG } from '@/core/config';
import { MODE_LABELS } from '@/features/editor/live-sections/section-state';
import type { TemplateSummary } from '@/api/sections';
import { missingConnectors } from './templates.store';

/**
 * A template in the gallery or on home: what it's for, its live sections, and what it needs. One whose connectors
 * this server hasn't set up is shown disabled, saying which (C44). One made in the workspace says who made it, and
 * in the gallery its maker, Owners and Admins rename or delete it (C14.1).
 */
@Component({
  selector: 'app-template-card',
  standalone: true,
  host: {
    class: 'card flex flex-col gap-3',
    'data-testid': 'template-card',
    '[attr.aria-disabled]': 'template().available ? null : true',
  },
  template: `
    <div class="min-w-0" [class.opacity-60]="!template().available">
      <!-- An h2 in the gallery (under the page's h1), an h3 on home (under the shelf's h2). -->
      @if (level() === 2) {
        <h2 class="card-title" data-testid="template-name">{{ template().name }}</h2>
      } @else {
        <h3 class="card-title" data-testid="template-name">{{ template().name }}</h3>
      }
      @if (template().description) {
        <p class="mt-1 text-sm text-fg-2">{{ template().description }}</p>
      }
      @if (template().createdBy; as maker) {
        <p i18n class="mt-1 text-xs text-fg-3" data-testid="template-maker">
          Made by {{ maker.name }}
        </p>
      }
    </div>
    @if (!compact()) {
      <ul
        class="space-y-1 text-[13px]"
        [class.opacity-60]="!template().available"
        i18n-aria-label
        aria-label="Live sections"
      >
        @for (section of template().sections; track section.ref) {
          <li class="flex items-center gap-2">
            <span class="editor-live-dot shrink-0" data-tone="accent" aria-hidden="true"></span>
            <span class="truncate text-fg">{{ section.title }}</span>
            <span class="shrink-0 text-fg-3">{{ modes[section.mode] }}</span>
          </li>
        }
      </ul>
      @if (template().inputs.length > 0) {
        <p i18n class="text-xs text-fg-3">Needs: {{ needs() }}</p>
      }
    }
    @if (!template().available) {
      <p i18n class="text-xs font-medium text-fg-2" data-testid="template-unavailable">
        Needs {{ missing() }} set up on this server
      </p>
    }
    @if (canUse() || canManage()) {
      <div class="mt-auto flex flex-wrap items-center gap-2 pt-1">
        @if (canUse()) {
          <button
            i18n
            type="button"
            class="btn btn-secondary btn-sm"
            [disabled]="!template().available"
            (click)="use.emit(template())"
            data-testid="use-template"
          >
            Use template
          </button>
          @if (template().sample && !compact()) {
            <button
              type="button"
              class="btn btn-ghost btn-sm"
              [disabled]="!template().available || busy()"
              (click)="sample.emit(template())"
              data-testid="show-sample"
            >
              <ng-container i18n>Show me a sample</ng-container>
              &ngsp;<span i18n class="sr-only">of {{ template().name }}</span>
            </button>
          }
        }
        @if (canManage()) {
          <button
            type="button"
            class="btn btn-ghost btn-sm"
            (click)="rename.emit(template())"
            data-testid="rename-template"
          >
            <ng-container i18n>Rename</ng-container
            ><span class="sr-only">{{ ' ' + template().name }}</span>
          </button>
          <button
            type="button"
            class="btn btn-ghost btn-sm"
            (click)="remove.emit(template())"
            data-testid="delete-template"
          >
            <ng-container i18n>Delete</ng-container
            ><span class="sr-only">{{ ' ' + template().name }}</span>
          </button>
        }
      </div>
    }
  `,
})
export class TemplateCardComponent {
  private readonly settings = inject(APP_CONFIG).settings;

  readonly template = input.required<TemplateSummary>();
  /** Members and above. */
  readonly canUse = input(false);
  /** Home's shelf: name and description only. */
  readonly compact = input(false);
  /** The heading level of the template's name: 2 where the page's h1 is the closest heading above it. */
  readonly level = input<2 | 3>(3);
  readonly use = output<TemplateSummary>();
  /** Makes the template's sample, in the gallery; `busy` while one is being made. */
  readonly sample = output<TemplateSummary>();
  readonly busy = input(false);
  /** The gallery's Rename and Delete, for a workspace template this person may change (never on home's shelf). */
  readonly rename = output<TemplateSummary>();
  readonly remove = output<TemplateSummary>();
  readonly manage = input(false);
  readonly canManage = computed(
    () => this.manage() && !this.compact() && !!this.template().canManage
  );

  readonly modes = MODE_LABELS;
  readonly missing = computed(() =>
    missingConnectors(this.template(), this.settings.connectors.available)
  );

  needs(): string {
    return this.template()
      .inputs.map((i) => (i.optional ? $localize`${i.label}:what: (optional)` : i.label))
      .join(', ');
  }
}
