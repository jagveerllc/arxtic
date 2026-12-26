import {
  Component,
  computed,
  effect,
  inject,
  input,
  signal,
  untracked,
  viewChild,
} from '@angular/core';
import { ConfirmDialogComponent, DialogFocusDirective } from '@jagveerllc/platform/ui';
import { LiveSectionsStore, type SettingsRequest } from './live-sections.store';
import type { LiveSection } from '@/api/sections';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { EmbedsApi } from '../embeds/embeds-api';
import {
  SectionFormComponent,
  formProblem,
  formValueOf,
  rebase,
  updateRequestOf,
  type SectionFormValue,
} from './section-form';
import { sameScope, sectionScope } from './keep-current';
import { rhythmLabel } from './section-state';
import { workspaceApiUrl } from '@/core/services/api-url';

/** Narrower than this, the popover is a sheet along the bottom of the screen. */
const SHEET_QUERY = '(max-width: 39.99rem)';
const WIDTH = 416;
const MAX_HEIGHT = 640;
const MIN_HEIGHT = 360;
const GAP = 6;

/**
 * A live section's settings, in a popover under its header's settings button (a sheet on phones): the section form,
 * Pause or Resume, and "Stop keeping current", which unwraps the section and keeps its text. Saving sends only
 * what changed.
 */
@Component({
  selector: 'app-section-settings',
  standalone: true,
  imports: [SectionFormComponent, DialogFocusDirective, ConfirmDialogComponent],
  host: {
    '(window:resize)': 'place()',
    '(window:scroll)': 'place()',
  },
  template: `
    <div class="live-popover-backdrop" (click)="close()" aria-hidden="true"></div>
    @if (section(); as s) {
      <div
        appDialogFocus
        (escaped)="close()"
        class="live-popover"
        [class.is-sheet]="sheet()"
        [class.is-centered]="!sheet() && position().top === null"
        [style.top.px]="position().top"
        [style.left.px]="position().left"
        [style.max-height.px]="position().maxHeight"
        role="dialog"
        aria-modal="true"
        aria-labelledby="live-settings-title"
        data-testid="section-settings"
      >
        <div class="live-popover-head">
          <div class="min-w-0">
            <h2 i18n id="live-settings-title" class="dialog-title truncate">
              Live section settings
            </h2>
            <p class="mt-0.5 text-[12px] text-fg-3">{{ status() }}</p>
          </div>
          <button
            type="button"
            (click)="close()"
            class="btn btn-ghost btn-icon btn-sm -mr-1.5"
            i18n-aria-label
            aria-label="Close"
          >
            <svg
              fill="none"
              viewBox="0 0 24 24"
              stroke="currentColor"
              stroke-width="1.6"
              aria-hidden="true"
            >
              <path stroke-linecap="round" stroke-linejoin="round" d="M6 18L18 6M6 6l12 12" />
            </svg>
          </button>
        </div>
        <div class="live-popover-body">
          @if (store.document(); as doc) {
            <p class="live-brief" data-testid="section-brief">
              @if (doc.brief) {
                <ng-container i18n
                  ><span class="font-medium text-fg-2">Brief:</span> {{ doc.brief }}</ng-container
                >
              } @else {
                <ng-container i18n
                  >Every run also reads the document's brief: add one under the title to say who the
                  document is for.</ng-container
                >
              }
            </p>
            <app-section-form
              [(value)]="value"
              [projectId]="doc.projectId"
              [sectionId]="s.id"
              [scope]="scope()"
              [alreadyAutomatic]="s.mode !== 'Watch' && s.changes === 'ApplyAutomatically'"
              [current]="s.inputs"
              [upstream]="upstream()"
            />
          }
          @if (problem(); as text) {
            <p class="field-error" role="alert" data-testid="section-problem">{{ text }}</p>
          }
        </div>
        <div class="live-popover-foot">
          <button
            i18n
            type="button"
            class="link text-[13px] text-danger-fg"
            (click)="confirmRemove.set(true)"
            data-testid="section-remove"
          >
            Stop keeping current
          </button>
          @if (s.status !== 'Detached') {
            <button
              type="button"
              class="btn btn-ghost btn-sm"
              [disabled]="saving()"
              (click)="togglePause()"
              data-testid="section-pause"
            >
              {{ s.status === 'Paused' ? text.resume : text.pause }}
            </button>
          }
          <span class="ml-auto flex gap-2">
            <button i18n type="button" class="btn btn-ghost btn-sm" (click)="close()">
              Cancel
            </button>
            <button
              type="button"
              class="btn btn-primary btn-sm"
              [disabled]="saving() || !changed() || !!problem() || !form()?.approved()"
              (click)="save()"
              data-testid="section-save"
            >
              @if (saving()) {
                <span class="spinner spinner-sm" aria-hidden="true"></span>
              }
              <ng-container i18n>Save</ng-container>
            </button>
          </span>
        </div>
      </div>
    }
    @if (confirmRemove()) {
      <app-confirm-dialog
        i18n-title
        title="Stop keeping this section current?"
        [message]="removeMessage()"
        i18n-confirmLabel
        confirmLabel="Stop keeping current"
        [busy]="saving()"
        (confirmed)="remove()"
        (cancelled)="confirmRemove.set(false)"
      />
    }
  `,
})
export class SectionSettingsComponent {
  /** Words the template chooses between. */
  readonly text = {
    resume: $localize`Resume`,
    pause: $localize`Pause`,
  };
  readonly store = inject(LiveSectionsStore);
  private readonly workspaces = inject(WorkspaceService);

