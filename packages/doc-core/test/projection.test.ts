import type { Node as PMNode } from '@tiptap/pm/model';
import { describe, expect, it } from 'vitest';
import {
  acceptedView,
  blockHash,
  blockToMarkdown,
  buildProjection,
  docHash,
  docToMarkdown,
  listSuggestions,
  normalizeText,
  sha256Hex,
  writeNodeToYDoc,
  yDocToNode,
} from '../src/index.js';
import * as Y from 'yjs';
import { SECTION, SECTION_2, SUGGESTION, doc, find, hasSuggestions, rangeOf, schema, stateOf } from './helpers.js';

const BRIEF = `# Acme competitor brief

Intro written by a person.

<!-- live:${SECTION} -->

## Pricing

The Starter plan costs **$12** per month for 3 seats.

| Plan | Price | Seats |
| --- | --- | --- |
| Starter | $12 | 3 |
| Team | $40 | 10 |

- one item
- two items

\`\`\`mermaid
graph TD; A-->B
\`\`\`

<!-- /live -->

> [!NOTE]
> Prices are monthly.

<!-- live:${SECTION_2} -->

### Shipped

Nothing yet.

<!-- /live -->
`;

const OTHER = 'b7c1d2e3-2222-4c3a-8d7e-000000000002';

/** The brief with a pending suggestion: "$12" to "$15" in b5, b28 (the list) deleted, a paragraph inserted. */
function withPending(base: PMNode): PMNode {
  const tr = stateOf(base).tr;
  const ins = schema.marks['suggestionInsert']!.create({ suggestionId: SUGGESTION });
  const del = schema.marks['suggestionDelete']!.create({ suggestionId: SUGGESTION });
  const r = rangeOf(base, 'b5', '12');
  tr.addMark(r.from, r.to, del);
  tr.insert(r.to, schema.text('15', [schema.marks['bold']!.create(), ins]));
  const list = find(tr.doc, (n) => n.attrs['id'] === 'b28');
  tr.setNodeAttribute(list.pos, 'suggestion', { id: SUGGESTION, op: 'delete' });
  const inserted = schema.nodes['paragraph']!.create(
    { id: 'new1', suggestion: { id: SUGGESTION, op: 'insert' } },
    schema.text('A brand new paragraph.'),
  );
  tr.insert(list.pos + list.node.nodeSize, inserted);
  return tr.doc;
}

