import { Component, computed, input } from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';
import { RouterLink } from '@angular/router';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import { ReviewBadgeComponent } from '@/features/reviews/review-badge';
import { RestrictedMarkComponent } from '@/features/sharing/restricted-mark';
import type { DocumentSummary } from '@/api/documents';
import { counted } from '@/shared/utils/words';

/**
 * One document in a `card-flush` list: icon, title, project and when it was last edited (or deleted), with its live
 * section badges and, when its review is due or overdue, that (C12.2). With `link` the whole row opens the document; buttons projected into it (row actions) stay
 * clickable on their own.
 */
@Component({
  selector: 'app-document-row',
  standalone: true,
  imports: [
    NgTemplateOutlet,
    RouterLink,
    RelativeTimePipe,
    RestrictedMarkComponent,
    ReviewBadgeComponent,
  ],
  host: {
    class:
      'list-row relative gap-3 py-3 transition-colors has-[a:hover]:bg-surface-2/60 max-sm:flex-wrap max-sm:gap-y-1 max-sm:px-3',
    'data-testid': 'document-row',
  },
  template: `
    @if (link(); as link) {
      <a
        [routerLink]="link"
        class="flex min-w-0 flex-1 items-center gap-3 rounded-md after:absolute after:inset-0 after:content-[''] max-sm:basis-48 max-sm:flex-wrap max-sm:gap-y-1"
        data-testid="document-link"
      >
        <ng-container [ngTemplateOutlet]="body" />
      </a>
    } @else {
      <div
        class="flex min-w-0 flex-1 items-center gap-3 max-sm:basis-48 max-sm:flex-wrap max-sm:gap-y-1"
      >
        <ng-container [ngTemplateOutlet]="body" />
      </div>
    }
    <div class="relative z-10 ml-auto flex shrink-0 items-center gap-1 empty:hidden">
      <ng-content />
    </div>

    <ng-template #body>
      <span
        class="hidden size-8 shrink-0 place-items-center rounded-lg border border-line bg-surface-2 text-fg-3 sm:grid"
      >
        <svg
          class="size-4"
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
      </span>
      <span class="min-w-0 flex-1 max-sm:basis-full">
        <span
          class="line-clamp-2 text-sm font-medium wrap-anywhere text-fg sm:line-clamp-1"
          data-testid="document-title"
          >{{ document().title || untitled }}</span
        >
        <span class="line-clamp-2 text-xs text-fg-3 sm:line-clamp-1">
          @if (projectName(); as name) {
            {{ name }} ·
          }
          @if (meta() === 'deleted' && document().deletedAt) {
            <ng-container i18n>Deleted {{ document().deletedAt | relativeTime }}</ng-container>
          } @else if (document().lastEditedBy; as editor) {
            <ng-container i18n="edited by a person"
              >Edited {{ editedAt() | relativeTime }} by {{ editor.name }}</ng-container
            >
          } @else {
            <ng-container i18n>Edited {{ editedAt() | relativeTime }}</ng-container>
          }
        </span>
      </span>
      @if (document().restricted) {
        <app-restricted-mark />
      }
      @if (document().changesWaiting > 0) {
        <span class="badge badge-warning" [title]="waitingLabel()">
          <span class="hidden sm:inline">{{ waitingLabel() }}</span>
          <span class="sm:hidden" i18n="changes waiting, short"
            >{{ document().changesWaiting }} waiting</span
          >
        </span>
      } @else if (document().staleSections > 0) {
        <span class="badge badge-warning" i18n="a live section is out of date">Stale</span>
      }
      @if (meta() !== 'deleted') {
        <app-review-badge [review]="document().review" [compact]="true" />
      }
      @if (document().liveSectionCount > 0) {
        <span class="badge badge-accent hidden sm:inline-flex" i18n="number of live sections"
          >{{ document().liveSectionCount }} live</span
        >
      }
    </ng-template>
  `,
})
export class DocumentRowComponent {
  readonly document = input.required<DocumentSummary>();
  /** The project's name, when the list spans projects. */
  readonly projectName = input<string | null>(null);
  /** Where the row goes (the editor), or null for a row that doesn't open. */
  readonly link = input<string[] | null>(null);
  /** What the second line says: when it was last edited, or when it was deleted (the trash). */
  readonly meta = input<'edited' | 'deleted'>('edited');

  readonly untitled = $localize`Untitled`;
  readonly editedAt = computed(() => this.document().lastEditedAt ?? this.document().updatedAt);
  readonly waitingLabel = computed(() => counted.changesWaiting(this.document().changesWaiting));
}
