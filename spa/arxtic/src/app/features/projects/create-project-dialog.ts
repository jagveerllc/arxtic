import { Component, computed, inject, signal, output } from '@angular/core';
import { Dialog, ToastService } from '@jagveerllc/platform/ui';
import { FormsModule } from '@angular/forms';
import { ApiService } from '@/core/services/api.service';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import type { Project } from '@/api/types';

@Component({
  selector: 'app-create-project-dialog',
  standalone: true,
  imports: [FormsModule, Dialog],
  template: `
    <app-dialog
      i18n-heading
      heading="Create project"
      [detail]="place()"
      [busy]="submitting()"
      (closed)="dismiss()"
    >
      <form class="contents" (ngSubmit)="submit()">
        <div class="dialog-body">
          <div class="field">
            <label i18n class="label" for="project-name">Name</label>
            <input
              id="project-name"
              name="name"
              type="text"
              [(ngModel)]="name"
              i18n-placeholder
              placeholder="Payments platform"
              class="input"
              maxlength="200"
              required
            />
          </div>
          <div class="field">
            <label i18n class="label" for="project-description"
              >Description <span class="font-normal text-fg-3">(optional)</span></label
            >
            <textarea
              id="project-description"
              name="description"
              [(ngModel)]="description"
              i18n-placeholder
              placeholder="What this project documents"
              class="textarea"
              maxlength="2000"
            ></textarea>
          </div>
        </div>

        <div class="dialog-footer">
          <button i18n type="button" (click)="dismiss()" class="btn btn-ghost">Cancel</button>
          <button type="submit" [disabled]="submitting() || !name.trim()" class="btn btn-primary">
            @if (submitting()) {
              <span class="spinner spinner-sm"></span>
              <ng-container i18n>Creating…</ng-container>
            } @else {
              <ng-container i18n>Create project</ng-container>
            }
          </button>
        </div>
      </form>
    </app-dialog>
  `,
})
/** Creates a project in the current workspace. */
export class CreateProjectDialogComponent {
  private readonly api = inject(ApiService);
  private readonly toast = inject(ToastService);
  private readonly workspaces = inject(WorkspaceService);
  readonly place = computed(() => $localize`In ${this.workspaces.current()?.name}:workspace:`);

  readonly close = output<void>();
  readonly created = output<Project>();

  readonly submitting = signal(false);

  name = '';
  description = '';

  /** Escape, the backdrop, Cancel and the close button; ignored while the request runs. */
  dismiss(): void {
    if (!this.submitting()) {
      this.close.emit();
    }
  }

  submit(): void {
    if (this.submitting()) return;
    if (!this.name.trim()) return;

    this.submitting.set(true);
    this.api
      .createProject({
        name: this.name.trim(),
        description: this.description.trim() || undefined,
      })
      .subscribe({
        next: (project) => {
          this.submitting.set(false);
          this.toast.success($localize`Project created.`);
          this.created.emit(project);
        },
        error: () => {
          this.submitting.set(false);
        },
      });
  }
}
