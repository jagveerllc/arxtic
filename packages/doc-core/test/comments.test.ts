// C19.2: comment anchors as block IDs and inline-unit offsets, the `comment` marks, and how they survive edits.
import type { Node as PMNode } from '@tiptap/pm/model';
import { EditorState } from '@tiptap/pm/state';
import { describe, expect, it } from 'vitest';
import * as Y from 'yjs';
import {
  COMMENT_QUOTE_LIMIT,
  addCommentMark,
  applyBlockPatch,
  resolveSuggestion,
  blockHash,
  buildProjection,
  docToMarkdown,
  listCommentThreads,
  normalizeText,
  pointsFromSelection,
  rangeExtent,
  removeCommentMarks,
  resolveTextPoint,
  resolveTextRange,
  textOfRange,
  writeNodeToYDoc,
  writeTransactionToYDoc,
  yDocToNode,
  type TextPoint,
} from '../src/index.js';
import { RICH, THREADS, USER, markdownCorpusDocs, seeded, suggestionCorpus } from './corpora.js';
import { SECTION, SUGGESTION, doc, find, rangeOf, schema, stateOf, suggestionMarks as suggestionMarksOf } from './helpers.js';

const [T1, T2, T3] = THREADS as [string, string, string];

const comment = (d: PMNode, threadId: string, from: number, to: number) => {
  const state = stateOf(d);
  const tr = addCommentMark(state, threadId, from, to);
  const next = state.apply(tr).doc;
  next.check();
  return next;
};

/** Text of the nodes carrying a thread's mark, in order. */
const marked = (d: PMNode, threadId: string) => {
  const out: string[] = [];
  d.descendants((n) => {
    if (n.isText && n.marks.some((m) => m.type.name === 'comment' && m.attrs['threadId'] === threadId)) out.push(n.text!);
    return true;
  });
  return out.join('');
};

const SMALL = `First paragraph with @[Ann](arxtic-user:${USER}) and a<br>break.

- one
- two **bold**

| a | b |
| --- | --- |
| c | d |

\`\`\`js
code here
\`\`\`

<!-- live:${SECTION} -->

## Inside

Last words.

<!-- /live -->
`;

