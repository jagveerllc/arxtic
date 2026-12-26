import { Component, computed, input, signal } from '@angular/core';
import type { ConnectorDescriptor } from '@/api/sources';
import type { Source } from '@/api/types';
import { type ConnectorForm, type ConnectorFormValue, parseConfig, text } from './connector-form';

/** An uploaded document (PDF, CSV or text). It never changes: a new version is a new upload. */
@Component({
  selector: 'app-document-form',
  standalone: true,
  template: `
    @if (source(); as source) {
      <div data-testid="document-form">
        <p i18n class="label">Document</p>
        <p class="text-sm text-fg">{{ fileName() || source.name }}</p>
        <p i18n class="hint">
          An uploaded document doesn't change. To read a newer version, upload it as another source.
        </p>
      </div>
    } @else {
      <div data-testid="document-form">
        <label i18n class="label" for="source-field-11">Upload document</label>
        <div
          class="relative rounded-lg border-2 border-dashed p-6 text-center transition-colors focus-within:border-accent-line"
          [class]="
            file() ? 'border-accent-line bg-accent-soft' : 'border-line hover:border-line-strong'
          "
        >
          @if (file(); as file) {
            <div class="flex items-center justify-center gap-3">
              <svg
                class="size-5 text-accent-fg"
                fill="none"
                viewBox="0 0 24 24"
                stroke="currentColor"
                stroke-width="1.5"
                aria-hidden="true"
              >
                <path
                  stroke-linecap="round"
                  stroke-linejoin="round"
                  d="M9 12.75L11.25 15 15 9.75M21 12a9 9 0 11-18 0 9 9 0 0118 0z"
                />
              </svg>
              <div class="text-left">
                <p class="text-sm font-medium text-fg" data-testid="document-name">
                  {{ file.name }}
                </p>
                <p class="text-xs text-fg-3">{{ size(file.size) }}</p>
              </div>
              <button
                type="button"
                (click)="clear()"
                class="btn btn-ghost btn-icon btn-sm ml-2 hover:text-danger-fg"
                i18n-aria-label
                aria-label="Remove the file"
              >
                <svg
                  fill="none"
                  viewBox="0 0 24 24"
                  stroke="currentColor"
                  stroke-width="1.5"
                  aria-hidden="true"
                >
                  <path stroke-linecap="round" stroke-linejoin="round" d="M6 18L18 6M6 6l12 12" />
                </svg>
              </button>
            </div>
          } @else {
            <input
              id="source-field-11"
              type="file"
              accept=".pdf,.csv,.txt"
              (change)="onFileSelected($event)"
              class="absolute inset-0 h-full w-full cursor-pointer opacity-0"
              aria-describedby="source-field-11-help"
              data-testid="document-file"
            />
            <svg
              class="mx-auto mb-2 size-8 text-fg-3"
              fill="none"
              viewBox="0 0 24 24"
              stroke="currentColor"
              stroke-width="1.5"
              aria-hidden="true"
            >
              <path
                stroke-linecap="round"
                stroke-linejoin="round"
                d="M3 16.5v2.25A2.25 2.25 0 005.25 21h13.5A2.25 2.25 0 0021 18.75V16.5m-13.5-9L12 3m0 0l4.5 4.5M12 3v13.5"
              />
            </svg>
            <p i18n class="text-sm text-fg-2">Click to upload or drag & drop</p>
            <p i18n class="mt-1 text-xs text-fg-3" id="source-field-11-help">
              PDF, CSV, or TXT (max 10MB)
            </p>
          }
        </div>
        @if (error(); as error) {
          <p class="field-error" data-testid="document-error">{{ error }}</p>
        }
      </div>
    }
  `,
})
export class DocumentFormComponent implements ConnectorForm {
  readonly descriptor = input.required<ConnectorDescriptor>();
  readonly projectId = input.required<string>();
  readonly source = input<Source | null>(null);

  private readonly _file = signal<File | null>(null);
  readonly file = this._file.asReadonly();
  readonly error = signal<string | null>(null);
  readonly fileName = computed(() => text(parseConfig(this.source()), 'fileName'));

  onFileSelected(event: Event): void {
    const input = event.target as HTMLInputElement;
    this._file.set(input.files?.[0] ?? null);
    this.error.set(null);
  }

  clear(): void {
    this._file.set(null);
  }

  size(bytes: number): string {
    if (bytes < 1024) return `${bytes} B`;
    if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
    return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
  }

  value(): ConnectorFormValue {
    const source = this.source();
    if (source) {
      // Only the name changes; the settings go back as the API gave them.
      return { kind: 'config', config: source.connectionConfig };
    }
    const file = this.file();
    if (!file) {
      const error = $localize`Choose a file to upload.`;
      this.error.set(error);
      return { kind: 'invalid', error };
    }
    return { kind: 'upload', file };
  }
}
