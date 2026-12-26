import {
  Component,
  OnInit,
  computed,
  inject,
  input,
  output,
  signal,
  viewChild,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ApiService } from '@/core/services/api.service';
import { ChannelCard, type ChannelEvent } from '@jagveerllc/platform/channels';
import { ToastService, ConfirmDialogComponent } from '@jagveerllc/platform/ui';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { workspaceApiUrl } from '@/core/services/api-url';
import { ArchiveHistoryComponent } from '@/features/archives/archive-history';
import { ExportArchiveDialogComponent } from '@/features/archives/export-archive-dialog';
import { ImportArchiveDialogComponent } from '@/features/archives/import-archive-dialog';
import type { Project } from '@/api/types';
import { ProjectReviewCardComponent } from '@/features/reviews/project-review-card';

@Component({
  selector: 'app-settings-tab',
  standalone: true,
  imports: [
    FormsModule,
    ConfirmDialogComponent,
    ChannelCard,
    ArchiveHistoryComponent,
    ExportArchiveDialogComponent,
    ImportArchiveDialogComponent,
    ProjectReviewCardComponent,
  ],
  template: `
    @if (!workspaces.canEdit()) {
      <p i18n class="notice notice-info mb-6" data-testid="viewer-note">
        You're a Viewer in this workspace, so project settings are read-only.
      </p>
    }
    <div class="page-narrow">
      <fieldset [disabled]="!workspaces.canEdit()" class="contents">
        <section class="card">
          <h2 i18n class="section-title">General</h2>
          <p i18n class="mt-1 mb-5 text-sm text-fg-2">The project's name and description.</p>
          <form (ngSubmit)="saveSettings()">
            <div class="field">
              <label i18n class="label" for="project-settings-name">Name</label>
              <input
                id="project-settings-name"
                name="name"
                type="text"
                [(ngModel)]="editName"
                i18n-placeholder
                placeholder="Project name"
                class="input"
                maxlength="200"
              />
            </div>
            <div class="field">
              <label i18n class="label" for="project-settings-description">Description</label>
              <textarea
                id="project-settings-description"
                name="description"
                [(ngModel)]="editDescription"
                i18n-placeholder
                placeholder="What this project documents"
                class="textarea"
                maxlength="2000"
              ></textarea>
            </div>
            <div class="mt-5 flex justify-end">
              <button type="submit" [disabled]="saving()" class="btn btn-primary">
                @if (saving()) {
                  <span class="spinner spinner-sm"></span>
                  <ng-container i18n>Saving…</ng-container>
                } @else {
                  <ng-container i18n>Save changes</ng-container>
                }
              </button>
            </div>
          </form>
        </section>

        @if (workspaces.canEdit()) {
          @for (path of [channelPath()]; track path) {
            <app-channel-card
              class="mt-6"
              heading="Post to a channel"
              i18n-heading
              [path]="path"
              [events]="channelEvents"
              i18n
              >Tell a chat or your own service when this project's live sections need
              attention.</app-channel-card
            >
          }
        }
      </fieldset>

      <!-- Outside the fieldsets: Viewers can export too (C48.1). -->
      <section class="card mt-6" data-testid="export-import">
        <h2 i18n class="section-title">Export and import</h2>
        <p i18n class="mt-1 text-sm text-fg-2">
          Download every document as Markdown in a zip, with its images and files and the live
          sections' settings, or bring in a zip of Markdown or HTML files: one made here, or from
          Notion, Obsidian or Outline.
        </p>
        <div class="mt-4 flex flex-wrap gap-2">
          <button
            i18n
            type="button"
            class="btn btn-secondary"
            (click)="showExport.set(true)"
            data-testid="settings-export"
          >
            Export project
          </button>
          @if (workspaces.canEdit() && !project().archivedAt) {
            <button
              i18n
              type="button"
              class="btn btn-secondary"
              (click)="showZipImport.set(true)"
              data-testid="settings-import"
            >
              Import a zip
            </button>
          }
        </div>
        <h3 i18n class="mt-6 mb-2 text-sm font-medium text-fg">Your recent exports and imports</h3>
        <app-archive-history [projectId]="project().id" />
      </section>

      <fieldset [disabled]="!workspaces.canEdit()" class="contents">
        <app-project-review-card class="mt-6 block" [projectId]="project().id" />

        <section class="card mt-6 flex flex-wrap items-center justify-between gap-4">
          <div>
            @if (project().archivedAt) {
              <h2 i18n class="section-title">Unarchive this project</h2>
              <p i18n class="mt-1 text-sm text-fg-2">
                It shows in the sidebar again and its scheduled updates resume.
              </p>
            } @else {
              <h2 i18n class="section-title">Archive this project</h2>
              <p i18n class="mt-1 text-sm text-fg-2">
                It leaves the sidebar and its scheduled updates stop. The Projects page still lists
                it.
              </p>
            }
          </div>
          <button
            type="button"
            (click)="showArchiveConfirm.set(true)"
            [disabled]="archiving()"
            class="btn"
            [class]="project().archivedAt ? 'btn-secondary' : 'btn-danger-subtle'"
          >
            @if (archiving()) {
              <span class="spinner spinner-sm"></span>
              <ng-container i18n>Working…</ng-container>
            } @else if (project().archivedAt) {
              <ng-container i18n>Unarchive</ng-container>
            } @else {
              <ng-container i18n>Archive project</ng-container>
            }
          </button>
        </section>
      </fieldset>
    </div>

    @if (showExport()) {
      <app-export-archive-dialog
        [projectId]="project().id"
        [name]="project().name"
        (close)="closeArchiveDialog()"
      />
    }

    @if (showZipImport()) {
      <app-import-archive-dialog
        [projectId]="project().id"
        [projectName]="project().name"
        (close)="closeArchiveDialog()"
      />
    }

    @if (showArchiveConfirm()) {
      <app-confirm-dialog
        [title]="project().archivedAt ? text.askUnarchive : text.askArchive"
        [message]="project().archivedAt ? text.unarchiving : text.archiving"
        [confirmLabel]="project().archivedAt ? text.unarchive : text.archive"
        [destructive]="!project().archivedAt"
        (confirmed)="confirmArchive()"
        (cancelled)="showArchiveConfirm.set(false)"
      />
    }
  `,
})
export class SettingsTabComponent implements OnInit {
  /** Words the template chooses between. */
  readonly text = {
    askUnarchive: $localize`Unarchive this project?`,
    askArchive: $localize`Archive this project?`,
    unarchiving: $localize`It shows in the sidebar again and its scheduled updates resume.`,
    archiving: $localize`It leaves the sidebar and its scheduled updates stop. The Projects page still lists it, and you can unarchive it at any time.`,
    unarchive: $localize`Unarchive`,
    archive: $localize`Archive`,
  };
  readonly workspaces = inject(WorkspaceService);
  private readonly api = inject(ApiService);
  private readonly toast = inject(ToastService);

