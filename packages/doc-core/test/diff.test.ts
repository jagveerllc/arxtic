import type { JSONContent } from '@tiptap/core';
import type { Node as PMNode } from '@tiptap/pm/model';
import { describe, expect, it } from 'vitest';
import { applyBlockPatch, blockHash, changedHeadings, diffDocs, diffWords, wordTokens, similarity, alignItems } from '../src/index.js';
import { SECTION, SUGGESTION, doc, find, stateOf } from './helpers.js';

const json = (d: PMNode) => d.toJSON() as JSONContent;
const nodeOf = (d: PMNode, id: string) => find(d, (n) => n.attrs['id'] === id).node;

const MD = `# Title

First paragraph.

<!-- live:${SECTION} -->

Price is $12 per month.

- one
- two

<!-- /live -->

Last paragraph.
`;

describe('changedHeadings', () => {
  const MARKDOWN = 'Opening.\n\n# Prices\n\nPro is $20.\n\n# Rivals\n\nFour of them.\n\n# Team\n\nSix people.\n';
  const before = json(doc(MARKDOWN));
  const change = (edit: (blocks: JSONContent[]) => void) => {
    const after = structuredClone(before);
    edit(after.content!);
    return changedHeadings(before, after);
  };

  it('names the headings above what was edited, added and removed, each once', () => {
    expect(change(() => undefined)).toEqual([]);
    expect(
      change((blocks) => {
        blocks[2]!.content = [{ type: 'text', text: 'Pro is $25.' }];
        blocks.splice(3, 0, { type: 'paragraph', attrs: { id: crypto.randomUUID() }, content: [{ type: 'text', text: 'Team is $30.' }] });
        blocks.splice(7, 1);
      }),
    ).toEqual(['Prices', 'Team']);
  });

  it('says a new or renamed part by its name now, a removed one by its last, and what is above them all as empty', () => {
    expect(
      change((blocks) => {
        blocks[0]!.content = [{ type: 'text', text: 'Hello.' }];
        blocks[3]!.content = [{ type: 'text', text: 'Competitors' }];
        blocks.splice(5, 2);
      }),
    ).toEqual(['', 'Competitors', 'Team']);
  });
});

describe('diffDocs', () => {
  const a = doc(MD);
  const ids = (d: PMNode) => {
    const out: string[] = [];
    d.forEach((c) => (c.type.name === 'liveSection' ? c.forEach((x) => out.push(x.attrs['id'] as string)) : out.push(c.attrs['id'] as string)));
    return out;
  };
  const [title, first, price, list, last] = ids(a) as [string, string, string, string, string];

  it('finds nothing between equal documents', () => {
    const d = diffDocs(json(a), json(a));
    expect(d).toMatchObject({ added: 0, removed: 0, edited: 0, moved: 0 });
    expect(d.blocks.map((b) => b.status)).toEqual(['unchanged', 'unchanged', 'unchanged', 'unchanged', 'unchanged']);
  });

  it('aligns by block ID: edited, added, removed and moved blocks, in the new order', () => {
    const tr = stateOf(a).tr;
    // Edit the price, remove "First paragraph.", add a paragraph at the end, move the title after "Last".
    const priceNode = find(a, (n) => n.attrs['id'] === price);
    const at = priceNode.pos + 1 + priceNode.node.textContent.indexOf('12');
    tr.insertText('15', at, at + 2);
    const lastNode = find(tr.doc, (n) => n.attrs['id'] === last);
    tr.insert(lastNode.pos + lastNode.node.nodeSize, [nodeOf(a, title)]);
    tr.insert(tr.doc.content.size, a.type.schema.nodes['paragraph']!.create({ id: 'added' }, a.type.schema.text('New one.')));
    const firstNode = find(tr.doc, (n) => n.attrs['id'] === first);
    tr.delete(firstNode.pos, firstNode.pos + firstNode.node.nodeSize);
    tr.delete(0, nodeOf(a, title).nodeSize);
    const b = tr.doc;

    const d = diffDocs(json(a), json(b));
    expect(d.blocks.map((x) => [x.id, x.status, x.moved])).toEqual([
      [first, 'removed', false],
      [price, 'edited', false],
      [list, 'unchanged', false],
      [last, 'unchanged', false],
      [title, 'unchanged', true],
      ['added', 'added', false],
    ]);
    expect(d).toMatchObject({ added: 1, removed: 1, edited: 1, moved: 1 });
    const edited = d.blocks[1]!;
    expect(edited.sectionId).toBe(SECTION);
    expect(edited.before).toBe('Price is $12 per month.');
    expect(edited.after).toBe('Price is $15 per month.');
    expect(edited.words).toEqual([
      { op: 'equal', text: 'Price is $' },
      { op: 'delete', text: '12' },
      { op: 'insert', text: '15' },
      { op: 'equal', text: ' per month.' },
    ]);
    expect(d.blocks[0]!.before).toBe('First paragraph.');
    expect(d.blocks[5]!.after).toBe('New one.');
  });

  it('compares accepted views: a pending suggestion is not a change', () => {
    const state = stateOf(a);
    const { tr } = applyBlockPatch(state, {
      sectionId: SECTION,
      suggestionId: SUGGESTION,
      mode: 'suggest',
      edits: [{ op: 'replace', block: price, markdown: 'Price is $15 per month.', baseHash: blockHash(nodeOf(a, price)) }],
    });
    const d = diffDocs(json(a), json(tr.doc));
    expect(d.edited).toBe(0);
  });

  it('marks a block that moved into or out of a live section as moved', () => {
    // Move the price paragraph out of the section, to just before it.
    const tr = stateOf(a).tr;
    const p = find(a, (n) => n.attrs['id'] === price);
    tr.delete(p.pos, p.pos + p.node.nodeSize);
    const section = find(tr.doc, (n) => n.type.name === 'liveSection');
    tr.insert(section.pos, p.node);
    const d = diffDocs(json(a), json(tr.doc));
    expect(d.blocks.map((x) => [x.id, x.status, x.moved, x.sectionId])).toEqual([
      [title, 'unchanged', false, null],
      [first, 'unchanged', false, null],
      [price, 'unchanged', true, null],
      [list, 'unchanged', false, SECTION],
      [last, 'unchanged', false, null],
    ]);
    expect(d.moved).toBe(1);
  });

  it('shows formatting changes as edits', () => {
    const b = doc(MD.replace('First paragraph.', 'First **paragraph**.'));
    const d = diffDocs(json(a), json(b));
    const edited = d.blocks.find((x) => x.status === 'edited')!;
    expect(edited.words).toEqual([
      { op: 'equal', text: 'First ' },
      { op: 'insert', text: '**' },
      { op: 'equal', text: 'paragraph' },
      { op: 'insert', text: '**' },
      { op: 'equal', text: '.' },
    ]);
  });
});

