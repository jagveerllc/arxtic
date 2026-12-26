import { Component, computed, inject, input, output, signal } from '@angular/core';
import { Dialog, ToastService } from '@jagveerllc/platform/ui';
import type { DocumentDetail } from '@/api/documents';
import { DocumentsApiService } from '@/core/services/documents-api';
import { ProjectsStore } from './projects.store';

/** Moves a document to another project of the workspace. Its live sections keep the sources they read. */
@Component({
  selector: 'app-move-document-dialog',
  standalone: true,
  imports: [Dialog],
  template: `
    <app-dialog
      i18n-heading
      heading="Move to a project"
      [detail]="text.note"
      [busy]="busy()"
      testId="move-dialog"
      (closed)="dismiss()"
    >
      <form class="contents" (submit)="$event.preventDefault(); move()">
        <div class="dialog-body">
          <div class="field">
            <label i18n class="label" for="move-project">Project</label>
            <select
              #select
              id="move-project"
              class="select"
              (change)="picked.set(select.value)"
              data-testid="move-project"
            >
              @for (project of projects.active(); track project.id) {
                <option [value]="project.id" [selected]="project.id === projectId()">
                  {{ project.name }}
                </option>
              }
            </select>
          </div>
        </div>
        <div class="dialog-footer">
          <button i18n type="button" (click)="dismiss()" class="btn btn-ghost">Cancel</button>
          <button
            type="submit"
            [disabled]="busy() || !elsewhere()"
            class="btn btn-primary"
            data-testid="move-submit"
          >
            {{ busy() ? text.moving : text.move }}
          </button>
        </div>
      </form>
    </app-dialog>
  `,
})
export class MoveDocumentDialogComponent {
  /** Words the template chooses between. */
  readonly text = {
    moving: $localize`Moving…`,
    move: $localize`Move`,
    note: $localize`Links, comments and sharing stay as they are, and its live sections keep reading the same sources.`,
  };
  private readonly api = inject(DocumentsApiService);
  private readonly toast = inject(ToastService);
  readonly projects = inject(ProjectsStore);

  readonly document = input.required<DocumentDetail>();
  readonly closed = output<void>();
  readonly moved = output<DocumentDetail>();

  readonly busy = signal(false);
  readonly picked = signal<string | null>(null);
  readonly projectId = computed(
    () => this.picked() ?? this.projects.activeOrFirst(this.document().projectId)
  );
  readonly elsewhere = computed(() => this.projectId() !== this.document().projectId);

  /** Escape, the backdrop and Cancel; ignored while the request runs. */
  dismiss(): void {
    if (!this.busy()) this.closed.emit();
  }

  move(): void {
    if (this.busy() || !this.elsewhere()) return;
    this.busy.set(true);
    this.api.update(this.document().id, { projectId: this.projectId() }).subscribe({
      next: (document) => {
        this.toast.success(
          $localize`Moved to ${this.projects.nameOf(document.projectId)}:nameOf:.`
        );
        this.moved.emit(document);
      },
      error: () => this.busy.set(false),
    });
  }
}
