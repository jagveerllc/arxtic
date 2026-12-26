import { Component, computed, input, linkedSignal, signal } from '@angular/core';
import type { ConnectorDescriptor } from '@/api/sources';
import type { Source } from '@/api/types';
import {
  ConfigFieldsComponent,
  type FieldErrors,
  buildConfig,
  initialValues,
} from './config-fields';
import { type ConnectorForm, type ConnectorFormValue, parseConfig } from './connector-form';

/**
 * An inbound email source (CONTRACTS C40.1): mail sent or forwarded to the source's own address, with the senders it
 * keeps and how much it reads. The address is made when the source is added; its settings show it, with Rotate.
 * "Read attachments" starts ticked, as the server reads them when the setting is left out.
 */
@Component({
  selector: 'app-inbound-email-form',
  standalone: true,
  imports: [ConfigFieldsComponent],
  template: `
    <div class="space-y-4" data-testid="inbound-form">
      @if (!source()) {
        <p i18n class="text-xs text-fg-3" data-testid="inbound-address-later">
          The source gets an address of its own once it's added. Send or forward mail to it, and
          each message is an item.
        </p>
      }
      <app-config-fields
        [fields]="descriptor().fields"
        [idPrefix]="idp() + 'source-inbound'"
        [(values)]="values"
        [errors]="errors()"
      />
    </div>
  `,
})
export class InboundEmailFormComponent implements ConnectorForm {
  readonly descriptor = input.required<ConnectorDescriptor>();
  readonly projectId = input.required<string>();
  readonly source = input<Source | null>(null);

  readonly idp = computed(() => (this.source() ? 'edit-' : ''));
  private readonly stored = computed(() => parseConfig(this.source()));
  readonly values = linkedSignal(() => {
    const values = initialValues(this.descriptor().fields, this.stored());
    // ConfigField has no default; the server's for attachments is true.
    if ('attachments' in values && this.stored()['attachments'] === undefined)
      values['attachments'] = true;
    return values;
  });
  readonly errors = signal<FieldErrors>({});

  value(): ConnectorFormValue {
    const result = buildConfig(this.descriptor().fields, this.values(), this.stored());
    if (!result.ok) {
      this.errors.set(result.errors);
      return { kind: 'invalid', error: Object.values(result.errors)[0] };
    }
    this.errors.set({});
    return { kind: 'config', config: JSON.stringify(result.config) };
  }
}
