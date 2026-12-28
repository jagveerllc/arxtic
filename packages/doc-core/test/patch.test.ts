import type { Node as PMNode } from '@tiptap/pm/model';
import { describe, expect, it } from 'vitest';
import * as Y from 'yjs';
import {
  applyBlockPatch,
  blockHash,
  blockToMarkdown,
  buildProjection,
  docToMarkdown,
  resolveSuggestion,
  resolvedBlocks,
  sectionDeletion,
  sectionRender,
  undoResolve,
  writeNodeToYDoc,
  writeTransactionToYDoc,
  yDocToNode,
  type PatchEdit,
} from '../src/index.js';
import { SECTION, SECTION_2, SUGGESTION, doc, find, schema, stateOf, suggestionMarks } from './helpers.js';

const OTHER = 'b7c1d2e3-2222-4c3a-8d7e-000000000002';

const MD = `# Brief

Intro paragraph.

<!-- live:${SECTION} -->

## Pricing

The Starter plan costs **$12** per month for 3 seats.

| Plan | Price | Seats |
| --- | --- | --- |
| Starter | $12 | 3 |
| Team | $40 | 10 |

- Alpha ships in May
- Beta ships in June
- Gamma ships in July

\`\`\`mermaid
graph TD; A-->B
\`\`\`

<!-- /live -->

<!-- live:${SECTION_2} -->

Other section.

<!-- /live -->

Outro.
`;

const base = () => doc(MD);
/** The ID of the section block of this type (the first one). */
const idOf = (d: PMNode, type: string, sectionId = SECTION) =>
  buildProjection(d).blocks.find((b) => b.sectionId === sectionId && b.type === type)!.id;
const nodeOf = (d: PMNode, id: string) => find(d, (n) => n.attrs['id'] === id).node;

function patch(d: PMNode, edits: PatchEdit[], opts: { mode?: 'suggest' | 'direct'; suggestionId?: string; sectionId?: string } = {}) {
  const state = stateOf(d);
  const result = applyBlockPatch(state, {
    sectionId: opts.sectionId ?? SECTION,
    suggestionId: opts.suggestionId ?? SUGGESTION,
    mode: opts.mode ?? 'suggest',
    edits,
  });
  const next = state.apply(result.tr);
  next.doc.check();
  return { ...result, doc: next.doc };
}

const replace = (d: PMNode, id: string, markdown: string): PatchEdit => ({ op: 'replace', block: id, markdown, baseHash: blockHash(nodeOf(d, id)) });
const resolve = (d: PMNode, action: 'accept' | 'reject', blocks?: string[], sid = SUGGESTION) => {
  const state = stateOf(d);
  const { tr, remainingBlocks } = resolveSuggestion(state, sid, action, blocks);
  const next = state.apply(tr).doc;
  next.check();
  return { doc: next, remainingBlocks, tr };
};
const md = (d: PMNode, id: string) => blockToMarkdown(nodeOf(d, id));

