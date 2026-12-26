import { Component, computed, input, output } from '@angular/core';
import type { Weekday } from '@/api/sections';
import { WEEKDAYS, timeZoneOptions, weekdayLabel } from './section-state';

export interface RhythmFields {
  weekday: Weekday;
  /** HH:mm in `timezone`. */
  time: string;
  timezone: string;
}

let nextId = 0;

/** When something happens every day or week: the day (weekly), the time and its time zone. */
@Component({
  selector: 'app-rhythm-fields',
  standalone: true,
  host: { class: 'block' },
  template: `
    <div class="live-rhythm">
      @if (weekly()) {
        <div>
          <label i18n class="label" [for]="id + '-weekday'">Day</label>
          <select
            [id]="id + '-weekday'"
            class="select"
            [value]="value().weekday"
            (change)="changed.emit({ weekday: $any($event.target).value })"
            data-testid="rhythm-weekday"
          >
            @for (day of weekdays; track day) {
              <option [value]="day" [selected]="day === value().weekday">{{ label(day) }}</option>
            }
          </select>
        </div>
      }
      <div>
        <label i18n class="label" [for]="id + '-time'">Time</label>
        <input
          [id]="id + '-time'"
          type="time"
          class="input"
          [value]="value().time"
          (input)="changed.emit({ time: $any($event.target).value })"
          data-testid="rhythm-time"
        />
      </div>
      <div class="min-w-0 flex-1">
        <label i18n class="label" [for]="id + '-zone'">Time zone</label>
        <select
          [id]="id + '-zone'"
          class="select"
          [value]="value().timezone"
          (change)="changed.emit({ timezone: $any($event.target).value })"
          data-testid="rhythm-timezone"
        >
          @for (zone of zones(); track zone) {
            <option [value]="zone" [selected]="zone === value().timezone">{{ zone }}</option>
          }
        </select>
      </div>
    </div>
  `,
})
export class RhythmFieldsComponent {
  readonly value = input.required<RhythmFields>();
  readonly weekly = input(false);
  readonly changed = output<Partial<RhythmFields>>();

  readonly id = `rhythm-${nextId++}`;
  readonly weekdays = WEEKDAYS;
  readonly label = weekdayLabel;
  readonly zones = computed(() => timeZoneOptions(this.value().timezone));
}
