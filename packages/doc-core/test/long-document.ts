// The long documents the budgets are measured on: "pages" of a heading, eight paragraphs, a list and a table, with
// one live section ten pages long. 50 pages are about 21,000 words (the C18.3 yardstick); 190 pages about 80,000.
import type { Node as PMNode } from '@tiptap/pm/model';
import { getArxticSchema, markdownToDoc } from '../src/index.js';
import { SECTION } from './helpers.js';

const VOCABULARY = (
  'pricing plan seats month annual discount team starter scale enterprise support response hours feature release ' +
  'roadmap quarter growth market share competitor brief summary customer review security audit report status update ' +
  'migration database storage region latency budget forecast revenue churn retention onboarding trial upgrade invoice'
).split(' ');

/** A deterministic sentence of `n` words. */
function sentence(seed: number, n: number): string {
  let s = seed >>> 0;
  const words: string[] = [];
  for (let k = 0; k < n; k++) {
    s = (s * 1664525 + 1013904223) >>> 0;
    words.push(VOCABULARY[s % VOCABULARY.length]!);
  }
  const text = words.join(' ');
  return `${text[0]!.toUpperCase()}${text.slice(1)}.`;
}

/** Markdown of `pages` pages; the live section spans pages 21 to 30 (or the middle ten of a shorter document). */
export function longMarkdown(pages: number): string {
  const first = pages >= 30 ? 20 : Math.max(0, Math.floor(pages / 2) - 5);
  let md = '';
  for (let p = 0; p < pages; p++) {
    if (p === first) md += `<!-- live:${SECTION} -->\n\n`;
    md += `## Page ${p + 1}\n\n`;
    for (let i = 0; i < 8; i++) md += `${sentence(p * 100 + i, 48 + (i % 5))} **Note ${p}.${i}** here.\n\n`;
    md += `- ${sentence(p, 3)}\n- ${sentence(p + 1, 3)}\n\n`;
    md += `| Plan | Price | Seats |\n| --- | --- | --- |\n| Starter | $${p + 10} | 3 |\n\n`;
    if (p === first + 9) md += '<!-- /live -->\n\n';
  }
  return md;
}

const cache = new Map<number, PMNode>();

/** The document of `pages` pages (built once per run). */
export function longDocument(pages: number): PMNode {
  let d = cache.get(pages);
  if (!d) cache.set(pages, (d = getArxticSchema().nodeFromJSON(markdownToDoc(longMarkdown(pages)))));
  return d;
}
