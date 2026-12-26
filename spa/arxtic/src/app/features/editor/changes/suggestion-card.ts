import { Component, computed, input, output } from '@angular/core';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import type { Suggestion, SuggestionEdit } from '@/api/sections';
import { CitationListComponent } from '@/features/changes/citation-list';
import { authorLabel, citedSources, reasonLabel } from '@/features/changes/suggestion-text';

/** Where the card goes: under (or above) the text it's about, in viewport pixels. */
export interface CardPlacement {
  top: number | null;
  bottom: number | null;
  left: number;
}

/**
 * The card over a suggested change: who suggested it and why (the summary), a warning for a
 * flagged edit, the citations behind it, and Accept and Reject for people who can edit; anyone withdraws their own. With
 * several changed blocks, the buttons act on the block under the pointer; the Changes panel has the rest.
 */
@Component({
  selector: 'app-suggestion-card',
  standalone: true,
  imports: [CitationListComponent, RelativeTimePipe],
  host: {
    class: 'live-card',
    role: 'dialog',
    '[attr.aria-label]': 'name',
    '[style.top.px]': 'placement().top',
    '[style.bottom.px]': 'placement().bottom',
    '[style.left.px]': 'placement().left',
    '(mouseenter)': 'entered.emit()',
    '(mouseleave)': 'left.emit()',
    '(keydown.escape)': 'closed.emit()',
    'data-testid': 'suggestion-card',
  },
  template: `
    @if (suggestion(); as s) {
      <div class="live-card-head">
        <span class="editor-live-dot" data-tone="accent" aria-hidden="true"></span>
        <span class="truncate font-medium text-fg">{{ author() }}</span>
        <span class="shrink-0 text-fg-3">{{ s.createdAt | relativeTime }}</span>
      </div>
      @if (s.summary) {
        <p class="live-card-summary" data-testid="card-summary">{{ s.summary }}</p>
      }
      @if (flagged(); as reasons) {
        <div class="live-flag" data-testid="card-flagged">
          <strong i18n>Check this change.</strong>
          @for (reason of reasons; track reason) {
            <span>{{ label(reason) }}</span>
          }
        </div>
      }
      <app-citation-list [sources]="sources()" />
      @if (canResolve() || own() || multiple()) {
        <div class="live-card-actions">
          @if (canResolve()) {
            <button
              i18n
              type="button"
              class="btn btn-primary btn-sm"
              [disabled]="busy()"
              (click)="accept.emit()"
              data-testid="card-accept"
            >
              Accept
            </button>
          }
          @if (canResolve() || own()) {
            <button
              type="button"
              class="btn btn-secondary btn-sm"
              [disabled]="busy()"
              (click)="reject.emit()"
              [attr.data-testid]="own() ? 'card-withdraw' : 'card-reject'"
            >
              {{ own() ? text.withdraw : text.reject }}
            </button>
          }
          @if (multiple()) {
            <button
              i18n
              type="button"
              class="link ml-auto text-[12px]"
              (click)="review.emit()"
              data-testid="card-review"
            >
              {{ blockCount() }} changes in this update
            </button>
          }
        </div>
      }
    } @else if (failed()) {
      <p i18n class="text-[13px] text-fg-2" data-testid="card-error">
        The details of this change couldn't be loaded.
      </p>
    } @else {
      <div class="space-y-2 py-1" aria-hidden="true">
        <div class="skeleton h-3.5 w-40"></div>
        <div class="skeleton h-3.5 w-56"></div>
      </div>
    }
  `,
})
export class SuggestionCardComponent {
  readonly name = $localize`Suggested change`;
  /** Words the template chooses between. */
  readonly text = {
    withdraw: $localize`Withdraw`,
    reject: $localize`Reject`,
  };
  readonly suggestion = input<Suggestion | undefined>(undefined);
  /** The edit that changed the block under the pointer. */
  readonly edit = input<SuggestionEdit | null>(null);
  readonly sectionTitle = input<string | null>(null);
  readonly blockCount = input(1);
  readonly canResolve = input(false);
  /** The reader's own suggestion: rejecting it is withdrawing it. */
  readonly own = input(false);
  readonly busy = input(false);
  readonly failed = input(false);
  readonly placement = input.required<CardPlacement>();

  readonly accept = output<void>();
  readonly reject = output<void>();
  readonly review = output<void>();
  readonly entered = output<void>();
  readonly left = output<void>();
  readonly closed = output<void>();

  readonly label = reasonLabel;
  readonly author = computed(() => {
    const s = this.suggestion();
    return s ? authorLabel(s, this.sectionTitle(), this.own() ? s.author.userId : null) : '';
  });
  readonly multiple = computed(() => this.blockCount() > 1);
  /** This block's edit when it can be told, else every edit of the suggestion. */
  private readonly edits = computed(() => {
    const s = this.suggestion();
    if (!s) return [];
    const edit = this.edit();
    return edit ? [edit] : s.edits.filter((e) => e.status !== 'Conflict');
  });
  readonly sources = computed(() => citedSources(this.edits()));
  readonly flagged = computed(() => {
    const reasons = [
      ...new Set(
        this.edits()
          .filter((e) => e.verdict === 'Flagged')
          .flatMap((e) => e.reasons)
      ),
    ];
    return this.edits().some((e) => e.verdict === 'Flagged')
      ? reasons.length
        ? reasons
        : [$localize`Flagged`]
      : null;
  });
}
