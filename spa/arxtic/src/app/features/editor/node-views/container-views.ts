import { ChangeDetectorRef, Component, computed, inject, signal } from '@angular/core';
import type { NodeViewRenderer } from '@tiptap/core';
import { EDITOR_EDITABLE } from './editable';
import { AngularNodeViewComponent, TiptapNodeViewContentDirective } from 'ngx-tiptap';
import { CALLOUT_TONES, blockSuggestion, type CalloutTone } from '@arxtic/doc-core';

export const CALLOUT_LABELS: Record<CalloutTone, string> = {
  info: $localize`Note`,
  warning: $localize`Warning`,
  success: $localize`Tip`,
  danger: $localize`Caution`,
};

const CALLOUT_GLYPHS: Record<CalloutTone, string> = {
  info: 'i',
  warning: '!',
  success: '✓',
  danger: '×',
};

/** `callout {tone}`: a note, warning, tip or caution around normal blocks. Editors pick the tone. */
@Component({
  selector: 'app-callout-view',
  standalone: true,
  imports: [TiptapNodeViewContentDirective],
  host: {
    class: 'editor-node editor-node-callout',
    '[attr.data-suggestion-op]': 'suggestionOp()',
    '[attr.data-id]': 'blockId()',
  },
  template: `
    <aside class="editor-callout" [attr.data-tone]="tone()" data-testid="callout">
      <div class="editor-callout-marker" contenteditable="false">
        <span class="editor-callout-glyph" aria-hidden="true">{{ glyph() }}</span>
        @if (editable()) {
          <label i18n class="sr-only" [for]="selectId">Callout type</label>
          <select
            class="editor-callout-tone"
            [id]="selectId"
            [value]="tone()"
            (change)="setTone($any($event.target).value)"
            data-testid="callout-tone"
          >
            @for (t of tones; track t) {
              <option [value]="t" [selected]="t === tone()">{{ labels[t] }}</option>
            }
          </select>
        } @else {
          <span class="editor-callout-label">{{ labels[tone()] }}</span>
        }
      </div>
      <div tiptapNodeViewContent class="editor-callout-body"></div>
    </aside>
  `,
})
export class CalloutViewComponent extends AngularNodeViewComponent {
  readonly tones = CALLOUT_TONES;
  readonly labels = CALLOUT_LABELS;
  readonly selectId = `callout-tone-${Math.random().toString(36).slice(2)}`;
  readonly tone = computed<CalloutTone>(() => {
    const tone = this.node().attrs['tone'] as CalloutTone;
    return CALLOUT_TONES.includes(tone) ? tone : 'info';
  });
  readonly glyph = computed(() => CALLOUT_GLYPHS[this.tone()]);
  readonly suggestionOp = computed(() => blockSuggestion(this.node().attrs)?.op ?? null);
  readonly blockId = computed(() => (this.node().attrs['id'] as string | null) ?? null);
  private readonly editableNow = inject(EDITOR_EDITABLE, { optional: true });
  /** Follows the page (the first sync, a switch to read-only); without the page, the editor's setting. */
  readonly editable = computed(() => this.editableNow?.() ?? this.editor().isEditable);

  setTone(tone: string): void {
    if (CALLOUT_TONES.includes(tone as CalloutTone) && tone !== this.tone()) {
      this.updateAttributes()({ tone });
    }
  }
}

/**
 * `details`: a collapsible section (summary, then content). Open or closed is this reader's choice, not part of the
 * document (doc-core sets `persist: false`), so it never syncs. Closed content is hidden with CSS, which Tiptap's
 * details plugins read through layout to keep the caret out of it. Find, the outline and a comment's quote open it
 * ({@link openSectionsAround}).
 */
@Component({
  selector: 'app-details-view',
  standalone: true,
  imports: [TiptapNodeViewContentDirective],
  host: {
    class: 'editor-node editor-node-details',
    '(opensection)': 'show()',
    '[attr.data-suggestion-op]': 'suggestionOp()',
    '[attr.data-id]': 'blockId()',
  },
  template: `
    <div class="editor-details" data-type="details" [class.is-open]="open()" data-testid="details">
      <button
        type="button"
        class="editor-details-toggle"
        contenteditable="false"
        [attr.aria-expanded]="open()"
        [attr.aria-label]="open() ? text.collapse : text.expand"
        (click)="toggle()"
      ></button>
      <div tiptapNodeViewContent class="editor-details-body"></div>
    </div>
  `,
})
export class DetailsViewComponent extends AngularNodeViewComponent {
  /** Words the template chooses between. */
  readonly text = {
    collapse: $localize`Collapse section`,
    expand: $localize`Expand section`,
  };
  readonly open = signal(true);
  readonly suggestionOp = computed(() => blockSuggestion(this.node().attrs)?.op ?? null);
  readonly blockId = computed(() => (this.node().attrs['id'] as string | null) ?? null);

  private readonly changes = inject(ChangeDetectorRef);

  toggle(): void {
    this.open.update((open) => !open);
  }

  /** Opens at once: the caller goes on to put the selection inside. */
  show(): void {
    this.open.set(true);
    this.changes.detectChanges();
  }
}

/**
 * `detailsContent` as a plain container. Tiptap's own view toggles a `hidden` attribute in step with its own
 * details view; with {@link DetailsViewComponent} the CSS decides instead.
 */
export const detailsContentView: NodeViewRenderer = () => {
  const dom = document.createElement('div');
  dom.setAttribute('data-type', 'detailsContent');
  dom.className = 'editor-details-content';
  return { dom, contentDOM: dom };
};
