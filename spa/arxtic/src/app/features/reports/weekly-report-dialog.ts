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
import { Dialog, ToastService } from '@jagveerllc/platform/ui';
import { RegionDatePipe, RelativeTimePipe } from '@jagveerllc/platform/i18n';
import type { WeeklyReportDetail } from '@/api/documents';
import { DocumentsApiService } from '@/core/services/documents-api';
import {
  RhythmFieldsComponent,
  type RhythmFields,
} from '@/features/editor/live-sections/rhythm-fields';
import { localTimeZone, weekdayLabel } from '@/features/editor/live-sections/section-state';

/**
 * A document's weekly report (CONTRACTS C12.4): the day and time it is made, and the members it goes to. The reports
 * themselves are in the document's history.
 */
@Component({
  selector: 'app-weekly-report-dialog',
  standalone: true,
  imports: [Dialog, RegionDatePipe, RelativeTimePipe, RhythmFieldsComponent],
  template: `
    <app-dialog
      i18n-heading
      heading="Weekly report"
      [detail]="text.intro"
      [busy]="busy()"
      testId="report-dialog"
      (closed)="dismiss()"
    >
      <form class="contents" (submit)="$event.preventDefault(); save()">
        <div class="dialog-body space-y-5">
          @if (failed()) {
            <p class="field-error" role="alert" data-testid="report-error">
              <ng-container i18n>The report's settings couldn't be loaded.</ng-container>&ngsp;
              <button i18n type="button" class="link" (click)="load()">Try again</button>
            </p>
          } @else if (detail(); as d) {
            <app-rhythm-fields [value]="rhythm()" [weekly]="true" (changed)="patch($event)" />
            <fieldset class="field">
              <legend i18n class="label">Who gets it</legend>
              <ul
                class="max-h-56 overflow-y-auto"
                tabindex="0"
                i18n-aria-label
                aria-label="Who gets it"
              >
                @for (person of d.people; track person.id) {
                  <li>
                    <label class="flex min-h-8 items-center gap-2.5 px-1 text-sm text-fg">
                      <input
                        type="checkbox"
                        class="checkbox"
                        [checked]="readers().has(person.id)"
                        (change)="toggle(person.id)"
                        data-testid="report-reader"
                      />
                      {{ person.name }}
                    </label>
                  </li>
                }
              </ul>
              <p i18n class="hint">
                In their notifications and by email. The project's channel gets it too, if weekly
                reports are on in the project's settings.
              </p>
            </fieldset>
            @if (d.report || d.lastReportAt) {
              <p class="text-sm text-fg-2" data-testid="report-status">
                @if (d.report; as report) {
                  <ng-container i18n
                    >The next one is made on
                    {{ report.nextAt | regionDate: 'dateTime' }}.</ng-container
                  >
                }
                @if (d.lastReportAt; as at) {
                  &ngsp;<ng-container i18n
                    >The last one was made {{ at | relativeTime }}.</ng-container
                  >
                }
              </p>
            }
          } @else {
            <div class="space-y-2" role="status">
              <span i18n class="sr-only">Loading the report's settings</span>
              <div class="skeleton h-9 w-full"></div>
              <div class="skeleton h-4 w-48"></div>
            </div>
          }
        </div>
        <div class="dialog-footer">
          @if (detail()?.report) {
            <button
              i18n
              type="button"
              class="btn btn-ghost mr-auto"
              [disabled]="busy()"
              (click)="stop()"
              data-testid="report-stop"
            >
              Stop the report
            </button>
          }
          <button i18n type="button" class="btn btn-ghost" (click)="dismiss()">Cancel</button>
          <button
            type="submit"
            class="btn btn-primary"
            [disabled]="busy() || !detail() || !rhythm().time || readers().size === 0"
            data-testid="report-save"
          >
            {{ detail()?.report ? text.save : text.start }}
          </button>
        </div>
      </form>
    </app-dialog>
  `,
})
export class WeeklyReportDialogComponent {
  /** Words the template chooses between. */
  readonly text = {
    intro: $localize`Once a week a dated copy of this document goes into its history, and the people you choose hear what changed since the last one.`,
    save: $localize`Save`,
    start: $localize`Start`,
  };
  private readonly api = inject(DocumentsApiService);
  private readonly toast = inject(ToastService);

  readonly documentId = input.required<string>();
  readonly closed = output<void>();

  readonly detail = signal<WeeklyReportDetail | null>(null);
  readonly failed = signal(false);
  readonly busy = signal(false);
  readonly rhythm = signal<RhythmFields>({
    weekday: 'Monday',
    time: '09:00',
    timezone: localTimeZone(),
  });
  private readonly chosen = signal<ReadonlySet<string>>(new Set());
  /** Someone chosen who can't open the document any more isn't offered, and goes with the next save. */
  readonly readers = computed(
    () =>
      new Set(
        this.detail()
          ?.people.map((p) => p.id)
          .filter((id) => this.chosen().has(id))
      )
  );

  constructor() {
    effect(() => {
      this.documentId();
      untracked(() => this.load());
    });
  }

  load(): void {
    this.failed.set(false);
    this.api.weeklyReport(this.documentId()).subscribe({
      next: (detail) => {
        this.detail.set(detail);
        this.chosen.set(new Set(detail.report?.readers ?? [detail.you]));
        if (detail.report) this.rhythm.set(detail.report);
      },
      error: () => this.failed.set(true),
    });
  }

  patch(change: Partial<RhythmFields>): void {
    this.rhythm.update((rhythm) => ({ ...rhythm, ...change }));
  }

  toggle(id: string): void {
    const next = new Set(this.chosen());
    if (!next.delete(id)) next.add(id);
    this.chosen.set(next);
  }

  /** Escape, the backdrop and Cancel; ignored while a request runs. */
  dismiss(): void {
    if (!this.busy()) this.closed.emit();
  }

  save(): void {
    if (this.busy() || this.readers().size === 0) return;
    this.busy.set(true);
    const { weekday, time, timezone } = this.rhythm();
    this.api
      .setWeeklyReport(this.documentId(), {
        weekday,
        time,
        timezone,
        readers: [...this.readers()],
      })
      .subscribe({
        next: () =>
          this.done(
            $localize`A report every ${weekdayLabel(weekday)}:weekday: at ${time}:time:. Find them in the history.`
          ),
        error: () => this.busy.set(false),
      });
  }

  stop(): void {
    this.busy.set(true);
    this.api.stopWeeklyReport(this.documentId()).subscribe({
      next: () =>
        this.done($localize`The weekly report is off. The ones made stay in the history.`),
      error: () => this.busy.set(false),
    });
  }

  private done(message: string): void {
    this.toast.success(message);
    this.closed.emit();
  }
}
