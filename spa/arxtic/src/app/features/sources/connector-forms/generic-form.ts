import { Component, computed, input, linkedSignal, signal } from '@angular/core';
import type { ConnectorDescriptor } from '@/api/sources';
import type { Source } from '@/api/types';
import { AccountLineComponent } from './account-line';
import {
  ConfigFieldsComponent,
  type FieldErrors,
  buildConfig,
  initialValues,
} from './config-fields';
import { type ConnectorForm, type ConnectorFormValue, parseConfig } from './connector-form';

/**
 * Any connector's settings, from its catalog entry's `fields`, under the account it reads through: for connectors that
 * need nothing special. Settings it doesn't show are kept as they are when editing.
 */
@Component({
  selector: 'app-generic-connector-form',
  standalone: true,
  imports: [AccountLineComponent, ConfigFieldsComponent],
  template: `
    <div class="space-y-4" data-testid="generic-form">
      @if (descriptor().credentialProvider; as provider) {
        <app-account-line [provider]="provider" />
      }
      @if (descriptor().fields.length === 0) {
        <p i18n class="text-sm text-fg-3">{{ descriptor().label }} has no settings to fill in.</p>
      } @else {
        <app-config-fields
          [fields]="descriptor().fields"
          [idPrefix]="idPrefix()"
          [(values)]="values"
          [errors]="errors()"
        />
      }
    </div>
  `,
})
export class GenericConnectorFormComponent implements ConnectorForm {
  readonly descriptor = input.required<ConnectorDescriptor>();
  readonly projectId = input.required<string>();
  readonly source = input<Source | null>(null);

  /** Editing shares the page with the add form, so the edit form's IDs differ. */
  readonly idPrefix = computed(
    () => `${this.source() ? 'edit-' : ''}source-${this.descriptor().type}`
  );
  readonly values = linkedSignal(() =>
    initialValues(this.descriptor().fields, parseConfig(this.source()))
  );
  readonly errors = signal<FieldErrors>({});

  value(): ConnectorFormValue {
    const result = buildConfig(this.descriptor().fields, this.values(), parseConfig(this.source()));
    if (!result.ok) {
      this.errors.set(result.errors);
      return { kind: 'invalid', error: Object.values(result.errors)[0] };
    }
    this.errors.set({});
    return { kind: 'config', config: JSON.stringify(result.config) };
  }
}
