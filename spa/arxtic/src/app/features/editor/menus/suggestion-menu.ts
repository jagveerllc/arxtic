import {
  Component,
  ElementRef,
  afterRenderEffect,
  computed,
  input,
  signal,
  viewChild,
} from '@angular/core';
import { computePosition, flip, offset, shift } from '@floating-ui/dom';
import type { Editor } from '@tiptap/core';
import type {
  SuggestionKeyDownProps,
  SuggestionOptions,
  SuggestionProps,
} from '@tiptap/suggestion';

/** One choice in a suggestion menu. */
export interface MenuItem {
  key: string;
  label: string;
  /** A second line or a right-aligned hint (a shortcut, an email, "Document"). */
  hint?: string;
  /** A short glyph shown before the label (an emoji, `H1`). */
  glyph?: string;
  group?: string;
}

let menuSeq = 0;

/**
 * The state of one suggestion popup (the slash menu, mentions, emoji), driven by `@tiptap/suggestion` through
 * {@link render} and shown by {@link SuggestionMenuComponent}. The editor keeps the focus: arrow keys move the
 * active item, Enter or Tab picks it and Escape closes the menu. The active item is the editor's
 * `aria-activedescendant` while the menu is open.
 */
export class SuggestionMenu<T extends MenuItem> {
  readonly id = `suggestion-menu-${++menuSeq}`;
  readonly open = signal(false);
  readonly items = signal<T[]>([]);
  readonly active = signal(0);
  readonly loading = signal(false);
  readonly query = signal('');
  readonly rect = signal<DOMRect | null>(null);
  readonly activeId = computed(() =>
    this.open() && this.items().length > 0 ? `${this.id}-${this.active()}` : null
  );

  private command: ((item: T) => void) | null = null;
  private editor: Editor | null = null;

  constructor(readonly label: string) {}

  /** What the `render` option of `Suggestion(...)` returns: `render: () => menu.render()`. */
  render(): ReturnType<NonNullable<SuggestionOptions<T, T>['render']>> {
    const update = (props: SuggestionProps<T, T>) => {
      this.editor = props.editor;
      this.command = props.command;
      this.items.set(props.items);
      this.query.set(props.query);
      this.loading.set(props.loading);
      this.rect.set(props.clientRect?.() ?? null);
      this.active.update((i) => (i < props.items.length ? i : 0));
      this.describe();
    };
    return {
      onStart: (props) => {
        this.active.set(0);
        this.open.set(true);
        update(props);
      },
      onUpdate: update,
      onKeyDown: (props) => this.keyDown(props),
      onExit: () => this.close(),
    };
  }

  keyDown({ event }: SuggestionKeyDownProps): boolean {
    if (!this.open()) return false;
    const count = this.items().length;
    switch (event.key) {
      case 'ArrowDown':
        if (count === 0) return false;
        this.active.set((this.active() + 1) % count);
        this.describe();
        return true;
      case 'ArrowUp':
        if (count === 0) return false;
        this.active.set((this.active() - 1 + count) % count);
        this.describe();
        return true;
      case 'Enter':
      case 'Tab':
        // While the list is loading, the key is held: it would otherwise split the paragraph under the menu.
        if (count === 0) return this.loading();
        this.select(this.active());
        return true;
      case 'Escape':
        this.close();
        return true;
      default:
        return false;
    }
  }

  select(index: number): void {
    const item = this.items()[index];
    if (item && this.command) {
      this.command(item);
    }
  }

  close(): void {
    this.open.set(false);
    this.items.set([]);
    this.rect.set(null);
    this.describe();
  }

  /** Points the editor's `aria-activedescendant` at the active item while the menu is open. */
  private describe(): void {
    const dom = this.editor && !this.editor.isDestroyed ? this.editor.view.dom : null;
    if (!dom) return;
    const active = this.activeId();
    if (active) {
      dom.setAttribute('aria-activedescendant', active);
      dom.setAttribute('aria-controls', this.id);
    } else if (dom.getAttribute('aria-controls') === this.id) {
      dom.removeAttribute('aria-activedescendant');
      dom.removeAttribute('aria-controls');
    }
  }
}

/** The popup of a {@link SuggestionMenu}, placed under the text being typed. */
@Component({
  selector: 'app-suggestion-menu',
  standalone: true,
  template: `
    @if (menu().open()) {
      <div
        #panel
        class="menu editor-suggestion-menu"
        [id]="menu().id"
        role="listbox"
        [attr.aria-label]="menu().label"
        [attr.data-testid]="testId()"
        (mousedown)="$event.preventDefault()"
      >
        @for (item of menu().items(); track item.key; let i = $index) {
          @if (item.group && (i === 0 || menu().items()[i - 1].group !== item.group)) {
            <div class="menu-label" role="presentation">{{ item.group }}</div>
          }
          <button
            type="button"
            role="option"
            tabindex="-1"
            class="menu-item"
            [id]="menu().id + '-' + i"
            [class.menu-item-active]="i === menu().active()"
            [attr.aria-selected]="i === menu().active()"
            (mouseenter)="menu().active.set(i)"
            (click)="menu().select(i)"
          >
            @if (item.glyph) {
              <span class="editor-suggestion-glyph" aria-hidden="true">{{ item.glyph }}</span>
            }
            <span class="min-w-0 flex-1 truncate">{{ item.label }}</span>
            @if (item.hint) {
              <span class="editor-suggestion-hint truncate text-xs">{{ item.hint }}</span>
            }
          </button>
        } @empty {
          <p class="px-3 py-2 text-sm text-fg-3">
            {{ menu().loading() ? text.searching : text.none }}
          </p>
        }
      </div>
    }
  `,
})
export class SuggestionMenuComponent {
  /** Words the template chooses between. */
  readonly text = {
    searching: $localize`Searching…`,
    none: $localize`No matches`,
  };
  readonly menu = input.required<SuggestionMenu<MenuItem>>();
  readonly testId = input<string>('suggestion-menu');

  private readonly panel = viewChild<ElementRef<HTMLElement>>('panel');

  constructor() {
    afterRenderEffect(() => {
      const panel = this.panel()?.nativeElement;
      const rect = this.menu().rect();
      this.menu().items();
      this.menu().active();
      if (!panel || !rect) return;
      void computePosition({ getBoundingClientRect: () => rect }, panel, {
        strategy: 'fixed',
        placement: 'bottom-start',
        middleware: [offset(6), flip({ padding: 8 }), shift({ padding: 8 })],
      }).then(({ x, y }) => {
        panel.style.left = `${x}px`;
        panel.style.top = `${y}px`;
      });
      panel.querySelector('[aria-selected="true"]')?.scrollIntoView?.({ block: 'nearest' });
    });
  }
}
