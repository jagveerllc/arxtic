import {
  Component,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
  untracked,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ApiService } from '@/core/services/api.service';
import { ReviewsApiService } from '@/core/services/reviews-api';
import { ToastService, Dialog } from '@jagveerllc/platform/ui';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { RelativeTimePipe, formatDate } from '@jagveerllc/platform/i18n';
import type { UserRef } from '@/api/documents';
import {
  MAX_VERIFICATION_NOTE_LENGTH,
  REVIEW_INTERVAL_CHOICES,
  intervalLabel,
  type DocumentReview,
  type DocumentReviewDetail,
} from '@/api/reviews';
import { ReviewBadgeComponent } from './review-badge';
import { inSentence } from '@/shared/utils/words';

/**
 * A document's review (CONTRACTS C12.2): where it stands, Verify (members who edit it, with an optional note), the
 * owner and interval (Owners and Admins; others read them), and the history of verifications. `changed` gives the
 * document's new review after a verification or a change of settings, so the header's badge follows.
 */
@Component({
  selector: 'app-review-dialog',
  standalone: true,
  imports: [FormsModule, Dialog, RelativeTimePipe, ReviewBadgeComponent],
  template: `
    <app-dialog
      i18n-heading
      heading="Review"
      [detail]="intro"
      testId="review-dialog"
      (closed)="dismiss()"
    >
      <div class="dialog-body space-y-5">
        @switch (status()) {
          @case ('loading') {
            <div class="space-y-2" aria-busy="true" role="status">
              <span i18n class="sr-only">Loading the review</span>
              <div class="skeleton h-4 w-48"></div>
              <div class="skeleton h-4 w-64"></div>
            </div>
          }
          @case ('error') {
            <p class="field-error" role="alert" data-testid="review-error">
              <ng-container i18n>The review couldn't be loaded.</ng-container>&ngsp;
              <button i18n type="button" class="link" (click)="load()">Try again</button>
            </p>
          }
          @default {
            @if (detail(); as d) {
              <div class="space-y-2" data-testid="review-status">
                <div class="flex flex-wrap items-center gap-2">
                  <app-review-badge [review]="d.review" />
                  <span class="text-sm text-fg-2">{{ statusText() }}</span>
                </div>
                @if (d.review?.changedSinceVerified) {
                  <p i18n class="notice notice-warning" data-testid="review-changed">
                    <span>People have edited it since it was last verified.</span>
                  </p>
                }
              </div>

              @if (d.canVerify) {
                <section class="space-y-2" aria-labelledby="review-verify-title">
                  <h3 i18n id="review-verify-title" class="text-sm font-semibold text-fg">
                    Verify
                  </h3>
                  <div class="field">
                    <label i18n class="label" for="review-note">What you checked (optional)</label>
                    <textarea
                      id="review-note"
                      name="note"
                      class="textarea"
                      rows="2"
                      [attr.maxlength]="maxNote"
                      [ngModel]="note()"
                      (ngModelChange)="note.set($event)"
                      [disabled]="busy()"
                      i18n-placeholder
                      placeholder="Prices and dates match the pricing page"
                      data-testid="review-note"
                    ></textarea>
                  </div>
                  <button
                    i18n
                    type="button"
                    class="btn btn-primary"
                    (click)="verify()"
                    [disabled]="busy()"
                    data-testid="review-verify"
                  >
                    Mark as verified
                  </button>
                </section>
              }

              <section class="space-y-3" aria-labelledby="review-settings-title">
                <h3 i18n id="review-settings-title" class="text-sm font-semibold text-fg">
                  Owner and interval
                </h3>
                @if (d.canAssign) {
                  <form class="space-y-3" (ngSubmit)="save()">
                    <div class="field">
                      <label i18n="who looks after a document|" class="label" for="review-owner"
                        >Owner</label
                      >
                      <select
                        id="review-owner"
                        name="owner"
                        class="select"
                        [ngModel]="owner()"
                        (ngModelChange)="owner.set($event)"
                        [disabled]="busy()"
                        aria-describedby="review-owner-hint"
                        data-testid="review-owner"
                      >
                        <option i18n value="">Nobody</option>
                        @for (person of owners(); track person.id) {
                          <option [value]="person.id">{{ person.name }}</option>
                        }
                      </select>
                      <p i18n id="review-owner-hint" class="hint">
                        The owner is reminded when it's due. Viewers can't own documents.
                      </p>
                    </div>
                    <div class="field">
                      <label i18n class="label" for="review-interval">Review</label>
                      <select
                        id="review-interval"
                        name="interval"
                        class="select"
                        [ngModel]="interval()"
                        (ngModelChange)="interval.set($event)"
                        [disabled]="busy()"
                        data-testid="review-interval"
                      >
                        <option value="">{{ projectDefaultLabel() }}</option>
                        @for (days of intervals(); track days) {
                          <option [value]="'' + days">{{ intervalLabel(days) }}</option>
                        }
                      </select>
                    </div>
                    <button
                      i18n
                      type="submit"
                      class="btn btn-secondary"
                      [disabled]="busy() || !dirty()"
                      data-testid="review-save"
                    >
                      Save
                    </button>
                  </form>
                } @else {
                  <p class="text-sm text-fg-2" data-testid="review-settings">
                    @if (d.review?.owner; as person) {
                      <ng-container i18n>Owned by {{ person.name }}.</ng-container>&ngsp;
                    } @else {
                      <ng-container i18n>Nobody owns it.</ng-container>&ngsp;
                    }
                    <ng-container i18n
                      >{{ intervalSentence() }} Owners and Admins change these.</ng-container
                    >
                  </p>
                }
              </section>

              <section class="space-y-2" aria-labelledby="review-history-title">
                <h3 i18n id="review-history-title" class="text-sm font-semibold text-fg">
                  History
                </h3>
                @if (d.verifications.length === 0) {
                  <p i18n class="text-sm text-fg-3">Nobody has verified it yet.</p>
                } @else {
                  <ul class="space-y-2" data-testid="review-history">
                    @for (entry of d.verifications; track entry.id) {
                      <li class="text-sm">
                        <span class="font-medium text-fg">{{
                          entry.verifiedBy.name
                        }}</span>&ngsp;<span i18n class="text-fg-3"
                          >verified it {{ entry.verifiedAt | relativeTime }}</span
                        >
                        @if (entry.note; as text) {
                          <span class="block text-fg-2 whitespace-pre-wrap">{{ text }}</span>
                        }
                      </li>
                    }
                  </ul>
                }
                @if (d.checkedAt; as at) {
                  <p i18n class="text-sm text-fg-3" data-testid="review-checked">
                    Last checked against its sources {{ at | relativeTime }}.
                  </p>
                }
              </section>
            }
          }
        }
      </div>
      <div class="dialog-footer">
        <button i18n type="button" class="btn btn-secondary" (click)="dismiss()">Close</button>
      </div>
    </app-dialog>
  `,
})
export class ReviewDialogComponent {
  readonly intro = $localize`Its owner checks it every so often and verifies that it's still right. Live sections keep their own parts current.`;
  private readonly api = inject(ReviewsApiService);
  private readonly workspacesApi = inject(ApiService);
  private readonly workspaces = inject(WorkspaceService);
  private readonly toasts = inject(ToastService);

