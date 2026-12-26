import { Component, computed, input, linkedSignal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import type { ConnectorDescriptor } from '@/api/sources';
import type { Source } from '@/api/types';
import type { ConnectorForm, ConnectorFormValue } from './connector-form';

/** Notes: text someone writes or pastes. Saving a change to it counts as a change of the source. */
@Component({
  selector: 'app-notes-form',
  standalone: true,
  imports: [FormsModule],
  template: `
    <div data-testid="notes-form">
      <label i18n class="label" [for]="idp() + 'source-field-2'">Content</label>
      <textarea
        [id]="idp() + 'source-field-2'"
        [(ngModel)]="content"
        i18n-placeholder
        placeholder="Paste or write the content"
        class="textarea min-h-32 font-mono"
      ></textarea>
    </div>
  `,
})
export class NotesFormComponent implements ConnectorForm {
  readonly descriptor = input.required<ConnectorDescriptor>();
  readonly projectId = input.required<string>();
  readonly source = input<Source | null>(null);

  readonly idp = computed(() => (this.source() ? 'edit-' : ''));
  /** Notes are stored as the text itself, not JSON. */
  readonly content = linkedSignal(() => this.source()?.connectionConfig ?? '');

  value(): ConnectorFormValue {
    return { kind: 'config', config: this.content().trim() || undefined };
  }
}
