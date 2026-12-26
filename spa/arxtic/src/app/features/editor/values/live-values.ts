import { Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import type { Editor } from '@tiptap/core';
import type { Node as PMNode, Slice } from '@tiptap/pm/model';
import { NodeSelection, Plugin, PluginKey, type EditorState } from '@tiptap/pm/state';
import { isValue, mentionAsText } from '@arxtic/doc-core';
import { RelativeTimePipe } from '@jagveerllc/platform/i18n';
import { Dialog, ToastService } from '@jagveerllc/platform/ui';
import { DocumentsApiService } from '@/core/services/documents-api';
import { SectionsApiService } from '@/core/services/sections-api';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { EmbedsApi, type LiveValue } from '../embeds/embeds-api';
import { EmbedsStore } from '../embeds/embeds.store';
import { LiveSectionsStore } from '../live-sections/live-sections.store';
import {
  SectionFormComponent,
  createRequestOf,
  formProblem,
  newFormValue,
  type SectionFormValue,
} from '../live-sections/section-form';

/** The project's document that new live values are kept in. */
export const VALUES_DOCUMENT = 'Live values';
/** What a value says until its section has said something. */
export const NO_VALUE_YET = '…';
/** Added to what a person asks for: only a short answer is a value (doc-core's `MAX_VALUE_LENGTH`). */
export const ONLY_THE_VALUE =
  'Write only the value itself, such as a price, a date or a count: a few words at most, with no heading and nothing before or after it.';

/** Puts a section's value at the caret. */
export function insertValue(editor: Editor, sectionId: string, text: string): boolean {
  return editor
    .chain()
    .focus()
    .insertContent({ type: 'mention', attrs: { kind: 'value', id: sectionId, label: text } })
    .run();
}

/** The sections whose values are in `content`, outside its live sections: inside one, a value is only text. */
export function valuesIn(content: Slice['content']): string[] {
  const ids = new Set<string>();
  content.descendants((node) => {
    if (isValue(node)) ids.add(node.attrs['id'] as string);
    return node.type.name !== 'liveSection';
  });
  return [...ids];
}

const inSection = (state: EditorState, pos: number) =>
  state.doc.resolve(pos).node(1)?.type.name === 'liveSection';

/**
 * Live values on the editor page (CONTRACTS C42.8): a click on one, or Enter while it is selected, says where it comes
 * from and whether it is kept current here; a new one becomes a live section of the project's "Live values" document. The
 * picker is the embeds' (`/value`). What members put in here, pasted values included, is kept current from then on.
 */
@Component({
  selector: 'app-live-values',
  standalone: true,
  imports: [Dialog, RelativeTimePipe, RouterLink, SectionFormComponent],
  template: `
    @if (opened()) {
      <app-dialog
        [heading]="value()?.source?.title ?? text.value"
        [busy]="busy()"
        testId="live-value"
        (closed)="close()"
      >
        <div class="dialog-body text-sm text-fg-2">
          @if (failed()) {
            <p i18n role="alert">Couldn't look this up. Try again in a moment.</p>
          } @else if (value(); as shown) {
            @if (shown.source; as source) {
              <p>
                <ng-container i18n
                  >From
                  <a
                    class="link"
                    [routerLink]="['/w', slug(), 'd', source.documentId]"
                    data-testid="live-value-source"
                    >{{ source.documentTitle || text.untitled }}</a
                  ></ng-container
                >
                @if (source.lastChangedAt) {
                  &ngsp;<ng-container i18n
                    >· Changed {{ source.lastChangedAt | relativeTime }}</ng-container
                  >
                }
              </p>
              <p class="mt-2">
                @if (!shown.kept) {
                  <ng-container i18n>It isn't kept current in this document.</ng-container>
                } @else if (source.value === null) {
                  <ng-container i18n
                    >Its live section doesn't say one short text right now, so this stays as it
                    is.</ng-container
                  >
                } @else {
                  <ng-container i18n
                    >When a change to it is accepted there, it changes here within a minute or
                    two.</ng-container
                  >
                }
              </p>
            } @else {
              <p i18n>
                Its live section is gone, or this document can't show it. This text stays as it is.
              </p>
            }
          } @else {
            <span role="status"
              ><span class="spinner text-accent-fg" aria-hidden="true"></span
              ><span class="sr-only" i18n>Loading</span></span
            >
          }
        </div>
        <div class="dialog-footer">
          @if (canChange()) {
            <button
              i18n
              type="button"
              class="btn btn-ghost btn-sm mr-auto"
              (click)="turnIntoText()"
              data-testid="live-value-text"
            >
              Turn into text
            </button>
          }
          <button i18n type="button" class="btn btn-secondary btn-sm" (click)="close()">
            Close
          </button>
          @if (canChange() && value()?.source && !value()?.kept) {
            <button
              i18n
              type="button"
              class="btn btn-primary btn-sm"
              [disabled]="busy()"
              (click)="keepThis()"
              data-testid="live-value-keep"
            >
              Keep current
            </button>
          }
        </div>
      </app-dialog>
    }
    @if (store.newValue()) {
      <app-dialog
        i18n-heading
        heading="New live value"
        [detail]="text.about"
        panelClass="max-w-xl"
        [busy]="busy()"
        testId="new-value"
        (closed)="close()"
      >
        <div class="dialog-body">
          @if (sections.document(); as doc) {
            <app-section-form [(value)]="form" [projectId]="doc.projectId" />
          }
          @if (problem(); as text) {
            <p class="field-error" role="alert">{{ text }}</p>
          }
        </div>
        <div class="dialog-footer">
          @if (!complete()) {
            <p i18n class="min-w-40 flex-1 text-[12px] text-fg-3">
              Pick a source and say what to look for.
            </p>
          }
          <button i18n type="button" class="btn btn-ghost" (click)="close()">Cancel</button>
          <button
            type="button"
            class="btn btn-primary"
            [disabled]="busy() || !complete() || !!problem()"
            (click)="create()"
            data-testid="new-value-create"
          >
            @if (busy()) {
              <span class="spinner spinner-sm" aria-hidden="true"></span>
            }
            <ng-container i18n>Add</ng-container>
          </button>
        </div>
      </app-dialog>
    }
  `,
})
export class LiveValuesComponent {
  /** Words the template chooses between. */
  readonly text = {
    value: $localize`Live value`,
    about: $localize`One short text from a source, such as a price or a date. It's kept in the project's “Live values” document. Accept a change there once, and it changes everywhere you use it.`,
    untitled: $localize`Untitled`,
  };
  readonly store = inject(EmbedsStore);
  readonly sections = inject(LiveSectionsStore);
  private readonly api = inject(EmbedsApi);
  private readonly documentsApi = inject(DocumentsApiService);
  private readonly sectionsApi = inject(SectionsApiService);
  private readonly workspaces = inject(WorkspaceService);
  private readonly toast = inject(ToastService);

  /** The page's editor. */
  readonly editor = input<Editor | null>(null);

  /** The section whose value was opened. */
  readonly opened = signal<string | null>(null);
  readonly value = signal<LiveValue | null>(null);
  readonly failed = signal(false);
  readonly busy = signal(false);
  readonly canChange = signal(false);
  readonly slug = computed(() => this.workspaces.current()?.slug);

  readonly form = signal<SectionFormValue>(newFormValue('', true));
  /** What the section is asked: the form's instruction, and that only a short answer will do. */
  private readonly asked = computed(() => {
    const form = this.form();
    return { ...form, instruction: `${form.instruction.trim()}\n\n${ONLY_THE_VALUE}` };
  });
  readonly problem = computed(() => formProblem(this.asked()));
  readonly complete = computed(
    () => this.form().inputs.length > 0 && !!this.form().instruction.trim()
  );

  constructor() {
    effect((onCleanup) => {
      const editor = this.editor();
      // Guests see values as text.
      if (!editor || this.store.scope !== 'workspace') return;
      const key = new PluginKey('liveValues');
      // First, so a paste that another plugin handles is seen too.
      editor.registerPlugin(this.plugin(key), (own, others) => [own, ...others]);
      onCleanup(() => {
        if (!editor.isDestroyed) editor.unregisterPlugin(key);
      });
    });
    effect(() => {
      if (this.store.newValue())
        untracked(() => this.form.set(newFormValue('', this.workspaces.aiAvailable())));
    });
  }

  close(): void {
    if (this.busy()) return;
    this.opened.set(null);
    this.store.newValue.set(false);
    this.editor()?.commands.focus();
  }

  async keepThis(): Promise<void> {
    const documentId = this.store.documentId();
    const sectionId = this.opened();
    if (!documentId || !sectionId) return;
    this.busy.set(true);
    try {
      this.value.set(
        await firstValueFrom(this.api.keepValue(this.store.routesBase(), documentId, sectionId))
      );
    } catch {
      // The error interceptor said why.
    } finally {
      this.busy.set(false);
    }
  }

  turnIntoText(): void {
    const editor = this.editor();
    const { selection } = editor?.state ?? {};
    if (editor && selection instanceof NodeSelection && isValue(selection.node))
      editor.view.dispatch(editor.state.tr.replaceSelectionWith(mentionAsText(selection.node)));
    this.close();
  }

  async create(): Promise<void> {
    const editor = this.editor();
    const projectId = this.sections.document()?.projectId;
    if (!editor || !projectId || !this.complete()) return;
    this.busy.set(true);
    try {
      const request = createRequestOf(this.asked(), true);
      const home = await this.valuesDocument(projectId);
      const section = await firstValueFrom(this.sectionsApi.create(home, request));
      this.store.newValue.set(false);
      if (!editor.isDestroyed && insertValue(editor, section.id, NO_VALUE_YET))
        this.store.keepValues([section.id]);
      this.toast.success(
        $localize`“${section.title}:title:” is in the “${VALUES_DOCUMENT}:max:” document. It shows here once its first text is accepted there.`
      );
    } catch {
      // The error interceptor said why (the plan's live section limit, a source that's gone); the dialog stays.
    } finally {
      this.busy.set(false);
    }
  }

  private async valuesDocument(projectId: string): Promise<string> {
    const found = await firstValueFrom(this.documentsApi.list({ projectId, q: VALUES_DOCUMENT }));
    // What a restricted document says shows nowhere else.
    const home = found.find((d) => d.title === VALUES_DOCUMENT && !d.restricted);
    return (
      home?.id ??
      (await firstValueFrom(this.documentsApi.create({ projectId, title: VALUES_DOCUMENT }))).id
    );
  }

  private plugin(key: PluginKey): Plugin {
    const open = (state: EditorState, node: PMNode, pos: number) => {
      if (!isValue(node) || inSection(state, pos)) return false;
      this.open(node.attrs['id'] as string, pos);
      return true;
    };
    return new Plugin({
      key,
      props: {
        handleClickOn: (view, _pos, node, nodePos) => open(view.state, node, nodePos),
        handleKeyDown: (view, event) => {
          const { selection } = view.state;
          return (
            event.key === 'Enter' &&
            selection instanceof NodeSelection &&
            open(view.state, selection.node, selection.from)
          );
        },
        handlePaste: (_view, _event, slice) => {
          this.store.keepValues(valuesIn(slice.content));
          return false;
        },
        handleDrop: (_view, _event, slice, moved) => {
          if (!moved) this.store.keepValues(valuesIn(slice.content));
          return false;
        },
      },
    });
  }

  private open(sectionId: string, pos: number): void {
    const editor = this.editor();
    const documentId = this.store.documentId();
    if (!editor || !documentId) return;
    // Selected, so that "Turn into text" still finds it when someone types before it meanwhile.
    if (editor.isEditable) editor.commands.setNodeSelection(pos);
    this.canChange.set(editor.isEditable && this.sections.document()?.access === 'Edit');
    this.value.set(null);
    this.failed.set(false);
    this.opened.set(sectionId);
    this.api.value(this.store.routesBase(), documentId, sectionId).subscribe({
      next: (value) => {
        if (this.opened() === sectionId) this.value.set(value);
      },
      error: () => {
        if (this.opened() === sectionId) this.failed.set(true);
      },
    });
  }
}
