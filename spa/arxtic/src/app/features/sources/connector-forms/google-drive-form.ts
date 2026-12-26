import { Component, computed, input, linkedSignal, signal, viewChild } from '@angular/core';
import { FormsModule } from '@angular/forms';
import type { ConnectorDescriptor } from '@/api/sources';
import type { Source } from '@/api/types';
import { type DriveFile, DriveFileComponent, GOOGLE_SHEET } from '../google/drive-file';
import {
  type ConnectorForm,
  type ConnectorFormValue,
  omit,
  parseConfig,
  text,
} from './connector-form';

/** An A1 range without a sheet name (A1:F200, B3, A:F, 2:500), as the server reads it. */
const A1_RANGE = /^([A-Za-z]{1,3})?([1-9][0-9]{0,7})?(?::([A-Za-z]{1,3})?([1-9][0-9]{0,7})?)?$/;

/**
 * A Google Drive source (CONTRACTS C36.2): one file someone chose in Google Drive (a Doc, Sheet, Slides deck, text file
 * or PDF). A Sheet can name its tab and range.
 */
@Component({
  selector: 'app-google-drive-form',
  standalone: true,
  imports: [FormsModule, DriveFileComponent],
  template: `
    <div class="space-y-4" data-testid="drive-form">
      <app-drive-file
        [projectId]="projectId()"
        [fieldId]="idp() + 'source-drive-file'"
        [(file)]="file"
        [error]="file() ? null : fileError()"
      />
      @if (sheetFields()) {
        <div class="grid gap-4 sm:grid-cols-2" data-testid="drive-sheet-fields">
          <div>
            <label i18n class="label" [for]="idp() + 'source-drive-sheet'">
              Sheet <span class="font-normal text-fg-3 normal-case">(optional)</span>
            </label>
            <input
              [id]="idp() + 'source-drive-sheet'"
              type="text"
              class="input"
              maxlength="100"
              i18n-placeholder
              placeholder="Prices"
              autocomplete="off"
              [(ngModel)]="sheet"
              [attr.aria-describedby]="idp() + 'source-drive-sheet-help'"
            />
            <p i18n class="hint" [id]="idp() + 'source-drive-sheet-help'">
              The tab to read. Empty reads the first.
            </p>
          </div>
          <div>
            <label i18n class="label" [for]="idp() + 'source-drive-range'">
              Range <span class="font-normal text-fg-3 normal-case">(optional)</span>
            </label>
            <input
              [id]="idp() + 'source-drive-range'"
              type="text"
              class="input font-mono"
              maxlength="40"
              placeholder="A1:F200"
              autocomplete="off"
              [ngModel]="range()"
              (ngModelChange)="range.set($event); rangeError.set(null)"
              [attr.aria-invalid]="rangeError() ? true : null"
              [attr.aria-describedby]="idp() + 'source-drive-range-help'"
            />
            <p class="hint" [id]="idp() + 'source-drive-range-help'">{{ rangeHelp() }}</p>
            @if (rangeError(); as error) {
              <p class="field-error" data-testid="drive-range-error">{{ error }}</p>
            }
          </div>
        </div>
      }
    </div>
  `,
})
export class GoogleDriveFormComponent implements ConnectorForm {
  readonly descriptor = input.required<ConnectorDescriptor>();
  readonly projectId = input.required<string>();
  readonly source = input<Source | null>(null);

  private readonly picker = viewChild.required(DriveFileComponent);

  readonly idp = computed(() => (this.source() ? 'edit-' : ''));
  private readonly stored = computed(() => parseConfig(this.source()));

  readonly file = linkedSignal<DriveFile | null>(() => {
    const id = text(this.stored(), 'file');
    return id ? { id, name: text(this.stored(), 'name') } : null;
  });
  readonly sheet = linkedSignal(() => text(this.stored(), 'sheet'));
  readonly range = linkedSignal(() => text(this.stored(), 'range'));

  readonly fileError = signal<string | null>(null);
  readonly rangeError = signal<string | null>(null);

  readonly sheetFields = computed(
    () =>
      this.picker().mimeType() === GOOGLE_SHEET || !!this.sheet().trim() || !!this.range().trim()
  );
  readonly rangeHelp = computed(() => {
    const rows = this.descriptor().fields.find((f) => f.key === 'range')?.help;
    return (
      rows ?? $localize`An A1 range such as A1:F200, A:F or 2:500. Empty reads the whole sheet.`
    );
  });

  value(): ConnectorFormValue {
    const file = this.file();
    const sheet = this.sheetFields() ? this.sheet().trim() : '';
    const range = this.sheetFields() ? this.range().trim() : '';
    this.fileError.set(file ? null : $localize`Choose a file in Google Drive.`);
    this.rangeError.set(
      range && !A1_RANGE.test(range)
        ? $localize`Enter an A1 range, such as A1:F200, A:F or 2:500.`
        : null
    );
    // The host focuses the first field marked invalid.
    const error = this.fileError() ?? this.rangeError();
    if (error || !file) return { kind: 'invalid', error: error ?? '' };
    return {
      kind: 'config',
      config: JSON.stringify({
        ...omit(this.stored(), 'file', 'name', 'sheet', 'range'),
        file: file.id,
        name: file.name,
        ...(sheet ? { sheet } : {}),
        ...(range ? { range } : {}),
      }),
    };
  }
}
