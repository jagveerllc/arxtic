// Patch and suggestion edge cases: cells that can't be diffed in place, inserts next to replaced or pending blocks,
// overlapping suggestions, inline atoms, row alignment, huge rewrites, empty inserts and the merge rules.
import type { Node as PMNode } from '@tiptap/pm/model';
import { describe, expect, it } from 'vitest';
import * as Y from 'yjs';
import {
  applyBlockPatch,
  blockHash,
  blockToMarkdown,
  buildProjection,
  resolveSuggestion,
  writeNodeToYDoc,
  yDocToNode,
  type PatchEdit,
} from '../src/index.js';
import { SECTION, SUGGESTION, doc, find, schema, stateOf, suggestionMarks } from './helpers.js';

const OTHER = 'b7c1d2e3-2222-4c3a-8d7e-000000000002';

const section = (body: string) => doc(`Intro.\n\n<!-- live:${SECTION} -->\n\n${body}\n\n<!-- /live -->`);
const nodeOf = (d: PMNode, id: string) => find(d, (n) => n.attrs['id'] === id).node;
const firstOf = (d: PMNode, type: string) => buildProjection(d).blocks.find((b) => b.sectionId === SECTION && b.type === type)!.id;
const replace = (d: PMNode, id: string, markdown: string): PatchEdit => ({ op: 'replace', block: id, markdown, baseHash: blockHash(nodeOf(d, id)) });

function patch(d: PMNode, edits: (d: PMNode) => PatchEdit[], opts: { mode?: 'suggest' | 'direct'; suggestionId?: string } = {}) {
  const state = stateOf(d);
  const result = applyBlockPatch(state, { sectionId: SECTION, suggestionId: opts.suggestionId ?? SUGGESTION, mode: opts.mode ?? 'suggest', edits: edits(d) });
  const next = state.apply(result.tr).doc;
  next.check();
  return { ...result, doc: next };
}

function resolve(d: PMNode, action: 'accept' | 'reject', sid = SUGGESTION): PMNode {
  const state = stateOf(d);
  const next = state.apply(resolveSuggestion(state, sid, action).tr).doc;
  next.check();
  return next;
}

/** The section's accepted Markdown, block by block. */
const sectionMarkdown = (d: PMNode) =>
  buildProjection(d)
    .blocks.filter((b) => b.sectionId === SECTION)
    .map((b) => b.markdown);

