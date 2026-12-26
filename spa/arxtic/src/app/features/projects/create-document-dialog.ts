import { Component, OnInit, computed, inject, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { formatNumber } from '@jagveerllc/platform/i18n';
import { Dialog, ToastService } from '@jagveerllc/platform/ui';
import { DocumentsApiService } from '@/core/services/documents-api';
import { ProjectsStore } from './projects.store';
import {
  DOCX_ACCEPT,
  MAX_MARKDOWN_LENGTH,
  MAX_TITLE_LENGTH,
  importWarnings,
  isWordFile,
  type DocumentDetail,
} from '@/api/documents';
import { ZIP_ACCEPT, isZipFile } from '@/api/archives';

/** A Markdown file larger than this can't be within the character limit (UTF-8 takes at most 4 bytes a character). */
const MAX_FILE_BYTES = MAX_MARKDOWN_LENGTH * 4;

/**
 * Creates a document: blank, from Markdown (a file or pasted text), or from a Word file (converted by the server, titled
 * after the file). With `zip`, a chosen .zip goes to `zipChosen` for the zip import (C48.2). Without a fixed `projectId`
 * it asks which project the document goes in.
 */
@Component({
  selector: 'app-create-document-dialog',
  standalone: true,
  imports: [FormsModule, Dialog],
  template: `
    <app-dialog
      [heading]="markdown() ? words.importOne : words.newOne"
      [detail]="detail()"
      [busy]="submitting()"
      (closed)="dismiss()"
    >
      <form class="contents" (ngSubmit)="submit()">
        <div class="dialog-body">
          @if (!projectId()) {
            <div class="field">
              <label i18n class="label" for="document-project">Project</label>
              <select
                id="document-project"
                name="project"
                class="select"
                [(ngModel)]="selectedProject"
                required
                data-testid="document-project"
              >
                @for (project of projects.active(); track project.id) {
                  <option [value]="project.id">{{ project.name }}</option>
                }
              </select>
            </div>
          }

          @if (markdown()) {
            <div class="field">
              <label class="label" for="document-file">{{
                zip() ? words.anyFile : words.file
              }}</label>
              <input
                id="document-file"
                type="file"
                [accept]="zip() ? accept + ',' + zipAccept : accept"
                (change)="onFile($event)"
                class="block w-full text-sm text-fg-2 file:mr-3 file:h-8 file:cursor-pointer file:rounded-lg file:border file:border-line file:bg-surface-2 file:px-3 file:text-[13px] file:font-medium file:text-fg hover:file:bg-surface-3"
                data-testid="document-file"
              />
            </div>
            @if (wordFile(); as word) {
              <!-- A Word file goes to the server whole; its images become files of the document. -->
              <p i18n class="text-sm text-fg-2" data-testid="document-word-file">
                {{ word.name }} is converted on the server and titled after the file. Images come
                along; anything Word-only is noted when it's done.
              </p>
              @if (fileError(); as error) {
                <p class="field-error" data-testid="document-error">{{ error }}</p>
              }
            } @else {
              <div class="field">
                <label class="label" for="document-markdown">
                  {{ fileName() ? 'Markdown' : words.paste }}
                </label>
                <textarea
                  id="document-markdown"
                  name="markdown"
                  class="textarea min-h-40 font-mono text-[13px]"
                  [ngModel]="text()"
                  (ngModelChange)="onText($event)"
                  i18n-placeholder
                  placeholder="# Release notes&#10;&#10;- Faster sync"
                  [attr.aria-invalid]="tooLong() ? 'true' : null"
                  data-testid="document-markdown"
                ></textarea>
                @if (fileError(); as error) {
                  <p class="field-error" data-testid="document-error">{{ error }}</p>
                } @else if (tooLong()) {
                  <p i18n class="field-error" data-testid="document-error">
                    That's more than {{ maxLength }} characters. Split it into smaller documents.
                  </p>
                }
              </div>
            }
          }

          @if (!wordFile()) {
            <div class="field">
              <label i18n class="label" for="document-title">Title</label>
              <input
                id="document-title"
                name="title"
                type="text"
                class="input"
                [(ngModel)]="title"
                (ngModelChange)="titleEdited = true"
                i18n-placeholder
                placeholder="Untitled"
                [maxlength]="maxTitle"
                data-testid="document-title-input"
              />
            </div>
          }
        </div>

        <div class="dialog-footer">
          <button i18n type="button" (click)="dismiss()" class="btn btn-ghost">Cancel</button>
          <button
            type="submit"
            [disabled]="!canSubmit()"
            class="btn btn-primary"
            data-testid="create-document-submit"
          >
            @if (submitting()) {
              <span class="spinner spinner-sm"></span>
              <ng-container i18n>Creating…</ng-container>
            } @else {
              {{ markdown() ? words.import : words.create }}
            }
          </button>
        </div>
      </form>
    </app-dialog>
  `,
})
export class CreateDocumentDialogComponent implements OnInit {
  /** Words the template chooses between. */
  readonly words = {
    importOne: $localize`Import a document`,
    formats: $localize`Markdown or Word (.docx).`,
    formatsWithZip: $localize`Markdown, Word (.docx), or a zip of many.`,
    keeps: $localize`Headings, lists, tables, code and links come across as they are.`,
    newOne: $localize`New document`,
    anyFile: $localize`Markdown, Word or zip file`,
    file: $localize`Markdown or Word file`,
    paste: $localize`Or paste Markdown`,
    import: $localize`Import`,
    create: $localize`Create document`,
  };
  private readonly api = inject(DocumentsApiService);
  private readonly toast = inject(ToastService);
  readonly projects = inject(ProjectsStore);
  readonly detail = computed(() =>
    this.markdown()
      ? `${this.zip() ? this.words.formatsWithZip : this.words.formats} ${this.words.keeps}`
      : null
  );

  /** The project it goes in; omitted, the dialog asks. */
  readonly projectId = input<string | null>(null);
  /** Import Markdown instead of starting blank. */
  readonly markdown = input(false);
  /** Offer a .zip too (a Notion, Obsidian or Outline export, or Arxtic's own), handed to `zipChosen`. */
  readonly zip = input(false);
  readonly close = output<void>();
  readonly created = output<DocumentDetail>();
  readonly zipChosen = output<File>();

  readonly maxLength = formatNumber(MAX_MARKDOWN_LENGTH);
  readonly maxTitle = MAX_TITLE_LENGTH;
  readonly submitting = signal(false);
  readonly text = signal('');
  readonly fileName = signal<string | null>(null);
  readonly fileError = signal<string | null>(null);
  readonly tooLong = computed(() => this.text().length > MAX_MARKDOWN_LENGTH);
  /** A chosen Word file, imported as it is (`POST documents/import`). */
  readonly wordFile = signal<File | null>(null);
  readonly accept = `.md,.markdown,.txt,text/markdown,text/plain,${DOCX_ACCEPT}`;
  readonly zipAccept = ZIP_ACCEPT;

  selectedProject = '';
  title = '';
  /** The user typed a title, so a file or pasted text no longer suggests one. */
  titleEdited = false;

  /** A project, and for an import a Word file or some Markdown within the limit. */
  canSubmit(): boolean {
    return (
      !this.submitting() &&
      !!(this.projectId() ?? this.selectedProject) &&
      (!this.markdown() ||
        !!this.wordFile() ||
        (this.text().trim().length > 0 && !this.tooLong() && !this.fileError()))
    );
  }

  ngOnInit(): void {
    this.selectedProject = this.projectId() ?? this.projects.active()[0]?.id ?? '';
  }

  /** Escape, the backdrop, Cancel and the close button; ignored while the request runs. */
  dismiss(): void {
    if (!this.submitting()) {
      this.close.emit();
    }
  }

  async onFile(event: Event): Promise<void> {
    const file = (event.target as HTMLInputElement).files?.[0];
    this.fileError.set(null);
    this.wordFile.set(null);
    if (!file) {
      return;
    }
    if (this.zip() && isZipFile(file)) {
      this.zipChosen.emit(file);
      return;
    }
    if (isWordFile(file)) {
      this.fileName.set(file.name);
      this.wordFile.set(file);
      return;
    }
    if (file.size > MAX_FILE_BYTES) {
      this.fileName.set(file.name);
      this.fileError.set($localize`That file is too large to import.`);
      return;
    }
    let content: string;
    try {
      content = await file.text();
    } catch {
      this.fileError.set($localize`That file couldn't be read.`);
      return;
    }
    this.fileName.set(file.name);
    this.text.set(content);
    this.suggestTitle(file.name.replace(/\.(md|markdown|txt)$/i, ''));
  }

  onText(value: string): void {
    this.text.set(value);
    this.fileError.set(null);
    this.suggestTitle(null);
  }

  submit(): void {
    const projectId = this.projectId() ?? this.selectedProject;
    if (!this.canSubmit() || !projectId) {
      return;
    }
    const word = this.wordFile();
    if (word) {
      this.importWord(projectId, word);
      return;
    }
    const title = this.title.trim().slice(0, MAX_TITLE_LENGTH) || $localize`Untitled`;
    this.submitting.set(true);
    this.api
      .create({
        projectId,
        title,
        ...(this.markdown() ? { content: { markdown: this.text() } } : {}),
      })
      .subscribe({
        next: (document) => {
          this.submitting.set(false);
          if (this.markdown()) {
            this.toast.success($localize`Markdown imported.`);
          }
          this.created.emit(document);
        },
        error: () => this.submitting.set(false),
      });
  }

  /** The server converts the file and stores its images; what it left out is shown once it's done. */
  private importWord(projectId: string, file: File): void {
    this.submitting.set(true);
    this.api.importFile(projectId, file).subscribe({
      next: (document) => {
        this.submitting.set(false);
        const left = importWarnings(document.warnings);
        if (left) {
          this.toast.warning($localize`Word document imported. ${left}:left:`, 8000);
        } else {
          this.toast.success($localize`Word document imported.`);
        }
        this.created.emit(document);
      },
      error: () => this.submitting.set(false),
    });
  }

  /** The Markdown's first heading, else the file's name, unless the user has typed a title. */
  private suggestTitle(fallback: string | null): void {
    if (this.titleEdited) {
      return;
    }
    const heading = /^#{1,3}[ \t]+(.+?)[ \t#]*$/m.exec(this.text())?.[1]?.trim();
    const suggestion = heading || fallback;
    if (suggestion) {
      this.title = suggestion.slice(0, MAX_TITLE_LENGTH);
    }
  }
}
