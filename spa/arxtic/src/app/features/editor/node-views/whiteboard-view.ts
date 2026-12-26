import { Component, computed, inject } from '@angular/core';
import { AngularNodeViewComponent } from 'ngx-tiptap';
import { blockSuggestion, parseWhiteboard } from '@arxtic/doc-core';
import { EDITOR_EDITABLE } from './editable';
import { openWhiteboard } from '../whiteboard/whiteboard';
import { WhiteboardDrawing } from '../whiteboard/whiteboard-drawing';

/**
 * `whiteboard {scene}`: the drawing, and for editors an
 * "Edit whiteboard" button (or a double click) that opens the page's whiteboard editor. The scene is read from
 * `node()` each time, never ngx-tiptap's `attrs`, which keeps stale values.
 */
@Component({
  selector: 'app-whiteboard-view',
  imports: [WhiteboardDrawing],
  host: {
    class: 'editor-node editor-node-whiteboard',
    '[attr.data-suggestion-op]': 'suggestionOp()',
    '[attr.data-id]': 'blockId()',
  },
  template: `
    <figure
      class="editor-whiteboard"
      contenteditable="false"
      [class.is-selected]="selected()"
      data-testid="whiteboard"
    >
      <app-whiteboard-drawing [scene]="scene()" (dblclick)="edit()" />
      @if (editable()) {
        <button
          i18n
          type="button"
          class="editor-node-action"
          (click)="edit()"
          data-testid="whiteboard-edit"
        >
          Edit whiteboard
        </button>
      }
    </figure>
  `,
})
export class WhiteboardViewComponent extends AngularNodeViewComponent {
  readonly scene = computed(() => parseWhiteboard(this.node().attrs['scene']));
  readonly suggestionOp = computed(() => blockSuggestion(this.node().attrs)?.op ?? null);
  readonly blockId = computed(() => (this.node().attrs['id'] as string | null) ?? null);
  private readonly editableNow = inject(EDITOR_EDITABLE, { optional: true });
  /** Follows the page (the first sync, a switch to read-only); without the page, the editor's setting. */
  readonly editable = computed(() => this.editableNow?.() ?? this.editor().isEditable);

  edit(): void {
    const id = this.blockId();
    if (id && this.editable()) openWhiteboard(this.editor(), id);
  }
}
