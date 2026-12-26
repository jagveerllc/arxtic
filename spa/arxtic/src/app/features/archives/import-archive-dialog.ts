import { Component, computed, OnInit, inject, input, output, signal } from '@angular/core';
import { HttpEventType } from '@angular/common/http';
import { Dialog } from '@jagveerllc/platform/ui';
import { ArchivesApiService } from '@/core/services/archives-api';
import { ArchiveProgressComponent } from './archive-progress';
import { ZIP_ACCEPT, isZipFile, type ArchiveView } from '@/api/archives';

/**
 * Imports a zip of Markdown or HTML files into a project (CONTRACTS C48.2): a Notion, Obsidian or Outline export, or
 * Arxtic's own. Uploads it, then shows the job's progress and what it created and left out.
 */
@Component({
  selector: 'app-import-archive-dialog',
  standalone: true,
  imports: [Dialog, ArchiveProgressComponent],
  template: `
    <app-dialog
      i18n-heading
      heading="Import a zip"
      [detail]="place()"
      [busy]="uploading()"
      testId="import-archive-dialog"
      (closed)="dismiss()"
    >
      <div class="dialog-body">
        @if (archive(); as archive) {
          <app-archive-progress [archive]="archive" (finished)="onFinished($event)" />
        } @else {
          <p i18n class="mb-4 text-sm text-fg-2">
            A zip of Markdown or HTML files, such as a Notion, Obsidian or Outline export, or one
            exported here. Each file becomes a document; the images they show come along, and links
            between them keep working. Live sections in the export come back set to ask first.
          </p>
          <div class="field">
            <label i18n class="label" for="archive-file">Zip file</label>
            <input
              id="archive-file"
              type="file"
              [accept]="accept"
              (change)="onFile($event)"
              [disabled]="uploading()"
              class="block w-full text-sm text-fg-2 file:mr-3 file:h-8 file:cursor-pointer file:rounded-lg file:border file:border-line file:bg-surface-2 file:px-3 file:text-[13px] file:font-medium file:text-fg hover:file:bg-surface-3"
              data-testid="archive-file"
            />
            @if (file(); as chosen) {
              <p class="mt-2 text-xs text-fg-3" data-testid="archive-chosen">
                {{ chosen.name }} · {{ size(chosen.size) }}
              </p>
            }
            @if (fileError(); as error) {
              <p class="mt-2 text-sm text-danger-fg" role="alert">{{ error }}</p>
            }
          </div>
          @if (uploading()) {
            <div
              class="mt-2 h-2 overflow-hidden rounded-full bg-surface-3"
              role="progressbar"
              i18n-aria-label
              aria-label="Upload progress"
              aria-valuemin="0"
              aria-valuemax="100"
              [attr.aria-valuenow]="uploaded()"
            >
              <div class="h-full rounded-full bg-accent" [style.width.%]="uploaded()"></div>
            </div>
            <p i18n class="mt-2 text-xs text-fg-3" role="status">Uploading… {{ uploaded() }}%</p>
          }
        }
      </div>
      <div class="dialog-footer">
        @if (archive()) {
          <button i18n type="button" (click)="dismiss()" class="btn btn-ghost">Close</button>
        } @else {
          <button
            i18n
            type="button"
            (click)="dismiss()"
            class="btn btn-ghost"
            [disabled]="uploading()"
          >
            Cancel
          </button>
          <button
            type="button"
            (click)="upload()"
            [disabled]="!file() || !!fileError() || uploading()"
            class="btn btn-primary"
            data-testid="archive-upload"
          >
            @if (uploading()) {
              <span class="spinner spinner-sm"></span>
            }
            <ng-container i18n>Import</ng-container>
          </button>
        }
      </div>
    </app-dialog>
  `,
})
export class ImportArchiveDialogComponent implements OnInit {
  private readonly api = inject(ArchivesApiService);

  readonly projectId = input.required<string>();
  readonly projectName = input<string>('this project');
  readonly place = computed(() => $localize`Into ${this.projectName()}:project:`);
  /** A zip already chosen (from the document import's file picker). */
  readonly initialFile = input<File | null>(null);

  readonly close = output<void>();
  /** The import finished and created documents: the list should reload. */
  readonly imported = output<ArchiveView>();

  readonly accept = ZIP_ACCEPT;
  readonly file = signal<File | null>(null);
  readonly fileError = signal<string | null>(null);
  readonly uploading = signal(false);
  readonly uploaded = signal(0);
  readonly archive = signal<ArchiveView | null>(null);

  ngOnInit(): void {
    const initial = this.initialFile();
    if (initial) {
      this.choose(initial);
    }
  }

  /** Escape, the backdrop and Cancel; not while the zip uploads. An import keeps running after it closes. */
  dismiss(): void {
    if (!this.uploading()) {
      this.close.emit();
    }
  }

  onFile(event: Event): void {
    const file = (event.target as HTMLInputElement).files?.[0] ?? null;
    if (file) {
      this.choose(file);
    }
  }

  size(bytes: number): string {
    return bytes >= 1024 * 1024
      ? `${(bytes / (1024 * 1024)).toFixed(1)} MB`
      : `${Math.max(1, Math.round(bytes / 1024))} KB`;
  }

  upload(): void {
    const file = this.file();
    if (!file || this.fileError() || this.uploading()) {
      return;
    }
    this.uploading.set(true);
    this.uploaded.set(0);
    this.api.importZip(this.projectId(), file).subscribe({
      next: (event) => {
        if (event.type === HttpEventType.UploadProgress && event.total) {
          this.uploaded.set(Math.round((event.loaded / event.total) * 100));
        } else if (event.type === HttpEventType.Response && event.body) {
          this.uploading.set(false);
          this.archive.set(event.body);
        }
      },
      // The interceptor says why (not a zip, too large, refused entries).
      error: () => this.uploading.set(false),
    });
  }

  onFinished(archive: ArchiveView): void {
    if (archive.status === 'Succeeded' && (archive.report?.documents ?? 0) > 0) {
      this.imported.emit(archive);
    }
  }

  private choose(file: File): void {
    this.file.set(file);
    // The server's size limit (Archives:MaxImportBytes) answers 413, which the interceptor shows.
    this.fileError.set(isZipFile(file) ? null : $localize`Choose a .zip file.`);
  }
}
