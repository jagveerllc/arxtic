import { Component, inject, input, linkedSignal, output, signal } from '@angular/core';
import { SourcesApiService } from '@/core/services/sources-api';
import { ConfirmDialogComponent, CopyField, ToastService } from '@jagveerllc/platform/ui';
import type { Source } from '@/api/types';

/**
 * An inbound email source's address (CONTRACTS C40.1), for editors: copy it into the sender or a forwarding rule, or
 * rotate it after a confirmation, which stops the old one at once.
 */
@Component({
  selector: 'app-inbound-address',
  standalone: true,
  imports: [ConfirmDialogComponent, CopyField],
  host: { class: 'block' },
  template: `
    @if (address(); as address) {
      <div class="space-y-2" data-testid="inbound-address">
        <app-copy-field
          i18n-label
          label="Address"
          testId="inbound-address"
          [text]="address"
          i18n-hint
          hint="Send or forward mail here. Anyone who has it can send to this source, unless Allowed senders limits who."
        />
        <button
          i18n
          type="button"
          class="btn btn-secondary btn-sm"
          (click)="confirming.set(true)"
          [disabled]="busy()"
          data-testid="inbound-rotate"
        >
          Rotate address
        </button>
      </div>
    } @else {
      <p i18n class="text-sm text-fg-3" data-testid="inbound-address-none">
        This source has no address yet.
      </p>
    }

    @if (confirming()) {
      <app-confirm-dialog
        i18n-title
        title="Rotate the address?"
        i18n-message
        message="Mail to the current address stops reaching this source at once. Give senders and forwarding rules the new one."
        i18n-confirmLabel
        confirmLabel="Rotate"
        [busy]="busy()"
        (confirmed)="rotate()"
        (cancelled)="confirming.set(false)"
      />
    }
  `,
})
export class InboundAddressComponent {
  private readonly api = inject(SourcesApiService);
  private readonly toast = inject(ToastService);

  readonly projectId = input.required<string>();
  readonly source = input.required<Source>();
  readonly rotated = output<string>();

  readonly address = linkedSignal(() => this.source().inboundAddress ?? null);
  readonly confirming = signal(false);
  readonly busy = signal(false);

  rotate(): void {
    this.busy.set(true);
    this.api.rotateInboundAddress(this.projectId(), this.source().id).subscribe({
      next: ({ inboundAddress }) => {
        this.busy.set(false);
        this.confirming.set(false);
        this.address.set(inboundAddress);
        this.rotated.emit(inboundAddress);
        this.toast.success($localize`New address made. The old one no longer works.`);
      },
      // The error interceptor says why.
      error: () => {
        this.busy.set(false);
        this.confirming.set(false);
      },
    });
  }
}
