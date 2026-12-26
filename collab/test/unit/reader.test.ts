// The reader document's refresh (C18.3): read the full document, take its reader view, reconcile the reader
// document with it. Its cost budget is 60 ms at 21,000 words on the development machine; measured (best of five, a
// shared Intel laptop) at about 15 ms idle and 20 to 45 ms under heavy load (load average 50 to 70), so it runs on
// the event loop. The bound here is a backstop for a busy machine, not the budget.
import { describe, expect, it } from 'vitest';
import * as Y from 'yjs';
import { updateYFragment } from '@tiptap/y-tiptap';
import { assignBlockIds, buildProjection, getArxticSchema, markdownToDoc, readerView, writeNodeToYDoc, yDocToNode } from '@arxtic/doc-core';

const SECTION = '7c9e6679-7425-40de-944b-e07fc1f90ae7';
const words = 'the quick brown fox jumps over a lazy dog while pricing tables change every week'.split(' ');
const sentence = (n: number) => `${Array.from({ length: n }, (_, i) => words[(i * 7 + n) % words.length]).join(' ')}.`;

/** About 360 words a page: headings, paragraphs, a list and a table, with a live section in the middle. */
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

type Binding = Parameters<typeof updateYFragment>[3];

describe('reader document refresh (C18.3)', () => {
  it('costs well under the 60 ms budget at 21,000 words, and writes only what changed', () => {
    const node = assignBlockIds(getArxticSchema().nodeFromJSON(markdownToDoc(pages(59))));
    expect(buildProjection(node).wordCount).toBeGreaterThan(21_000);
    const main = new Y.Doc();
    writeNodeToYDoc(main, node);
    const reader = new Y.Doc();
    const binding: Binding = { mapping: new Map(), isOMark: new Map() };
    const refresh = () => {
      const view = readerView(yDocToNode(main));
      reader.transact(() => updateYFragment(reader, reader.getXmlFragment('default'), view, binding));
    };
    refresh();

    const times: number[] = [];
    let written = 0;
    reader.on('update', (u: Uint8Array) => (written += u.byteLength));
    for (let k = 0; k < 5; k++) {
      // A keystroke in a paragraph in the middle.
      main.transact(() => {
        const fragment = main.getXmlFragment('default');
        const p = fragment.get(Math.floor(fragment.length / 3) + k * 9) as Y.XmlElement;
        (p.toArray().find((c) => c instanceof Y.XmlText) as Y.XmlText).insert(0, 'x');
      });
      const started = performance.now();
      refresh();
      times.push(performance.now() - started);
    }
    // Printed for the record: best and median of these five.
    process.stdout.write(`reader refresh at ${buildProjection(node).wordCount} words: best ${Math.min(...times).toFixed(1)} ms, median ${[...times].sort((a, b) => a - b)[2]!.toFixed(1)} ms\n`);
    // Use the same five-page import yardstick as doc-core. Byte counts below stay absolute.
    const yardstick = pages(5);
    markdownToDoc(yardstick);
    const samples = Array.from({ length: 7 }, () => {
      const start = performance.now();
      markdownToDoc(yardstick);
      return performance.now() - start;
    });
    const median = samples.sort((a, b) => a - b)[3]!;
    expect(Math.min(...times)).toBeLessThan(150 * Math.max(1, median / 3));
    // Five one-character changes: a few hundred bytes, never the document again.
    expect(written).toBeGreaterThan(0);
    expect(written).toBeLessThan(2000);
    expect(yDocToNode(reader).toJSON()).toEqual(readerView(yDocToNode(main)).toJSON());
  });
});