describe('points and positions (C19.2)', () => {
  it('count inline units: text by UTF-16 code units, one per mention or line break, nothing for block boundaries', () => {
    const d = doc(SMALL);
    const p = find(d, (n) => n.attrs['id'] === 'b1');
    // "First paragraph with " is 21 units, the mention 1, " and a" 6, the break 1.
    expect(pointsFromSelection(d, p.pos + 1, p.pos + 23)).toMatchObject({ start: { block: 'b1', offset: 0 }, end: { block: 'b1', offset: 22 } });
    expect(pointsFromSelection(d, p.pos + 22, p.pos + 30)).toMatchObject({ start: { offset: 21 }, end: { offset: 29 }, quote: '@Ann and a\n' });
    // A list counts its items' text in order, without anything for the item boundaries.
    const list = buildProjection(d).blocks.find((b) => b.type === 'bulletList')!;
    const two = rangeOf(d, list.id, 'two');
    expect(pointsFromSelection(d, two.from, two.to)).toMatchObject({ start: { block: list.id, offset: 3 }, end: { block: list.id, offset: 6 }, quote: 'two' });
  });

  it('round-trip: every selection resolves back to the same text, across paragraphs, lists, tables, mentions and breaks', () => {
    // Every selection of the small document, and a spread of the rich one's.
    for (const [d, step] of [[doc(SMALL), 1], [doc(RICH), 5]] as const) {
      const size = d.content.size;
      let anchored = 0;
      for (let a = 0; a < size; a += step) {
        for (let b = a + 1; b <= size; b += step + 2) {
          const points = pointsFromSelection(d, a, b);
          if (!points) continue;
          anchored++;
          const range = resolveTextRange(d, points.start, points.end)!;
          expect(range).not.toBeNull();
          expect(normalizeText(textOfRange(d, range.from, range.to))).toBe(normalizeText(textOfRange(d, a, b)));
          expect(points.quote).toBe(textOfRange(d, range.from, range.to));
          expect(rangeExtent(d, range.from, range.to).units).toBe(rangeExtent(d, a, b).units);
          // Points of the resolved range are the same points.
          expect(pointsFromSelection(d, range.from, range.to)).toEqual(points);
        }
      }
      expect(anchored).toBeGreaterThan(1000);
    }
  });

  it('resolve ranges spanning blocks and sections, and mark all of them', () => {
    const d = doc(SMALL);
    const from = rangeOf(d, 'b1', 'paragraph').from;
    const to = rangeOf(d, buildProjection(d).blocks.find((b) => b.text === 'Last words.')!.id, 'Last').to;
    const points = pointsFromSelection(d, from, to)!;
    const range = resolveTextRange(d, points.start, points.end)!;
    const after = comment(d, T1, range.from, range.to);
    const [thread] = listCommentThreads(after);
    const projection = buildProjection(d);
    // Every patchable block with text, but not the code block (its text takes no marks), in order.
    expect(thread!.blocks).toEqual(projection.blocks.filter((b) => b.type !== 'codeBlock').map((b) => b.id));
    expect(thread!.quote).toBe('paragraph with @Ann and a\nbreak.\none\ntwo bold\na\nb\nc\nd\nInside\nLast');
    expect(rangeExtent(d, range.from, range.to).blocks).toBe(projection.blocks.length);
  });

  it('a selection between blocks belongs to the blocks it covers', () => {
    const d = doc('One.\n\nTwo.');
    // From the end of "One." (after its closing token) to the start of "Two." (before its text): nothing.
    expect(pointsFromSelection(d, 6, 7)).toBeNull();
    // From the gap before "Two." to its end: all of "Two.".
    expect(pointsFromSelection(d, 6, 11)).toEqual({ start: { block: 'b2', offset: 0 }, end: { block: 'b2', offset: 4 }, quote: 'Two.' });
    // From inside "One." to the gap after it: ends at the end of "One.".
    expect(pointsFromSelection(d, 2, 6)).toEqual({ start: { block: 'b1', offset: 1 }, end: { block: 'b1', offset: 4 }, quote: 'ne.' });
  });

  it('are null for nothing to anchor: empty, only code, only a mention', () => {
    const d = doc(SMALL);
    expect(pointsFromSelection(d, 5, 5)).toBeNull();
    const code = find(d, (n) => n.type.name === 'codeBlock');
    expect(pointsFromSelection(d, code.pos + 1, code.pos + 5)).toBeNull();
    const mention = find(d, (n) => n.type.name === 'mention');
    expect(pointsFromSelection(d, mention.pos, mention.pos + 1)).toBeNull();
    // A backwards selection reads forwards.
    expect(pointsFromSelection(d, 10, 3)).toEqual(pointsFromSelection(d, 3, 10));
  });

  it('refuse points that do not resolve: unknown or nested blocks, sections, bad offsets, a backwards range', () => {
    const d = doc(SMALL);
    const ok: TextPoint = { block: 'b1', offset: 2 };
    const listItem = find(d, (n) => n.type.name === 'listItem').node.attrs['id'] as string;
    const section = find(d, (n) => n.type.name === 'liveSection').node.attrs['id'] as string;
    for (const bad of [
      { block: 'nope', offset: 0 },
      { block: listItem, offset: 0 },
      { block: section, offset: 0 },
      { block: 'b1', offset: -1 },
      { block: 'b1', offset: 1.5 },
      { block: 'b1', offset: 36 },
      { block: 'b1', offset: Number.NaN },
      { block: 5, offset: 0 } as unknown as TextPoint,
      null as unknown as TextPoint,
    ]) {
      expect(resolveTextPoint(d, bad, 'start'), JSON.stringify(bad)).toBeNull();
      expect(resolveTextRange(d, ok, bad)).toBeNull();
    }
    expect(resolveTextPoint(d, { block: 'b1', offset: 35 }, 'end')).toBe(find(d, (n) => n.attrs['id'] === 'b1').pos + 36);
    expect(resolveTextRange(d, { block: 'b1', offset: 5 }, { block: 'b1', offset: 2 })).toBeNull();
    expect(resolveTextRange(d, { block: 'b1', offset: 5 }, { block: 'b1', offset: 5 })).toBeNull();
  });

  it('never split a surrogate pair', () => {
    const d = doc('a\u{1F600}b \u{1F600}');
    const p = find(d, (n) => n.attrs['id'] === 'b1');
    // Offset 2 is inside the emoji: a start moves back over it, an end forward.
    const range = resolveTextRange(d, { block: 'b1', offset: 2 }, { block: 'b1', offset: 5 })!;
    expect(range).toEqual({ from: p.pos + 2, to: p.pos + 6 });
    expect(textOfRange(d, range.from, range.to)).toBe('\u{1F600}b ');
    const end = resolveTextRange(d, { block: 'b1', offset: 0 }, { block: 'b1', offset: 6 })!;
    expect(textOfRange(d, end.from, end.to)).toBe('a\u{1F600}b \u{1F600}');
    // A quote is never cut inside one either, and lone surrogates a client wrote become U+FFFD.
    const lone = doc('x');
    const tr = stateOf(lone).tr.insertText('\uD83D lone', 2);
    expect(textOfRange(tr.doc, 0, tr.doc.content.size)).toBe('x� lone');
  });

  it('rangeExtent counts blocks and units for the 50-block and 10,000-unit caps', () => {
    const d = doc(Array.from({ length: 60 }, (_, k) => `Paragraph ${k}.`).join('\n\n'));
    const all = rangeExtent(d, 0, d.content.size);
    expect(all.blocks).toBe(60);
    expect(all.units).toBe(buildProjection(d).blocks.reduce((n, b) => n + b.text.length, 0));
  });
});