describe('tables: cells that do not change are left alone', () => {
  /** A table whose Starter cell holds two paragraphs: its Markdown reads "Starter<br>Basic". */
  function twoParagraphCell(): PMNode {
    const d = section('| Plan | Price |\n| --- | --- |\n| Starter | $12 |\n| Team | $40 |');
    const cell = find(d, (n) => n.type.name === 'tableCell' && n.textContent === 'Starter');
    const tr = stateOf(d).tr.replaceWith(cell.pos + 1, cell.pos + cell.node.nodeSize - 1, [
      schema.nodes['paragraph']!.create({ id: 'c1' }, schema.text('Starter')),
      schema.nodes['paragraph']!.create({ id: 'c2' }, schema.text('Basic')),
    ]);
    return tr.doc;
  }

  it('changes only $40 next to a two-paragraph cell; accept and reject keep the cell; the hash is stable', () => {
    const d = twoParagraphCell();
    const table = firstOf(d, 'table');
    const md = blockToMarkdown(nodeOf(d, table));
    expect(md).toContain('Starter<br>Basic');
    let current = d;
    for (let cycle = 0; cycle < 3; cycle++) {
      const out = patch(current, (x) => [replace(x, table, md.replace('$40', '$45'))]);
      expect(out.conflicts).toEqual([]);
      expect(suggestionMarks(out.doc)).toEqual(['delete:40', 'insert:45']);
      expect(blockHash(nodeOf(out.doc, table))).toBe(blockHash(nodeOf(d, table)));
      expect(blockToMarkdown(nodeOf(resolve(out.doc, 'accept'), table))).toBe(md.replace('$40', '$45'));
      current = resolve(out.doc, 'reject');
      // Run and reject, again and again: nothing accumulates.
      expect(current.eq(d)).toBe(true);
    }
  });

  it('replaces a table whose column alignment changes as a whole', () => {
    const d = section('| Plan | Price |\n| --- | --- |\n| Starter | $12 |');
    const table = firstOf(d, 'table');
    const out = patch(d, (x) => [replace(x, table, '| Plan | Price |\n| --- | --: |\n| Starter | $12 |')]);
    expect(nodeOf(out.doc, table).attrs['suggestion']).toEqual({ id: SUGGESTION, op: 'delete' });
    expect(suggestionMarks(out.doc)).toEqual([]);
    expect(sectionMarkdown(resolve(out.doc, 'accept'))).toEqual(['| Plan    | Price |\n| ------- | -----: |\n| Starter | $12   |']);
    expect(resolve(out.doc, 'reject').eq(d)).toBe(true);
  });

  it('aligns rows even when the shape is the same: swapped rows are moved, not rewritten cell by cell', () => {
    const d = section('| Plan | Price |\n| --- | --- |\n| Starter | $12 |\n| Team | $40 |');
    const table = firstOf(d, 'table');
    const swapped = '| Plan | Price |\n| --- | --- |\n| Team | $40 |\n| Starter | $12 |';
    const out = patch(d, (x) => [replace(x, table, swapped)]);
    // One row stays; the other is removed and added whole (no "Starter" turned into "Team" word by word).
    const marks = suggestionMarks(out.doc);
    expect(marks.filter((m) => m.startsWith('delete:'))).toHaveLength(2);
    expect(marks.filter((m) => m.startsWith('insert:'))).toHaveLength(2);
    expect(blockToMarkdown(nodeOf(resolve(out.doc, 'accept'), table))).toBe(blockToMarkdown(doc(swapped).firstChild!));
    expect(resolve(out.doc, 'reject').eq(d)).toBe(true);
  });

  it('replaces a table whose empty row gets filled as a whole (marks could not show it)', () => {
    const d = section('| Plan | Price |\n| --- | --- |\n| Starter | $12 |\n|  |  |');
    const table = firstOf(d, 'table');
    const out = patch(d, (x) => [replace(x, table, '| Plan | Price |\n| --- | --- |\n| Starter | $12 |\n| Team | $40 |')]);
    expect(nodeOf(out.doc, table).attrs['suggestion']).toEqual({ id: SUGGESTION, op: 'delete' });
    expect(blockHash(nodeOf(out.doc, table))).toBe(blockHash(nodeOf(d, table)));
    expect(resolve(out.doc, 'reject').eq(d)).toBe(true);
    expect(sectionMarkdown(resolve(out.doc, 'accept'))[0]).toContain('| Team    | $40   |');
  });
});