describe('applyBlockPatch: text', () => {
  it('turns a replace into word-level suggestion marks, leaving the accepted view alone', () => {
    const d = base();
    const p = idOf(d, 'paragraph');
    const out = patch(d, [replace(d, p, 'The Starter plan costs **$15** per month for 5 seats.')]);
    expect(out).toMatchObject({ applied: [0], conflicts: [] });
    expect(suggestionMarks(out.doc)).toEqual(['delete:12', 'insert:15', 'delete:3', 'insert:5']);
    expect(out.tr.getMeta('addToHistory')).toBe(false);
    expect(blockHash(nodeOf(out.doc, p))).toBe(blockHash(nodeOf(d, p)));
    expect(buildProjection(out.doc).suggestions).toEqual([{ id: SUGGESTION, blocks: [p] }]);
    expect(nodeOf(out.doc, p).attrs['id']).toBe(p);

    expect(md(resolve(out.doc, 'accept').doc, p)).toBe('The Starter plan costs **$15** per month for 5 seats.');
    expect(resolve(out.doc, 'reject').doc.eq(d)).toBe(true);
  });

  it('shows a change of marks alone as a deletion and an insertion', () => {
    const d = base();
    const p = idOf(d, 'paragraph');
    const out = patch(d, [replace(d, p, 'The Starter plan costs $12 per month for 3 seats.')]);
    expect(suggestionMarks(out.doc)).toEqual(['delete:$12', 'insert:$12']);
    expect(md(resolve(out.doc, 'accept').doc, p)).toBe('The Starter plan costs $12 per month for 3 seats.');
  });

  it('treats punctuation as its own token', () => {
    const d = base();
    const p = idOf(d, 'paragraph');
    const out = patch(d, [replace(d, p, 'The Starter plan costs **$12** per month, for 3 seats!')]);
    expect(suggestionMarks(out.doc)).toEqual(['insert:,', 'delete:.', 'insert:!']);
  });

  it('applies a replace that changes nothing as a no-op', () => {
    const d = base();
    const p = idOf(d, 'paragraph');
    const out = patch(d, [replace(d, p, 'The  Starter plan costs **$12** per month for 3 seats.')]);
    expect(out.applied).toEqual([0]);
    expect(out.tr.docChanged).toBe(false);
  });

  it("refuses to edit a block that holds another pending suggestion (suggestions never overlap)", () => {
    const d = base();
    const p = idOf(d, 'paragraph');
    const first = patch(d, [replace(d, p, 'The Starter plan really costs **$12** per month for 3 seats.')], { suggestionId: OTHER });
    // The accepted view is unchanged, so the base hash still matches; the pending suggestion is the conflict.
    expect(blockHash(nodeOf(first.doc, p))).toBe(blockHash(nodeOf(d, p)));
    const second = patch(first.doc, [
      replace(first.doc, p, 'The Starter plan costs **$15** per month for 3 seats.'),
      { op: 'delete', block: p, baseHash: blockHash(nodeOf(first.doc, p)) },
    ]);
    expect(second.conflicts).toEqual([
      { edit: 0, reason: 'pending-suggestion' },
      { edit: 1, reason: 'pending-suggestion' },
    ]);
    expect(second.tr.docChanged).toBe(false);
    // Once it is resolved, the edit applies.
    const resolved = resolve(first.doc, 'reject', undefined, OTHER).doc;
    expect(patch(resolved, [replace(resolved, p, 'The Starter plan costs **$15** per month for 3 seats.')]).conflicts).toEqual([]);
  });

  it('applies the same words directly in direct mode, keeping the block ID', () => {
    const d = base();
    const p = idOf(d, 'paragraph');
    const out = patch(d, [replace(d, p, 'The Starter plan costs **$15** per month for 5 seats.')], { mode: 'direct' });
    expect(suggestionMarks(out.doc)).toEqual([]);
    expect(md(out.doc, p)).toBe('The Starter plan costs **$15** per month for 5 seats.');
  });

  it('writes only the changed tokens to Yjs', () => {
    const d = base();
    const p = idOf(d, 'paragraph');
    const strings = (mode: 'suggest' | 'direct') => {
      const ydoc = new Y.Doc();
      writeNodeToYDoc(ydoc, d);
      const sv = Y.encodeStateVector(ydoc);
      const state = stateOf(yDocToNode(ydoc));
      const { tr } = applyBlockPatch(state, {
        sectionId: SECTION,
        suggestionId: SUGGESTION,
        mode,
        edits: [replace(d, p, 'The Starter plan costs **$15** per month for 5 seats.')],
      });
      writeTransactionToYDoc(ydoc, tr);
      expect(yDocToNode(ydoc).eq(tr.doc)).toBe(true);
      return Y.decodeUpdate(Y.encodeStateAsUpdate(ydoc, sv))
        .structs.map((s) => (s as unknown as { content?: { str?: string } }).content?.str)
        .filter((s): s is string => typeof s === 'string')
        .sort();
    };
    expect(strings('suggest')).toEqual(['15', '5']);
    // Directly, Yjs even keeps the "1" of "12".
    expect(strings('direct').join('').length).toBeLessThanOrEqual(3);
  });
});

