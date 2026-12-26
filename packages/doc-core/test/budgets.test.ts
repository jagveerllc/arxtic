// Performance budgets: the reader view, suggesting mode and block patches on the 21,000-word
// document and an 80,000-word one. The times are recorded in the README; a test fails when one takes more than twice
// its recorded time. The machine is shared (and vitest runs other test files beside this one), so each time is the
// best of several runs, and the bound grows with a yardstick (ordinary Markdown import) measured right before each of
// those runs, when the machine is slower than when the times were recorded.
// `ARXTIC_BUDGETS=print npx vitest run test/budgets.test.ts --reporter=verbose` prints the measured times, for
// recording new ones.
import type { Node as PMNode } from '@tiptap/pm/model';
import { EditorState, TextSelection } from '@tiptap/pm/state';
import { describe, expect, it } from 'vitest';
import { splitBlock } from '@tiptap/pm/commands';
import { addCommentMark, applyBlockPatch, blockHash, buildProjection, markdownToDoc, readerView, suggestTransaction } from '../src/index.js';
import { longDocument } from './long-document.js';
import { recordedYardstickMs, yardstickMarkdown } from './yardstick.js';
import { SECTION, SUGGESTION, schema } from './helpers.js';

/**
 * Milliseconds per call, the best of 7 runs, on the development machine: a shared Intel MacBook, load average 20 to
 * 50 while they were recorded (2026-11-06). Each is the highest of three such measurements. The README has the table.
 */
export const RECORDED: Record<string, number> = {
  yardstick: recordedYardstickMs,
  'readerView, 21k': 1.8,
  'readerView + buildProjection, 21k': 75,
  'readerView + buildProjection, 80k': 240,
  'suggestTransaction, a keystroke, 21k': 0.12,
  'suggestTransaction, a keystroke, 80k': 0.12,
  'suggestTransaction, Enter mid-paragraph, 21k': 0.7,
  'suggestTransaction, Enter mid-paragraph, 80k': 1.2,
  'applyBlockPatch, one replace in a section, 21k': 1,
  'applyBlockPatch, one replace in a section, 80k': 0.9,
  'applyBlockPatch, one replace in document scope, 21k': 0.4,
  'applyBlockPatch, one replace in document scope, 80k': 1,
};

const RUNS = 7;

/** Yardstick times taken right before each sample of the current case. */
let yardSamples: number[] = [];
function yardstickOnce(): void {
  const s = performance.now();
  markdownToDoc(yardstickMarkdown);
  yardSamples.push(performance.now() - s);
}
/** How much slower the machine is now than when the times were recorded (at least 1): the median yardstick. */
function slowdown(): number {
  const sorted = [...yardSamples].sort((a, b) => a - b);
  return Math.max(1, sorted[Math.floor(sorted.length / 2)]! / RECORDED['yardstick']!);
}

/**
 * The time of one call: the best of RUNS samples, each repeating the call until it lasts about 5 ms, so a
 * sub-millisecond operation isn't measured at the timer's resolution.
 */
function best(fn: () => unknown): number {
  const start = performance.now();
  fn(); // warm up, and size the samples
  const reps = Math.min(500, Math.max(1, Math.ceil(5 / Math.max(performance.now() - start, 0.001))));
  let t = Infinity;
  for (let k = 0; k < RUNS; k++) {
    yardstickOnce();
    const s = performance.now();
    for (let r = 0; r < reps; r++) fn();
    t = Math.min(t, (performance.now() - s) / reps);
  }
  return t;
}

const PAGES = { '21k': 50, '80k': 190 } as const;
type Size = keyof typeof PAGES;

/**
 * The time of one call on a document built afresh for each run (outside the timer), as the collab service reads one
 * from Yjs for every change: per-node caches (block Markdown) start cold.
 */
function bestFresh(d: PMNode, fn: (doc: PMNode) => unknown): number {
  const json = d.toJSON();
  const copies = Array.from({ length: RUNS + 1 }, () => schema.nodeFromJSON(json));
  fn(copies.pop()!);
  let t = Infinity;
  for (const copy of copies) {
    yardstickOnce();
    const s = performance.now();
    fn(copy);
    t = Math.min(t, performance.now() - s);
  }
  return t;
}

/** The long document with a pending suggestion in its section and three comment threads, as a live document has. */
const busy = new Map<Size, PMNode>();
function busyDocument(size: Size): PMNode {
  let d = busy.get(size);
  if (d) return d;
  const base = longDocument(PAGES[size]);
  let state = EditorState.create({ schema, doc: base });
  const p = buildProjection(base);
  const target = p.blocks.find((b) => b.sectionId === SECTION && b.type === 'paragraph')!;
  const patched = applyBlockPatch(state, {
    sectionId: SECTION,
    suggestionId: SUGGESTION,
    mode: 'suggest',
    edits: [{ op: 'replace', block: target.id, markdown: `${target.markdown} And one more sentence.`, baseHash: target.hash }],
  });
  state = state.apply(patched.tr);
  for (const [k, thread] of ['d0c00001-1111-4c3a-8d7e-000000000001', 'd0c00002-1111-4c3a-8d7e-000000000002', 'd0c00003-1111-4c3a-8d7e-000000000003'].entries()) {
    const at = Math.floor((state.doc.content.size * (k + 1)) / 4);
    state = state.apply(addCommentMark(state, thread, at, at + 40));
  }
  busy.set(size, (d = state.doc));
  return d;
}

