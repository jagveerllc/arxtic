import { Component, computed, inject } from '@angular/core';
import { RouterLink, RouterLinkActive } from '@angular/router';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { ReviewStore } from './review.store';

/** The top of the two pages under Review in the sidebar: their title, and the way to the other one. */
@Component({
  selector: 'app-review-header',
  standalone: true,
  imports: [RouterLink, RouterLinkActive],
  template: `
    <div class="page-header">
      <div><ng-content /></div>
    </div>
    @if (workspaces.canEdit()) {
      <nav class="tabs mb-6" aria-label="Review" i18n-aria-label>
        <a
          class="tab"
          [routerLink]="base()"
          routerLinkActive="tab-active"
          [routerLinkActiveOptions]="{ exact: true }"
          ariaCurrentWhenActive="page"
          data-testid="review-tab-changes"
        >
          <ng-container i18n>Changes</ng-container>
          @if (review.waiting(); as count) {
            <span class="badge badge-accent">{{ count }}</span>
          }
        </a>
        <a
          class="tab"
          [routerLink]="base().concat('health')"
          routerLinkActive="tab-active"
          ariaCurrentWhenActive="page"
          data-testid="review-tab-health"
          i18n
          >Health</a
        >
      </nav>
    }
  `,
})
export class ReviewHeaderComponent {
  readonly workspaces = inject(WorkspaceService);
  readonly review = inject(ReviewStore);
  readonly base = computed(() => ['/w', this.workspaces.current()?.slug ?? '', 'review']);
}
