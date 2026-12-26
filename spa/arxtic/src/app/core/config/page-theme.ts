import { DOCUMENT, DestroyRef, Injectable, inject, signal } from '@angular/core';

export type PageTheme = 'light' | 'dark';

/** The theme the page is painted in: `<html data-theme>`, which the branding code sets before the app starts. */
export function pageTheme(document: Document = globalThis.document): PageTheme {
  return document.documentElement.dataset['theme'] === 'light' ? 'light' : 'dark';
}

/**
 * The page's theme as a signal, for what can't take its colours from CSS (Mermaid's drawings). It follows the theme
 * picker in the footer and, on System, the computer's setting.
 */
@Injectable({ providedIn: 'root' })
export class PageThemeService {
  private readonly document = inject(DOCUMENT);
  private readonly current = signal<PageTheme>(pageTheme(this.document));
  readonly theme = this.current.asReadonly();

  constructor() {
    const observer = new MutationObserver(() => this.current.set(pageTheme(this.document)));
    observer.observe(this.document.documentElement, { attributeFilter: ['data-theme'] });
    inject(DestroyRef).onDestroy(() => observer.disconnect());
  }
}
