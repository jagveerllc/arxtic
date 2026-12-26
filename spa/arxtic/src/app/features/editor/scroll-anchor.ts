/**
 * Keeps the reader's place when the editor's content is replaced (a new session's editor, C17): the first top-level
 * block still in view is remembered by its block ID with its distance from the top of the viewport, and after the
 * replacement the scroll moves so the same block is at the same place again.
 */
export function captureScrollAnchor(dom: Element | null): (next: Element | null) => void {
  const anchor = dom ? firstVisibleBlock(dom) : null;
  if (!anchor) return () => undefined;
  const top = anchor.element.getBoundingClientRect().top;
  return (next) => {
    if (!next) return;
    const element = next.querySelector(`:scope > [data-id="${CSS.escape(anchor.id)}"]`);
    if (!element) return;
    const delta = element.getBoundingClientRect().top - top;
    if (Math.abs(delta) < 1) return;
    const scroller = scrollParent(next);
    if (scroller) scroller.scrollTop += delta;
    else window.scrollBy(0, delta);
  };
}

function firstVisibleBlock(dom: Element): { id: string; element: Element } | null {
  for (const child of Array.from(dom.children)) {
    const id = child.getAttribute('data-id');
    if (id && child.getBoundingClientRect().bottom > 0) return { id, element: child };
  }
  return null;
}

/** The nearest ancestor that scrolls vertically; null when the page itself scrolls. */
function scrollParent(element: Element): HTMLElement | null {
  for (
    let node = element.parentElement;
    node && node !== document.body;
    node = node.parentElement
  ) {
    const overflow = getComputedStyle(node).overflowY;
    if ((overflow === 'auto' || overflow === 'scroll') && node.scrollHeight > node.clientHeight)
      return node;
  }
  return null;
}
