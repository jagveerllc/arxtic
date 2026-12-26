import { Component, input, output } from '@angular/core';
import type { OutlineEntry } from './document-io';
import { EditorIconComponent } from './icons';
import { counted } from '@/shared/utils/words';

/** The table of contents: the document's headings, indented by level. Choosing one scrolls to it. */
@Component({
  selector: 'app-document-outline',
  standalone: true,
  imports: [EditorIconComponent],
  host: {
    class: 'editor-outline',
    role: 'navigation',
    '[attr.aria-label]': 'name',
    '(keydown.escape)': 'closed.emit()',
  },
  template: `
    <div class="mb-2 flex items-center justify-between">
      <h2 i18n class="editor-outline-title">Outline</h2>
      <button
        type="button"
        class="btn btn-ghost btn-sm btn-icon"
        i18n-aria-label
        aria-label="Close outline"
        (click)="closed.emit()"
      >
        <app-editor-icon name="close" />
      </button>
    </div>
    @if (entries().length === 0) {
      <p i18n class="px-3 text-xs text-fg-3">Headings you add show up here.</p>
    } @else {
      <ol data-testid="outline">
        @for (entry of entries(); track $index) {
          <li>
            <button
              type="button"
              class="editor-outline-item"
              [attr.data-level]="entry.level"
              [class.is-current]="entry.pos === current()"
              [attr.aria-current]="entry.pos === current() ? 'location' : null"
              (click)="selected.emit(entry)"
            >
              {{ entry.text }}
            </button>
          </li>
        }
      </ol>
    }
    <p class="editor-outline-count" data-testid="word-count">
      {{ counted.words(words()) }}
    </p>
  `,
})
export class DocumentOutlineComponent {
  readonly name = $localize`Outline`;
  readonly counted = counted;
  readonly entries = input.required<OutlineEntry[]>();
  readonly words = input(0);
  /** The heading the caret is under, by position. */
  readonly current = input<number | null>(null);
  readonly selected = output<OutlineEntry>();
  readonly closed = output<void>();
}