  readonly documentId = input.required<string>();
  readonly closed = output<void>();
  /** The document's review after a change (null: no longer reviewed). */
  readonly changed = output<DocumentReview | null>();

  readonly maxNote = MAX_VERIFICATION_NOTE_LENGTH;
  readonly intervalLabel = intervalLabel;
  readonly status = signal<'loading' | 'ready' | 'error'>('loading');
  readonly detail = signal<DocumentReviewDetail | null>(null);
  readonly busy = signal(false);
  readonly note = signal('');
  /** The owner and interval chosen in the form: '' is nobody, and the project's interval. */
  readonly owner = signal('');
  readonly interval = signal('');
  private readonly members = signal<UserRef[]>([]);

  /** Members who edit (not Viewers), and the current owner even if they no longer are. */
  readonly owners = computed(() => {
    const list = [...this.members()];
    const current = this.detail()?.review?.owner;
    if (current && !list.some((person) => person.id === current.id)) list.unshift(current);
    return list;
  });
  readonly intervals = computed(() => {
    const own = this.detail()?.intervalDays;
    return own && !REVIEW_INTERVAL_CHOICES.includes(own)
      ? [...REVIEW_INTERVAL_CHOICES, own].sort((a, b) => a - b)
      : REVIEW_INTERVAL_CHOICES;
  });
  readonly projectDefaultLabel = computed(() => {
    const d = this.detail();
    if (!d) return $localize`Project default`;
    const days = d.projectIntervalDays;
    return days
      ? $localize`Project default (${inSentence(intervalLabel(days))}:interval:)`
      : $localize`Default (${inSentence(intervalLabel(90))}:interval:)`;
  });
  readonly dirty = computed(() => {
    const d = this.detail();
    if (!d) return false;
    return (
      this.owner() !== (d.review?.owner?.id ?? '') ||
      this.interval() !== (d.intervalDays ? `${d.intervalDays}` : '')
    );
  });
  readonly statusText = computed(() => {
    const review = this.detail()?.review;
    if (!review) return $localize`Nobody owns it, and it hasn't been verified.`;
    const due = formatDate(review.dueAt, 'longDate');
    const by = review.verifiedBy?.name ?? $localize`someone`;
    if (review.state === 'Verified')
      return $localize`Verified by ${by}:name:. Next review ${due}:date:.`;
    if (review.verifiedAt) return $localize`Due ${due}:date:. Last verified by ${by}:name:.`;
    return review.owner
      ? $localize`It hasn't been verified since ${review.owner.name}:name: became its owner.`
      : $localize`It hasn't been verified since it was set up.`;
  });
  readonly intervalSentence = computed(() => {
    const d = this.detail();
    if (!d) return '';
    const every = inSentence(intervalLabel(d.effectiveIntervalDays));
    if (d.intervalSource === 'Document') return $localize`It's due for review ${every}:interval:.`;
    return d.intervalSource === 'Project'
      ? $localize`It's due for review ${every}:interval:, the project's default.`
      : $localize`It's due for review ${every}:interval:, the default.`;
  });