describe('buildProjection (C5)', () => {
  const base = doc(BRIEF);

  it('matches the snapshot', () => {
    expect(buildProjection(base)).toMatchSnapshot();
  });

  it('lists top-level blocks and section children, and sections with their blocks', () => {
    const p = buildProjection(base);
    expect(p.blocks.map((b) => [b.id, b.type, b.sectionId])).toEqual([
      ['b1', 'heading', null],
      ['b2', 'paragraph', null],
      ['b4', 'heading', SECTION],
      ['b5', 'paragraph', SECTION],
      ['b6', 'table', SECTION],
      ['b28', 'bulletList', SECTION],
      ['b33', 'mermaid', SECTION],
      ['b34', 'callout', null],
      ['b37', 'heading', SECTION_2],
      ['b38', 'paragraph', SECTION_2],
    ]);
    expect(p.sections).toEqual([
      { sectionId: SECTION, block: 'b3', blocks: ['b4', 'b5', 'b6', 'b28', 'b33'] },
      { sectionId: SECTION_2, block: 'b36', blocks: ['b37', 'b38'], value: 'Nothing yet.' },
    ]);
    expect(p.outline).toEqual([
      { block: 'b1', level: 1, text: 'Acme competitor brief' },
      { block: 'b4', level: 2, text: 'Pricing' },
      { block: 'b37', level: 3, text: 'Shipped' },
    ]);
    expect(p.v).toBe(1);
    expect(p.suggestions).toEqual([]);
    expect(p.duplicateSectionIds).toEqual([]);
  });

  it('describes each block by normalized text, accepted Markdown and blockHash', () => {
    const p = buildProjection(base);
    const table = p.blocks.find((b) => b.type === 'table')!;
    expect(table.text).toBe('Plan Price Seats Starter $12 3 Team $40 10');
    expect(table.markdown).toBe('| Plan    | Price | Seats |\n| ------- | ----- | ----- |\n| Starter | $12   | 3     |\n| Team    | $40   | 10    |');
    expect(p.blocks.find((b) => b.type === 'mermaid')!.text).toBe('graph TD; A-->B');
    for (const b of p.blocks) {
      // Code and diagrams keep their whitespace; everything else is C2-normalized.
      const content = b.type === 'mermaid' || b.type === 'codeBlock' ? b.markdown : normalizeText(b.markdown);
      expect(b.hash).toBe(sha256Hex(`${b.type}\n${content}`));
      expect(b.hash).toMatch(/^[0-9a-f]{64}$/);
      expect(blockHash(find(base, (n) => n.attrs['id'] === b.id).node)).toBe(b.hash);
    }
    expect(p.wordCount).toBe(p.blocks.reduce((n, b) => n + (b.text ? b.text.split(' ').length : 0), 0));
  });

  it('flags a section ID that appears twice', () => {
    const twice = doc(`<!-- live:${SECTION} -->\n\na\n\n<!-- /live -->\n\n<!-- live:${SECTION} -->\n\nb\n\n<!-- /live -->`);
    const p = buildProjection(twice);
    expect(p.duplicateSectionIds).toEqual([SECTION]);
    expect(p.sections.map((s) => s.sectionId)).toEqual([SECTION, SECTION]);
  });

  it('hashes the full document canonically: equal after a Yjs round trip, different after any change', () => {
    const ydoc = new Y.Doc();
    writeNodeToYDoc(ydoc, base);
    expect(buildProjection(yDocToNode(ydoc)).stateHash).toBe(buildProjection(base).stateHash);
    expect(docHash(base)).toBe(buildProjection(base).stateHash);
    expect(docHash(withPending(base))).not.toBe(docHash(base));
    const tr = stateOf(base).tr.setNodeAttribute(find(base, (n) => n.attrs['id'] === 'b2').pos, 'id', 'renamed');
    expect(docHash(tr.doc)).not.toBe(docHash(base));
  });
});

describe('buildProjection: threads, mentions and files (C5 additions)', () => {
  const USER_1 = 'c0ffee00-1111-4c3a-8d7e-0000000000aa';
  const USER_2 = 'c0ffee00-1111-4c3a-8d7e-0000000000bb';
  const FILE_1 = 'f11e0000-1111-4c3a-8d7e-0000000000ff';
  const THREAD = 'd0c00001-1111-4c3a-8d7e-000000000001';
  const MD = `Hi @[Ann](arxtic-user:${USER_1}) and @[Ann](arxtic-user:${USER_1}), see @[the plan](arxtic-document:${OTHER}).

<!-- live:${SECTION} -->

- @[Bo](arxtic-user:${USER_2}) owns this

![chart](arxtic-file:${FILE_1})

![again](arxtic-file:${FILE_1.toUpperCase()})

<!-- /live -->
`;

  it('lists user mentions once per user and block, and image files once each', () => {
    const p = buildProjection(doc(MD));
    expect(p.mentions).toEqual([
      { id: USER_1, block: 'b1' },
      { id: USER_2, block: 'b3' },
    ]);
    expect(p.files).toEqual([FILE_1]);
    expect(p.threads).toEqual([]);
  });

  it('describes the accepted view for mentions and files, and the full document for threads', () => {
    const base = doc(MD);
    const tr = stateOf(base).tr;
    const mention = schema.nodes['mention']!.create({ kind: 'user', id: USER_2, label: 'Bo', suggestion: { id: SUGGESTION, op: 'insert' } });
    tr.insert(rangeOf(base, 'b1', 'Hi').to, mention);
    const image = schema.nodes['image']!.create({ id: 'img', fileId: OTHER, suggestion: { id: SUGGESTION, op: 'insert' } });
    tr.insert(tr.doc.content.size, image);
    const r = rangeOf(tr.doc, 'b1', 'see');
    tr.addMark(r.from, r.to, schema.marks['comment']!.create({ threadId: THREAD }));
    const p = buildProjection(tr.doc);
    expect(p.mentions.map((m) => m.id)).toEqual([USER_1, USER_2]);
    expect(p.mentions.find((m) => m.id === USER_2)!.block).toBe('b3');
    expect(p.files).toEqual([FILE_1]);
    expect(p.threads).toEqual([{ threadId: THREAD, blocks: ['b1'], quote: 'see' }]);
  });

  it('leaves out mentions and files whose IDs are not UUIDs', () => {
    const d = schema.nodes['doc']!.create(null, [
      schema.nodes['paragraph']!.create({ id: 'p1' }, [schema.nodes['mention']!.create({ kind: 'user', id: 'not-a-uuid', label: 'x' }), schema.text(' and')]),
      schema.nodes['image']!.create({ id: 'i1', fileId: 'nope' }),
      schema.nodes['paragraph']!.create({ id: 'p2' }, [schema.nodes['mention']!.create({ kind: 'document', id: OTHER, label: 'doc' })]),
    ]);
    const p = buildProjection(d);
    expect(p.mentions).toEqual([]);
    expect(p.files).toEqual([]);
  });
});