describe('applyBlockPatch: lists', () => {
  const LIST = '- Alpha ships in May\n- Beta ships in June\n- Gamma ships in July';

  it('diffs a changed item inside the item', () => {
    const d = base();
    const list = idOf(d, 'bulletList');
    const out = patch(d, [replace(d, list, LIST.replace('June', 'August'))]);
    expect(suggestionMarks(out.doc)).toEqual(['delete:June', 'insert:August']);
  });

  it('aligns lists whose item count differs: an added item', () => {
    const d = base();
    const list = idOf(d, 'bulletList');
    const out = patch(d, [replace(d, list, '- Alpha ships in May\n- Beta ships in June\n- Delta ships in June\n- Gamma ships in July')]);
    expect(suggestionMarks(out.doc)).toEqual(['insert:Delta ships in June']);
    expect(blockHash(nodeOf(out.doc, list))).toBe(blockHash(nodeOf(d, list)));
    expect(md(resolve(out.doc, 'accept').doc, list)).toBe('- Alpha ships in May\n- Beta ships in June\n- Delta ships in June\n- Gamma ships in July');
    expect(resolve(out.doc, 'reject').doc.eq(d)).toBe(true);
  });

  it('aligns lists whose item count differs: a removed item and an edited one', () => {
    const d = base();
    const list = idOf(d, 'bulletList');
    const out = patch(d, [replace(d, list, '- Alpha ships in April\n- Gamma ships in July')]);
    expect(suggestionMarks(out.doc)).toEqual(['delete:May', 'insert:April', 'delete:Beta ships in June']);
    const accepted = resolve(out.doc, 'accept').doc;
    // The emptied item goes with its text.
    expect(md(accepted, list)).toBe('- Alpha ships in April\n- Gamma ships in July');
    expect(resolve(out.doc, 'reject').doc.eq(d)).toBe(true);
  });

  it('replaces an item that shares nothing with its replacement', () => {
    const d = base();
    const list = idOf(d, 'bulletList');
    const out = patch(d, [replace(d, list, '- Zeta launched\n- Beta ships in June\n- Gamma ships in July')]);
    expect(suggestionMarks(out.doc)).toEqual(['delete:Alpha ships in May', 'insert:Zeta launched']);
    expect(md(resolve(out.doc, 'accept').doc, list)).toBe('- Zeta launched\n- Beta ships in June\n- Gamma ships in July');
  });

  it('follows nested lists', () => {
    const d = doc(`<!-- live:${SECTION} -->\n\n- Parent\n  - Child one\n  - Child two\n- Next\n\n<!-- /live -->`);
    const list = idOf(d, 'bulletList');
    const out = patch(d, [replace(d, list, '- Parent\n  - Child one\n  - Child 2\n  - Child three\n- Next')]);
    expect(suggestionMarks(out.doc)).toEqual(['delete:two', 'insert:2', 'insert:Child three']);
    expect(md(resolve(out.doc, 'accept').doc, list)).toBe('- Parent\n  - Child one\n  - Child 2\n  - Child three\n- Next');
  });

  it('shows a checked task as the old item removed and the new one added', () => {
    const d = doc(`<!-- live:${SECTION} -->\n\n- [ ] Write the brief\n- [ ] Ship it\n\n<!-- /live -->`);
    const list = idOf(d, 'taskList');
    const out = patch(d, [replace(d, list, '- [x] Write the brief\n- [ ] Ship it')]);
    expect(suggestionMarks(out.doc)).toEqual(['delete:Write the brief', 'insert:Write the brief']);
    expect(md(resolve(out.doc, 'accept').doc, list)).toBe('- [x] Write the brief\n- [ ] Ship it');
  });

  it('aligns lists directly in direct mode, keeping the IDs of kept items', () => {
    const d = base();
    const list = idOf(d, 'bulletList');
    const itemIds = (n: PMNode) => {
      const ids: string[] = [];
      nodeOf(n, list).forEach((c) => ids.push(c.attrs['id'] as string));
      return ids;
    };
    const before = itemIds(d);
    const out = patch(d, [replace(d, list, '- Zeta first\n- Alpha ships in May\n- Gamma ships in August')], { mode: 'direct' });
    expect(md(out.doc, list)).toBe('- Zeta first\n- Alpha ships in May\n- Gamma ships in August');
    const after = itemIds(out.doc);
    expect(after[1]).toBe(before[0]);
    expect(after[2]).toBe(before[2]);
    expect(suggestionMarks(out.doc)).toEqual([]);
  });
});

