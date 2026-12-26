import { Component, OnInit, inject, input, output, signal } from '@angular/core';
import { Dialog } from '@jagveerllc/platform/ui';
import { ArchivesApiService } from '@/core/services/archives-api';
import { ArchiveProgressComponent } from './archive-progress';
import type { ArchiveView } from '@/api/archives';

/**
 * Exports a project (`projectId`) or the whole workspace (none) as a zip (CONTRACTS C48.1): one Markdown file per
 * document in a folder per project, its images and other files, and a manifest. Starts when it opens, shows the job's
 * progress, then the download.
 */
@Component({
  selector: 'app-export-archive-dialog',
  standalone: true,
  imports: [Dialog, ArchiveProgressComponent],
  template: `
    <app-dialog
      [heading]="projectId() ? text.project : text.workspace"
      [detail]="name()"
      testId="export-archive-dialog"
      (closed)="close.emit()"
    >
      <div class="dialog-body">
        <p class="mb-4 text-sm text-fg-2">
          <ng-container i18n
            >A zip with a Markdown file for each document, their images and files, and the live
            sections' settings. Sources are listed without their secrets.</ng-container
          >
          @if (!projectId()) {
            &ngsp;<ng-container i18n>Each project has a folder.</ng-container>
          }
        </p>
        @if (archive(); as archive) {
          <app-archive-progress [archive]="archive" />
        } @else if (failed()) {
          <p i18n class="notice notice-danger" role="alert">
            The export couldn't start. Try again in a moment.
          </p>
        } @else {
          <div class="flex items-center gap-2 text-sm text-fg-2" role="status">
            <span class="spinner spinner-sm"></span>
            <ng-container i18n>Starting…</ng-container>
          </div>
        }
      </div>
      <div class="dialog-footer">
        <button i18n type="button" (click)="close.emit()" class="btn btn-ghost">Close</button>
      </div>
    </app-dialog>
  `,
})
export class ExportArchiveDialogComponent implements OnInit {
  /** Words the template chooses between. */
  readonly text = {
    project: $localize`Export project`,
    workspace: $localize`Export workspace`,
  };
  private readonly api = inject(ArchivesApiService);

  /** The project to export, or null for the whole workspace (Owners and Admins). */
  readonly projectId = input<string | null>(null);
  /** The project's or workspace's name, for the subtitle. */
  readonly name = input<string>('');

  readonly close = output<void>();

  readonly archive = signal<ArchiveView | null>(null);
  readonly failed = signal(false);

  ngOnInit(): void {
    const projectId = this.projectId();
    (projectId ? this.api.exportProject(projectId) : this.api.exportWorkspace()).subscribe({
      next: (archive) => this.archive.set(archive),
      // The interceptor says why (two already running, rate limited, no access).
      error: () => this.failed.set(true),
    });
  }
}
