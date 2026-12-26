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
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { Dialog } from '@jagveerllc/platform/ui';
import { sameScope, sectionScope, type SectionDraft } from './keep-current';
import { LiveSectionsStore } from './live-sections.store';
import {
  SectionFormComponent,
  createRequestOf,
  formProblem,
  newFormValue,
  type SectionFormValue,
} from './section-form';

/**
 * "Keep this current": from a selection, or `/live` for a new section. Pick or
 * paste a source and say in a sentence what the section should hold; Arxtic creates the section, this page puts its
 * node in place, and its first fill runs a few seconds later.
 */
@Component({
  selector: 'app-keep-current-dialog',
  standalone: true,
  imports: [SectionFormComponent, Dialog],
  template: `
    <app-dialog
      i18n-heading
      heading="Keep this current"
      [detail]="draft().target.kind === 'wrap' ? text.wrap : text.insert"
      panelClass="max-w-xl"
      [busy]="creating()"
      testId="keep-current-dialog"
      (closed)="cancel()"
    >
      <div class="dialog-body">
        @if (store.document(); as doc) {
          @if (doc.brief) {
            <p i18n class="live-brief">
              <span class="font-medium text-fg-2">Brief:</span> {{ doc.brief }}
            </p>
          }
          <app-section-form
            [(value)]="value"
            [projectId]="doc.projectId"
            [upstream]="upstream()"
            [scope]="scope()"
          />
        }
        @if (problem(); as text) {
          <p class="field-error" role="alert" data-testid="keep-current-problem">{{ text }}</p>
        }
      </div>
      <div class="dialog-footer">
        @if (value().inputs.length === 0) {
          <p
            i18n
            class="min-w-40 flex-1 text-[12px] text-fg-3"
            data-testid="keep-current-needs-input"
          >
            Pick or add a source first.
          </p>
        }
        <button i18n type="button" class="btn btn-ghost" (click)="cancel()">Cancel</button>
        <button
          type="button"
          class="btn btn-primary"
          [disabled]="!canCreate()"
          (click)="create()"
          data-testid="keep-current-create"
        >
          @if (creating()) {
            <span class="spinner spinner-sm" aria-hidden="true"></span>
          }
          {{ value().mode === 'Watch' ? text.watch : text.keep }}
        </button>
      </div>
    </app-dialog>
  `,
})
export class KeepCurrentDialogComponent {
  /** Words the template chooses between. */
  readonly text = {
    wrap: $localize`This includes whole paragraphs, lists and other blocks, even if you selected just a word.`,
    insert: $localize`A new section, filled in and kept current from the sources you choose.`,
    watch: $localize`Watch this`,
    keep: $localize`Keep current`,
  };
  readonly store = inject(LiveSectionsStore);
  private readonly workspaces = inject(WorkspaceService);

  readonly draft = input.required<SectionDraft>();

  readonly value = signal<SectionFormValue>(newFormValue('', false));
  readonly creating = signal(false);
  private readonly form = viewChild(SectionFormComponent);
  readonly scope = computed(
    () => {
      this.store.docVersion();
      return sectionScope(this.store.editor()?.state.doc, this.draft().target);
    },
    { equal: sameScope }
  );
  readonly canCreate = computed(
    () =>
      !this.creating() &&
      this.value().inputs.length > 0 &&
      !this.problem() &&
      !!this.form()?.approved()
  );
  readonly problem = computed(() => formProblem(this.value()));
  readonly upstream = computed(() =>
    this.store.sections().map((s) => ({ id: s.id, title: s.title }))
  );

  constructor() {
    effect(() => {
      const draft = this.draft();
      untracked(() => this.value.set(newFormValue(draft.title, this.workspaces.aiAvailable())));
    });
  }

  cancel(): void {
    if (this.creating()) return;
    this.store.draft.set(null);
    this.store.editor()?.commands.focus();
  }

  async create(): Promise<void> {
    const scope = this.scope();
    if (!scope || !this.canCreate()) return;
    if (!sameScope(scope, sectionScope(this.store.editor()?.state.doc, this.draft().target))) {
      this.store.scan();
      return;
    }
    this.creating.set(true);
    try {
      const section = await this.store.create(
        this.draft(),
        createRequestOf(this.value(), this.workspaces.aiAvailable()),
        scope
      );
      this.store.draft.set(null);
      if (section) this.store.editor()?.commands.focus();
    } catch {
      // The error interceptor said why (the plan's live section limit, a source that's gone); the dialog stays.
    } finally {
      this.creating.set(false);
    }
  }
}