describe('applyBlockPatch: tables', () => {
  const TABLE = '| Plan | Price | Seats |\n| --- | --- | --- |\n| Starter | $12 | 3 |\n| Team | $40 | 10 |';

  it('diffs a table with the same shape cell by cell', () => {
    const d = base();
    const table = idOf(d, 'table');
    const out = patch(d, [replace(d, table, TABLE.replace('$40', '$45'))]);
    expect(suggestionMarks(out.doc)).toEqual(['delete:40', 'insert:45']);
    expect(md(resolve(out.doc, 'accept').doc, table)).toContain('| Team    | $45   | 10    |');
  });

  it('aligns rows when the row count differs: an added row', () => {
    const d = base();
    const table = idOf(d, 'table');
    const out = patch(d, [replace(d, table, `${TABLE}\n| Scale | $60 | 50 |`)]);
    expect(suggestionMarks(out.doc)).toEqual(['insert:Scale', 'insert:$60', 'insert:50']);
    const accepted = resolve(out.doc, 'accept').doc;
    expect(nodeOf(accepted, table).childCount).toBe(4);
    expect(resolve(out.doc, 'reject').doc.eq(d)).toBe(true);
  });

  it('aligns rows when the row count differs: a removed row', () => {
    const d = base();
    const table = idOf(d, 'table');
    const out = patch(d, [replace(d, table, '| Plan | Price | Seats |\n| --- | --- | --- |\n| Team | $40 | 10 |')]);
    expect(suggestionMarks(out.doc)).toEqual(['delete:Starter', 'delete:$12', 'delete:3']);
    expect(md(resolve(out.doc, 'accept').doc, table)).toBe('| Plan | Price | Seats |\n| ---- | ----- | ----- |\n| Team | $40   | 10    |');
  });

  it('replaces a table whose columns change as a whole', () => {
    const d = base();
    const table = idOf(d, 'table');
    const out = patch(d, [replace(d, table, '| Plan | Price |\n| --- | --- |\n| Starter | $12 |')]);
    expect(nodeOf(out.doc, table).attrs['suggestion']).toEqual({ id: SUGGESTION, op: 'delete' });
    const p = buildProjection(out.doc);
    expect(p.suggestions[0]!.blocks).toHaveLength(2);
    const added = p.suggestions[0]!.blocks[1]!;
    expect(added).not.toBe(table);
    expect(nodeOf(out.doc, added).attrs['suggestion']).toEqual({ id: SUGGESTION, op: 'insert' });
    expect(p.blocks.some((b) => b.id === added)).toBe(false);
    const accepted = resolve(out.doc, 'accept').doc;
    expect(buildProjection(accepted).blocks.find((b) => b.id === added)!.markdown).toBe('| Plan    | Price |\n| ------- | ----- |\n| Starter | $12   |');
    expect(buildProjection(accepted).blocks.some((b) => b.id === table)).toBe(false);
    expect(resolve(out.doc, 'reject').doc.eq(d)).toBe(true);
  });

  it('applies cell changes directly in direct mode', () => {
    const d = base();
    const table = idOf(d, 'table');
    const out = patch(d, [replace(d, table, TABLE.replace('$40', '$45'))], { mode: 'direct' });
    expect(md(out.doc, table)).toBe(blockToMarkdown(doc(TABLE.replace('$40', '$45')).firstChild!));
  });
});

