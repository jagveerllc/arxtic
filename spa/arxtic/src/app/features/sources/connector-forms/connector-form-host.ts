import { Component, computed, input, viewChild } from '@angular/core';
import { NgComponentOutlet } from '@angular/common';
import type { ConnectorDescriptor } from '@/api/sources';
import type { Source } from '@/api/types';
import { connectorForm } from './index';
import type { ConnectorForm, ConnectorFormInputs, ConnectorFormValue } from './connector-form';

/** Shows the registered form for a connector (else the generic one), and asks it for its value. */
@Component({
  selector: 'app-connector-form-host',
  standalone: true,
  imports: [NgComponentOutlet],
  host: { class: 'block' },
  template: `<ng-container *ngComponentOutlet="form(); inputs: inputs()" />`,
})
export class ConnectorFormHostComponent {
  readonly descriptor = input.required<ConnectorDescriptor>();
  readonly projectId = input.required<string>();
  readonly source = input<Source | null>(null);

  private readonly outlet = viewChild.required(NgComponentOutlet);

  readonly form = computed(() => connectorForm(this.descriptor().type));
  readonly inputs = computed<ConnectorFormInputs>(() => ({
    descriptor: this.descriptor(),
    projectId: this.projectId(),
    source: this.source(),
  }));

  private get instance(): ConnectorForm | null {
    return this.outlet().componentInstance as ConnectorForm | null;
  }

  value(): ConnectorFormValue {
    return (
      this.instance?.value() ?? { kind: 'invalid', error: $localize`The form is still loading.` }
    );
  }

  /** Whether the form could ask for the keys again; if not, the caller says so itself. */
  requireSecrets(keys: readonly string[]): boolean {
    const form = this.instance;
    if (!form?.requireSecrets) return false;
    form.requireSecrets(keys);
    return true;
  }
}
