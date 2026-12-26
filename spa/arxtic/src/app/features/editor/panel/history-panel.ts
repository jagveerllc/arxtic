import {
  Component,
  computed,
  effect,
  inject,
  input,
  model,
  signal,
  untracked,
} from '@angular/core';
import { forkJoin, of } from 'rxjs';
import type { Editor, JSONContent } from '@tiptap/core';
import { diffDocs, type DocDiff } from '@arxtic/doc-core';
import { ToastService, ConfirmDialogComponent } from '@jagveerllc/platform/ui';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import type { Version } from '@/api/documents';
import { EditorApiService, type VersionContent } from '../editor-api';
import { EditorIconComponent } from '../icons';
import { VersionDiffComponent } from './version-diff';

export const MAX_VERSION_NAME_LENGTH = 200;

const REASONS: Record<string, string> = {
  Auto: $localize`Autosaved`,
  Named: $localize`Named`,
  BeforeAi: $localize`Before an AI change`,
  AfterAi: $localize`AI change`,
  Restore: $localize`Restored`,
  Import: $localize`Imported`,
  Created: $localize`Created`,
  Report: $localize`Weekly report`,
};

export function reasonLabel(reason: string): string {
  return REASONS[reason] ?? reason;
}

const EMPTY_DOC: JSONContent = { type: 'doc', content: [] };

type Compare = 'previous' | 'current';

function blank(content: JSONContent): boolean {
  const blocks = content.content ?? [];
  return (
    !blocks.length ||
    (blocks.length === 1 && blocks[0]?.type === 'paragraph' && !blocks[0].content?.length)
  );
}

// ProseMirror repairs an empty document with an anonymous paragraph. It is
// editor scaffolding, not an addition or removal in the version history.
function historyDiff(before: JSONContent, after: JSONContent): DocDiff {
  const fromBlank = blank(before);
  const toBlank = blank(after);
  const diff = diffDocs(fromBlank ? EMPTY_DOC : before, toBlank ? EMPTY_DOC : after);
  if (!fromBlank && !toBlank) return diff;
  return {
    ...diff,
    removed: fromBlank ? 0 : diff.removed,
    added: toBlank ? 0 : diff.added,
    blocks: diff.blocks.filter(
      (block) =>
        !(fromBlank && block.status === 'removed') && !(toBlank && block.status === 'added')
    ),
  };
}

/**
 * The History tab: the document's versions, newest first, with what each one changed (`diffDocs` against the version
 * before it, a weekly report's against the report before it, or against the document now), restore and "Name current version" for editors. Restore writes the old
 * content as a new change, so history stays linear and everyone sees it live.
 */