describe('applyBlockPatch: structural changes', () => {
  it('replaces a block whose type changes: the old one keeps its ID, the new one gets a fresh one', () => {
    const d = base();
    const p = idOf(d, 'paragraph');
    const out = patch(d, [replace(d, p, '### The Starter plan costs $12')]);
    expect(nodeOf(out.doc, p).attrs['suggestion']).toEqual({ id: SUGGESTION, op: 'delete' });
    const section = buildProjection(out.doc).sections[0]!;
    expect(section.blocks).toContain(p);
    const { blocks } = buildProjection(out.doc).suggestions[0]!;
    expect(blocks[0]).toBe(p);
    expect(nodeOf(out.doc, blocks[1]!).type.name).toBe('heading');
  });

  it('replaces a diagram and a code block as a whole', () => {
    const d = base();
    const mermaid = idOf(d, 'mermaid');
    const out = patch(d, [replace(d, mermaid, '```mermaid\ngraph TD; A-->C\n```')]);
    expect(nodeOf(out.doc, mermaid).attrs['suggestion']).toEqual({ id: SUGGESTION, op: 'delete' });
    const code = doc(`<!-- live:${SECTION} -->\n\n\`\`\`js\nlet a = 1\n\`\`\`\n\n<!-- /live -->`);
    const codeId = idOf(code, 'codeBlock');
    expect(nodeOf(patch(code, [replace(code, codeId, '```js\nlet a = 2\n```')]).doc, codeId).attrs['suggestion']).toEqual({
      id: SUGGESTION,
      op: 'delete',
    });
    // Directly, code is diffed like text.
    const direct = patch(code, [replace(code, codeId, '```js\nlet a = 2\n```')], { mode: 'direct' });
    expect(md(direct.doc, codeId)).toBe('```js\nlet a = 2\n```');
  });

  it('replaces one block with several', () => {
    const d = base();
    const p = idOf(d, 'paragraph');
    const out = patch(d, [replace(d, p, 'First new paragraph.\n\nSecond new paragraph.')]);
    const blocks = buildProjection(out.doc).suggestions[0]!.blocks;
    expect(blocks).toHaveLength(3);
    const accepted = resolve(out.doc, 'accept').doc;
    expect(buildProjection(accepted).sections[0]!.blocks).toHaveLength(6);
  });

  it('gives the old ID to the first new block in direct mode', () => {
    const d = base();
    const p = idOf(d, 'paragraph');
    const out = patch(d, [replace(d, p, '### New heading\n\nAnd a paragraph.')], { mode: 'direct' });
    const section = buildProjection(out.doc).sections[0]!;
    expect(section.blocks[1]).toBe(p);
    expect(nodeOf(out.doc, p).type.name).toBe('heading');
    expect(section.blocks).toHaveLength(6);
  });
});

describe('applyBlockPatch: inserts and deletes', () => {
  it('inserts blocks as pending insertions, ignoring baseHash', () => {
    const d = base();
    const heading = idOf(d, 'heading');
    const out = patch(d, [
      { op: 'insert_after', block: heading, markdown: 'After the heading.', baseHash: 'stale' },
      { op: 'insert_before', block: heading, markdown: 'Before the heading.' },
    ]);
    expect(out.applied).toEqual([0, 1]);
    const section = out.doc.child(2);
    expect([section.child(0).textContent, section.child(1).textContent, section.child(2).textContent]).toEqual([
      'Before the heading.',
      'Pricing',
      'After the heading.',
    ]);
    expect(section.child(0).attrs['suggestion']).toEqual({ id: SUGGESTION, op: 'insert' });
    expect(buildProjection(out.doc).sections[0]!.blocks).toEqual(buildProjection(d).sections[0]!.blocks);
    expect(resolve(out.doc, 'reject').doc.eq(d)).toBe(true);
  });

  it('deletes a block as a pending deletion, or directly', () => {
    const d = base();
    const mermaid = idOf(d, 'mermaid');
    const edit: PatchEdit = { op: 'delete', block: mermaid, baseHash: blockHash(nodeOf(d, mermaid)) };
    const out = patch(d, [edit]);
    expect(nodeOf(out.doc, mermaid).attrs['suggestion']).toEqual({ id: SUGGESTION, op: 'delete' });
    expect(buildProjection(resolve(out.doc, 'accept').doc).blocks.some((b) => b.id === mermaid)).toBe(false);
    const direct = patch(d, [edit], { mode: 'direct' });
    expect(buildProjection(direct.doc).blocks.some((b) => b.id === mermaid)).toBe(false);
  });

  it('keeps a section non-empty when its only block is deleted directly', () => {
    const d = base();
    const only = idOf(d, 'paragraph', SECTION_2);
    const out = patch(d, [{ op: 'delete', block: only, baseHash: blockHash(nodeOf(d, only)) }], { mode: 'direct', sectionId: SECTION_2 });
    const section = buildProjection(out.doc).sections[1]!;
    expect(section.blocks).toHaveLength(1);
    expect(section.blocks[0]).not.toBe(only);
    expect(nodeOf(out.doc, section.blocks[0]!).textContent).toBe('');
  });
});