describe('comment marks', () => {
  it('cover text only: not mentions, line breaks or code blocks; inline code is covered', () => {
    const d = doc(`Say \`code\` to @[Ann](arxtic-user:${USER})<br>now.\n\n\`\`\`\nblock code\n\`\`\``);
    const after = comment(d, T1, 0, d.content.size);
    expect(marked(after, T1)).toBe('Say code to now.');
    after.descendants((n, _pos, parent) => {
      if (!n.isText) expect(n.marks.map((m) => m.type.name)).not.toContain('comment');
      if (parent?.type.name === 'codeBlock') expect(n.marks).toEqual([]);
      return true;
    });
    expect(listCommentThreads(after)).toEqual([{ threadId: T1, blocks: ['b1'], quote: 'Say code to @Ann\nnow.' }]);
  });

  it('overlap, are idempotent, are server transactions, and refuse a thread ID that is not a UUID', () => {
    const d = doc('The quick brown fox jumps.');
    const a = rangeOf(d, 'b1', 'quick brown');
    const b = rangeOf(d, 'b1', 'brown fox');
    const both = comment(comment(d, T1, a.from, a.to), T2, b.from, b.to);
    expect(marked(both, T1)).toBe('quick brown');
    expect(marked(both, T2)).toBe('brown fox');
    const again = addCommentMark(stateOf(both), T1, a.from, a.to);
    expect(again.docChanged).toBe(false);
    expect(again.getMeta('addToHistory')).toBe(false);
    expect(() => addCommentMark(stateOf(d), 'D0C00001-1111-4C3A-8D7E-000000000001', 1, 4)).toThrow(TypeError);
    expect(() => addCommentMark(stateOf(d), 'thread', 1, 4)).toThrow(TypeError);
  });

  it('removeCommentMarks removes one thread everywhere, and nothing else', () => {
    const d = doc('One two three.\n\nFour five.');
    let x = comment(d, T1, 1, 8);
    x = comment(x, T1, 17, 21);
    x = comment(x, T2, 3, 12);
    const state = stateOf(x);
    const tr = removeCommentMarks(state, T1);
    expect(tr.getMeta('addToHistory')).toBe(false);
    const out = state.apply(tr).doc;
    expect(marked(out, T1)).toBe('');
    expect(marked(out, T2)).toBe(marked(x, T2));
    expect(removeCommentMarks(stateOf(out), T1).docChanged).toBe(false);
    expect(removeCommentMarks(stateOf(out), T3).docChanged).toBe(false);
  });

  it('never change the Markdown, the block hashes or the accepted projection', () => {
    const random = seeded(7);
    for (const { name, doc: d } of [...markdownCorpusDocs(), ...suggestionCorpus()]) {
      let x = d;
      for (let k = 0; k < 6; k++) {
        const a = Math.floor(random() * d.content.size);
        x = comment(x, THREADS[k % 3]!, a, Math.min(d.content.size, a + 1 + Math.floor(random() * 30)));
      }
      expect(docToMarkdown(x), name).toBe(docToMarkdown(d));
      expect(docToMarkdown(x, { accepted: false }), name).toBe(docToMarkdown(d, { accepted: false }));
      const before = buildProjection(d);
      const after = buildProjection(x);
      expect(after.blocks, name).toEqual(before.blocks);
      d.forEach((block, _o, i) => expect(blockHash(x.child(i))).toBe(blockHash(block)));
    }
  });

  it('a patch elsewhere in the block leaves a word split by a thread’s edge, and the thread, alone', () => {
    const d = doc(`<!-- live:${SECTION} -->\n\nThe bold claim stays here.\n\n<!-- /live -->`);
    const id = buildProjection(d).blocks[0]!.id;
    const r = rangeOf(d, id, 'bold claim');
    const x = comment(d, T1, r.from + 2, r.to);
    expect(marked(x, T1)).toBe('ld claim');
    for (const mode of ['suggest', 'direct'] as const) {
      const state = stateOf(x);
      const block = find(x, (n) => n.attrs['id'] === id).node;
      const result = applyBlockPatch(state, { sectionId: SECTION, suggestionId: SUGGESTION, mode, edits: [{ op: 'replace', block: id, markdown: 'The bold claim stays there.', baseHash: blockHash(block) }] });
      let out = state.apply(result.tr).doc;
      if (mode === 'suggest') {
        expect(suggestionMarksOf(out)).toEqual(['delete:here', 'insert:there']);
        out = stateOf(out).apply(resolveSuggestion(stateOf(out), SUGGESTION, 'accept').tr).doc;
      }
      expect(listCommentThreads(out)).toEqual([{ threadId: T1, blocks: [id], quote: 'ld claim' }]);
    }
  });

  it('typing inside a thread takes its mark; typing at its edges does not', () => {
    const d = doc('The quick brown fox.');
    const r = rangeOf(d, 'b1', 'quick brown');
    const x = comment(d, T1, r.from, r.to);
    const inside = stateOf(x).tr.insertText('very ', r.from + 6).doc;
    expect(marked(inside, T1)).toBe('quick very brown');
    const edges = stateOf(x).tr.insertText('[', r.from).insertText(']', r.to + 1).doc;
    expect(marked(edges, T1)).toBe('quick brown');
  });
});