@Component({
  selector: 'app-history-panel',
  standalone: true,
  imports: [RelativeTimePipe, VersionDiffComponent, ConfirmDialogComponent, EditorIconComponent],
  template: `
    @if (selected(); as version) {
      <div class="flex items-center gap-2 border-b border-line px-4 py-3">
        <button
          type="button"
          class="btn btn-ghost btn-icon btn-sm -ml-2"
          i18n-aria-label
          aria-label="Back to versions"
          (click)="back()"
        >
          <app-editor-icon name="back" />
        </button>
        <div class="min-w-0 flex-1">
          <h3 class="truncate text-sm font-semibold text-fg" data-testid="version-title">
            {{ title(version) }}
          </h3>
          <p class="text-xs text-fg-3">
            {{ reason(version.reason) }} · {{ version.createdAt | relativeTime }}
          </p>
        </div>
        @if (editable()) {
          <button
            type="button"
            class="btn btn-secondary btn-sm"
            (click)="confirmRestore.set(version)"
            data-testid="restore-version"
          >
            <app-editor-icon name="restore" />
            <ng-container i18n>Restore</ng-container>
          </button>
        }
      </div>
      <div class="px-4 py-3">
        <div
          class="segmented editor-history-compare mb-3"
          role="radiogroup"
          i18n-aria-label
          aria-label="Compare"
        >
          <button
            type="button"
            role="radio"
            class="segment"
            [class.segment-active]="compare() === 'previous'"
            [attr.aria-checked]="compare() === 'previous'"
            (click)="compare.set('previous')"
          >
            {{ sinceReport() ? text.sinceReport : text.thisVersion }}
          </button>
          <button
            i18n
            type="button"
            role="radio"
            class="segment"
            [class.segment-active]="compare() === 'current'"
            [attr.aria-checked]="compare() === 'current'"
            (click)="compare.set('current')"
            data-testid="compare-current"
          >
            Compare with now
          </button>
        </div>
        @if (detailLoading()) {
          <div class="flex justify-center py-8">
            <span role="status"
              ><span class="spinner" aria-hidden="true"></span
              ><span class="sr-only" i18n>Loading</span></span
            >
          </div>
        } @else if (blankStart()) {
          <p i18n class="text-sm text-fg-3" data-testid="version-blank">
            This document started blank.
          </p>
        } @else if (diff(); as d) {
          <app-version-diff [diff]="d" />
        } @else {
          <p i18n class="text-sm text-fg-3">This version can't be shown.</p>
        }
      </div>
    } @else {
      @if (editable()) {
        <div class="border-b border-line px-4 py-3">
          @if (naming()) {
            <form class="flex gap-2" (submit)="$event.preventDefault(); saveName()">
              <label i18n class="sr-only" for="version-name">Version name</label>
              <input
                id="version-name"
                class="input h-8"
                i18n-placeholder
                placeholder="Name, for example “Sent to legal”"
                [attr.maxlength]="maxName"
                autofocus
                [value]="name()"
                (input)="name.set($any($event.target).value)"
                (keydown.escape)="naming.set(false)"
                data-testid="version-name"
              />
              <button
                i18n
                type="submit"
                class="btn btn-primary btn-sm"
                [disabled]="!name().trim() || busy()"
              >
                Save
              </button>
              <button i18n type="button" class="btn btn-ghost btn-sm" (click)="naming.set(false)">
                Cancel
              </button>
            </form>
          } @else {
            <button
              type="button"
              class="btn btn-secondary btn-sm w-full"
              (click)="startNaming()"
              data-testid="name-version"
            >
              <app-editor-icon name="tag" />
              <ng-container i18n>Name current version</ng-container>
            </button>
          }
        </div>
      }
      @if (loading()) {
        <div class="flex justify-center py-10">
          <span role="status"
            ><span class="spinner" aria-hidden="true"></span
            ><span class="sr-only" i18n>Loading</span></span
          >
        </div>
      } @else if (failed()) {
        <div class="px-4 py-6 text-sm text-fg-3">
          <ng-container i18n>The history couldn't be loaded.</ng-container>&ngsp;
          <button i18n type="button" class="link" (click)="load()">Try again</button>
        </div>
      } @else if (versions().length === 0) {
        <p i18n class="px-4 py-6 text-sm text-fg-3">
          No versions yet. One is saved a few minutes after editing stops.
        </p>
      } @else {
        <ul class="py-1" data-testid="version-list">
          @for (version of versions(); track version.id) {
            <li>
              <button
                type="button"
                class="editor-version-row"
                (click)="open(version)"
                [attr.data-testid]="'version-' + version.number"
              >
                <span class="flex items-baseline gap-2">
                  <span class="truncate font-medium text-fg">{{ title(version) }}</span>
                  <span class="ml-auto shrink-0 text-xs text-fg-3">{{
                    version.createdAt | relativeTime
                  }}</span>
                </span>
                <span class="flex flex-wrap items-center gap-1.5 text-xs text-fg-3">
                  <span
                    class="badge"
                    [class.badge-accent]="version.reason === 'Named' || version.reason === 'Report'"
                    [class.badge-info]="version.reason === 'AfterAi'"
                  >
                    {{ reason(version.reason) }}
                  </span>
                  @if (editorNames(version); as names) {
                    <span class="truncate">{{ names }}</span>
                  }
                </span>
                @if (version.summary) {
                  <span class="line-clamp-2 text-xs text-fg-2">{{ version.summary }}</span>
                }
              </button>
            </li>
          }
        </ul>
      }
    }
    @if (confirmRestore(); as version) {
      <app-confirm-dialog
        i18n-title
        title="Restore this version?"
        i18n-message
        message="The document goes back to {{
          title(version)
        }}. Everyone editing sees the change, and the current state stays in the history."
        i18n-confirmLabel
        confirmLabel="Restore"
        [destructive]="false"
        [busy]="busy()"
        (confirmed)="restore(version)"
        (cancelled)="confirmRestore.set(null)"
      />
    }
  `,
})
export class HistoryPanelComponent {
  /** Words the template chooses between. */
  readonly text = {
    sinceReport: $localize`Since the last report`,
    thisVersion: $localize`This version`,
  };
  private readonly api = inject(EditorApiService);
  private readonly toast = inject(ToastService);

  readonly documentId = input.required<string>();
  readonly editor = input.required<Editor>();
  readonly editable = input(false);
  /** The version a link opens: its id, or `report` for the latest weekly report. Null again once it has. */
  readonly wanted = model<string | null>(null);