describe('applyBlockPatch: Add new items', () => {
  it('adds list entries inserted next to a list to that list, at the top or the bottom', () => {
    const d = base();
    const list = idOf(d, 'bulletList');
    const out = patch(d, [
      { op: 'insert_before', block: list, markdown: '- Omega ships in April' },
      { op: 'insert_after', block: list, markdown: '- Delta ships in August\n- Epsilon ships in September' },
    ]);
    expect(out.applied).toEqual([0, 1]);
    expect(buildProjection(out.doc).sections[0]!.blocks).toEqual(buildProjection(d).sections[0]!.blocks);
    expect(suggestionMarks(out.doc)).toEqual(['insert:Omega ships in April', 'insert:Delta ships in August', 'insert:Epsilon ships in September']);
    expect(md(resolve(out.doc, 'accept').doc, list)).toBe(
      '- Omega ships in April\n- Alpha ships in May\n- Beta ships in June\n- Gamma ships in July\n- Delta ships in August\n- Epsilon ships in September',
    );
    expect(resolve(out.doc, 'reject').doc.eq(d)).toBe(true);
  });

  it('adds table rows next to a table to it, below the header, dropping a repeated header', () => {
    const d = base();
    const table = idOf(d, 'table');
    const out = patch(d, [
      { op: 'insert_after', block: table, markdown: '| Plan | Price | Seats |\n| --- | --- | --- |\n| Scale | $60 | 50 |' },
      { op: 'insert_before', block: table, markdown: '| Free | $0 | 1 |' },
    ]);
    expect(out.applied).toEqual([0, 1]);
    const accepted = resolve(out.doc, 'accept').doc;
    expect(md(accepted, table)).toBe(
      '| Plan    | Price | Seats |\n| ------- | ----- | ----- |\n| Free    | $0    | 1     |\n| Starter | $12   | 3     |\n| Team    | $40   | 10    |\n| Scale   | $60   | 50    |',
    );
  });

  it('inserts other blocks next to a list as blocks of their own', () => {
    const d = base();
    const list = idOf(d, 'bulletList');
    const out = patch(d, [{ op: 'insert_after', block: list, markdown: '1. An ordered list' }]);
    expect(buildProjection(out.doc).suggestions[0]!.blocks).toHaveLength(1);
    expect(buildProjection(out.doc).suggestions[0]!.blocks[0]).not.toBe(list);
  });

  it('adds entries directly in direct mode', () => {
    const d = base();
    const list = idOf(d, 'bulletList');
    const out = patch(d, [{ op: 'insert_after', block: list, markdown: '- Delta ships in August' }], { mode: 'direct' });
    expect(md(out.doc, list)).toBe('- Alpha ships in May\n- Beta ships in June\n- Gamma ships in July\n- Delta ships in August');
  });
});