describe('inserts next to replaced or pending blocks', () => {
  /** Accepting the suggestion gives what direct mode gives. */
  function acceptEqualsDirect(body: string, edits: (d: PMNode, id: string) => PatchEdit[], type: string): string[] {
    const d = section(body);
    const id = firstOf(d, type);
    const suggested = patch(d, (x) => edits(x, id));
    const direct = patch(d, (x) => edits(x, id), { mode: 'direct' });
    expect(suggested.conflicts).toEqual([]);
    expect(direct.conflicts).toEqual([]);
    const accepted = sectionMarkdown(resolve(suggested.doc, 'accept'));
    expect(accepted).toEqual(sectionMarkdown(direct.doc));
    expect(resolve(suggested.doc, 'reject').eq(d)).toBe(true);
    return accepted;
  }

  it('a paragraph replaced by a heading, then insert_after: Heading then Inserted', () => {
    const out = acceptEqualsDirect('Old paragraph.', (d, id) => [replace(d, id, '## Heading'), { op: 'insert_after', block: id, markdown: 'Inserted.' }], 'paragraph');
    expect(out).toEqual(['## Heading', 'Inserted.']);
  });

  it('a table replaced from two columns to three, then insert_after the same table', () => {
    const out = acceptEqualsDirect(
      '| A | B |\n| - | - |\n| 1 | 2 |',
      (d, id) => [replace(d, id, '| A | B | C |\n| - | - | - |\n| 1 | 2 | 3 |'), { op: 'insert_after', block: id, markdown: '| 4 | 5 | 6 |' }],
      'table',
    );
    expect(out).toHaveLength(2);
    expect(out[0]).toContain('| A   | B   | C   |');
  });

  it('a list replaced from bullets to numbers, then insert_after', () => {
    const out = acceptEqualsDirect('- one\n- two', (d, id) => [replace(d, id, '1. one\n2. two'), { op: 'insert_after', block: id, markdown: '- three' }], 'bulletList');
    expect(out).toEqual(['1. one\n2. two', '- three']);
  });

  it('never merges into a block another suggestion deletes, so accepting both keeps the new items', () => {
    const d = section('- Alpha\n- Beta');
    const list = firstOf(d, 'bulletList');
    const s1 = patch(d, (x) => [{ op: 'delete', block: list, baseHash: blockHash(nodeOf(x, list)) }], { suggestionId: OTHER });
    const s2 = patch(s1.doc, () => [{ op: 'insert_after', block: list, markdown: '- Gamma' }]);
    expect(s2.conflicts).toEqual([]);
    const both = resolve(resolve(s2.doc, 'accept', OTHER), 'accept');
    expect(sectionMarkdown(both)).toEqual(['- Gamma']);
  });

  it('inserts next to a block another suggestion is changing as a block of its own', () => {
    const d = section('- Alpha\n- Beta');
    const list = firstOf(d, 'bulletList');
    const s1 = patch(d, (x) => [replace(x, list, '- Alpha\n- Bravo')], { suggestionId: OTHER });
    // Replacing it again would overlap ("BetaBravo"): a conflict that changes nothing.
    const overlap = patch(s1.doc, (x) => [replace(x, list, '- Alpha\n- Bravo\n- Charlie')]);
    expect(overlap.conflicts).toEqual([{ edit: 0, reason: 'pending-suggestion' }]);
    expect(overlap.tr.docChanged).toBe(false);
    const s2 = patch(s1.doc, () => [{ op: 'insert_after', block: list, markdown: '- Gamma' }]);
    expect(buildProjection(s2.doc).suggestions.find((s) => s.id === SUGGESTION)!.blocks).not.toContain(list);
    const both = resolve(resolve(s2.doc, 'accept', OTHER), 'accept');
    expect(sectionMarkdown(both)).toEqual(['- Alpha\n- Bravo', '- Gamma']);
  });

  it('in direct mode, inserts where a block deleted earlier in the patch was', () => {
    const d = section('First.\n\nSecond.\n\nThird.');
    const [, second] = buildProjection(d).sections[0]!.blocks as [string, string];
    const out = patch(
      d,
      (x) => [
        { op: 'delete', block: second, baseHash: blockHash(nodeOf(x, second)) },
        { op: 'insert_after', block: second, markdown: 'Instead.' },
      ],
      { mode: 'direct' },
    );
    expect(out.conflicts).toEqual([]);
    expect(sectionMarkdown(out.doc)).toEqual(['First.', 'Instead.', 'Third.']);
  });
});

describe('inline atoms in patches use the suggestion attribute', () => {
  it('adds a mention as a pending atom that never leaks into the accepted view', () => {
    const d = section('Ask Ada about it.');
    const p = firstOf(d, 'paragraph');
    const out = patch(d, (x) => [replace(x, p, 'Ask @[Ada](arxtic-user:u1) about it.')]);
    const mention = find(out.doc, (n) => n.type.name === 'mention').node;
    expect(mention.attrs['suggestion']).toEqual({ id: SUGGESTION, op: 'insert' });
    expect(mention.marks).toEqual([]);
    expect(blockHash(nodeOf(out.doc, p))).toBe(blockHash(nodeOf(d, p)));
    // Through Yjs, which would drop a mark on the atom.
    const ydoc = new Y.Doc();
    writeNodeToYDoc(ydoc, out.doc);
    const back = yDocToNode(ydoc);
    expect(back.eq(out.doc)).toBe(true);
    expect(blockToMarkdown(nodeOf(resolve(back, 'accept'), p))).toBe('Ask @[Ada](arxtic-user:u1) about it.');
    expect(resolve(back, 'reject').eq(d)).toBe(true);
  });

  it('removes a mention and a line break by attribute', () => {
    const d = section('Ask @[Ada](arxtic-user:u1) now<br>please.');
    const p = firstOf(d, 'paragraph');
    const out = patch(d, (x) => [replace(x, p, 'Ask now please.')]);
    expect(find(out.doc, (n) => n.type.name === 'mention').node.attrs['suggestion']).toEqual({ id: SUGGESTION, op: 'delete' });
    expect(find(out.doc, (n) => n.type.name === 'hardBreak').node.attrs['suggestion']).toEqual({ id: SUGGESTION, op: 'delete' });
    expect(blockHash(nodeOf(out.doc, p))).toBe(blockHash(nodeOf(d, p)));
    expect(blockToMarkdown(nodeOf(resolve(out.doc, 'accept'), p))).toBe('Ask now please.');
    expect(resolve(out.doc, 'reject').eq(d)).toBe(true);
  });

  it('adds list items holding a mention through the attribute too', () => {
    const d = section('- Alpha');
    const list = firstOf(d, 'bulletList');
    const out = patch(d, () => [{ op: 'insert_after', block: list, markdown: '- Ping @[Ada](arxtic-user:u1)' }]);
    expect(find(out.doc, (n) => n.type.name === 'mention').node.attrs['suggestion']).toEqual({ id: SUGGESTION, op: 'insert' });
    expect(blockHash(nodeOf(out.doc, list))).toBe(blockHash(nodeOf(d, list)));
    expect(resolve(out.doc, 'reject').eq(d)).toBe(true);
  });
});

