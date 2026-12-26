import { Component, DestroyRef, computed, inject, input, output, signal } from '@angular/core';
import { Router } from '@angular/router';
import type { Editor } from '@tiptap/core';
import {
  ConfirmDialogComponent,
  LinkSharing,
  MenuKeysDirective,
  ToastService,
  saveBlob,
} from '@jagveerllc/platform/ui';
import { DOCX_ACCEPT, importWarnings, isWordFile, type DocumentDetail } from '@/api/documents';
import type { TemplateSummary } from '@/api/sections';
import { DocumentsApiService } from '@/core/services/documents-api';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { DuplicateDocumentDialogComponent } from '@/features/projects/duplicate-document-dialog';
import { MoveDocumentDialogComponent } from '@/features/projects/move-document-dialog';
import { ProjectsStore } from '@/features/projects/projects.store';
import { StarredDocumentsStore } from '@/features/projects/starred.store';
import { WeeklyReportDialogComponent } from '@/features/reports/weekly-report-dialog';
import { TemplateDetailsDialogComponent } from '@/features/templates/template-details-dialog';
import { TemplatesStore } from '@/features/templates/templates.store';
import {
  MAX_IMPORT_BYTES,
  exportMarkdown,
  fileName,
  importMarkdown,
  importTooLarge,
} from '../document-io';
import { EDITOR_DOCUMENT_API } from '../editor-document-api';
import { EditorIconComponent } from '../icons';
import { counted } from '@/shared/utils/words';

/**
 * The editor's More menu: the star (on phones, where the bar has no room for it), the document's link, a copy, a
 * template, its weekly report, another project, files in and out, print and the trash, with the dialogs these open. What a guest
 * (`/shared`) or a Viewer can't do isn't in it.
 */
