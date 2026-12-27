import {
  Component,
  ElementRef,
  afterNextRender,
  computed,
  inject,
  Injector,
  input,
  linkedSignal,
  signal,
} from '@angular/core';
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
import { listOf } from '@/shared/utils/words';

/**
 * An HTTP endpoint read as JSON or text, with optional headers. Header values are secrets: the API never shows them
 * again. Editing keeps the saved ones unless a header is typed again (an empty value removes it).
 */
@Component({
  selector: 'app-api-form',
  standalone: true,
  imports: [FormsModule, SavedKeyComponent],
  template: `
    <div class="space-y-4" data-testid="api-form">
      <div>
        <label i18n class="label" [for]="idp() + 'source-field-7'">Endpoint URL</label>
        <input
          [id]="idp() + 'source-field-7'"
          type="url"
          [(ngModel)]="url"
          placeholder="https://api.example.com/data"
          class="input"
          [attr.aria-invalid]="urlError() ? true : null"
          data-testid="api-url"
        />
        <app-saved-key [address]="url()" />
        @if (urlError(); as error) {
          <p class="field-error" data-testid="api-url-error">{{ error }}</p>
        }
      </div>
      <div>
        <label i18n class="label" [for]="idp() + 'source-field-8'">Method</label>
        <select [id]="idp() + 'source-field-8'" [(ngModel)]="method" class="select">
          <option value="GET">GET</option>
          <option value="HEAD">HEAD</option>
        </select>
      </div>
      <div>
        <label i18n class="label" [for]="idp() + 'source-field-9'">
          Headers <span class="font-normal text-fg-3 normal-case">(optional JSON)</span>
        </label>
        <textarea
          [id]="idp() + 'source-field-9'"
          [(ngModel)]="headers"
          placeholder='{"Authorization": "Bearer ..."}'
          class="textarea h-24 w-full resize-none font-mono text-sm"
          [attr.aria-invalid]="headersError() ? true : null"
          [attr.aria-describedby]="source()?.hasToken ? idp() + 'source-field-9-help' : null"
          data-testid="api-headers"
        ></textarea>
        @if (source()?.hasToken) {
          <p i18n class="hint" [id]="idp() + 'source-field-9-help'" data-testid="api-headers-saved">
            Saved headers are kept, with their values hidden. Type a header to replace it, or give
            it an empty value ("") to remove it.
          </p>
        }
        @if (needed().length) {
          <p i18n class="field-error" data-testid="api-headers-needed">
            The address now points elsewhere, so enter {{ needed().join(', ') }} again, or remove
            the saved headers.
          </p>
          <label class="mt-2 flex items-center gap-2 text-sm text-fg-2">
            <input
              type="checkbox"
              class="checkbox"
              [(ngModel)]="removeSaved"
              data-testid="api-headers-remove"
            />
            <ng-container i18n>Remove the saved headers</ng-container>
          </label>
        }
        @if (headersError(); as error) {
          <p class="field-error" data-testid="api-headers-error">{{ error }}</p>
        }
      </div>
    </div>
  `,
})
export class ApiFormComponent implements ConnectorForm {
  readonly descriptor = input.required<ConnectorDescriptor>();
  readonly projectId = input.required<string>();
  readonly source = input<Source | null>(null);

  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly injector = inject(Injector);

  readonly idp = computed(() => (this.source() ? 'edit-' : ''));
  private readonly stored = computed(() => parseConfig(this.source()));
  readonly url = linkedSignal(() => text(this.stored(), 'url'));
  readonly method = linkedSignal(() => text(this.stored(), 'method').toUpperCase() || 'GET');
  /** Typed headers only: the saved ones are never shown. */
  readonly headers = signal('');
  readonly urlError = signal<string | null>(null);
  readonly headersError = signal<string | null>(null);
  /** The saved headers a `secret-required` answer asked for again. */
  readonly needed = signal<readonly string[]>([]);
  readonly removeSaved = signal(false);

  value(): ConnectorFormValue {
    const url = this.url().trim();
    this.urlError.set(
      isWebUrl(url)
        ? null
        : $localize`Enter the endpoint address, starting with https:// or http://.`
    );
    const headers = this.parseHeaders();
    if (this.urlError() || headers === null) {
      return { kind: 'invalid', error: this.urlError() ?? this.headersError()! };
    }
    if (this.needed().length && !this.removeSaved()) {
      const missing = this.needed().filter(
        (name) => !Object.keys(headers).some((h) => h.toLowerCase() === name.toLowerCase())
      );
      if (missing.length) {
        const error = $localize`Enter ${listOf(missing)}:headers: again, or remove the saved headers.`;
        this.headersError.set(error);
        return { kind: 'invalid', error };
      }
    }
    if (this.removeSaved()) {
      for (const name of this.needed()) {
        if (!Object.keys(headers).some((h) => h.toLowerCase() === name.toLowerCase()))
          headers[name] = '';
      }
    }
    // With saved headers, always send the object: the server then names each header it can't keep (secret-required).
    const sendHeaders = Object.keys(headers).length > 0 || this.source()?.hasToken === true;
    const config = {
      ...omit(this.stored(), 'url', 'method', 'headers'),
      url,
      method: this.method(),
      ...(sendHeaders ? { headers } : {}),
    };
    return { kind: 'config', config: JSON.stringify(config) };
  }

  requireSecrets(keys: readonly string[]): void {
    this.needed.set(keys.filter((key) => key.toLowerCase() !== 'headers'));
    this.removeSaved.set(false);
    afterNextRender(
      () =>
        this.host.nativeElement.querySelector<HTMLElement>('[data-testid="api-headers"]')?.focus(),
      {
        injector: this.injector,
      }
    );
  }

  /** The typed headers as an object of strings; null (with the message set) when they aren't. */
  private parseHeaders(): Record<string, string> | null {
    const raw = this.headers().trim();
    this.headersError.set(null);
    if (!raw) {
      return {};
    }
    try {
      const value = JSON.parse(raw) as unknown;
      if (
        value &&
        typeof value === 'object' &&
        !Array.isArray(value) &&
        Object.values(value).every((v) => typeof v === 'string')
      ) {
        return value as Record<string, string>;
      }
    } catch {
      // Falls through to the message.
    }
    this.headersError.set(
      $localize`Headers must be a JSON object of names and text values, such as {"Accept": "application/json"}.`
    );
    return null;
  }
}
