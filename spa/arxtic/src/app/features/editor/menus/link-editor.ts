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
import { autoUpdate, computePosition, flip, offset, shift } from '@floating-ui/dom';
import { posToDOMRect, type Editor } from '@tiptap/core';
import { isAllowedHref } from '@arxtic/doc-core';
import { DialogFocusDirective } from '@jagveerllc/platform/ui';

/**
 * What someone typed as a link target, as an href the document accepts (CONTRACTS C2: http, https, mailto,
 * arxtic-* and #fragment), or null. A bare domain or address gets `https://` or `mailto:`.
 */
export function normalizeHref(raw: string): string | null {
  const value = raw.trim();
  if (!value) return null;
  let href = value;
  if (!/^[a-z][a-z0-9+.-]*:/i.test(value) && !value.startsWith('#')) {
    href = /^[^\s@/]+@[^\s@/]+\.[^\s@/]+$/.test(value)
      ? `mailto:${value}`
      : `https://${value.replace(/^\/+/, '')}`;
  }
  return isAllowedHref(href) ? href : null;
}

/**
 * The link popover (Mod+K, the toolbar's and the selection menu's Link): a URL for the selected text, or text and a
 * URL when nothing is selected. Placed under the selection; Escape or a click outside closes it.
 */
@Component({
  selector: 'app-link-editor',
  standalone: true,
  imports: [DialogFocusDirective],
  template: `
    <div class="fixed inset-0 z-40" (mousedown)="close.emit()" aria-hidden="true"></div>
    <form
      #panel
      appDialogFocus
      (escaped)="close.emit()"
      class="editor-link-editor"
      role="dialog"
      i18n-aria-label
      aria-label="Link"
      (submit)="$event.preventDefault(); apply()"
      data-testid="link-editor"
    >
      @if (needsText()) {
        <label i18n class="label" for="link-text">Text</label>
        <input
          id="link-text"
          class="input mb-2"
          [value]="text()"
          (input)="text.set($any($event.target).value)"
        />
      }
      <label i18n class="label" for="link-href">Link</label>
      <input
        id="link-href"
        class="input"
        i18n-placeholder
        placeholder="https://… or #heading"
        autocomplete="off"
        autofocus
        [value]="href()"
        (input)="href.set($any($event.target).value); invalid.set(false)"
        [attr.aria-invalid]="invalid()"
        aria-describedby="link-error"
        data-testid="link-href"
      />
      @if (invalid()) {
        <p i18n id="link-error" class="field-error">
          Use an http, https or mailto link, or a #heading in this document.
        </p>
      }
      <div class="mt-3 flex items-center justify-end gap-2">
        @if (existing()) {
          <button i18n type="button" class="btn btn-ghost btn-sm mr-auto" (click)="remove()">
            Remove link
          </button>
        }
        <button i18n type="button" class="btn btn-ghost btn-sm" (click)="close.emit()">
          Cancel
        </button>
        <button
          i18n
          type="submit"
          class="btn btn-primary btn-sm"
          [disabled]="!canApply()"
          data-testid="link-apply"
        >
          Apply
        </button>
      </div>
    </form>
  `,
})
export class LinkEditorComponent {
  readonly editor = input.required<Editor>();
  readonly close = output<void>();

  private readonly panel = viewChild.required<ElementRef<HTMLElement>>('panel');
  readonly href = signal('');
  readonly text = signal('');
  readonly invalid = signal(false);
  readonly canApply = computed(() => this.href().trim().length > 0);

  /** The selection is in a link: the popover edits it. Read once, when the popover opens. */
  readonly existing = computed(() => this.editor().isActive('link'));
  /** Nothing is selected and there's no link here: the popover asks for the text too. */
  readonly needsText = computed(() => this.editor().state.selection.empty && !this.existing());

  constructor() {
    const destroy = inject(DestroyRef);
    afterNextRender(() => {
      const editor = this.editor();
      this.href.set((editor.getAttributes('link')['href'] as string | undefined) ?? '');
      const panel = this.panel().nativeElement;
      const selection = {
        contextElement: editor.view.dom,
        getBoundingClientRect: () => {
          const { from, to } = editor.state.selection;
          return posToDOMRect(editor.view, from, to);
        },
      };
      // Reposition on rotation, scrolling and size changes such as an inline validation error.
      const update = () => {
        if (editor.isDestroyed) return;
        void computePosition(selection, panel, {
          strategy: 'fixed',
          placement: 'bottom-start',
          middleware: [offset(8), flip({ padding: 8 }), shift({ padding: 8, crossAxis: true })],
        }).then(({ x, y }) => {
          panel.style.left = `${x}px`;
          panel.style.top = `${y}px`;
        });
      };
      destroy.onDestroy(autoUpdate(selection, panel, update));
    });
  }

  apply(): void {
    const href = normalizeHref(this.href());
    if (!href) {
      this.invalid.set(true);
      return;
    }
    const editor = this.editor();
    if (this.needsText()) {
      const text = this.text().trim() || href;
      editor
        .chain()
        .focus()
        .insertContent({ type: 'text', text, marks: [{ type: 'link', attrs: { href } }] })
        .run();
    } else {
      editor.chain().focus().extendMarkRange('link').setLink({ href }).run();
    }
    this.close.emit();
  }

  remove(): void {
    this.editor().chain().focus().extendMarkRange('link').unsetLink().run();
    this.close.emit();
  }
}
