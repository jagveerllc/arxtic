import { Component, inject, input, output, signal } from '@angular/core';
import { DocumentsApiService } from '@/core/services/documents-api';
import { ToastService, Dialog } from '@jagveerllc/platform/ui';
import { importWarnings, type DocumentDetail } from '@/api/documents';
import { type DriveFile, DriveFileComponent } from './drive-file';

/**
 * Import from Google Docs (CONTRACTS C36.5): a Doc someone chooses in Google Drive becomes a new document in the
 * project, imported as a Word file is (images come along; what's left out is listed).
 */
@Component({
  selector: 'app-import-google-doc-dialog',
  standalone: true,
  imports: [Dialog, DriveFileComponent],
  template: `
    <app-dialog
      i18n-heading
      heading="Import from Google Docs"
      [detail]="note"
      [busy]="importing()"
      testId="import-google-dialog"
      (closed)="dismiss()"
    >
      <form class="contents" (submit)="$event.preventDefault(); submit()">
        <div class="dialog-body space-y-4">
          <app-drive-file
            [projectId]="projectId()"
            fieldId="import-google-file"
            i18n-label
            label="Google Doc"
            i18n-hint
            hint="Titled after the Doc. Images come along, and anything Word can't carry is noted."
            [docs]="true"
            [error]="file() ? null : error()"
            [(file)]="file"
          />
        </div>
        <div class="dialog-footer">
          <button
            i18n
            type="button"
            class="btn btn-ghost"
            (click)="dismiss()"
            [disabled]="importing()"
          >
            Cancel
          </button>
          <button
            type="submit"
            class="btn btn-primary"
            [disabled]="importing()"
            data-testid="import-google-submit"
          >
            @if (importing()) {
              <span class="spinner spinner-sm"></span>
              <ng-container i18n>Importing…</ng-container>
            } @else {
              <ng-container i18n>Import</ng-container>
            }
          </button>
        </div>
      </form>
    </app-dialog>
  `,
})
export class ImportGoogleDocDialogComponent {
  readonly note = $localize`A copy of the Doc as it is now, as a new document in this project. The Doc itself isn't changed.`;
  private readonly api = inject(DocumentsApiService);
  private readonly toast = inject(ToastService);

  readonly projectId = input.required<string>();
  readonly created = output<DocumentDetail>();
  readonly closed = output<void>();

  readonly file = signal<DriveFile | null>(null);
  readonly error = signal<string | null>(null);
  readonly importing = signal(false);

  submit(): void {
    if (this.importing()) return;
    const file = this.file();
    this.error.set(file ? null : $localize`Choose a Google Doc.`);
    if (!file) return;
    this.importing.set(true);
    this.api.importGoogleDoc(this.projectId(), file.id).subscribe({
      next: (document) => {
        this.importing.set(false);
        const left = importWarnings(document.warnings);
        if (left) {
          this.toast.warning($localize`Google Doc imported. ${left}:left:`, 8000);
        } else {
          this.toast.success($localize`Google Doc imported.`);
        }
        this.created.emit(document);
      },
      // The error interceptor says why; the form keeps the file.
      error: () => this.importing.set(false),
    });
  }

  dismiss(): void {
    if (!this.importing()) this.closed.emit();
  }
}