describe('buildProjection: IDs', () => {
  it('leaves out blocks without an ID and reports duplicated IDs', () => {
    const p = (id: string | null, text: string) => schema.nodes['paragraph']!.create({ id }, schema.text(text));
    const d = schema.nodes['doc']!.create(null, [
      p('a', 'one'),
      p(null, 'no id'),
      schema.nodes['liveSection']!.create({ id: 's', sectionId: SECTION }, [p('a', 'again'), p(null, 'none')]),
    ]);
    const projection = buildProjection(d);
    expect(projection.blocks.map((b) => b.id)).toEqual(['a', 'a']);
    expect(projection.sections).toEqual([{ sectionId: SECTION, block: 's', blocks: ['a'] }]);
    expect(projection.duplicateBlockIds).toEqual(['a']);
  });
});

describe('block hashes of code', () => {
  const hashOf = (md: string) => blockHash(doc(md).firstChild!);

  it('keep whitespace inside code blocks and diagrams', () => {
    expect(hashOf('```py\nif x:\n    y()\n```')).not.toBe(hashOf('```py\nif x:\n  y()\n```'));
    expect(hashOf('```mermaid\ngraph TD\n  A-->B\n```')).not.toBe(hashOf('```mermaid\ngraph TD\n    A-->B\n```'));
    // Line endings and trailing newlines don't count.
    expect(hashOf('```\na\r\nb\n\n\n```')).toBe(hashOf('```\na\nb\n```'));
  });
});

describe('block hashes', () => {
  const hashOf = (md: string) => blockHash(doc(md).firstChild!);

  it('are stable across table padding and alignment-row width', () => {
    const padded = hashOf('| Plan    | Price |\n| ------- | ----- |\n| Starter | $12   |');
    expect(hashOf('| Plan | Price |\n| --- | --- |\n| Starter | $12 |')).toBe(padded);
    expect(hashOf('|Plan|Price|\n|-|-|\n|Starter|$12|')).toBe(padded);
    // Widening one cell re-pads every row; the hash only follows the content.
    expect(hashOf('| Plan | Price |\n| --- | --- |\n| Starter | $12 per month |')).not.toBe(padded);
  });

  it('ignore whitespace and quote style, and follow text, marks and type', () => {
    const base = hashOf('The price is "twelve" dollars.');
    expect(hashOf('The   price is \u201Ctwelve\u201D dollars.')).toBe(base);
    expect(hashOf('The price is "thirteen" dollars.')).not.toBe(base);
    expect(hashOf('The price is "**twelve**" dollars.')).not.toBe(base);
    expect(hashOf('# The price is "twelve" dollars.')).not.toBe(base);
  });

  it('are the same in a fresh schema and after a Markdown round trip', () => {
    const d = doc(BRIEF);
    const again = doc(docToMarkdown(d));
    const hashes = (n: PMNode) => buildProjection(n).blocks.map((b) => b.hash);
    expect(hashes(again)).toEqual(hashes(d));
  });
});

