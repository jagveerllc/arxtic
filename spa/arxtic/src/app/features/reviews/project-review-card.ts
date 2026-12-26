import { Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { APP_CONFIG } from '@/core/config';
import { ReviewsApiService } from '@/core/services/reviews-api';
import { ToastService } from '@jagveerllc/platform/ui';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { REVIEW_INTERVAL_CHOICES, intervalLabel, type ProjectReviewSettings } from '@/api/reviews';

/**
 * A project's review settings (CONTRACTS C12.2): how often its documents are due for review when they don't set their
 * own interval, and whether AI checks them against the project's sources every week (C12.3). Owners and Admins change
 * them; everyone else reads them.
 */
@Component({
  selector: 'app-project-review-card',
  standalone: true,
  imports: [FormsModule],
  template: `
    <section class="card" aria-labelledby="project-review-title" data-testid="project-review-card">
      <h2 i18n id="project-review-title" class="section-title">Reviews</h2>
      <p i18n class="mt-1 mb-5 text-sm text-fg-2">
        How often a document's owner is asked to verify that it's still right, unless the document
        sets its own interval.
      </p>
      @if (settings(); as current) {
        <form (ngSubmit)="save()">
          <div class="field">
            <label i18n class="label" for="project-review-interval">Review documents</label>
            <select
              id="project-review-interval"
              name="interval"
              class="select"
              [ngModel]="interval()"
              (ngModelChange)="interval.set($event)"
              [disabled]="!canChange() || saving()"
              data-testid="project-review-interval"
            >
              <option value="">{{ defaultLabel(current.defaultIntervalDays) }}</option>
              @for (days of choices(); track days) {
                <option [value]="'' + days">{{ label(days) }}</option>
              }
            </select>
          </div>
          @if (checksAvailable()) {
            <div class="mt-5">
              <label class="flex items-center gap-2.5 text-sm text-fg" for="project-weekly-checks">
                <input
                  id="project-weekly-checks"
                  name="weeklyChecks"
                  type="checkbox"
                  role="switch"
                  class="switch"
                  [ngModel]="weeklyChecks()"
                  (ngModelChange)="weeklyChecks.set($event)"
                  [attr.aria-checked]="weeklyChecks()"
                  [disabled]="!canChange() || saving()"
                  aria-describedby="project-weekly-checks-help"
                  data-testid="project-weekly-checks"
                />
                <span i18n class="font-medium"
                  >Check documents against their sources every week</span
                >
              </label>
              <p i18n class="hint" id="project-weekly-checks-help">
                AI compares each document that changed, or whose sources changed, with this
                project's sources and suggests corrections where they disagree. A check uses as much
                of the workspace's AI usage as asking the assistant to check the document.
              </p>
            </div>
          }
          @if (!canChange()) {
            <p i18n class="hint mt-5">Owners and Admins change these.</p>
          }
          @if (canChange()) {
            <div class="mt-5 flex justify-end">
              <button
                i18n
                type="submit"
                class="btn btn-primary"
                [disabled]="saving() || !dirty()"
                data-testid="project-review-save"
              >
                Save
              </button>
            </div>
          }
        </form>
      } @else if (failed()) {
        <p class="field-error" role="alert">
          <ng-container i18n>The review settings couldn't be loaded.</ng-container>&ngsp;
          <button i18n type="button" class="link" (click)="load()">Try again</button>
        </p>
      } @else {
        <div class="skeleton h-9 w-full" aria-hidden="true"></div>
      }
    </section>
  `,
})
export class ProjectReviewCardComponent {
  private readonly api = inject(ReviewsApiService);
  private readonly toasts = inject(ToastService);
  private readonly workspaces = inject(WorkspaceService);
  private readonly server = inject(APP_CONFIG).settings;

  readonly projectId = input.required<string>();

  readonly settings = signal<ProjectReviewSettings | null>(null);
  readonly failed = signal(false);
  readonly saving = signal(false);
  readonly interval = signal('');
  readonly weeklyChecks = signal(false);
  readonly canChange = computed(() => this.workspaces.canManage());
  readonly checksAvailable = computed(() => this.server.assistant && this.workspaces.aiAvailable());
  readonly dirty = computed(
    () =>
      this.interval() !== this.saved() ||
      this.weeklyChecks() !== (this.settings()?.weeklyChecks ?? false)
  );
  readonly choices = computed(() => {
    const own = this.settings()?.intervalDays;
    return own && !REVIEW_INTERVAL_CHOICES.includes(own)
      ? [...REVIEW_INTERVAL_CHOICES, own].sort((a, b) => a - b)
      : REVIEW_INTERVAL_CHOICES;
  });
  private readonly saved = computed(() => {
    const days = this.settings()?.intervalDays;
    return days ? `${days}` : '';
  });

  constructor() {
    effect(() => {
      this.projectId();
      untracked(() => this.load());
    });
  }

  label(days: number): string {
    return intervalLabel(days);
  }

  defaultLabel(days: number): string {
    return $localize`${intervalLabel(days)}:interval: (the default)`;
  }

  load(): void {
    this.failed.set(false);
    this.settings.set(null);
    this.api.projectSettings(this.projectId()).subscribe({
      next: (settings) => this.show(settings),
      error: () => this.failed.set(true),
    });
  }

  save(): void {
    if (this.saving() || !this.dirty()) return;
    this.saving.set(true);
    const interval = this.interval();
    this.api
      .updateProjectSettings(this.projectId(), {
        intervalDays: interval ? Number(interval) : null,
        weeklyChecks: this.weeklyChecks(),
      })
      .subscribe({
        next: (settings) => {
          this.saving.set(false);
          this.show(settings);
          this.toasts.success($localize`Review settings saved`);
        },
        // The error interceptor says why.
        error: () => this.saving.set(false),
      });
  }

  private show(settings: ProjectReviewSettings): void {
    this.settings.set(settings);
    this.interval.set(settings.intervalDays ? `${settings.intervalDays}` : '');
    this.weeklyChecks.set(settings.weeklyChecks);
  }
}
