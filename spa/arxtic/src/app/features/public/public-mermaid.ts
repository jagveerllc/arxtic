import { DestroyRef, effect, inject, untracked } from '@angular/core';
import { PageThemeService } from '@/core/config';
import { loadDiagramTools, loadMermaid } from '@/features/editor/node-views/mermaid';

/** Draws Mermaid sources; tests replace it. */
export interface DiagramRenderer {
  render(id: string, source: string): Promise<DocumentFragment>;
}

let loading: Promise<DiagramRenderer> | null = null;
let seq = 0;

/**
 * Mermaid and the diagram tools, loaded on the first diagram (they're large, and most pages have none), with the
 * editor's settings: the strict security level, the page's theme, labels without media or styles, `%%{init}%%` unable
 * to set CSS, image shapes removed from the source, and the SVG sanitized again so nothing in it loads from elsewhere.
 * Nodes are inserted, never markup parsed again.
 */
export function loadDiagramRenderer(): Promise<DiagramRenderer> {
  loading ??= Promise.all([loadMermaid(), loadDiagramTools()]).then(([, tools]) => ({
    async render(id: string, source: string) {
      try {
        // Asked again for each diagram: its settings follow the page's theme.
        const { svg } = await (await loadMermaid()).render(id, tools.localSource(source));
        return tools.sanitize(svg);
      } finally {
        // Mermaid leaves its scratch element behind when a diagram fails.
        globalThis.document?.getElementById(`d${id}`)?.remove();
      }
    },
  }));
  return loading;
}

/**
 * Draws every figure under `root` that a renderer marked (`figure.public-mermaid[data-rendered=pending]`). A diagram
 * that can't be drawn shows its source as text.
 */
export async function renderDiagrams(
  root: HTMLElement,
  load: () => Promise<DiagramRenderer> = loadDiagramRenderer
): Promise<void> {
  const figures = Array.from(
    root.querySelectorAll<HTMLElement>('figure.public-mermaid[data-rendered="pending"]')
  );
  if (figures.length === 0) return;
  let renderer: DiagramRenderer;
  try {
    renderer = await load();
  } catch {
    figures.forEach(showSource);
    return;
  }
  for (const figure of figures) {
    figure.dataset['rendered'] = 'drawing';
    try {
      const svg = await renderer.render(
        `arx-public-mermaid-${++seq}`,
        figure.dataset['source'] ?? ''
      );
      figure.replaceChildren(svg);
      figure.dataset['rendered'] = 'true';
    } catch {
      showSource(figure);
    }
  }
}

/**
 * Draws the diagrams under `host()` again when the page's theme changes: their colours are part of the SVG. Called
 * where a component is constructed.
 */
export function redrawDiagramsOnThemeChange(host: () => HTMLElement | undefined): void {
  const { theme } = inject(PageThemeService);
  let drawn = theme();
  let alive = true;
  inject(DestroyRef).onDestroy(() => (alive = false));
  effect(() => {
    const now = theme();
    if (now === drawn) return;
    drawn = now;
    const root = untracked(host);
    if (!root || !alive) return;
    for (const figure of root.querySelectorAll<HTMLElement>(
      'figure.public-mermaid[data-rendered="true"]'
    ))
      figure.dataset['rendered'] = 'pending';
    void renderDiagrams(root);
  });
}

function showSource(figure: HTMLElement): void {
  const pre = figure.ownerDocument.createElement('pre');
  pre.textContent = figure.dataset['source'] ?? '';
  figure.replaceChildren(pre);
  figure.setAttribute('aria-label', $localize`Diagram (couldn't be drawn)`);
  figure.dataset['rendered'] = 'error';
}
