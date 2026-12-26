import { Component, OnInit, computed, inject, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Dialog, ToastService } from '@jagveerllc/platform/ui';
import { DocumentsApiService } from '@/core/services/documents-api';
import { ProjectsStore } from './projects.store';
import {
  MAX_TITLE_LENGTH,
  copyTitle,
  type DocumentDetail,
  type DocumentSummary,
} from '@/api/documents';

/**
 * Duplicates a document (CONTRACTS C12): its title ("Copy of …" to start with) and the project the copy goes in. The
 * copy holds the accepted text and the live sections, which ask before they change anything; comments, versions and
 * sharing stay with the original.
 */
@Component({
  selector: 'app-duplicate-document-dialog',
  standalone: true,
  imports: [FormsModule, Dialog],
  template: `
    <app-dialog
      i18n-heading
      heading="Duplicate document"
      [detail]="note"
      [busy]="submitting()"
      testId="duplicate-dialog"
      (closed)="dismiss()"
    >
      <form class="contents" (ngSubmit)="submit()">
        <div class="dialog-body">
          <div class="field">
            <label i18n class="label" for="duplicate-title">Title</label>
            <input
              id="duplicate-title"
              name="title"
              type="text"
              class="input"
              [(ngModel)]="title"
              [maxlength]="maxTitle"
              required
              data-testid="duplicate-title"
            />
          </div>
          <div class="field">
            <label i18n class="label" for="duplicate-project">Project</label>
            <select
              id="duplicate-project"
              name="project"
              class="select"
              [ngModel]="projectId()"
              (ngModelChange)="picked.set($event)"
              data-testid="duplicate-project"
            >
              @for (project of projects.active(); track project.id) {
                <option [value]="project.id">{{ project.name }}</option>
              }
            </select>
          </div>
        </div>

        <div class="dialog-footer">
          <button i18n type="button" (click)="dismiss()" class="btn btn-ghost">Cancel</button>
          <button
            type="submit"
            [disabled]="!canSubmit()"
            class="btn btn-primary"
            data-testid="duplicate-submit"
          >
            @if (submitting()) {
              <span class="spinner spinner-sm"></span>
              <ng-container i18n>Duplicating…</ng-container>
            } @else {
              <ng-container i18n>Duplicate</ng-container>
            }
          </button>
        </div>
      </form>
    </app-dialog>
  `,
})
export class DuplicateDocumentDialogComponent implements OnInit {
  readonly note = $localize`The copy has the document's accepted text, without pending suggestions. Its live sections come along with their settings and sources, and ask first before they change anything. Comments, versions and sharing stay with the original.`;
  private readonly api = inject(DocumentsApiService);
  private readonly toast = inject(ToastService);
  readonly projects = inject(ProjectsStore);

  readonly document = input.required<DocumentSummary>();
  readonly close = output<void>();
  readonly created = output<DocumentDetail>();

  readonly maxTitle = MAX_TITLE_LENGTH;
  readonly submitting = signal(false);

  title = '';
  readonly picked = signal<string | null>(null);
  readonly projectId = computed(
    () => this.picked() ?? this.projects.activeOrFirst(this.document().projectId)
  );

  ngOnInit(): void {
    this.projects.ensureLoaded();
    this.title = copyTitle(this.document().title);
  }

  canSubmit(): boolean {
    return !this.submitting() && this.title.trim().length > 0 && !!this.projectId();
  }

  /** Escape, the backdrop, Cancel and the close button; ignored while the request runs. */
  dismiss(): void {
    if (!this.submitting()) {
      this.close.emit();
    }
  }

  submit(): void {
    if (!this.canSubmit()) {
      return;
    }
    this.submitting.set(true);
    this.api
      .duplicate(this.document().id, {
        title: this.title.trim().slice(0, MAX_TITLE_LENGTH),
        projectId: this.projectId(),
      })
      .subscribe({
        next: (copy) => {
          this.submitting.set(false);
          this.toast.success(
            copy.liveSectionCount > 0
              ? $localize`Duplicated. Its live sections ask before they change anything.`
              : $localize`Duplicated.`
          );
          this.created.emit(copy);
        },
        error: () => this.submitting.set(false),
      });
  }
}
