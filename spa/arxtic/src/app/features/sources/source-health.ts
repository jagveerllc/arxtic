import { Component, computed, input } from '@angular/core';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import type { Source } from '@/api/types';

const HEALTH: Record<Source['healthStatus'], { label: string; text: string; dot: string }> = {
  Healthy: { label: $localize`Healthy`, text: 'text-success-fg', dot: 'bg-success-fg' },
  Unhealthy: { label: $localize`Can’t be read`, text: 'text-danger-fg', dot: 'bg-danger-fg' },
  Unknown: { label: $localize`Not checked yet`, text: 'text-fg-3', dot: 'bg-fg-4' },
};

/** Whether a source could be read at its last check; when it couldn't, why, and when it last could. */
@Component({
  selector: 'app-source-health',
  standalone: true,
  imports: [RelativeTimePipe],
  template: `
    <span class="inline-flex items-center gap-1" [class]="health().text">
      <span class="size-1.5 rounded-full" [class]="health().dot" aria-hidden="true"></span>
      {{ health().label }}
    </span>
    @if (source().healthStatus === 'Unhealthy') {
      <span class="block break-words text-fg-2">
        {{ source().lastError }}
        @if (source().lastReadAtUtc; as read) {
          &ngsp;<ng-container i18n>Last read {{ read | relativeTime }}.</ng-container>
        }
      </span>
    }
  `,
})
export class SourceHealthComponent {
  readonly source = input.required<Source>();
  readonly health = computed(() => HEALTH[this.source().healthStatus]);
}
