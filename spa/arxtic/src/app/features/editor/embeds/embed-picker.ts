import {
  Component,
  DestroyRef,
  computed,
  effect,
  inject,
  input,
  signal,
  untracked,
} from '@angular/core';
import { Router } from '@angular/router';
import { Subject, catchError, debounceTime, map, of, switchMap } from 'rxjs';
import type { Editor } from '@tiptap/core';
import { DocumentsApiService } from '@/core/services/documents-api';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { Dialog } from '@jagveerllc/platform/ui';
import { MAX_TITLE_LENGTH, type DocumentSummary } from '@/api/documents';
import { EDITOR_EDITABLE } from '../node-views/editable';
import { MODE_LABELS } from '../live-sections/section-state';
import { insertValue } from '../values/live-values';
import { EmbedsApi, type EmbeddableSection } from './embeds-api';
import { EmbedsStore, embedPosition, insertEmbed, registerEmbedPicker } from './embeds.store';
import { counted } from '@/shared/utils/words';

/** Typing pauses this long before the picker asks again. */
export const SEARCH_DEBOUNCE_MS = 200;

/** "Show in another document" lists at most this many documents, the most recently edited that match. */
export const ELSEWHERE_LIMIT = 50;

/** A section on its way into a document. */
interface Arrival {
  documentId: string;
  sectionId: string;
}

/**
 * Embeds' dialogs on the editor page (CONTRACTS C42.7):
 *
 * - **Embed a live section** (`/embed` in the slash menu): the workspace's live sections, by their title or their
 *   document's, with how many documents show each already. The node goes after the caret's top-level block, or after
 *   the section when the caret is inside one.
 * - **Live value** (`/value`): the sections that say one short text, to put in at the caret (values/live-values.ts).
 * - **Show in another document** (a section's header): a document to show the section in, found by its title on the
 *   server (never the whole workspace's list). That document opens, and once it can be edited the section goes at its
 *   end (or, when it shows the section already, is brought into view). The section travels in the navigation's state,
 *   not in the address: a link that somebody wrote can't add to a document.
 */
