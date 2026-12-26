/**
 * The toolbar pattern: one Tab stop, and Left and Right (Home, End) move between the controls marked
 * `data-toolbar-item`. Call {@link RovingToolbar.normalize} after the controls change.
 */
export class RovingToolbar {
  private current = 0;

  constructor(private readonly element: () => HTMLElement | undefined) {}

  private items(): HTMLElement[] {
    const root = this.element();
    return root
      ? Array.from(root.querySelectorAll<HTMLElement>('[data-toolbar-item]')).filter(
          (el) => !(el as HTMLButtonElement).disabled
        )
      : [];
  }

  /** One control is tabbable: the last one focused, or the first. */
  normalize(): void {
    const items = this.items();
    if (this.current >= items.length) this.current = 0;
    items.forEach((el, i) => el.setAttribute('tabindex', i === this.current ? '0' : '-1'));
  }

  focusFirst(): void {
    this.current = 0;
    this.normalize();
    this.items()[0]?.focus();
  }

  onKeydown(event: KeyboardEvent): void {
    const items = this.items();
    const index = items.indexOf(event.target as HTMLElement);
    if (index === -1) return;
    // A select uses the arrow keys itself.
    if (
      event.target instanceof HTMLSelectElement &&
      (event.key === 'ArrowUp' || event.key === 'ArrowDown')
    )
      return;
    let next: number;
    switch (event.key) {
      case 'ArrowRight':
        next = (index + 1) % items.length;
        break;
      case 'ArrowLeft':
        next = (index - 1 + items.length) % items.length;
        break;
      case 'Home':
        next = 0;
        break;
      case 'End':
        next = items.length - 1;
        break;
      default:
        this.current = index;
        return;
    }
    event.preventDefault();
    this.current = next;
    this.normalize();
    items[next]?.focus();
  }

  onFocusin(event: FocusEvent): void {
    const index = this.items().indexOf(event.target as HTMLElement);
    if (index !== -1 && index !== this.current) {
      this.current = index;
      this.normalize();
    }
  }
}
