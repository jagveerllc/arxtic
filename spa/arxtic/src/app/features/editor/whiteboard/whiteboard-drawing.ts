import { Component, ElementRef, effect, inject, input } from '@angular/core';
import type { WhiteboardScene } from '@arxtic/doc-core';
import { renderWhiteboard } from './whiteboard';

/** A whiteboard's drawing: doc-core's SVG, built as nodes, never parsed from markup. */
@Component({
  selector: 'app-whiteboard-drawing',
  host: { class: 'editor-whiteboard-drawing block', '[attr.data-items]': 'scene().items.length' },
  template: '',
})
export class WhiteboardDrawing {
  readonly scene = input.required<WhiteboardScene>();

  constructor() {
    const host = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;
    effect(() => host.replaceChildren(renderWhiteboard(host.ownerDocument, this.scene())));
  }
}
