import { Component, computed, inject, input } from '@angular/core';
import { StarredDocumentsStore } from './starred.store';
import type { DocumentSummary } from '@/api/documents';

/** Filled for a starred document, outlined otherwise (24×24). */
const STAR =
  'M11.48 3.499a.562.562 0 011.04 0l2.125 5.111a.563.563 0 00.475.345l5.518.442c.499.04.701.663.321.988l-4.204 3.602a.563.563 0 00-.182.557l1.285 5.385a.562.562 0 01-.84.61l-4.725-2.885a.563.563 0 00-.586 0L6.982 20.54a.562.562 0 01-.84-.61l1.285-5.386a.562.562 0 00-.182-.557l-4.204-3.602a.563.563 0 01.321-.988l5.518-.442a.563.563 0 00.475-.345L11.48 3.5z';

/**
 * Stars or unstars a document for the person (CONTRACTS C12.1), any role: a toggle button whose pressed state is the
 * star. Nothing for a document in the trash.
 */
@Component({
  selector: 'app-star-button',
  standalone: true,
  host: { class: 'contents' },
  template: `
    @if (!document().deletedAt) {
      <button
        type="button"
        class="btn btn-ghost btn-icon btn-sm"
        [class.text-warning-fg]="starred()"
        [attr.aria-pressed]="starred()"
        [attr.title]="starred() ? text.starred : text.star"
        (click)="toggle($event)"
        data-testid="star-document"
      >
        <svg
          viewBox="0 0 24 24"
          [attr.fill]="starred() ? 'currentColor' : 'none'"
          stroke="currentColor"
          stroke-width="1.6"
          aria-hidden="true"
        >
          <path stroke-linecap="round" stroke-linejoin="round" [attr.d]="star" />
        </svg>
        <span class="sr-only" i18n>Star {{ document().title || text.untitled }}</span>
      </button>
    }
  `,
})
export class StarButtonComponent {
  private readonly store = inject(StarredDocumentsStore);

  readonly document = input.required<DocumentSummary>();
  readonly star = STAR;
  readonly text = {
    starred: $localize`Starred: remove the star`,
    star: $localize`Star: keep it in the sidebar and on home`,
    untitled: $localize`Untitled`,
  };
  readonly starred = computed(() => this.store.isStarred(this.document().id));

  toggle(event: Event): void {
    // In a row that opens the document, the click stays with the button.
    event.preventDefault();
    event.stopPropagation();
    if (this.starred()) {
      this.store.unstar(this.document().id);
    } else {
      this.store.star(this.document());
    }
  }
}
