import { Component, DestroyRef, computed, inject, input, output } from '@angular/core';
import type { Editor } from '@tiptap/core';
import { isAllowedHref } from '@arxtic/doc-core';
import { NodeSelection, type EditorState } from '@tiptap/pm/state';
import { TiptapBubbleMenuDirective } from 'ngx-tiptap';
import { EditorIconComponent } from '../icons';
import { CommentsStore } from '../comments/comments.store';
import { canKeepSelectionCurrent, keepSelectionCurrent } from '../live-sections/keep-current';
import { editorTick } from '../toolbar/editor-toolbar';

type Mark = 'bold' | 'italic' | 'underline' | 'strike' | 'code' | 'highlight';

const MARKS: { key: Mark; label: string; glyph: string }[] = [
  { key: 'bold', label: $localize`Bold`, glyph: 'B' },
  { key: 'italic', label: $localize`Italic`, glyph: 'I' },
  { key: 'underline', label: $localize`Underline`, glyph: 'U' },
  { key: 'strike', label: $localize`Strikethrough`, glyph: 'S' },
  { key: 'code', label: $localize`Inline code`, glyph: '‹›' },
  { key: 'highlight', label: $localize`Highlight`, glyph: 'H' },
];

function inCode(state: EditorState): boolean {
  return state.selection.$from.parent.type.spec.code === true;
}

/** The formatting menu over selected text. */
export function showSelectionMenu({
  editor,
  state,
}: {
  editor: Editor;
  state: EditorState;
}): boolean {
  const { selection } = state;
  return (
    editor.isEditable &&
    editor.isFocused &&
    !selection.empty &&
    !(selection instanceof NodeSelection) &&
    !inCode(state) &&
    state.doc.textBetween(selection.from, selection.to).trim().length > 0
  );
}

/** The link bar when the caret is inside a link. */
export function showLinkMenu({ editor, state }: { editor: Editor; state: EditorState }): boolean {
  return editor.isEditable && editor.isFocused && state.selection.empty && editor.isActive('link');
}

/**
 * The menus that float over the document for editors: formatting for a selection, and the link bar (open, edit,
 * remove) when the caret is in a link. The editor keeps the focus; the toolbar has the same commands for the
 * keyboard (Alt+F10).
 */
@Component({
  selector: 'app-selection-menu',
  standalone: true,
  imports: [TiptapBubbleMenuDirective, EditorIconComponent],
  template: `
    <div
      tiptapBubbleMenu
      [editor]="editor()"
      pluginKey="selectionMenu"
      [shouldShow]="showSelection"
      [options]="{ placement: 'top', offset: 8, flip: true, shift: { padding: 8 } }"
      class="editor-bubble"
      role="toolbar"
      i18n-aria-label
      aria-label="Format selection"
      data-testid="selection-menu"
      (mousedown)="$event.preventDefault()"
    >
      @for (mark of marks; track mark.key) {
        <button
          type="button"
          tabindex="-1"
          class="tb-btn tb-mark"
          [class]="'tb-mark-' + mark.key"
          [attr.aria-label]="mark.label"
          [attr.aria-pressed]="active()[mark.key]"
          (click)="toggle(mark.key)"
        >
          {{ mark.glyph }}
        </button>
      }
      <button
        type="button"
        tabindex="-1"
        class="tb-btn"
        i18n-aria-label
        aria-label="Link"
        [attr.aria-pressed]="active()['link']"
        (click)="openLink.emit()"
      >
        <app-editor-icon name="link" />
      </button>
      @if (comments?.canComment()) {
        <span class="tb-sep" aria-hidden="true"></span>
        <button
          type="button"
          tabindex="-1"
          class="tb-btn"
          i18n-aria-label
          aria-label="Comment"
          i18n-title
          title="Comment (Mod+Alt+M)"
          aria-keyshortcuts="Control+Alt+M Meta+Alt+M"
          (click)="comments?.startDraft()"
          data-testid="comment-selection"
        >
          <app-editor-icon name="comment" />
        </button>
      }
      @if (canKeepCurrent()) {
        <span class="tb-sep" aria-hidden="true"></span>
        <button
          i18n
          type="button"
          tabindex="-1"
          class="tb-btn tb-text live-keep-current"
          (click)="keepCurrent()"
          data-testid="keep-current"
        >
          Keep this current
        </button>
      }
    </div>
    <div
      tiptapBubbleMenu
      [editor]="editor()"
      pluginKey="linkMenu"
      [shouldShow]="showLink"
      [options]="{ placement: 'bottom-start', offset: 6, flip: true, shift: { padding: 8 } }"
      class="editor-bubble editor-link-bar"
      data-testid="link-menu"
      (mousedown)="$event.preventDefault()"
    >
      @if (href(); as link) {
        <a
          class="editor-link-bar-href"
          [href]="link"
          target="_blank"
          rel="noopener noreferrer nofollow"
          >{{ link }}</a
        >
      }
      <button
        type="button"
        tabindex="-1"
        class="tb-btn"
        i18n-aria-label
        aria-label="Edit link"
        (click)="openLink.emit()"
      >
        <app-editor-icon name="edit" />
      </button>
      <button
        type="button"
        tabindex="-1"
        class="tb-btn"
        i18n-aria-label
        aria-label="Remove link"
        (click)="unlink()"
      >
        <app-editor-icon name="unlink" />
      </button>
    </div>
  `,
})
export class SelectionMenuComponent {
  readonly comments = inject(CommentsStore, { optional: true });
  readonly editor = input.required<Editor>();
  readonly openLink = output<void>();

  readonly marks = MARKS;
  readonly showSelection = showSelectionMenu;
  readonly showLink = showLinkMenu;
  private readonly tick = editorTick(() => this.editor(), inject(DestroyRef));

  readonly active = computed(() => {
    this.tick();
    const e = this.editor();
    return Object.fromEntries(
      [...MARKS.map((m) => m.key), 'link'].map((k) => [k, e.isActive(k)])
    ) as Record<string, boolean>;
  });

  /** Live sections: the selected blocks can become one. */
  readonly canKeepCurrent = computed(() => {
    this.tick();
    return canKeepSelectionCurrent(this.editor());
  });

  readonly href = computed(() => {
    this.tick();
    const href = this.editor().getAttributes('link')['href'];
    // Any client can write through Yjs: only hrefs the schema allows are offered (CONTRACTS C2).
    return typeof href === 'string' && isAllowedHref(href) ? href : '';
  });

  toggle(mark: Mark): void {
    const chain = this.editor().chain().focus();
    const commands = {
      bold: () => chain.toggleBold(),
      italic: () => chain.toggleItalic(),
      underline: () => chain.toggleUnderline(),
      strike: () => chain.toggleStrike(),
      code: () => chain.toggleCode(),
      highlight: () => chain.toggleHighlight(),
    };
    commands[mark]().run();
  }

  keepCurrent(): void {
    keepSelectionCurrent(this.editor());
  }

  unlink(): void {
    this.editor().chain().focus().extendMarkRange('link').unsetLink().run();
  }
}