  /** What the project's channel can post (C47). */
  protected readonly channelEvents: readonly ChannelEvent[] = [
    {
      id: 'changes-waiting',
      label: $localize`Changes waiting for review`,
      hint: $localize`A section suggested an update, or an agent did.`,
    },
    {
      id: 'updated',
      label: $localize`Updated directly`,
      hint: $localize`A section that applies its changes itself updated.`,
    },
    {
      id: 'stale',
      label: $localize`Inputs changed`,
      hint: $localize`What a Watch section reads changed.`,
    },
    {
      id: 'failing',
      label: $localize`Update failed`,
      hint: $localize`A section's update failed, even after retries.`,
    },
    {
      id: 'report',
      label: $localize`Weekly report`,
      hint: $localize`A document's weekly report is ready, with what changed.`,
    },
  ];
  protected readonly channelPath = computed(
    () =>
      `${workspaceApiUrl(this.workspaces.current()?.slug)}/projects/${this.project().id}/channel`
  );

  readonly project = input.required<Project>();
  readonly projectUpdated = output<Project>();

  readonly saving = signal(false);
  readonly archiving = signal(false);
  readonly showArchiveConfirm = signal(false);
  readonly showExport = signal(false);
  readonly showZipImport = signal(false);
  private readonly history = viewChild(ArchiveHistoryComponent);

  editName = '';
  editDescription = '';

  ngOnInit(): void {
    const p = this.project();
    this.editName = p.name;
    this.editDescription = p.description ?? '';
  }

  saveSettings(): void {
    if (this.saving() || !this.editName.trim()) return;
    this.saving.set(true);
    this.api
      .updateProject(this.project().id, {
        name: this.editName.trim(),
        description: this.editDescription.trim() || undefined,
      })
      .subscribe({
        next: (updated) => {
          this.saving.set(false);
          this.projectUpdated.emit(updated);
          this.toast.success($localize`Project updated.`);
        },
        error: () => {
          this.saving.set(false);
        },
      });
  }

  /** The new export or import shows in the list as it is now. */
  closeArchiveDialog(): void {
    this.showExport.set(false);
    this.showZipImport.set(false);
    this.history()?.reload();
  }

  confirmArchive(): void {
    this.showArchiveConfirm.set(false);
    this.toggleArchive();
  }

  private toggleArchive(): void {
    this.archiving.set(true);
    const p = this.project();
    const action = p.archivedAt ? this.api.unarchiveProject(p.id) : this.api.archiveProject(p.id);

    action.subscribe({
      next: (updated) => {
        this.archiving.set(false);
        this.projectUpdated.emit(updated);
        this.toast.success(
          p.archivedAt ? $localize`Project unarchived.` : $localize`Project archived.`
        );
      },
      error: () => {
        this.archiving.set(false);
      },
    });
  }
}