/** Enter at the cursor, as the editor's keymap dispatches it. */
function splitBlockForBudget(state: EditorState) {
  let out: ReturnType<EditorState['tr']['setMeta']> | null = null;
  splitBlock(state, (tr) => (out = tr));
  return out!;
}

/** A state with the cursor in the middle of a paragraph halfway through the document, outside the section. */
function midParagraph(d: PMNode): EditorState {
  const blocks = buildProjection(d).blocks.filter((b) => b.sectionId === null && b.type === 'paragraph');
  const id = blocks[Math.floor(blocks.length * 0.75)]!.id;
  let pos = -1;
  d.descendants((n, at) => {
    if (pos < 0 && n.attrs['id'] === id) pos = at + 1 + Math.floor(n.content.size / 2);
    return pos < 0;
  });
  return EditorState.create({ schema, doc: d, selection: TextSelection.create(d, pos) });
}

function measure(name: string, size: Size): number {
  const d = busyDocument(size);
  switch (name) {
    case 'readerView':
      return bestFresh(d, (x) => readerView(x));
    case 'readerView + buildProjection':
      return bestFresh(d, (x) => buildProjection(readerView(x)));
    case 'suggestTransaction, a keystroke': {
      const state = midParagraph(d);
      return best(() => suggestTransaction(state, state.tr.insertText('x'), { suggestionId: SUGGESTION }));
    }
    case 'suggestTransaction, Enter mid-paragraph': {
      const state = midParagraph(d);
      return best(() => suggestTransaction(state, splitBlockForBudget(state), { suggestionId: SUGGESTION }));
    }
    case 'applyBlockPatch, one replace in a section':
    case 'applyBlockPatch, one replace in document scope': {
      const sectionId = name.endsWith('section') ? SECTION : null;
      const blocks = buildProjection(d).blocks.filter((b) => b.sectionId === sectionId && b.type === 'paragraph');
      const target = sectionId ? blocks[3]! : blocks[blocks.length - 1]!;
      const edits = [{ op: 'replace' as const, block: target.id, markdown: `${target.markdown} More.`, baseHash: target.hash }];
      return bestFresh(d, (x) => applyBlockPatch(EditorState.create({ schema, doc: x }), { sectionId, suggestionId: SUGGESTION, mode: 'suggest', edits }));
    }
    default:
      throw new Error(name);
  }
}

export const CASES: [string, Size][] = [
  ['readerView', '21k'],
  ['readerView + buildProjection', '21k'],
  ['readerView + buildProjection', '80k'],
  ['suggestTransaction, a keystroke', '21k'],
  ['suggestTransaction, a keystroke', '80k'],
  ['suggestTransaction, Enter mid-paragraph', '21k'],
  ['suggestTransaction, Enter mid-paragraph', '80k'],
  ['applyBlockPatch, one replace in a section', '21k'],
  ['applyBlockPatch, one replace in a section', '80k'],
  ['applyBlockPatch, one replace in document scope', '21k'],
  ['applyBlockPatch, one replace in document scope', '80k'],
];

describe('performance budgets', { timeout: 300_000 }, () => {
  it('measures documents of about 21,000 and 80,000 words', () => {
    expect(buildProjection(longDocument(PAGES['21k'])).wordCount).toBeGreaterThan(20_000);
    expect(buildProjection(longDocument(PAGES['21k'])).wordCount).toBeLessThan(22_500);
    expect(buildProjection(longDocument(PAGES['80k'])).wordCount).toBeGreaterThan(78_000);
    expect(buildProjection(longDocument(PAGES['80k'])).wordCount).toBeLessThan(85_000);
    expect(blockHash(longDocument(PAGES['21k']).child(0))).toMatch(/^[0-9a-f]{64}$/);
  });

  it.each(CASES)('%s, %s words: within twice its recorded time', (name, size) => {
    markdownToDoc(yardstickMarkdown); // warm up
    yardSamples = [];
    const elapsed = measure(name, size);
    const key = `${name}, ${size}`;
    if (process.env['ARXTIC_BUDGETS'] === 'print') console.log(`BUDGET ${JSON.stringify(key)}: ${elapsed.toFixed(3)}, slowdown ${slowdown().toFixed(2)}`);
    const recorded = RECORDED[key];
    expect(recorded, `no recorded time for ${key}`).toBeDefined();
    expect(elapsed).toBeLessThan(2 * recorded! * slowdown());
  });
});