describe('listCommentThreads', () => {
  it('lists threads in document order with their blocks and the text they cover', () => {
    const d = doc(`Alpha beta.\n\nGamma @[Ann](arxtic-user:${USER}) delta.\n\nEpsilon.`);
    let x = comment(d, T2, rangeOf(d, 'b3', 'Epsilon').from, rangeOf(d, 'b3', 'Epsilon').to);
    x = comment(x, T1, rangeOf(x, 'b1', 'beta').from, rangeOf(x, 'b2', 'delta').to);
    expect(listCommentThreads(x)).toEqual([
      { threadId: T1, blocks: ['b1', 'b2'], quote: 'beta.\nGamma @Ann delta' },
      { threadId: T2, blocks: ['b3'], quote: 'Epsilon' },
    ]);
  });

  it('joins pieces of a thread split by unmarked text with a space, and leaves out atoms at its edges', () => {
    const d = doc(`One two three @[Ann](arxtic-user:${USER}) four.`);
    let x = comment(d, T1, rangeOf(d, 'b1', 'One').from, rangeOf(d, 'b1', 'One').to);
    x = comment(x, T1, rangeOf(x, 'b1', 'three').from, rangeOf(x, 'b1', 'three ').to);
    expect(listCommentThreads(x)[0]!.quote).toBe('One three ');
  });

  it('cuts the quote to 1,000 code units, never inside a surrogate pair', () => {
    const d = doc(`${'x'.repeat(COMMENT_QUOTE_LIMIT - 1)}\u{1F600}${'y'.repeat(50)}`);
    const x = comment(d, T1, 0, d.content.size);
    const { quote } = listCommentThreads(x)[0]!;
    expect(quote).toBe('x'.repeat(COMMENT_QUOTE_LIMIT - 1));
  });

  it('reads the full document, pending insertions included, and ignores IDs that are not UUIDs', () => {
    const base = doc('Kept text.');
    const tr = stateOf(base).tr.insert(
      base.content.size,
      schema.nodes['paragraph']!.create({ id: 'ins', suggestion: { id: SUGGESTION, op: 'insert' } }, schema.text('Pending text.')),
    );
    let x = tr.doc;
    x = comment(x, T1, rangeOf(x, 'ins', 'Pending').from, rangeOf(x, 'ins', 'Pending').to);
    const bad = stateOf(x).tr.addMark(1, 5, schema.marks['comment']!.create({ threadId: 'not-a-uuid' })).doc;
    expect(listCommentThreads(bad)).toEqual([{ threadId: T1, blocks: ['ins'], quote: 'Pending' }]);
    expect(buildProjection(bad).threads).toEqual(listCommentThreads(bad));
  });
});