describe('applyBlockPatch: conflicts', () => {
  it('rejects a stale or missing base hash, and a second edit of the same block', () => {
    const d = base();
    const p = idOf(d, 'paragraph');
    const out = patch(d, [
      { op: 'replace', block: p, markdown: 'x', baseHash: 'stale' },
      { op: 'replace', block: p, markdown: 'x' },
      { op: 'delete', block: p },
      replace(d, p, 'Changed.'),
      replace(d, p, 'Changed again.'),
    ]);
    expect(out.applied).toEqual([3]);
    expect(out.conflicts).toEqual([
      { edit: 0, reason: 'hash-mismatch' },
      { edit: 1, reason: 'hash-mismatch' },
      { edit: 2, reason: 'hash-mismatch' },
      { edit: 4, reason: 'hash-mismatch' },
    ]);
  });

  it('reports missing blocks and blocks outside the section', () => {
    const d = base();
    const intro = buildProjection(d).blocks.find((b) => b.sectionId === null && b.type === 'paragraph')!.id;
    const other = idOf(d, 'paragraph', SECTION_2);
    const item = nodeOf(d, idOf(d, 'bulletList')).firstChild!.attrs['id'] as string;
    const out = patch(d, [
      { op: 'insert_after', block: 'nope', markdown: 'x' },
      { op: 'insert_after', block: intro, markdown: 'x' },
      { op: 'insert_after', block: other, markdown: 'x' },
      { op: 'insert_after', block: item, markdown: 'x' },
    ]);
    expect(out.conflicts).toEqual([
      { edit: 0, reason: 'missing-block' },
      { edit: 1, reason: 'outside-section' },
      { edit: 2, reason: 'outside-section' },
      { edit: 3, reason: 'missing-block' },
    ]);
    expect(out.tr.docChanged).toBe(false);
    expect(patch(d, [{ op: 'insert_after', block: intro, markdown: 'x' }], { sectionId: '00000000-0000-4000-8000-000000000000' }).conflicts).toEqual([
      { edit: 0, reason: 'missing-block' },
    ]);
  });

  it("treats a block another suggestion inserts as missing", () => {
    const d = base();
    const heading = idOf(d, 'heading');
    const first = patch(d, [{ op: 'insert_after', block: heading, markdown: 'Pending.' }], { suggestionId: OTHER });
    const pending = buildProjection(first.doc).suggestions[0]!.blocks[0]!;
    expect(patch(first.doc, [{ op: 'insert_after', block: pending, markdown: 'x' }]).conflicts).toEqual([{ edit: 0, reason: 'missing-block' }]);
  });

  it('rejects Markdown that is empty or holds a live section', () => {
    const d = base();
    const p = idOf(d, 'paragraph');
    const out = patch(d, [
      replace(d, p, ''),
      { op: 'insert_after', block: p, markdown: '   \n\n' },
      { op: 'insert_after', block: p },
      { op: 'insert_after', block: p, markdown: `<!-- live:${SECTION_2} -->\n\nx\n\n<!-- /live -->` },
    ]);
    expect(out.conflicts.map((c) => c.reason)).toEqual(['invalid-markdown', 'invalid-markdown', 'invalid-markdown', 'invalid-markdown']);
    expect(out.tr.docChanged).toBe(false);
  });

  it('drops disallowed links in patch Markdown', () => {
    const d = base();
    const p = idOf(d, 'paragraph');
    const out = patch(d, [{ op: 'insert_after', block: p, markdown: '[click](javascript:alert(1))' }]);
    expect(docToMarkdown(resolve(out.doc, 'accept').doc)).not.toContain('javascript:');
  });

  it('applies the other edits when one conflicts', () => {
    const d = base();
    const p = idOf(d, 'paragraph');
    const out = patch(d, [{ op: 'delete', block: 'nope', baseHash: 'x' }, replace(d, p, 'The Starter plan costs **$15** per month for 3 seats.')]);
    expect(out.applied).toEqual([1]);
    expect(suggestionMarks(out.doc)).toEqual(['delete:12', 'insert:15']);
  });

  it('throws on an unknown op or mode', () => {
    const d = base();
    expect(() => patch(d, [{ op: 'move' as PatchEdit['op'], block: 'x' }])).toThrow(TypeError);
    expect(() => patch(d, [], { mode: 'auto' as 'direct' })).toThrow(TypeError);
  });
});

describe('applyBlockPatch: edit blocks (C3)', () => {
  const pricing = (d: PMNode) => idOf(d, 'paragraph');
  const heading = (d: PMNode) => idOf(d, 'heading');

  it('names each edit\'s blocks: an in-place replace its target, an insert its new blocks, a conflict none', () => {
    const d = base();
    const r = patch(d, [
      replace(d, pricing(d), 'The Starter plan costs **$15** per month for 3 seats.'),
      { op: 'insert_after', block: heading(d), markdown: 'New paragraph one.\n\nNew paragraph two.' },
      { op: 'replace', block: heading(d), markdown: '## Prices', baseHash: 'stale' },
    ]);
    expect(r.applied).toEqual([0, 1]);
    expect(r.editBlocks[0]).toEqual([pricing(d)]);
    expect(r.editBlocks[1]).toHaveLength(2);
    expect(r.editBlocks[1]).not.toContain(heading(d));
    expect(r.editBlocks[2]).toEqual([]);
    // The inserted blocks hold the suggestion, and the accepted view leaves them out of the projection's blocks.
    const projection = buildProjection(r.doc);
    const listing = projection.suggestions.find((s) => s.id === SUGGESTION)!;
    for (const id of r.editBlocks[1]!) {
      expect(listing.blocks).toContain(id);
      expect(projection.blocks.map((b) => b.id)).not.toContain(id);
    }
  });

  it('names the old block and the new ones for a structural replace, and the list an item merged into', () => {
    const d = base();
    const list = idOf(d, 'bulletList');
    const r = patch(d, [
      replace(d, pricing(d), '> A quote now.'),
      { op: 'insert_after', block: list, markdown: '- Delta ships in August' },
    ]);
    expect(r.editBlocks[0]![0]).toBe(pricing(d));
    expect(r.editBlocks[0]!.length).toBeGreaterThan(1);
    expect(r.editBlocks[1]).toEqual([list]);
  });

  it('names the target of a delete, and nothing for a replace that changes nothing', () => {
    const d = base();
    const r = patch(d, [
      { op: 'delete', block: heading(d), baseHash: blockHash(nodeOf(d, heading(d))) },
      replace(d, pricing(d), 'The Starter plan costs **$12** per month for 3 seats.'),
    ]);
    expect(r.editBlocks).toEqual([[heading(d)], []]);
  });

  it('names the blocks in direct mode too', () => {
    const d = base();
    const r = patch(d, [{ op: 'insert_after', block: heading(d), markdown: 'Direct paragraph.' }], { mode: 'direct' });
    expect(r.editBlocks[0]).toHaveLength(1);
    expect(buildProjection(r.doc).blocks.map((b) => b.id)).toContain(r.editBlocks[0]![0]);
  });
});