@Component({
  selector: 'app-document-menu',
  standalone: true,
  imports: [
    ConfirmDialogComponent,
    DuplicateDocumentDialogComponent,
    EditorIconComponent,
    MenuKeysDirective,
    MoveDocumentDialogComponent,
    TemplateDetailsDialogComponent,
    WeeklyReportDialogComponent,
  ],
  host: { class: 'relative' },
  template: `
    <button
      #opener
      type="button"
      class="btn btn-ghost btn-icon btn-sm"
      i18n-aria-label
      aria-label="More"
      aria-haspopup="menu"
      [attr.aria-expanded]="open()"
      (click)="open.set(!open())"
      data-testid="more-menu"
    >
      <app-editor-icon name="more" />
    </button>
    @if (open()) {
      <div
        class="menu right-0 top-full mt-1 w-60"
        role="menu"
        i18n-aria-label
        aria-label="Document"
        [appMenuKeys]="opener"
        (closeMenu)="open.set(false)"
        (click)="open.set(false)"
      >
        @if (listed()) {
          <button
            type="button"
            role="menuitem"
            class="menu-item sm:hidden"
            (click)="toggleStar()"
            data-testid="star-document-menu"
          >
            <app-editor-icon name="star" />
            {{ isStarred() ? text.unstar : text.star }}
          </button>
          <button
            type="button"
            role="menuitem"
            class="menu-item"
            (click)="copyLink()"
            data-testid="copy-document-link"
          >
            <app-editor-icon name="link" />
            <ng-container i18n>Copy link</ng-container>
          </button>
        }
        @if (canManage()) {
          <button
            type="button"
            role="menuitem"
            class="menu-item"
            (click)="dialog.set('duplicate')"
            data-testid="duplicate-document"
          >
            <app-editor-icon name="copy" />
            <ng-container i18n>Duplicate…</ng-container>
          </button>
          <button
            type="button"
            role="menuitem"
            class="menu-item"
            (click)="dialog.set('template')"
            data-testid="save-as-template"
          >
            <app-editor-icon name="template" />
            <ng-container i18n>Save as template…</ng-container>
          </button>
          <button
            type="button"
            role="menuitem"
            class="menu-item"
            (click)="dialog.set('report')"
            data-testid="weekly-report"
          >
            <app-editor-icon name="history" />
            <ng-container i18n>Weekly report…</ng-container>
          </button>
          @if (projects.active().length > 1) {
            <button
              type="button"
              role="menuitem"
              class="menu-item"
              (click)="dialog.set('move')"
              data-testid="move-document"
            >
              <app-editor-icon name="folder" />
              <ng-container i18n>Move to a project…</ng-container>
            </button>
          }
        }
        @if (editing()) {
          <button
            type="button"
            role="menuitem"
            class="menu-item"
            (click)="markdownInput.click()"
            data-testid="import-markdown"
          >
            <app-editor-icon name="upload" />
            <ng-container i18n>Import Markdown…</ng-container>
          </button>
          <button
            type="button"
            role="menuitem"
            class="menu-item"
            (click)="wordInput.click()"
            data-testid="import-docx"
          >
            <app-editor-icon name="upload" />
            <ng-container i18n>Import Word as a new document…</ng-container>
          </button>
        }
        @if (listed() || editing()) {
          <div class="menu-separator" role="separator"></div>
        }
        <button
          type="button"
          role="menuitem"
          class="menu-item"
          (click)="downloadMarkdown()"
          data-testid="export-markdown"
        >
          <app-editor-icon name="download" />
          <ng-container i18n>Download Markdown</ng-container>
        </button>
        <button
          type="button"
          role="menuitem"
          class="menu-item"
          (click)="download('html')"
          data-testid="export-html"
        >
          <app-editor-icon name="download" />
          <ng-container i18n>Download HTML</ng-container>
        </button>
        <button
          type="button"
          role="menuitem"
          class="menu-item"
          (click)="download('docx')"
          data-testid="export-docx"
        >
          <app-editor-icon name="download" />
          <ng-container i18n>Download Word (.docx)</ng-container>
        </button>
        <div class="menu-separator" role="separator"></div>
        <button
          type="button"
          role="menuitem"
          class="menu-item"
          (click)="print()"
          data-testid="print"
        >
          <app-editor-icon name="print" />
          <ng-container i18n>Print or save as PDF</ng-container>
        </button>
        @if (canManage()) {
          <div class="menu-separator" role="separator"></div>
          <button
            type="button"
            role="menuitem"
            class="menu-item"
            (click)="dialog.set('trash')"
            data-testid="trash-document"
          >
            <app-editor-icon name="trash" />
            <ng-container i18n>Move to trash…</ng-container>
          </button>
        }
      </div>
    }

    @switch (dialog()) {
      @case ('duplicate') {
        <app-duplicate-document-dialog
          [document]="document()"
          (close)="dialog.set(null)"
          (created)="openCopy($event)"
        />
      }
      @case ('template') {
        <app-template-details-dialog
          [document]="document()"
          (close)="dialog.set(null)"
          (saved)="onSavedTemplate($event)"
        />
      }
      @case ('report') {
        <app-weekly-report-dialog [documentId]="document().id" (closed)="dialog.set(null)" />
      }
      @case ('move') {
        <app-move-document-dialog
          [document]="document()"
          (closed)="dialog.set(null)"
          (moved)="onMoved($event)"
        />
      }
      @case ('trash') {
        <app-confirm-dialog
          i18n-title
          title="Move to the trash?"
          i18n-message
          message="{{
            document().title || text.untitled
          }} moves to the trash. You can restore it from there."
          i18n-confirmLabel
          confirmLabel="Move to trash"
          [busy]="busy()"
          (confirmed)="moveToTrash()"
          (cancelled)="dialog.set(null)"
        />
      }
    }
    <input
      #markdownInput
      type="file"
      class="hidden"
      accept=".md,.markdown,.txt,text/markdown,text/plain"
      (change)="importMarkdown($event)"
      data-testid="import-input"
    />
    <input
      #wordInput
      type="file"
      class="hidden"
      [accept]="docxAccept"
      (change)="importWord($event)"
      data-testid="import-docx-input"
    />
  `,
})
export class DocumentMenuComponent {
  /** Words the template chooses between. */
  readonly text = {
    untitled: $localize`Untitled`,
    unstar: $localize`Remove the star`,
    star: $localize`:a verb:Star`,
  };
  private readonly documentApi = inject(EDITOR_DOCUMENT_API);
  /** The workspace's own routes, never called on a guest's page. */
  private readonly api = inject(DocumentsApiService);
  private readonly workspaces = inject(WorkspaceService);
  private readonly starred = inject(StarredDocumentsStore);
  private readonly templates = inject(TemplatesStore);
  private readonly sharing = inject(LinkSharing);
  private readonly toast = inject(ToastService);
  private readonly router = inject(Router);
  /** Gone with the document: what finishes later opens nothing. */
  private readonly life = inject(DestroyRef);
  readonly projects = inject(ProjectsStore);

  readonly document = input.required<DocumentDetail>();
  readonly editor = input.required<Editor>();
  /** The person can change the document now. */
  readonly editing = input.required<boolean>();
  readonly changed = output<DocumentDetail>();

  readonly docxAccept = DOCX_ACCEPT;
  readonly open = signal(false);
  readonly dialog = signal<'duplicate' | 'template' | 'report' | 'move' | 'trash' | null>(null);
  readonly busy = signal(false);

  /** In the workspace's lists: not a guest's page, nor in the trash. */
  readonly listed = computed(
    () => this.documentApi.scope !== 'shared' && !this.document().deletedAt
  );
  /** Who can edit a document of the workspace copies, moves and deletes it too (CONTRACTS C12). */
  readonly canManage = computed(() => this.listed() && this.document().access === 'Edit');
  readonly isStarred = computed(() => this.starred.isStarred(this.document().id));
  private readonly slug = computed(() => this.workspaces.current()?.slug ?? '');

