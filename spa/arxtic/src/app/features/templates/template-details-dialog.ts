import { HttpErrorResponse } from '@angular/common/http';
import { errorMessage } from '@jagveerllc/platform/http';
import { Component, OnInit, computed, inject, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Dialog } from '@jagveerllc/platform/ui';
import { SectionsApiService } from '@/core/services/sections-api';
import {
  MAX_TEMPLATE_DESCRIPTION_LENGTH,
  MAX_TEMPLATE_NAME_LENGTH,
  type TemplateSummary,
} from '@/api/sections';
import type { DocumentSummary } from '@/api/documents';

/**
 * A workspace template's name and description (CONTRACTS C14.1): saving a document as a template (`document`), or
 * renaming one (`template`). What went wrong shows in the dialog, never as a toast.
 */
@Component({
  selector: 'app-template-details-dialog',
  standalone: true,
  imports: [FormsModule, Dialog],
  template: `
    <app-dialog
      [heading]="saving() ? text.saveAs : text.rename"
      [detail]="saving() ? text.note : null"
      [busy]="submitting()"
      testId="template-details-dialog"
      (closed)="dismiss()"
    >
      <form class="contents" (ngSubmit)="submit()">
        <div class="dialog-body">
          <div class="field">
            <label i18n class="label" for="template-name">Name</label>
            <input
              id="template-name"
              name="name"
              type="text"
              class="input"
              [(ngModel)]="name"
              [maxlength]="maxName"
              required
              data-testid="template-name-input"
            />
          </div>
          <div class="field">
            <label i18n class="label" for="template-description"
              >Description <span class="font-normal text-fg-3">(optional)</span></label
            >
            <textarea
              id="template-description"
              name="description"
              class="textarea"
              rows="3"
              [(ngModel)]="description"
              [maxlength]="maxDescription"
              i18n-placeholder
              placeholder="What it's for, and what to give it"
              data-testid="template-description-input"
            ></textarea>
          </div>
          @if (error(); as message) {
            <p class="field-error" role="alert" data-testid="template-details-error">
              {{ message }}
            </p>
          }
        </div>

        <div class="dialog-footer">
          <button i18n type="button" (click)="dismiss()" class="btn btn-ghost">Cancel</button>
          <button
            type="submit"
            [disabled]="!canSubmit()"
            class="btn btn-primary"
            data-testid="template-details-submit"
          >
            @if (submitting()) {
              <span class="spinner spinner-sm"></span>
              <ng-container i18n>Saving…</ng-container>
            } @else {
              {{ saving() ? text.saveNew : text.save }}
            }
          </button>
        </div>
      </form>
    </app-dialog>
  `,
})
export class TemplateDetailsDialogComponent implements OnInit {
  /** Words the template chooses between. */
  readonly text = {
    saveAs: $localize`Save as template`,
    note: $localize`The template keeps the document's accepted text and its live sections with their settings. The sources they read become inputs, filled in with their settings but never their tokens. Everyone in the workspace can start a document from it.`,
    rename: $localize`Rename template`,
    saveNew: $localize`Save template`,
    save: $localize`Save`,
  };
  private readonly api = inject(SectionsApiService);

  /** The document to save as a template. */
  readonly document = input<DocumentSummary | null>(null);
  /** The workspace template to rename. */
  readonly template = input<TemplateSummary | null>(null);
  readonly close = output<void>();
  readonly saved = output<TemplateSummary>();

  readonly maxName = MAX_TEMPLATE_NAME_LENGTH;
  readonly maxDescription = MAX_TEMPLATE_DESCRIPTION_LENGTH;
  readonly saving = computed(() => this.document() !== null);
  readonly submitting = signal(false);
  readonly error = signal<string | null>(null);

  name = '';
  description = '';

  ngOnInit(): void {
    const template = this.template();
    this.name = (template?.name ?? this.document()?.title ?? '').slice(0, MAX_TEMPLATE_NAME_LENGTH);
    this.description = template?.description ?? '';
  }

  canSubmit(): boolean {
    return !this.submitting() && this.name.trim().length > 0;
  }

  /** Escape, the backdrop, Cancel and the close button; ignored while the request runs. */
  dismiss(): void {
    if (!this.submitting()) this.close.emit();
  }

  submit(): void {
    if (!this.canSubmit()) return;
    const request = {
      name: this.name.replace(/\s+/g, ' ').trim(),
      description: this.description.trim(),
    };
    const document = this.document();
    const template = this.template();
    const call = document
      ? this.api.saveAsTemplate(document.id, request)
      : template?.id
        ? this.api.updateTemplate(template.id, request)
        : null;
    if (!call) return;
    this.submitting.set(true);
    this.error.set(null);
    call.subscribe({
      next: (saved) => {
        this.submitting.set(false);
        this.saved.emit(saved);
      },
      error: (error: unknown) => {
        this.submitting.set(false);
        this.error.set(
          templateErrorMessage(
            error,
            document
              ? $localize`The template couldn't be saved.`
              : $localize`The template couldn't be renamed.`
          )
        );
      },
    });
  }
}

/** What a refused save or rename says. */
export function templateErrorMessage(error: unknown, fallback: string): string {
  const status = error instanceof HttpErrorResponse ? error.status : null;
  if (status === 429)
    return $localize`You've saved several templates in a row. Wait a minute and try again.`;
  if (status === 403)
    return $localize`Only its maker, an Owner or an Admin can change this template.`;
  return errorMessage(error, { other: fallback, server: fallback });
}