  readonly request = input.required<SettingsRequest>();
  readonly form = viewChild(SectionFormComponent);
  readonly scope = computed(
    () => {
      this.store.docVersion();
      return sectionScope(this.store.editor()?.state.doc, this.request().sectionId);
    },
    { equal: sameScope }
  );

  readonly section = computed(() => this.store.section(this.request().sectionId));
  /**
   * The settings as they were when the popover opened, moved along when a poll brings someone else's change. A
   * save sends only what differs from it: what this reader changed.
   */
  private readonly base = signal<SectionFormValue>({} as SectionFormValue);
  /** What the form shows. Fields this reader hasn't touched follow polled values. */
  readonly value = signal<SectionFormValue>({} as SectionFormValue);
  readonly saving = signal(false);
  readonly confirmRemove = signal(false);
  /** The documents that show this section (C42.4 `embedded-in`), for the confirmation; empty until known. */
  readonly shownIn = signal<{ id: string; title: string }[]>([]);
  readonly removeMessage = computed(() => {
    const base = $localize`Its text stays in the document as it is now, and is no longer updated. Suggestions already waiting stay in the document under Other suggestions, where you can still accept or reject them.`;
    const shown = this.shownIn();
    if (shown.length === 0) return base;
    const names =
      shown
        .slice(0, 3)
        .map((d) => `“${d.title || $localize`Untitled`}”`)
        .join(', ') + (shown.length > 3 ? ', …' : '');
    const count =
      shown.length === 1
        ? $localize`1 other document`
        : $localize`${shown.length}:count: other documents`;
    return $localize`${base}:base: It's also shown in ${count}:count: (${names}:names:), and won't be kept current there anymore.`;
  });
  private readonly embedsApi = inject(EmbedsApi);
  readonly sheet = signal(false);
  readonly position = signal<{ top: number | null; left: number | null; maxHeight: number | null }>(
    {
      top: null,
      left: null,
      maxHeight: null,
    }
  );

  readonly upstream = computed(() =>
    this.store.sections().map((s) => ({ id: s.id, title: s.title }))
  );
  readonly changed = computed(() => this.request$() !== null);
  /** What Save would send. */
  private readonly request$ = computed(() => {
    const section = this.section();
    return section
      ? updateRequestOf(this.base(), this.value(), section, this.workspaces.aiAvailable())
      : null;
  });
  readonly problem = computed(() => (this.section() ? formProblem(this.value()) : null));
  readonly status = computed(() => {
    const section = this.section();
    return section
      ? `${rhythmLabel(section.rhythm)}${section.status === 'Paused' ? ` · ${$localize`Paused`}` : ''}`
      : '';
  });