  toggleStar(): void {
    if (this.isStarred()) this.starred.unstar(this.document().id);
    else this.starred.star(this.document());
  }

  async copyLink(): Promise<void> {
    const { id, title } = this.document();
    const shared = await this.sharing.share({ title, url: `/w/${this.slug()}/d/${id}` });
    if (shared === 'copied')
      this.toast.success($localize`Link copied. It opens for people with access.`);
  }

  /** The copy opens in place of the original. */
  openCopy(copy: DocumentDetail): void {
    this.dialog.set(null);
    void this.router.navigate(['/w', this.slug(), 'd', copy.id]);
  }

  /** Says where the template is, and what it couldn't keep. */
  onSavedTemplate(template: TemplateSummary): void {
    this.dialog.set(null);
    this.templates.upsert(template);
    const left = template.leftOut ?? 0;
    this.toast.success(
      left > 0
        ? $localize`Saved as a template, without what is read from other documents (${counted.sections(left)}:sections:). Find it in Templates.`
        : $localize`Saved as a template. Find it in Templates.`
    );
  }

  onMoved(document: DocumentDetail): void {
    this.dialog.set(null);
    this.changed.emit(document);
  }

  moveToTrash(): void {
    const { id, projectId } = this.document();
    this.busy.set(true);
    this.api.moveToTrash(id).subscribe({
      next: () => {
        this.starred.forget(id);
        this.toast.success($localize`Moved to the trash.`);
        if (!this.life.destroyed)
          void this.router.navigate(['/w', this.slug(), 'projects', projectId]);
      },
      error: () => this.busy.set(false),
    });
  }

  async importMarkdown(event: Event): Promise<void> {
    const file = chosen(event);
    const editor = this.editor();
    // Before the first sync the local copy is empty: it would take the empty-document path and merge on top later.
    if (!file || !this.editing()) return;
    if (file.size > MAX_IMPORT_BYTES) {
      this.toast.warning($localize`That file is too large to import (1 MB at most).`);
      return;
    }
    let blocks;
    try {
      blocks = importMarkdown(await file.text());
    } catch {
      this.toast.error($localize`That file couldn't be read as Markdown.`);
      return;
    }
    if (blocks.length === 0) {
      this.toast.warning($localize`That file is empty.`);
      return;
    }
    if (importTooLarge(file.size, blocks)) {
      this.toast.warning(
        $localize`That file has too many blocks to import at once. Split it into smaller files.`
      );
      return;
    }
    if (editor !== this.editor() || editor.isDestroyed || !this.editing()) return;
    const { doc } = editor.state;
    const empty =
      doc.childCount === 1 && doc.textContent === '' && doc.firstChild?.type.name === 'paragraph';
    if (empty) editor.chain().focus().setContent({ type: 'doc', content: blocks }).run();
    else editor.chain().focus().insertContent(blocks).run();
    this.toast.success($localize`Imported ${file.name}:name:`);
  }

  /** A Word file becomes a new document in this document's project (its images included), which then opens (C24). */
  importWord(event: Event): void {
    const file = chosen(event);
    if (!file || !this.editing()) return;
    if (!isWordFile(file)) {
      this.toast.warning($localize`Choose a Word file (.docx).`);
      return;
    }
    this.toast.info($localize`Importing ${file.name}:name:…`);
    const slug = this.slug();
    this.api.importFile(this.document().projectId, file).subscribe({
      next: (created) => {
        if (this.life.destroyed) return;
        const left = importWarnings(created.warnings);
        if (left)
          this.toast.warning(
            $localize`Imported ${file.name}:name: as a new document. ${left}:left:`,
            8000
          );
        else this.toast.success($localize`Imported ${file.name}:name: as a new document.`);
        void this.router.navigate(['/w', slug, 'd', created.id]);
      },
      // The error interceptor shows why.
      error: () => undefined,
    });
  }

  downloadMarkdown(): void {
    const markdown = exportMarkdown(this.editor().state.doc);
    saveBlob(
      new Blob([markdown], { type: 'text/markdown;charset=utf-8' }),
      fileName(this.document().title, 'md')
    );
  }

  /** The server writes these (C24). */
  download(format: 'html' | 'docx'): void {
    const { id, title } = this.document();
    this.documentApi.exportFile(id, format).subscribe({
      next: (blob) => saveBlob(blob, fileName(title, format)),
      error: () => undefined,
    });
  }

  /** The browser's print, with the print stylesheet (C24.4). Readers print what they see. */
  print(): void {
    // After the menu has closed, so it isn't printed.
    setTimeout(() => window.print());
  }
}

/** The chosen file; the field is emptied, so the same file can be chosen again. */
function chosen(event: Event): File | undefined {
  const field = event.target as HTMLInputElement;
  const file = field.files?.[0];
  field.value = '';
  return file;
}