describe('removed items and rows holding inline atoms', () => {
  /** No suggestion mark on any inline atom (C2), and the state survives Yjs unchanged. */
  function checkAtoms(d: PMNode) {
    d.descendants((n) => {
      if (n.isInline && !n.isText) expect(n.marks.filter((m) => m.type.name.startsWith('suggestion')), n.type.name).toEqual([]);
      return true;
    });
    const ydoc = new Y.Doc();
    writeNodeToYDoc(ydoc, d);
    const back = yDocToNode(ydoc);
    expect(back.eq(d)).toBe(true);
    return back;
  }

  it.each([
    ['a list item', '- Ask @[Ann](arxtic-user:u1)<br>now\n- B', '- B', 'bulletList'],
    ['a table row', '| A | B |\n| - | - |\n| Ask @[Ann](arxtic-user:u1)<br>now | 1 |\n| C | 2 |', '| A | B |\n| - | - |\n| C | 2 |', 'table'],
  ])('%s with a mention and a line break: accept, reject and Yjs', (_name, before, after, type) => {
    const d = section(before);
    const block = firstOf(d, type);
    const out = patch(d, (x) => [replace(x, block, after)]);
    expect(out.conflicts).toEqual([]);
    expect(find(out.doc, (n) => n.type.name === 'mention').node.attrs['suggestion']).toEqual({ id: SUGGESTION, op: 'delete' });
    expect(find(out.doc, (n) => n.type.name === 'hardBreak').node.attrs['suggestion']).toEqual({ id: SUGGESTION, op: 'delete' });
    // Read back through Yjs, as the collab service does, then resolve.
    const back = checkAtoms(out.doc);
    expect(blockHash(nodeOf(back, block))).toBe(blockHash(nodeOf(d, block)));
    for (const action of ['accept', 'reject'] as const) {
      const state = stateOf(back);
      const { tr, remainingBlocks } = resolveSuggestion(state, SUGGESTION, action);
      const resolved = state.apply(tr).doc;
      expect(remainingBlocks).toEqual([]);
      expect(buildProjection(resolved).suggestions).toEqual([]);
      checkAtoms(resolved);
      if (action === 'reject') expect(resolved.eq(d)).toBe(true);
      else expect(blockToMarkdown(nodeOf(resolved, block))).toBe(blockToMarkdown(section(after).child(1).firstChild!));
    }
  });
});

describe('mention targets', () => {
  it('count in the diff: a mention that points elsewhere is a change', () => {
    const d = section('Ask @[Ann](arxtic-user:u1) now.');
    const p = firstOf(d, 'paragraph');
    const out = patch(d, (x) => [replace(x, p, 'Ask @[Ann](arxtic-user:u9) now.')]);
    expect(out.tr.docChanged).toBe(true);
    const mentions: unknown[] = [];
    out.doc.descendants((n) => {
      if (n.type.name === 'mention') mentions.push([n.attrs['id'], n.attrs['suggestion']?.op]);
      return true;
    });
    expect(mentions).toEqual([
      ['u1', 'delete'],
      ['u9', 'insert'],
    ]);
    expect(blockToMarkdown(nodeOf(resolve(out.doc, 'accept'), p))).toBe('Ask @[Ann](arxtic-user:u9) now.');
    expect(resolve(out.doc, 'reject').eq(d)).toBe(true);
  });
});

