import { pageTheme, type PageTheme } from '@/core/config';
import { diagramSanitizer, localDiagramSource, mermaidSettings } from './diagram-svg';

export type Mermaid = (typeof import('mermaid'))['default'];

let mermaidLoad: Promise<Mermaid> | null = null;
let mermaidTheme: PageTheme | null = null;

/** What a diagram goes through around Mermaid: its source made local before drawing, its SVG sanitized after. */
export interface DiagramTools {
  localSource: (source: string) => string;
  sanitize: (svg: string) => DocumentFragment;
}

let toolsLoad: Promise<DiagramTools> | null = null;

/**
 * Mermaid, loaded on first use (it is large, and most documents have no diagram) and set to the strict security
 * level: no scripts or click handlers, labels sanitized. Nothing in a diagram loads from elsewhere: labels can't
 * hold media or styles (`MERMAID_LABELS`), and a diagram's `%%{init}%%` can't set CSS (`MERMAID_SECURE`). It runs
 * under the page's CSP without `unsafe-eval`. Its settings follow the page's theme: they are set again when it changed.
 */
export async function loadMermaid(): Promise<Mermaid> {
  mermaidLoad ??= import('mermaid').then(({ default: mermaid }) => mermaid);
  const mermaid = await mermaidLoad;
  const theme = pageTheme();
  if (mermaidTheme !== theme) {
    mermaid.initialize(mermaidSettings(theme));
    mermaidTheme = theme;
  }
  return mermaid;
}

/**
 * The diagram tools, loaded with Mermaid on first use: DOMPurify for the second pass over the SVG
 * (`diagramSanitizer`), and js-yaml to read shape data as Mermaid does (`localDiagramSource`).
 */
export function loadDiagramTools(): Promise<DiagramTools> {
  toolsLoad ??= Promise.all([import('dompurify'), import('js-yaml')]).then(
    ([{ default: purify }, yaml]) => ({
      sanitize: diagramSanitizer(purify),
      localSource: (source: string) => localDiagramSource(source, yaml),
    })
  );
  return toolsLoad;
}