describe('word tokens (C3)', () => {
  it('are words, whitespace runs and single punctuation characters', () => {
    expect(wordTokens("Don't pay $1,200.50 — e-mail us!  Now")).toEqual([
      "Don't", ' ', 'pay', ' ', '$', '1', ',', '200', '.', '50', ' ', '—', ' ', 'e-mail', ' ', 'us', '!', '  ', 'Now',
    ]);
    expect(wordTokens('café 日本')).toEqual(['café', ' ', '日本']);
    expect(wordTokens('')).toEqual([]);
  });

  it('merge adjacent changes of one kind in diffWords', () => {
    expect(diffWords('a b c', 'a x y c')).toEqual([
      { op: 'equal', text: 'a ' },
      { op: 'delete', text: 'b' },
      { op: 'insert', text: 'x y' },
      { op: 'equal', text: ' c' },
    ]);
  });
});

describe('alignItems', () => {
  it('keeps equal items and pairs similar ones', () => {
    expect(alignItems(['Starter $12', 'Team $40'], ['Starter $15', 'Team $40'])).toEqual([{ old: 0, new: 0 }, { old: 1, new: 1 }]);
  });

  it('adds and removes items that pair with nothing, removals first', () => {
    expect(alignItems(['a b', 'c d', 'e f'], ['a b', 'x y', 'e f', 'g h'])).toEqual([
      { old: 0, new: 0 },
      { old: 1 },
      { new: 1 },
      { old: 2, new: 2 },
      { new: 3 },
    ]);
    expect(alignItems(['a', 'b'], [])).toEqual([{ old: 0 }, { old: 1 }]);
    expect(alignItems([], ['a'])).toEqual([{ new: 0 }]);
  });

  it('pairs an edited item and places an inserted one around it', () => {
    expect(alignItems(['Alpha ships in May', 'Beta ships in June'], ['Alpha ships in April', 'New item here', 'Beta ships in June'])).toEqual([
      { old: 0, new: 0 },
      { new: 1 },
      { old: 1, new: 2 },
    ]);
  });

  it('scores similarity by shared words', () => {
    // Starter, $, 12, 3 against Starter, $, 15, 3: three of four shared.
    expect(similarity('Starter $12 3', 'Starter $15 3')).toBeCloseTo(0.75);
    expect(similarity('Team $40', 'Scale $60')).toBeLessThan(0.5);
    expect(similarity('', '')).toBe(1);
    expect(similarity('x', '')).toBe(0);
  });
});