describe("deleting a section's only block, then inserting", () => {
  it('gives the same result directly as when accepted', () => {
    const d = doc(`<!-- live:${SECTION} -->\n\nOnly.\n\n<!-- /live -->`);
    const [only] = buildProjection(d).sections[0]!.blocks as [string];
    const edits = (x: PMNode): PatchEdit[] => [
      { op: 'delete', block: only, baseHash: blockHash(nodeOf(x, only)) },
      { op: 'insert_after', block: only, markdown: 'New.' },
    ];
    const direct = patch(d, edits, { mode: 'direct' });
    const accepted = resolve(patch(d, edits).doc, 'accept');
    expect(sectionMarkdown(direct.doc)).toEqual(['New.']);
    expect(sectionMarkdown(accepted)).toEqual(['New.']);
  });
});

describe('suggestions on inline code', () => {
  it('change a word inside inline code with marks on the code text; accept and reject', () => {
    const d = section('Run `npm ci` and [the `build()` step](https://x.example) first.');
    const p = firstOf(d, 'paragraph');
    const next = 'Run `npm install` and [the `test()` step](https://x.example) first.';
    const out = patch(d, (x) => [replace(x, p, next)]);
    expect(out.conflicts).toEqual([]);
    expect(suggestionMarks(out.doc)).toEqual(['delete:ci', 'insert:install', 'delete:build', 'insert:test']);
    // The code mark (and the link) stay on the suggested text.
    const inserted = find(out.doc, (n) => n.isText && n.text === 'install').node;
    expect(inserted.marks.map((m) => m.type.name).sort()).toEqual(['code', 'suggestionInsert']);
    const linked = find(out.doc, (n) => n.isText && n.text === 'test').node;
    expect(linked.marks.map((m) => m.type.name).sort()).toEqual(['code', 'link', 'suggestionInsert']);
    expect(blockHash(nodeOf(out.doc, p))).toBe(blockHash(nodeOf(d, p)));
    expect(blockToMarkdown(nodeOf(resolve(out.doc, 'accept'), p))).toBe(next);
    expect(resolve(out.doc, 'reject').eq(d)).toBe(true);
  });
});

describe('huge rewrites', () => {
  it('fall back to replacing the whole text, quickly', () => {
    const words = (seed: string, n: number) => Array.from({ length: n }, (_, i) => `${seed}${(i * 7919) % 5000}`).join(' ');
    const d = section(words('a', 5000));
    const p = firstOf(d, 'paragraph');
    const t = performance.now();
    const out = patch(d, (x) => [replace(x, p, words('b', 5000))]);
    expect(performance.now() - t).toBeLessThan(3000);
    expect(blockToMarkdown(nodeOf(resolve(out.doc, 'accept'), p))).toBe(words('b', 5000));
    expect(resolve(out.doc, 'reject').eq(d)).toBe(true);
  });
});

describe('empty inserts and the merge rules', () => {
  it('rejects inserting an empty list item or table row', () => {
    const d = section('- Alpha\n\n| A | B |\n| - | - |\n| 1 | 2 |');
    const list = firstOf(d, 'bulletList');
    const table = firstOf(d, 'table');
    const out = patch(d, () => [
      { op: 'insert_after', block: list, markdown: '-' },
      { op: 'insert_after', block: table, markdown: '|  |  |' },
    ]);
    expect(out.conflicts.map((c) => c.reason)).toEqual(['invalid-markdown', 'invalid-markdown']);
    expect(out.tr.docChanged).toBe(false);
  });

  it('merges bare rows only when their cell count matches, and a whole table only when its header does', () => {
    const d = section('| A | B |\n| - | - |\n| 1 | 2 |');
    const table = firstOf(d, 'table');
    const out = patch(d, () => [
      { op: 'insert_after', block: table, markdown: '| 3 | 4 | 5 |' },
      { op: 'insert_after', block: table, markdown: '| X | Y |\n| - | - |\n| 6 | 7 |' },
      { op: 'insert_after', block: table, markdown: '| A | B |\n| - | - |\n| 8 | 9 |' },
    ]);
    expect(out.conflicts).toEqual([]);
    const accepted = sectionMarkdown(resolve(out.doc, 'accept'));
    // The matching table's row joined; the other two became blocks of their own.
    expect(accepted).toHaveLength(3);
    expect(accepted[0]).toBe('| A   | B   |\n| --- | --- |\n| 1   | 2   |\n| 8   | 9   |');
  });
});