  constructor() {
    // ---- Embedded sections (C42.7): the confirmation says where the section is shown too.
    effect(() => {
      const id = this.request().sectionId;
      const slug = this.workspaces.current()?.slug;
      if (!this.confirmRemove() || !slug) return;
      untracked(() => {
        this.shownIn.set([]);
        this.embedsApi.embeddedIn(workspaceApiUrl(slug), id).subscribe({
          next: (hosts) =>
            this.shownIn.set(hosts.documents.filter((d) => d.id !== this.store.document()?.id)),
          error: () => this.shownIn.set([]),
        });
      });
    });
    effect(() => {
      const id = this.request().sectionId;
      untracked(() => {
        const section = this.store.section(id);
        if (section) {
          const value = formValueOf(section);
          this.base.set(value);
          this.value.set(value);
        } else {
          this.store.settings.set(null);
        }
        this.place();
      });
    });
    // A poll with someone else's change: untouched fields take it, so they show (and are saved as) the new values.
    let seen: LiveSection | undefined;
    effect(() => {
      const section = this.section();
      untracked(() => {
        if (seen && section && section !== seen) {
          const next = rebase(this.base(), this.value(), section);
          this.base.set(next.base);
          this.value.set(next.value);
        }
        seen = section;
      });
    });
  }

  /** Under the button, right-aligned to it and kept on screen; a sheet on phones. */
  place(): void {
    const sheet = typeof window.matchMedia === 'function' && window.matchMedia(SHEET_QUERY).matches;
    this.sheet.set(sheet);
    const anchor = this.request().anchor;
    if (sheet || !anchor?.isConnected) {
      this.position.set({ top: null, left: null, maxHeight: null });
      return;
    }
    const rect = anchor.getBoundingClientRect();
    const width = Math.min(WIDTH, window.innerWidth - 16);
    const left = Math.max(8, Math.min(rect.right - width, window.innerWidth - width - 8));
    // Under the button when there's room (its body scrolls); moved up, over the header, when there isn't.
    const below = window.innerHeight - rect.bottom - GAP - 8;
    const top =
      below >= MIN_HEIGHT
        ? rect.bottom + GAP
        : Math.max(8, window.innerHeight - Math.min(MAX_HEIGHT, window.innerHeight - 16) - 8);
    this.position.set({ top, left, maxHeight: Math.min(MAX_HEIGHT, window.innerHeight - top - 8) });
  }

  close(): void {
    const anchor = this.request().anchor;
    this.store.settings.set(null);
    if (anchor?.isConnected) setTimeout(() => anchor.focus());
  }

  async save(): Promise<void> {
    const section = this.section();
    const request = this.request$();
    if (!section || !request || this.problem() || this.saving() || !this.form()?.approved()) return;
    if (!sameScope(this.scope(), sectionScope(this.store.editor()?.state.doc, section.id))) {
      this.store.scan();
      return;
    }
    this.saving.set(true);
    try {
      await this.store.update(section.id, request);
      this.close();
    } catch {
      // The error interceptor said why (a dependency cycle, a source that's gone); the form stays open.
    } finally {
      this.saving.set(false);
    }
  }

  async togglePause(): Promise<void> {
    const section = this.section();
    if (!section || this.saving()) return;
    this.saving.set(true);
    try {
      await this.store.update(section.id, {
        status: section.status === 'Paused' ? 'Active' : 'Paused',
      });
    } catch {
      // Shown by the error interceptor.
    } finally {
      this.saving.set(false);
    }
  }

  async remove(): Promise<void> {
    const section = this.section();
    if (!section || this.saving()) return;
    this.saving.set(true);
    try {
      await this.store.remove(section.id);
    } catch {
      // Shown by the error interceptor.
    } finally {
      this.saving.set(false);
      this.confirmRemove.set(false);
    }
  }
}