@Component({
  selector: 'app-embed-picker',
  standalone: true,
  imports: [Dialog],
  template: `
    @if (store.picker(); as picker) {
      <app-dialog
        [heading]="picker.kind === 'value' ? text.value : text.embed"
        [detail]="explanation()"
        panelClass="max-w-xl"
        testId="embed-picker"
        (closed)="close()"
      >
        <div class="dialog-body" [hidden]="picker.kind === 'value' && inSection()">
          <input
            type="search"
            class="input"
            i18n-placeholder
            placeholder="Search sections and documents"
            i18n-aria-label
            aria-label="Search sections and documents"
            [value]="query()"
            (input)="search($any($event.target).value)"
            data-testid="embed-picker-search"
          />
          @if (sections(); as list) {
            @if (list.length === 0) {
              <p class="mt-3 text-sm text-fg-3" data-testid="embed-picker-empty">
                {{ picker.kind === 'embed' ? text.noSections : text.noValues }}
              </p>
            } @else {
              <ul class="embed-options" role="list">
                @for (s of list; track s.sectionId) {
                  <li>
                    <button
                      type="button"
                      class="embed-option"
                      (click)="choose(s)"
                      data-testid="embed-option"
                    >
                      <span class="embed-option-title">{{ s.value ?? s.title }}</span>
                      <span class="embed-option-meta">
                        @if (s.value) {
                          {{ s.title }}
                        }
                        <ng-container i18n
                          >in {{ s.documentTitle }} · {{ modeLabels[s.mode] }}</ng-container
                        >
                        @if (s.embeddedIn > 0) {
                          &ngsp;<ng-container i18n
                            >· Shown in {{ counted.documents(s.embeddedIn) }}</ng-container
                          >
                        }
                      </span>
                    </button>
                  </li>
                }
              </ul>
            }
          } @else {
            <div class="mt-3 flex justify-center py-4">
              <span role="status"
                ><span class="spinner text-accent-fg" aria-hidden="true"></span
                ><span class="sr-only" i18n>Loading</span></span
              >
            </div>
          }
        </div>
        <div class="dialog-footer">
          @if (picker.kind === 'value' && !inSection() && workspaces.aiAvailable()) {
            <button
              i18n
              type="button"
              class="btn btn-ghost btn-sm mr-auto"
              (click)="newValue()"
              data-testid="new-value-open"
            >
              New live value
            </button>
          }
          <button
            i18n
            type="button"
            class="btn btn-secondary btn-sm"
            (click)="close()"
            data-testid="embed-picker-cancel"
          >
            Cancel
          </button>
        </div>
      </app-dialog>
    }
    @if (store.showElsewhere(); as source) {
      <app-dialog
        [heading]="elsewhereHeading()"
        [detail]="text.elsewhere"
        panelClass="max-w-xl"
        testId="embed-elsewhere"
        (closed)="close()"
      >
        <div class="dialog-body">
          <input
            type="search"
            class="input"
            i18n-placeholder
            placeholder="Search documents"
            i18n-aria-label
            aria-label="Search documents"
            [value]="query()"
            (input)="search($any($event.target).value)"
            data-testid="embed-elsewhere-search"
          />
          @if (documents(); as list) {
            @if (list.length === 0) {
              <p i18n class="mt-3 text-sm text-fg-3">No other documents match.</p>
            } @else {
              <ul class="embed-options" role="list">
                @for (d of list; track d.id) {
                  <li>
                    <button
                      type="button"
                      class="embed-option"
                      (click)="showIn(d)"
                      data-testid="embed-elsewhere-option"
                    >
                      <span class="embed-option-title">{{ d.title || text.untitled }}</span>
                    </button>
                  </li>
                }
              </ul>
            }
          } @else {
            <div class="mt-3 flex justify-center py-4">
              <span role="status"
                ><span class="spinner text-accent-fg" aria-hidden="true"></span
                ><span class="sr-only" i18n>Loading</span></span
              >
            </div>
          }
        </div>
        <div class="dialog-footer">
          <button i18n type="button" class="btn btn-secondary btn-sm" (click)="close()">
            Cancel
          </button>
        </div>
      </app-dialog>
    }
  `,
})
export class EmbedPickerComponent {
  readonly counted = counted;
  /** Words the template chooses between. */
  readonly text = {
    value: $localize`Live value`,
    embed: $localize`Embed a live section`,
    elsewhere: $localize`It shows there read-only, as this document's readers see it, and stays current.`,
    stays: $localize`It shows here as its document's readers see it, and stays current. It's edited in its own document.`,
    caretInSection: $localize`The caret is in a live section, which writes its own text. Put a live value anywhere else in the document.`,
    keeps: $localize`A price, date or count that a live section keeps. Accept a change to it once, and it changes everywhere it's used.`,
    noSections: $localize`No live sections match.`,
    noValues: $localize`No live section says one short text that matches.`,
    untitled: $localize`Untitled`,
  };
  readonly store = inject(EmbedsStore);
  private readonly api = inject(EmbedsApi);
  private readonly documentsApi = inject(DocumentsApiService);
  readonly workspaces = inject(WorkspaceService);
  private readonly router = inject(Router);
  private readonly editableNow = inject(EDITOR_EDITABLE, { optional: true });

  /** The page's editor. */
  readonly editor = input<Editor | null>(null);
  readonly modeLabels = MODE_LABELS;

  readonly query = signal('');
  /** The caret is in a live section: an embed goes after it, and a value nowhere. */
  readonly inSection = computed(() => this.store.picker()?.target.anchorSectionId !== undefined);
  readonly explanation = computed(() =>
    this.store.picker()?.kind !== 'value'
      ? this.text.stays
      : this.inSection()
        ? this.text.caretInSection
        : this.text.keeps
  );
  readonly elsewhereHeading = computed(
    () => $localize`Show “${this.store.showElsewhere()?.title}:section:” in another document`
  );
  readonly sections = signal<EmbeddableSection[] | null>(null);
  readonly documents = signal<DocumentSummary[] | null>(null);
  private readonly queries = new Subject<string>();
  /** The section that "Show in another document" sent the person here with, until it is in. */
  private readonly arriving = signal<Arrival | null>(null);

