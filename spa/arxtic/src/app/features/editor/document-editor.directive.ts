import { DestroyRef, Directive, effect, inject, untracked } from '@angular/core';
import type { Editor, EditorEvents } from '@tiptap/core';
import { TiptapEditorDirective } from 'ngx-tiptap';

/**
 * ngx-tiptap's editor directive, without its form-control output: the base directive serializes the whole document
 * (`getHTML()`) on every change for `ngModel`, which a collaborative document doesn't use and a long one can't
 * afford on every keystroke. Content lives in Yjs; this only mounts the editor.
 *
 * It also mounts a new editor when the input changes (the base mounts once): the page replaces its editor in place
 * when it replaces its collab session (a reader's reconnect, or a level change, C17), so the page around it stays.
 */
@Directive({
  selector: '[appDocumentEditor][editor]',
  standalone: true,
})
export class DocumentEditorDirective extends TiptapEditorDirective {
  private mounted: Editor | null = null;

  constructor() {
    super();
    effect(() => {
      const editor = this.editor();
      untracked(() => this.mount(editor));
    });
    inject(DestroyRef).onDestroy(() => this.release());
  }

  protected override handleChange = ({ transaction }: EditorEvents['transaction']) => {
    if (transaction.docChanged) {
      this.changeDetectorRef.markForCheck();
    }
  };

  private readonly markForCheck = () => this.changeDetectorRef.markForCheck();
  private readonly touched = () => this.onTouched();

  override ngOnInit(): void {
    this.mount(this.editor());
  }

  /** The effect above follows the input. The base would mount the new editor a second time. */
  // eslint-disable-next-line @angular-eslint/no-empty-lifecycle-method
  override ngOnChanges(): void {}

  /** Moves the editor's view into this element, in place of the one shown before. */
  private mount(editor: Editor | null | undefined): void {
    if (!editor || editor === this.mounted || editor.isDestroyed) return;
    this.release();
    const host = this.elRef.nativeElement as HTMLElement;
    // The editor starts in a detached element of its own (or this one): its view moves here.
    const from = editor.options.element;
    if (from instanceof Element && from !== host)
      host.replaceChildren(...Array.from(from.childNodes));
    editor.setOptions({ element: host });
    editor.on('blur', this.touched);
    editor.on('update', this.handleChange);
    editor.on('selectionUpdate', this.markForCheck);
    this.mounted = editor;
  }

  private release(): void {
    const editor = this.mounted;
    if (!editor) return;
    editor.off('blur', this.touched);
    editor.off('update', this.handleChange);
    editor.off('selectionUpdate', this.markForCheck);
    this.mounted = null;
  }
}
