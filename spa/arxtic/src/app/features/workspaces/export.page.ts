import { Component, inject, signal, viewChild } from '@angular/core';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { ArchiveHistoryComponent } from '@/features/archives/archive-history';
import { ExportArchiveDialogComponent } from '@/features/archives/export-archive-dialog';

/**
 * `/w/:slug/settings/export`: for Owners and Admins, the whole workspace as a zip, and their earlier exports of it.
 */
@Component({
  selector: 'app-export-page',
  imports: [ArchiveHistoryComponent, ExportArchiveDialogComponent],
  template: `
    <div class="page">
      <div class="page-header">
        <div>
          <h1 class="page-title" i18n>Export</h1>
          <p class="page-subtitle">{{ workspaces.current()?.name }}</p>
        </div>
      </div>

      @if (workspaces.current(); as current) {
        <section class="card" data-testid="export-workspace">
          <h2 class="section-title" i18n>Export workspace</h2>
          <p class="mt-1 text-sm text-fg-2" i18n>
            A zip with a folder for each project: every document as Markdown, its images and files,
            and the live sections' settings. Sources are listed without their secrets.
          </p>
          <button
            type="button"
            class="btn btn-secondary mt-4"
            (click)="exporting.set(true)"
            data-testid="export-workspace-button"
            i18n
          >
            Export
            {{
              current.name // i18n(ph="workspace")
            }}
          </button>
          <h3 class="mt-6 mb-2 text-sm font-medium text-fg" i18n>Your recent workspace exports</h3>
          <app-archive-history scope="Workspace" />
        </section>
        @if (exporting()) {
          <app-export-archive-dialog [name]="current.name" (close)="closeExport()" />
        }
      }
    </div>
  `,
})
export class ExportPageComponent {
  protected readonly workspaces = inject(WorkspaceService);
  protected readonly exporting = signal(false);
  private readonly history = viewChild(ArchiveHistoryComponent);

  protected closeExport(): void {
    this.exporting.set(false);
    this.history()?.reload();
  }
}
