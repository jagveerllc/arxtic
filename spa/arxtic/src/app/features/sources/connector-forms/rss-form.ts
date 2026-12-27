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

/** An RSS or Atom feed's address. */
@Component({
  selector: 'app-rss-form',
  standalone: true,
  imports: [FormsModule, SavedKeyComponent],
  template: `
    <div data-testid="rss-form">
      <label i18n class="label" [for]="idp() + 'source-field-10'">Feed URL</label>
      <input
        [id]="idp() + 'source-field-10'"
        type="url"
        [(ngModel)]="feedUrl"
        placeholder="https://example.com/feed.xml"
        class="input"
        [attr.aria-invalid]="error() ? true : null"
        data-testid="rss-url"
      />
      <p i18n class="hint">
        Each new entry counts as a new item. The address of a public Zendesk help center, or of one
        of its sections, works too: its articles are the entries.
      </p>
      <app-saved-key [address]="feedUrl()" />
      @if (error(); as error) {
        <p class="field-error" data-testid="rss-url-error">{{ error }}</p>
      }
    </div>
  `,
})
export class RssFormComponent implements ConnectorForm {
  readonly descriptor = input.required<ConnectorDescriptor>();
  readonly projectId = input.required<string>();
  readonly source = input<Source | null>(null);

  readonly idp = computed(() => (this.source() ? 'edit-' : ''));
  private readonly stored = computed(() => parseConfig(this.source()));
  readonly feedUrl = linkedSignal(() => text(this.stored(), 'feedUrl'));
  readonly error = signal<string | null>(null);

  value(): ConnectorFormValue {
    const feedUrl = this.feedUrl().trim();
    if (!isWebUrl(feedUrl)) {
      const error = $localize`Enter the feed's address, starting with https:// or http://.`;
      this.error.set(error);
      return { kind: 'invalid', error };
    }
    this.error.set(null);
    return {
      kind: 'config',
      config: JSON.stringify({ ...omit(this.stored(), 'feedUrl'), feedUrl }),
    };
  }
}