  readonly maxName = MAX_VERSION_NAME_LENGTH;
  readonly versions = signal<Version[]>([]);
  readonly loading = signal(true);
  readonly failed = signal(false);
  readonly selected = signal<Version | null>(null);
  readonly detail = signal<{ version: VersionContent; previous: VersionContent | null } | null>(
    null
  );
  readonly detailLoading = signal(false);
  readonly compare = signal<Compare>('previous');
  readonly naming = signal(false);
  readonly name = signal('');
  readonly busy = signal(false);
  readonly confirmRestore = signal<Version | null>(null);

  readonly sinceReport = computed(
    () =>
      this.selected()?.reason === 'Report' && this.detail()?.previous?.version.reason === 'Report'
  );
  readonly blankStart = computed(() => {
    const detail = this.detail();
    return (
      this.compare() === 'previous' && !!detail && !detail.previous && blank(detail.version.content)
    );
  });
  readonly diff = computed<DocDiff | null>(() => {
    const detail = this.detail();
    if (!detail) return null;
    return this.compare() === 'current'
      ? historyDiff(detail.version.content, this.editor().getJSON())
      : historyDiff(detail.previous?.content ?? EMPTY_DOC, detail.version.content);
  });

  constructor() {
    effect(() => {
      this.documentId();
      untracked(() => this.load());
    });
    // Followed in an open document: the version may be newer than the list.
    effect(() => {
      if (this.wanted() && !untracked(this.loading)) untracked(() => this.load());
    });
  }

  title(version: Version): string {
    return version.name || $localize`Version ${version.number}:number:`;
  }

  reason(reason: string): string {
    return reasonLabel(reason);
  }

  editorNames(version: Version): string {
    return version.editors.map((e) => e.name).join(', ');
  }

  load(): void {
    const id = this.documentId();
    this.loading.set(true);
    this.failed.set(false);
    this.api.versions(id).subscribe({
      next: (versions) => {
        if (id !== this.documentId()) return;
        this.versions.set([...versions].sort((a, b) => b.number - a.number));
        this.loading.set(false);
        const wanted = this.wanted();
        if (!wanted) return;
        const version = this.versions().find(
          (v) => v.id === wanted || (wanted === 'report' && v.reason === 'Report')
        );
        if (version) this.open(version);
        this.wanted.set(null);
      },
      error: () => {
        if (id !== this.documentId()) return;
        this.loading.set(false);
        this.failed.set(true);
      },
    });
  }

  open(version: Version): void {
    const id = this.documentId();
    // What it changed from: the version before it in the list (they are newest first), for a report the report before it.
    const before = this.versions().filter((v) => v.number < version.number);
    const previous =
      (version.reason === 'Report' && before.find((v) => v.reason === 'Report')) ||
      (before[0] ?? null);
    this.selected.set(version);
    this.compare.set('previous');
    this.detail.set(null);
    this.detailLoading.set(true);
    forkJoin([
      this.api.version(id, version.id),
      previous ? this.api.version(id, previous.id) : of(null),
    ]).subscribe({
      next: ([content, before]) => {
        if (this.selected() !== version) return;
        this.detail.set({ version: content, previous: before });
        this.detailLoading.set(false);
      },
      error: () => {
        if (this.selected() !== version) return;
        this.detailLoading.set(false);
      },
    });
  }

  back(): void {
    this.selected.set(null);
    this.detail.set(null);
  }

  startNaming(): void {
    this.name.set('');
    this.naming.set(true);
  }

  saveName(): void {
    const name = this.name().trim().slice(0, MAX_VERSION_NAME_LENGTH);
    if (!name || this.busy()) return;
    this.busy.set(true);
    this.api.nameVersion(this.documentId(), name).subscribe({
      next: (version) => {
        this.busy.set(false);
        this.naming.set(false);
        this.versions.update((list) => [version, ...list.filter((v) => v.id !== version.id)]);
        this.toast.success($localize`Saved “${name}:name:”`);
      },
      error: () => this.busy.set(false),
    });
  }

  restore(version: Version): void {
    if (this.busy()) return;
    this.busy.set(true);
    this.api.restoreVersion(this.documentId(), version.id).subscribe({
      next: () => {
        this.busy.set(false);
        this.confirmRestore.set(null);
        this.toast.success($localize`Restored ${this.title(version)}:title:`);
        this.back();
        this.load();
      },
      error: () => {
        this.busy.set(false);
        this.confirmRestore.set(null);
      },
    });
  }
}
