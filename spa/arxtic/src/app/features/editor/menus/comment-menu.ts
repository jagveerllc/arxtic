import { Component, inject, input } from '@angular/core';
import type { Editor } from '@tiptap/core';
import { NodeSelection, type EditorState } from '@tiptap/pm/state';
import { TiptapBubbleMenuDirective } from 'ngx-tiptap';
import { CommentsStore } from '../comments/comments.store';
import { EditorIconComponent } from '../icons';

/** "Comment" over text selected in a read-only document (Comment access): the editing menu isn't there. */
export function showCommentMenu({
  editor,
  state,
}: {
  editor: Editor;
  state: EditorState;
}): boolean {
  const { selection } = state;
  return (
    !editor.isEditable &&
    !selection.empty &&
    !(selection instanceof NodeSelection) &&
    state.doc.textBetween(selection.from, selection.to).trim().length > 0
  );
}

/**
 * The menu over a selection for people who can comment but not edit (C19): one button, which starts a comment on the
 * selected text. Editors have the same button in their selection menu; everyone has Mod+Alt+M.
 */
@Component({
  selector: 'app-comment-menu',
  standalone: true,
  imports: [TiptapBubbleMenuDirective, EditorIconComponent],
  template: `
    <div
      tiptapBubbleMenu
      [editor]="editor()"
      pluginKey="commentMenu"
      [shouldShow]="show"
      [options]="{ placement: 'top', offset: 8, flip: true, shift: { padding: 8 } }"
      class="editor-bubble"
      role="toolbar"
      i18n-aria-label
      aria-label="Selection"
      data-testid="comment-menu"
      (mousedown)="$event.preventDefault()"
    >
      <button
        type="button"
        class="tb-btn tb-text"
        aria-keyshortcuts="Control+Alt+M Meta+Alt+M"
        (click)="comments.startDraft()"
        data-testid="comment-selection"
      >
        <app-editor-icon name="comment" />
        <ng-container i18n>Comment</ng-container>
      </button>
    </div>
  `,
})
export class CommentMenuComponent {
  readonly comments = inject(CommentsStore);
  readonly editor = input.required<Editor>();
  readonly show = showCommentMenu;
}