  constructor() {
    const destroyRef = inject(DestroyRef);
    // The slash menu reaches the store through the editor.
    effect((onCleanup) => {
      const editor = this.editor();
      if (editor) onCleanup(registerEmbedPicker(editor, (e, kind) => this.store.pick(e, kind)));
    });
    // Each dialog starts from an empty search.
    effect(() => {
      const picking = !!this.store.picker();
      const elsewhere = !!this.store.showElsewhere();
      untracked(() => {
        this.query.set('');
        this.sections.set(null);
        this.documents.set(null);
        if (picking || elsewhere) this.queries.next('');
      });
    });
    const subscription = this.queries
      .pipe(
        debounceTime(SEARCH_DEBOUNCE_MS),
        switchMap((q) => {
          const picker = this.store.picker();
          if (picker) {
            return this.api
              .sections(this.store.routesBase(), q, this.store.documentId(), picker.kind)
              .pipe(
                map((sections) => ({ sections })),
                catchError(() => of({ sections: [] as EmbeddableSection[] }))
              );
          }
          const source = this.store.showElsewhere();
          if (!source) return of(null);
          // One more than shown: the section's own document may be among them.
          return this.documentsApi
            .list({
              q: q.trim().slice(0, MAX_TITLE_LENGTH) || undefined,
              limit: ELSEWHERE_LIMIT + 1,
            })
            .pipe(
              map((list) => ({
                documents: list.filter((d) => d.id !== source.documentId).slice(0, ELSEWHERE_LIMIT),
              })),
              catchError(() => of({ documents: [] as DocumentSummary[] }))
            );
        })
      )
      .subscribe((result) => {
        if (result && 'sections' in result) this.sections.set(result.sections);
        if (result && 'documents' in result) this.documents.set(result.documents);
      });
    destroyRef.onDestroy(() => subscription.unsubscribe());
    effect(() => {
      const arrival = this.router.lastSuccessfulNavigation()?.extras.state?.['embed'] as
        Arrival | undefined;
      if (arrival) this.arriving.set(arrival);
    });
    // Once the document can be edited, the section goes in.
    effect(() => {
      const editor = this.editor();
      const editable = this.editableNow?.() ?? editor?.isEditable ?? false;
      const arrival = this.arriving();
      if (!editor || !editable || !arrival || arrival.documentId !== this.store.documentId())
        return;
      this.arriving.set(null);
      untracked(() => this.arrive(editor, arrival.sectionId));
    });
  }

  search(value: string): void {
    this.query.set(value);
    if (this.store.picker() || this.store.showElsewhere()) this.queries.next(value);
  }

  choose(section: EmbeddableSection): void {
    const picker = this.store.picker();
    if (!picker) return;
    this.store.picker.set(null);
    if (picker.kind === 'value') {
      if (insertValue(picker.editor, section.sectionId, section.value ?? ''))
        this.store.keepValues([section.sectionId]);
    } else if (insertEmbed(picker.editor, section.sectionId, picker.target))
      picker.editor.commands.focus();
  }

  newValue(): void {
    this.store.picker.set(null);
    this.store.newValue.set(true);
  }

  showIn(document: DocumentSummary): void {
    const source = this.store.showElsewhere();
    const slug = this.workspaces.current()?.slug;
    this.store.showElsewhere.set(null);
    if (!source || !slug) return;
    const embed: Arrival = { documentId: document.id, sectionId: source.sectionId };
    void this.router.navigate(['/w', slug, 'd', document.id], { state: { embed } });
  }

  close(): void {
    this.store.picker.set(null);
    this.store.showElsewhere.set(null);
  }

  private arrive(editor: Editor, sectionId: string): void {
    if (embedPosition(editor.state.doc, sectionId) === null)
      insertEmbed(editor, sectionId, { anchorId: null, replace: false });
    const pos = embedPosition(editor.state.doc, sectionId);
    if (pos !== null) {
      const dom = editor.view.nodeDOM(pos);
      if (dom instanceof HTMLElement) dom.scrollIntoView?.({ block: 'center' });
    }
  }
}
