import { Component, computed, input } from '@angular/core';
import { reviewLabel, type DocumentReview } from '@/api/reviews';

/**
 * A document's review state as a badge (CONTRACTS C12.2): Verified, Review due or Not verified yet, Review overdue.
 * Nothing when the document isn't reviewed. `compact` drops Verified, for lists where only what needs doing counts.
 */
@Component({
  selector: 'app-review-badge',
  standalone: true,
  host: { class: 'contents' },
  template: `
    @if (shown(); as review) {
      <span
        class="badge"
        [class.badge-success]="review.state === 'Verified'"
        [class.badge-warning]="review.state === 'Due'"
        [class.badge-danger]="review.state === 'Overdue'"
        [attr.data-state]="review.state"
        data-testid="review-badge"
      >
        @if (review.state === 'Verified') {
          <svg
            class="size-3"
            fill="none"
            viewBox="0 0 24 24"
            stroke="currentColor"
            stroke-width="2"
            aria-hidden="true"
          >
            <path stroke-linecap="round" stroke-linejoin="round" d="M4.5 12.75l6 6 9-13.5" />
          </svg>
        } @else {
          <svg
            class="size-3"
            fill="none"
            viewBox="0 0 24 24"
            stroke="currentColor"
            stroke-width="2"
            aria-hidden="true"
          >
            <path
              stroke-linecap="round"
              stroke-linejoin="round"
              d="M12 6v6h4.5m4.5 0a9 9 0 11-18 0 9 9 0 0118 0z"
            />
          </svg>
        }
        {{ label() }}
      </span>
    }
  `,
})
export class ReviewBadgeComponent {
  readonly review = input<DocumentReview | null | undefined>(null);
  readonly compact = input(false);

  readonly shown = computed(() => {
    const review = this.review();
    return review && !(this.compact() && review.state === 'Verified') ? review : null;
  });
  readonly label = computed(() => {
    const review = this.shown();
    return review ? reviewLabel(review) : '';
  });
}
