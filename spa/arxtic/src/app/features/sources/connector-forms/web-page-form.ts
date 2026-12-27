import { Component, computed, input, linkedSignal, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import type { ConnectorDescriptor } from '@/api/sources';
import type { Source } from '@/api/types';
import {
  type ConnectorForm,
  type ConnectorFormValue,
  isWebUrl,
  omit,
  parseConfig,
  text,
} from './connector-form';
import { SavedKeyComponent } from './saved-key';

/** A web page: its address, and optionally a CSS selector for the part to watch. */
@Component({
  selector: 'app-web-page-form',
  standalone: true,
  imports: [FormsModule, SavedKeyComponent],
  template: `
    <div class="space-y-4" data-testid="webpage-form">
      <div>
        <label i18n class="label" [for]="idp() + 'source-webpage-url'">Page URL</label>
        <input
          [id]="idp() + 'source-webpage-url'"
          type="url"
          [(ngModel)]="url"
          placeholder="https://example.com/pricing"
          class="input"
          [attr.aria-invalid]="error() ? true : null"
          [attr.aria-describedby]="idp() + 'source-webpage-url-help'"
          data-testid="webpage-url"
        />
        <p i18n class="hint" [id]="idp() + 'source-webpage-url-help'">
          A public page: its main text is read, and scripts on it don't run. Or a Google Doc or
          Sheet that anyone with the link can open. For part of a sheet, copy the link to that
          range.
        </p>
        <app-saved-key [address]="url()" />
        @if (error(); as error) {
          <p class="field-error" data-testid="webpage-url-error">{{ error }}</p>
        }
      </div>
      <div>
        <label i18n class="label" [for]="idp() + 'source-webpage-selector'">
          CSS selector <span class="font-normal text-fg-3 normal-case">(optional)</span>
        </label>
        <input
          [id]="idp() + 'source-webpage-selector'"
          type="text"
          [(ngModel)]="selector"
          placeholder="#pricing"
          class="input font-mono"
          maxlength="500"
          [attr.aria-describedby]="idp() + 'source-webpage-selector-hint'"
          data-testid="webpage-selector"
        />
        <p
          i18n
          class="hint"
          [id]="idp() + 'source-webpage-selector-hint'"
          data-testid="webpage-selector-hint"
        >
          Reads only the part of the page it picks, such as <code class="code">#pricing</code> or
          <code class="code">main .changelog</code>. Use one on busy pages: front pages and listings
          change on almost every visit, so without a selector nearly every check finds a change.
        </p>
      </div>
    </div>
  `,
})
export class WebPageFormComponent implements ConnectorForm {
  readonly descriptor = input.required<ConnectorDescriptor>();
  readonly projectId = input.required<string>();
  readonly source = input<Source | null>(null);

  /** Editing shares the page with the add form, so the edit form's IDs differ. */
  readonly idp = computed(() => (this.source() ? 'edit-' : ''));
  private readonly stored = computed(() => parseConfig(this.source()));

  readonly url = linkedSignal(() => text(this.stored(), 'url'));
  readonly selector = linkedSignal(() => text(this.stored(), 'selector'));
  readonly error = signal<string | null>(null);

  value(): ConnectorFormValue {
    const url = this.url().trim();
    if (!isWebUrl(url)) {
      const error = $localize`Enter the page address, starting with https:// or http://.`;
      this.error.set(error);
      return { kind: 'invalid', error };
    }
    this.error.set(null);
    const selector = this.selector().trim();
    const config = {
      ...omit(this.stored(), 'url', 'selector'),
      url,
      ...(selector ? { selector } : {}),
    };
    return { kind: 'config', config: JSON.stringify(config) };
  }
}
