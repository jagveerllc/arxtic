// Import must stay roughly linear: the collab service parses Markdown from users (up to 2 MiB). Before these
// fixes, 400 pages took 9 s and 40 KB of crafted openers 11 to 14 s.
import { describe, expect, it } from 'vitest';
import { buildProjection, getArxticSchema, markdownToDoc } from '../src/index.js';
import { SECTION } from './helpers.js';
import { scaledBudget } from './yardstick.js';

/** The best of three runs: a load spike from another process can only make one run slower. */
const best = (run: () => unknown) => {
  let shortest = Infinity;
  for (let k = 0; k < 3; k++) {
    const t = performance.now();
    run();
    shortest = Math.min(shortest, performance.now() - t);
  }
  return shortest;
};
const time = (md: string) => best(() => markdownToDoc(md));

const words = 'the quick brown fox jumps over a lazy dog while pricing tables change every week'.split(' ');
const sentence = (n: number) => `${Array.from({ length: n }, (_, i) => words[(i * 7 + n) % words.length]).join(' ')}.`;

function pages(n: number): string {
  let md = '';
  for (let p = 0; p < n; p++) {
    if (p === Math.floor(n / 2)) md += `<!-- live:${SECTION} -->\n\n`;
    md += `## Page ${p}\n\n`;
    for (let i = 0; i < 8; i++) md += `${sentence(40 + i)}\n\n`;
    md += '- one item here\n- two items here\n\n| Plan | Price | Seats |\n| --- | --- | --- |\n| Starter | $12 | 3 |\n\n';
    if (p === Math.floor(n / 2) + 2) md += '<!-- /live -->\n\n';
  }
  return md;
}

/** About 40 KB of each: what used to make a tokenizer scan the rest of the document again and again. */
const crafted: Record<string, string> = {
  'unclosed live markers': `<!-- live:${SECTION} -->\ntext\n\n`.repeat(800),
  'stray live closers': '<!-- /live -->\n'.repeat(2700),
  'unclosed details': '<details>\ntext\n\n'.repeat(2500),
  'nested details': `${'<details>\n'.repeat(2000)}${'</details>\n'.repeat(2000)}`,
  'alert lines': '> [!NOTE]\n'.repeat(4000),
  'unclosed fences': '```mermaid\nx\n'.repeat(3000),
  'task lines': '- [ ] task\n'.repeat(4000),
  'pipe lines': '| a | b |\ntext\n\n'.repeat(2500),
  'unclosed <u>': '<u>'.repeat(10000),
  'unclosed ==': '== a '.repeat(8000),
  'unclosed @[': '@[a '.repeat(10000),
  'unclosed emphasis after tags': '< a *'.repeat(8000),
  'unclosed strikethrough after tags': '< a ~~'.repeat(7000),
  'unclosed underscores after tags': '< a _'.repeat(8000),
};

/** Ordinary paragraphs of about `length` characters: the yardstick, measured under the same machine load. */
const plain = (length: number) => {
  const unit = 'The quick brown fox jumps over the lazy dog, and the price is twelve dollars a month.\n\n';
  return unit.repeat(Math.ceil(length / unit.length));
};

// Bounds are relative to ordinary text measured in the same run, because this machine is shared (its load
// average reached 56 during these runs); quadratic behaviour would be over 100 times slower at 40 KB. The
// absolute bounds are only a backstop. Idle, 400 pages take about 300 ms and every crafted input under 250 ms.
describe('import time', () => {
  it('is linear on a long ordinary document: 400 pages', () => {
    time(pages(5)); // warm up
    const md = pages(400);
    expect(md.length).toBeGreaterThan(750_000);
    const yardstick = time(plain(md.length));
    const elapsed = time(md);
    expect(elapsed).toBeLessThan(Math.max(yardstick, 50) * 5);
    expect(elapsed).toBeLessThan(scaledBudget(3000));
  });

  it.each(Object.entries(crafted))('is fast on crafted input: %s', (_name, md) => {
    time(md.slice(0, 2000));
    const yardstick = time(plain(md.length));
    const elapsed = time(md);
    expect(elapsed).toBeLessThan(Math.max(yardstick, 20) * 25);
    expect(elapsed).toBeLessThan(scaledBudget(3000));
  });

  it('grows linearly on crafted input', () => {
    const base = '<!-- live:x -->\n<details>\n> [!NOTE]\n< a *== @[a <u>\n\n';
    time(base.repeat(100));
    const small = time(base.repeat(500));
    const large = time(base.repeat(4000));
    // Eight times the input: quadratic would be about 64 times the time.
    expect(large).toBeLessThan(Math.max(small, 10) * 20);
  });
});

// The collab service writes every stored document as Markdown, for everyone on its one event loop. 60,000 characters
// of the first of these in a table cell took over a minute.
describe('export time', () => {
  const length = 60_000;
  const text = (content: string, ...marks: string[]) => ({ type: 'text', text: content, marks: marks.map((type) => ({ type })) });
  const paragraph = (...content: unknown[]) => ({ type: 'paragraph', content });
  const table = (content: string) => ({
    type: 'table',
    content: [
      { type: 'tableRow', content: [{ type: 'tableHeader', content: [paragraph(text('Plan'))] }] },
      ...Array.from({ length: 50 }, () => ({ type: 'tableRow', content: [{ type: 'tableCell', content: [paragraph(text('Pro'))] }] })),
      { type: 'tableRow', content: [{ type: 'tableCell', content: [paragraph(text(content))] }] },
    ],
  });
  const places: Record<string, (content: string) => unknown> = {
    'a paragraph': (content) => paragraph(text(content)),
    'bold text': (content) => paragraph(text('Now '), text(content, 'bold'), text(' then')),
    'a code block': (content) => ({ type: 'codeBlock', content: [text(content)] }),
    'a table cell': table,
    'a summary': (content) => ({
      type: 'details',
      content: [
        { type: 'detailsSummary', content: [text(content)] },
        { type: 'detailsContent', content: [paragraph(text('x'))] },
      ],
    }),
  };

  it.each(Object.entries(places))('is fast whatever is repeated in %s', (_name, place) => {
    for (const unit of ['&', ' ', '\n', ' \n', '\u00a0', '<', '*', '[', '`', '~~', 'a@']) {
      const doc = getArxticSchema().nodeFromJSON({ type: 'doc', content: [place(`a${unit.repeat(length / unit.length)}b`)] });
      doc.check();
      expect(best(() => buildProjection(doc)), JSON.stringify(unit)).toBeLessThan(scaledBudget(1000));
    }
  });
});
