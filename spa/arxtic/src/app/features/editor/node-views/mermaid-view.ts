import {
  Component,
  DestroyRef,
  ElementRef,
  computed,
  effect,
  inject,
  signal,
  untracked,
  viewChild,
} from '@angular/core';
import { EDITOR_EDITABLE } from './editable';
import { OpenDrafts } from '../open-drafts';
import { AngularNodeViewComponent } from 'ngx-tiptap';
import { blockSuggestion } from '@arxtic/doc-core';
import { PageThemeService } from '@/core/config';
import { loadDiagramTools, loadMermaid, type Mermaid } from './mermaid';

let renderSeq = 0;

/** Where the view gets Mermaid from; tests replace `load` with a stand-in. The sanitizer always runs. */
export const mermaidLoader: { load: () => Promise<Pick<Mermaid, 'render'>> } = {
  load: loadMermaid,
};

/** How long typing in the source waits before the preview redraws. */
const PREVIEW_DELAY_MS = 400;

/**
 * `mermaid {source}`: the rendered diagram, and for editors an "Edit diagram" button that opens the source with a
 * live preview. The source is written to the document only on Apply (Cmd/Ctrl+Enter), so collaborators don't see
 * every keystroke of a half-typed diagram; when one of them changed it meanwhile, Apply first shows their version and
 * asks again. State attributes are bound here from `node()`, never through
 * ngx-tiptap's `attrs`, which keeps stale values.
 */
@Component({
  selector: 'app-mermaid-view',
  standalone: true,
  host: {
    class: 'editor-node editor-node-mermaid',
    '[attr.data-suggestion-op]': 'suggestionOp()',
    '[attr.data-id]': 'blockId()',
  },
  template: `
    <figure
      class="editor-mermaid"
      contenteditable="false"
      [class.is-selected]="selected()"
      data-testid="mermaid"
    >
      <div
        #diagram
        class="editor-mermaid-diagram"
        role="img"
        [attr.aria-label]="error() ? text.failed : text.diagram"
        [attr.data-rendered]="rendered()"
      ></div>
      @if (error(); as message) {
        <p class="editor-mermaid-error" role="status">{{ message }}</p>
      }
      @if (editable()) {
        @if (editing()) {
          <div class="editor-mermaid-source">
            <label i18n class="sr-only" [for]="sourceId">Diagram source (Mermaid)</label>
            <textarea
              #source
              class="textarea font-mono text-[13px]"
              [id]="sourceId"
              rows="6"
              spellcheck="false"
              [value]="draft()"
              (input)="draft.set($any($event.target).value)"
              (keydown)="onSourceKey($event)"
              data-testid="mermaid-source"
            ></textarea>
            @if (theirs(); as source) {
              <div class="notice notice-warning mt-2" role="alert" data-testid="mermaid-changed">
                <p i18n>
                  This diagram was changed while you were editing it. Applying now replaces this
                  version:
                </p>
                <pre class="mt-1 max-h-40 overflow-auto text-xs" tabindex="0">{{ source }}</pre>
              </div>
            }
            <div class="mt-2 flex justify-end gap-2">
              <button i18n type="button" class="btn btn-ghost btn-sm" (click)="cancel()">
                Cancel
              </button>
              <button
                i18n
                type="button"
                class="btn btn-primary btn-sm"
                (click)="apply()"
                data-testid="mermaid-apply"
              >
                Apply
              </button>
            </div>
          </div>
        } @else {
          <button
            i18n
            type="button"
            class="editor-node-action"
            (click)="edit()"
            data-testid="mermaid-edit"
          >
            Edit diagram
          </button>
        }
      }
    </figure>
  `,
})
export class MermaidViewComponent extends AngularNodeViewComponent {
  /** Words the template chooses between. */
  readonly text = {
    diagram: $localize`Diagram`,
    failed: $localize`Diagram (couldn't be drawn)`,
  };
  private readonly diagram = viewChild.required<ElementRef<HTMLElement>>('diagram');
  private readonly sourceArea = viewChild<ElementRef<HTMLTextAreaElement>>('source');