describe('accepted view', () => {
  const base = doc(BRIEF);
  const pending = withPending(base);

  it('drops pending insertions and keeps pending deletions, unmarked', () => {
    expect(hasSuggestions(pending)).toBe(true);
    const view = acceptedView(pending);
    expect(hasSuggestions(view)).toBe(false);
    expect(view.eq(base)).toBe(true);
    expect(docToMarkdown(pending)).toBe(docToMarkdown(base));
  });

  it('returns the same document when nothing is pending', () => {
    expect(acceptedView(base)).toBe(base);
  });

  it('keeps the projection on the accepted content while a suggestion is pending', () => {
    const before = buildProjection(base);
    const after = buildProjection(pending);
    const strip = (p: typeof before) => p.blocks.map(({ pendingSuggestionIds: _p, ...b }) => b);
    expect(strip(after)).toEqual(strip(before));
    expect(after.sections).toEqual(before.sections);
    expect(after.wordCount).toBe(before.wordCount);
    expect(after.blocks.find((b) => b.id === 'b5')!.pendingSuggestionIds).toEqual([SUGGESTION]);
    expect(after.blocks.find((b) => b.id === 'b28')!.pendingSuggestionIds).toEqual([SUGGESTION]);
    expect(after.blocks.find((b) => b.id === 'b6')!.pendingSuggestionIds).toEqual([]);
    // The inserted block is only in suggestions.
    expect(after.blocks.some((b) => b.id === 'new1')).toBe(false);
    expect(after.suggestions).toEqual([{ id: SUGGESTION, blocks: ['b5', 'b28', 'new1'] }]);
    expect(after.stateHash).not.toBe(before.stateHash);
  });

  it('ignores text inside another suggestion when hashing', () => {
    const b5 = find(pending, (n) => n.attrs['id'] === 'b5').node;
    expect(blockHash(b5)).toBe(blockHash(find(base, (n) => n.attrs['id'] === 'b5').node));
    expect(blockToMarkdown(b5)).toBe('The Starter plan costs **$12** per month for 3 seats.');
    expect(blockToMarkdown(b5, { accepted: false })).toBe('The Starter plan costs **$1215** per month for 3 seats.');
  });

  it('fills a container whose whole content is a pending insertion', () => {
    const section = find(base, (n) => n.type.name === 'liveSection' && n.attrs['sectionId'] === SECTION_2);
    const tr = stateOf(base).tr;
    section.node.forEach((child, offset) => {
      tr.setNodeAttribute(section.pos + 1 + offset, 'suggestion', { id: OTHER, op: 'insert' });
    });
    const view = acceptedView(tr.doc);
    view.check();
    const viewSection = find(view, (n) => n.type.name === 'liveSection' && n.attrs['sectionId'] === SECTION_2).node;
    expect(viewSection.childCount).toBe(1);
    expect(viewSection.firstChild!.textContent).toBe('');
    expect(listSuggestions(tr.doc)).toEqual([{ id: OTHER, blocks: ['b37', 'b38'] }]);
  });

  it('drops a whole pending section, and lists it by its own ID', () => {
    const section = find(base, (n) => n.type.name === 'liveSection' && n.attrs['sectionId'] === SECTION_2);
    const tr = stateOf(base).tr.setNodeAttribute(section.pos, 'suggestion', { id: OTHER, op: 'insert' });
    const p = buildProjection(tr.doc);
    expect(p.sections.map((s) => s.sectionId)).toEqual([SECTION]);
    expect(p.suggestions).toEqual([{ id: OTHER, blocks: ['b36'] }]);
  });
});
