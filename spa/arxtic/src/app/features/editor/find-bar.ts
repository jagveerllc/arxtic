import {
  Component,
  DestroyRef,
  ElementRef,
  afterNextRender,
  computed,
  inject,
  input,
  output,
  signal,
  viewChild,
} from '@angular/core';
import type { Editor } from '@tiptap/core';
import { MAX_MATCHES, findState } from './extensions/find-replace';
import { EditorIconComponent } from './icons';
import { editorTick } from './toolbar/editor-toolbar';

/**
 * Find (and, for editors, replace) in the document. Enter finds the next match, Shift+Enter the previous one,
 * Escape closes the bar and returns to the document.
 */
@Component({
  selector: 'app-find-bar',
  standalone: true,
  imports: [EditorIconComponent],
  host: { class: 'editor-find-bar', role: 'search', '[attr.aria-label]': 'name' },
  template: `
    <div class="relative min-w-0">
      <label i18n class="sr-only" for="find-query">Find</label>
      <input
        #query
        id="find-query"
        class="input h-8 pr-20"
        i18n-placeholder
        placeholder="Find"
        autocomplete="off"
        [value]="term()"
        (input)="search($any($event.target).value)"
        (keydown)="onKey($event)"
        data-testid="find-query"
      />
      <span
        class="pointer-events-none absolute inset-y-0 right-2 flex items-center text-xs text-fg-3"
        aria-live="polite"
        data-testid="find-count"
      >
        {{ countLabel() }}
      </span>
    </div>
    <button
      type="button"
      class="btn btn-ghost btn-icon btn-sm"
      i18n-aria-label
      aria-label="Previous match"
      [disabled]="count() === 0"
      (click)="editor().commands.findPrevious()"
    >
      <app-editor-icon name="up" />
    </button>
    <button
      type="button"
      class="btn btn-ghost btn-icon btn-sm"
      i18n-aria-label
      aria-label="Next match"
      [disabled]="count() === 0"
      (click)="editor().commands.findNext()"
    >
      <app-editor-icon name="down" />
    </button>
    <label class="flex items-center gap-1.5 text-xs text-fg-2">
      <input
        type="checkbox"
        class="checkbox"
        [checked]="caseSensitive()"
        (change)="setCase($any($event.target).checked)"
      />
      <ng-container i18n>Match case</ng-container>
    </label>
    @if (editable()) {
      <div class="editor-find-replace flex min-w-0 items-center gap-2">
        <label i18n class="sr-only" for="find-replace">Replace with</label>
        <input
          id="find-replace"
          class="input h-8"
          i18n-placeholder
          placeholder="Replace with"
          autocomplete="off"
          [value]="replacement()"
          (input)="replacement.set($any($event.target).value)"
          (keydown.enter)="replace()"
          data-testid="find-replacement"
        />
        <button
          i18n
          type="button"
          class="btn btn-secondary btn-sm"
          [disabled]="count() === 0"
          (click)="replace()"
        >
          Replace
        </button>
        <button
          i18n
          type="button"
          class="btn btn-secondary btn-sm"
          [disabled]="count() === 0"
          (click)="replaceAll()"
          data-testid="replace-all"
        >
          All
        </button>
      </div>
    }
    <button
      type="button"
      class="editor-find-close btn btn-ghost btn-icon btn-sm"
      i18n-aria-label
      aria-label="Close find"
      (click)="close()"
    >
      <app-editor-icon name="close" />
    </button>
  `,
})
export class FindBarComponent {
  readonly name = $localize`Find in document`;
  readonly editor = input.required<Editor>();
  readonly editable = input(false);
  readonly closed = output<void>();

  private readonly queryInput = viewChild.required<ElementRef<HTMLInputElement>>('query');
  private readonly tick = editorTick(() => this.editor(), inject(DestroyRef));

  readonly term = signal('');
  readonly caseSensitive = signal(false);
  readonly replacement = signal('');

  private readonly found = computed(() => {
    this.tick();
    return findState(this.editor().state);
  });
  readonly count = computed(() => this.found()?.matches.length ?? 0);
  readonly countLabel = computed(() => {
    const found = this.found();
    if (!found?.query) return '';
    if (found.matches.length === 0) return $localize`No matches`;
    const total =
      found.matches.length >= MAX_MATCHES ? `${MAX_MATCHES}+` : String(found.matches.length);
    return `${found.index + 1} of ${total}`;
  });

  constructor() {
    afterNextRender(() => {
      // Start with the selected text, if it's a short phrase.
      const editor = this.editor();
      const { from, to, empty } = editor.state.selection;
      const selected = empty ? '' : editor.state.doc.textBetween(from, to, ' ');
      if (selected && selected.length <= 100 && !selected.includes('\n')) {
        this.search(selected);
      }
      this.focus();
    });
  }

  focus(): void {
    const input = this.queryInput().nativeElement;
    input.focus();
    input.select();
  }

  search(term: string): void {
    this.term.set(term);
    this.editor().commands.setFindQuery(term, this.caseSensitive());
  }

  setCase(caseSensitive: boolean): void {
    this.caseSensitive.set(caseSensitive);
    this.editor().commands.setFindQuery(this.term(), caseSensitive);
  }

  replace(): void {
    this.editor().commands.replaceMatch(this.replacement());
  }

  replaceAll(): void {
    this.editor().commands.replaceAllMatches(this.replacement());
  }

  onKey(event: KeyboardEvent): void {
    if (event.key === 'Enter') {
      event.preventDefault();
      if (event.shiftKey) {
        this.editor().commands.findPrevious();
      } else {
        this.editor().commands.findNext();
      }
    } else if (event.key === 'Escape') {
      event.preventDefault();
      this.close();
    }
  }

  close(): void {
    const editor = this.editor();
    editor.commands.clearFind();
    editor.commands.focus();
    this.closed.emit();
  }
}