  constructor() {
    effect(() => {
      this.documentId();
      untracked(() => this.load());
    });
  }

  load(): void {
    this.status.set('loading');
    this.api.get(this.documentId()).subscribe({
      next: (detail) => {
        this.show(detail);
        this.status.set('ready');
        if (detail.canAssign) this.loadMembers();
      },
      error: () => this.status.set('error'),
    });
  }

  verify(): void {
    if (this.busy()) return;
    this.busy.set(true);
    this.api.verify(this.documentId(), this.note().trim() || undefined).subscribe({
      next: (detail) => {
        this.busy.set(false);
        this.note.set('');
        this.show(detail);
        this.changed.emit(detail.review);
        this.toasts.success($localize`Marked as verified`);
      },
      // The error interceptor says why.
      error: () => this.busy.set(false),
    });
  }

  save(): void {
    if (this.busy() || !this.dirty()) return;
    this.busy.set(true);
    const interval = this.interval();
    this.api
      .update(this.documentId(), {
        ownerUserId: this.owner() || null,
        intervalDays: interval ? Number(interval) : null,
      })
      .subscribe({
        next: (detail) => {
          this.busy.set(false);
          this.show(detail);
          this.changed.emit(detail.review);
          this.toasts.success($localize`Review settings saved`);
        },
        error: () => this.busy.set(false),
      });
  }

  dismiss(): void {
    this.closed.emit();
  }

  private show(detail: DocumentReviewDetail): void {
    this.detail.set(detail);
    this.owner.set(detail.review?.owner?.id ?? '');
    this.interval.set(detail.intervalDays ? `${detail.intervalDays}` : '');
  }

  private loadMembers(): void {
    const slug = this.workspaces.current()?.slug;
    if (!slug) return;
    this.workspacesApi.getWorkspaceDetail(slug).subscribe({
      next: (workspace) =>
        this.members.set(
          workspace.members
            .filter((member) => member.role !== 'Viewer')
            .map((member) => ({
              id: member.userId,
              name: member.name || $localize`Unnamed member`,
            }))
            .sort((a, b) => a.name.localeCompare(b.name))
        ),
      // The owner list keeps the current owner; the interceptor says why the rest is missing.
      error: () => undefined,
    });
  }
}