describe('anchors through Yjs', () => {
  /** Two Y.Docs holding the same document, in sync. */
  function pair(d: PMNode): [Y.Doc, Y.Doc] {
    const a = new Y.Doc();
    writeNodeToYDoc(a, d);
    const b = new Y.Doc();
    Y.applyUpdate(b, Y.encodeStateAsUpdate(a));
    return [a, b];
  }
  const sync = (a: Y.Doc, b: Y.Doc) => {
    const ua = Y.encodeStateAsUpdate(a, Y.encodeStateVector(b));
    const ub = Y.encodeStateAsUpdate(b, Y.encodeStateVector(a));
    Y.applyUpdate(b, ua);
    Y.applyUpdate(a, ub);
  };
  /** A local transaction on a Y.Doc, written the server's way. */
  const edit = (ydoc: Y.Doc, f: (state: EditorState) => EditorState['tr']) => {
    const state = EditorState.create({ schema, doc: yDocToNode(ydoc) });
    writeTransactionToYDoc(ydoc, f(state));
  };

  it('keeps the mark, as overlapping formatting, through a Yjs round trip', () => {
    const d = doc('The quick brown fox.');
    const r = rangeOf(d, 'b1', 'quick brown');
    const x = comment(comment(d, T1, r.from, r.to), T2, r.from + 6, r.to + 4);
    const ydoc = new Y.Doc();
    writeNodeToYDoc(ydoc, x);
    const back = yDocToNode(ydoc);
    expect(back.eq(x)).toBe(true);
    expect(listCommentThreads(back)).toEqual(listCommentThreads(x));
  });

  it('with concurrent edits before, inside and after the range, the merged mark still covers the intended text', () => {
    const d = doc(`Intro.\n\n<!-- live:${SECTION} -->\n\nThe quick brown fox jumps over the lazy dog.\n\n<!-- /live -->`);
    const [a, b] = pair(d);
    // The server adds the thread on one side...
    const points = (() => {
      const r = rangeOf(d, 'b3', 'brown fox jumps');
      return pointsFromSelection(d, r.from, r.to)!;
    })();
    edit(a, (state) => {
      const range = resolveTextRange(state.doc, points.start, points.end)!;
      return addCommentMark(state, T1, range.from, range.to);
    });
    // ...while a person types before, inside and after it on the other.
    edit(b, (state) => {
      const at = (text: string) => rangeOf(state.doc, 'b3', text);
      return state.tr.insertText(' today', at('dog').to).insertText('red ', at('fox').from).insertText('very ', at('quick').from);
    });
    sync(a, b);
    const left = yDocToNode(a);
    const right = yDocToNode(b);
    expect(left.eq(right)).toBe(true);
    expect(buildProjection(left).blocks.find((x) => x.id === 'b3')!.text).toBe('The very quick brown red fox jumps over the lazy dog today.');
    expect(listCommentThreads(left)).toEqual([{ threadId: T1, blocks: ['b3'], quote: 'brown red fox jumps' }]);
  });

  it('with a concurrent deletion inside the range, the mark covers what is left', () => {
    const d = doc('Alpha beta gamma delta epsilon.');
    const [a, b] = pair(d);
    edit(a, (state) => addCommentMark(state, T1, rangeOf(state.doc, 'b1', 'beta').from, rangeOf(state.doc, 'b1', 'delta').to));
    edit(b, (state) => state.tr.delete(rangeOf(state.doc, 'b1', 'gamma ').from, rangeOf(state.doc, 'b1', 'gamma ').to));
    sync(a, b);
    expect(listCommentThreads(yDocToNode(a))).toEqual([{ threadId: T1, blocks: ['b1'], quote: 'beta delta' }]);
    expect(yDocToNode(a).eq(yDocToNode(b))).toBe(true);
  });

  it('removing a thread on one side while text is typed inside it on the other leaves no mark', () => {
    const d = doc('Alpha beta gamma.');
    const [a, b] = pair(d);
    edit(a, (state) => addCommentMark(state, T1, rangeOf(state.doc, 'b1', 'beta gamma').from, rangeOf(state.doc, 'b1', 'beta gamma').to));
    sync(a, b);
    edit(a, (state) => removeCommentMarks(state, T1));
    edit(b, (state) => state.tr.insertText('X', rangeOf(state.doc, 'b1', 'gamma').from));
    sync(a, b);
    expect(listCommentThreads(yDocToNode(a))).toEqual([]);
    expect(yDocToNode(a).eq(yDocToNode(b))).toBe(true);
  });
});
