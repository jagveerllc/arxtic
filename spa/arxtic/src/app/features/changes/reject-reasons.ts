import { Component, input, output } from '@angular/core';
import type { RejectReason } from '@/api/sections';

/** "Why?", under a rejected change of a live section: one tap, never needed. The section's next run is told. */
@Component({
  selector: 'app-reject-reasons',
  standalone: true,
  host: {
    class: 'flex flex-wrap items-center gap-1.5',
    role: 'group',
    '[attr.aria-label]': 'text.why',
    'data-testid': 'reject-reasons',
  },
  template: `
    <span class="text-xs text-fg-2" aria-hidden="true">{{ text.why }}</span>
    @for (reason of reasons; track reason.value) {
      <button
        type="button"
        class="btn btn-sm"
        [class]="chosen() === reason.value ? 'btn-primary' : 'btn-secondary'"
        [attr.aria-pressed]="chosen() === reason.value"
        (click)="choose.emit(reason.value)"
        [attr.data-testid]="'reason-' + reason.value"
      >
        {{ reason.label }}
      </button>
    }
  `,
})
export class RejectReasonsComponent {
  readonly chosen = input<RejectReason | null>(null);
  readonly choose = output<RejectReason>();

  readonly text = { why: $localize`:after rejecting a change:Why?` };
  readonly reasons: { value: RejectReason; label: string }[] = [
    { value: 'Wrong', label: $localize`:why a change was rejected:It's wrong` },
    { value: 'NotRelevant', label: $localize`:why a change was rejected:Doesn't belong here` },
    { value: 'SourceWrong', label: $localize`:why a change was rejected:The source is wrong` },
    { value: 'KeepWording', label: $localize`:why a change was rejected:Keep our wording` },
  ];
}