describe('a section that is itself a pending insertion', () => {
  it('is not the section with its ID: patches, renders and the deletion count take the one of the document', () => {
    const d = base();
    const pending = schema.nodes['liveSection']!.create({ id: 'copy', sectionId: SECTION, suggestion: { id: OTHER, op: 'insert' } }, schema.nodes['paragraph']!.create({ id: 'copied' }, schema.text('Copied.')));
    const both = d.copy(d.content.addToStart(pending));
    const p = idOf(d, 'paragraph');
    const edits = [replace(both, p, 'The Starter plan costs **$15** per month for 3 seats.')];
    const [alone, beside] = [d, both].map((of) => patch(of, edits, { mode: 'direct' }));
    expect(beside).toMatchObject({ applied: [0], conflicts: [] });
    expect(beside!.doc.child(0).eq(pending)).toBe(true);
    expect(sectionDeletion(both, beside!.doc, SECTION)).toEqual(sectionDeletion(d, alone!.doc, SECTION));
    expect(sectionRender(both, SECTION, 'reader')).toEqual(sectionRender(d, SECTION, 'reader'));
    expect(patch(both, [{ op: 'insert_after', block: 'copied', markdown: 'More.' }]).conflicts).toEqual([{ edit: 0, reason: 'outside-section' }]);

    // Taking back an accept puts the block into that section too.
    const suggested = patch(both, edits).doc;
    const accepted = resolve(suggested, 'accept', [p]).doc;
    const undone = undoResolve(stateOf(accepted), resolvedBlocks(suggested, accepted, [p]));
    expect(undone?.doc.eq(suggested)).toBe(true);
  });
});

describe('resolveSuggestion: resolved blocks (C3)', () => {
  it('names the blocks whose marks this call resolved, and only those', () => {
    const d = base();
    const heading = idOf(d, 'heading');
    const p = patch(d, [
      { op: 'insert_after', block: heading, markdown: 'First new paragraph.' },
      replace(d, idOf(d, 'paragraph'), 'The Starter plan costs **$15** per month for 3 seats.'),
    ]);
    const [inserted] = p.editBlocks[0]!;
    const replaced = p.editBlocks[1]![0]!;

    const first = resolveSuggestion(stateOf(p.doc), SUGGESTION, 'accept', [inserted!]);
    expect(first.resolvedBlocks).toEqual([inserted]);
    expect(first.remainingBlocks).toEqual([replaced]);
    const after = stateOf(p.doc).apply(first.tr).doc;

    const again = resolveSuggestion(stateOf(after), SUGGESTION, 'accept', [inserted!]);
    expect(again.resolvedBlocks).toEqual([]);

    const rest = resolveSuggestion(stateOf(after), SUGGESTION, 'reject');
    expect(rest.resolvedBlocks).toEqual([replaced]);
    expect(rest.remainingBlocks).toEqual([]);
  });
});