  readonly sourceId = `mermaid-source-${++renderSeq}`;
  readonly source = computed(() => {
    const value = this.node().attrs['source'];
    return typeof value === 'string' ? value : '';
  });
  readonly suggestionOp = computed(() => blockSuggestion(this.node().attrs)?.op ?? null);
  readonly blockId = computed(() => (this.node().attrs['id'] as string | null) ?? null);
  private readonly editableNow = inject(EDITOR_EDITABLE, { optional: true });
  /** Follows the page (the first sync, a switch to read-only); without the page, the editor's setting. */
  readonly editable = computed(() => this.editableNow?.() ?? this.editor().isEditable);

  readonly editing = signal(false);
  readonly draft = signal('');
  /** The source the draft started from, or that the person has seen since. */
  private readonly base = signal('');
  /** What somebody else made of the diagram meanwhile, shown before it is replaced. */
  readonly theirs = signal<string | null>(null);
  readonly error = signal<string | null>(null);
  readonly rendered = signal<'pending' | 'true' | 'error'>('pending');

  /** What the diagram shows: the draft while editing, else the document's source. */
  private readonly shown = computed(() => (this.editing() ? this.draft() : this.source()));

  constructor() {
    super();
    let timer: ReturnType<typeof setTimeout> | null = null;
    let seq = 0;
    const { theme } = inject(PageThemeService);
    effect(() => {
      const source = this.shown();
      // Drawn again when the theme changes: a diagram's colours are part of its SVG.
      theme();
      const delay = untracked(() => this.editing()) ? PREVIEW_DELAY_MS : 0;
      if (timer) clearTimeout(timer);
      const run = ++seq;
      timer = setTimeout(() => void this.render(source, () => run === seq), delay);
    });
    const counted = inject(OpenDrafts, { optional: true })?.add(
      computed(() => this.editing() && this.draft() !== this.base())
    );
    inject(DestroyRef).onDestroy(() => {
      counted?.();
      if (timer) clearTimeout(timer);
      seq++;
    });
  }

  edit(): void {
    this.draft.set(this.source());
    this.base.set(this.source());
    this.theirs.set(null);
    this.editing.set(true);
    setTimeout(() => this.sourceArea()?.nativeElement.focus());
  }

  apply(): void {
    const source = this.draft();
    const current = this.source();
    if (source !== current && current !== this.base()) {
      this.base.set(current);
      this.theirs.set(current);
      return;
    }
    this.editing.set(false);
    if (source !== current) this.updateAttributes()({ source });
  }

  cancel(): void {
    this.editing.set(false);
  }

  onSourceKey(event: KeyboardEvent): void {
    if (event.key === 'Enter' && (event.metaKey || event.ctrlKey)) {
      event.preventDefault();
      this.apply();
    } else if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      this.cancel();
    }
  }

  private async render(source: string, current: () => boolean): Promise<void> {
    const host = this.diagram().nativeElement;
    if (!source.trim()) {
      host.replaceChildren();
      this.error.set($localize`This diagram is empty.`);
      this.rendered.set('error');
      return;
    }
    const id = `arx-mermaid-${++renderSeq}`;
    try {
      const [mermaid, tools] = await Promise.all([mermaidLoader.load(), loadDiagramTools()]);
      const { svg } = await mermaid.render(id, tools.localSource(source));
      if (!current()) return;
      // The strict security level sanitizes the SVG (DOMPurify) and drops scripts and handlers; a second pass drops
      // what would load from elsewhere (images, styles' urls) and form controls. Nodes, not markup parsed again.
      host.replaceChildren(tools.sanitize(svg));
      this.error.set(null);
      this.rendered.set('true');
    } catch (e) {
      if (!current()) return;
      this.error.set(
        $localize`The diagram can't be drawn: ${e instanceof Error ? e.message : String(e)}:reason:`.slice(
          0,
          300
        )
      );
      this.rendered.set('error');
    } finally {
      // Mermaid leaves its scratch element behind when a diagram fails.
      document.getElementById(`d${id}`)?.remove();
    }
  }
}
