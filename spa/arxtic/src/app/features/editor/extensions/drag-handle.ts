import { computePosition } from '@floating-ui/dom';
import { Extension, type AnyExtension } from '@tiptap/core';
import { DragHandle, defaultComputePositionConfig } from '@tiptap/extension-drag-handle';
import { Plugin, PluginKey, type PluginView } from '@tiptap/pm/state';
import type { EditorView } from '@tiptap/pm/view';

/** The handle's grip: six dots. Decorative; moving blocks by keyboard is the toolbar's and the menus' job. */
export function dragHandleElement(): HTMLElement {
  const handle = document.createElement('div');
  handle.className = 'editor-drag-handle';
  handle.setAttribute('aria-hidden', 'true');
  handle.title = $localize`Drag to move`;
  handle.innerHTML =
    '<svg viewBox="0 0 10 16" width="10" height="16" fill="currentColor"><circle cx="2" cy="2" r="1.5"/><circle cx="8" cy="2" r="1.5"/><circle cx="2" cy="8" r="1.5"/><circle cx="8" cy="8" r="1.5"/><circle cx="2" cy="14" r="1.5"/><circle cx="8" cy="14" r="1.5"/></svg>';
  return handle;
}

export const dragHandleFollowKey = new PluginKey('dragHandleFollow');

/**
 * Tiptap's drag handle, kept beside its block when the layout moves under it. The handle is placed when the pointer
 * reaches a block, so opening or closing the side panel or the outline, a resize, or a notice above the document
 * would otherwise leave it where the block was. Here the editor and every element around it are watched
 * for size changes, and a visible handle is placed again next to its block, as Tiptap places it.
 */
export function followingDragHandle(): AnyExtension[] {
  const element = dragHandleElement();
  let hovered = -1;
  const follow = Extension.create({
    name: 'dragHandleFollow',
    addProseMirrorPlugins() {
      return [
        new Plugin({
          key: dragHandleFollowKey,
          view: (view) => watchLayout(view, element, () => hovered),
        }),
      ];
    },
  });
  return [
    DragHandle.configure({
      render: () => element,
      onNodeChange: (change) => {
        hovered = (change as { pos?: number }).pos ?? -1;
      },
    }),
    follow,
  ];
}

function watchLayout(view: EditorView, handle: HTMLElement, hovered: () => number): PluginView {
  if (typeof ResizeObserver === 'undefined') return {};
  let frame: number | null = null;
  const place = () => {
    frame = null;
    const pos = hovered();
    if (view.isDestroyed || pos < 0 || handle.style.visibility === 'hidden' || !handle.isConnected)
      return;
    const dom = view.nodeDOM(pos);
    if (!(dom instanceof Element) || !view.dom.contains(dom)) return;
    void computePosition(dom, handle, defaultComputePositionConfig).then(({ x, y, strategy }) => {
      Object.assign(handle.style, { position: strategy, left: `${x}px`, top: `${y}px` });
    });
  };
  const observer = new ResizeObserver(() => {
    frame ??= requestAnimationFrame(place);
  });
  const watched = new Set<Element>();
  const observe = () => {
    for (
      let node: Element | null = view.dom;
      node && node !== document.documentElement;
      node = node.parentElement
    ) {
      if (!watched.has(node)) {
        watched.add(node);
        observer.observe(node);
      }
    }
  };
  observe();
  return {
    // The page moves the editor into its place after the view exists: watch its new surroundings too.
    update: observe,
    destroy: () => {
      observer.disconnect();
      if (frame !== null) cancelAnimationFrame(frame);
    },
  };
}
