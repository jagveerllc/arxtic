// Corpora of documents for the reader-view and anchor invariants: every Markdown corpus case, documents holding
// pending suggestions (suggest-mode patches of every kind, two suggestions at once, partial resolves, block and
// inline-atom suggestions), and both of those with comment threads laid over them.
import type { Node as PMNode } from '@tiptap/pm/model';
import { EditorState } from '@tiptap/pm/state';
import { addCommentMark, applyBlockPatch, blockHash, buildProjection, resolveSuggestion, type PatchEdit } from '../src/index.js';
import { SECTION, SECTION_2, SUGGESTION, doc, find, schema, stateOf } from './helpers.js';
import { corpus } from './markdown-corpus.js';

export const OTHER = 'b7c1d2e3-2222-4c3a-8d7e-000000000002';
export const USER = 'c0ffee00-1111-4c3a-8d7e-0000000000aa';
export const FILE = 'f11e0000-1111-4c3a-8d7e-0000000000ff';
/** Sections of another document, embedded (C42.1). */
export const EMBEDDED = 'e4b3d000-1111-4c3a-8d7e-0000000000e1';
export const EMBEDDED_2 = 'e4b3d000-1111-4c3a-8d7e-0000000000e2';
export const THREADS = [
  'd0c00001-1111-4c3a-8d7e-000000000001',
  'd0c00002-1111-4c3a-8d7e-000000000002',
  'd0c00003-1111-4c3a-8d7e-000000000003',
];

/** A document with a bit of everything, live sections included. */
export const RICH = `# Brief

Intro by @[Ann](arxtic-user:${USER}), see [pricing](#pricing) and @[the plan](arxtic-document:${OTHER}).<br>Second line with **bold** and [a doc](arxtic-document:${OTHER}).

<!-- live:${SECTION} -->

## Pricing

The Starter plan costs **$12** per month for 3 seats, says @[Ann](arxtic-user:${USER}).

| Plan | Price | Seats |
| --- | --- | --- |
| Starter | $12 | 3 |
| Team | $40 | 10 |

- Alpha ships in May
- Beta ships in June
  - nested detail
- Gamma ships in July

- [ ] write the summary
- [x] check the prices

\`\`\`mermaid
graph TD; A-->B
\`\`\`

\`\`\`js
const price = 12;
\`\`\`

> [!NOTE]
> Prices are monthly.

![chart](arxtic-file:${FILE})

<!-- /live -->

<!-- live:${SECTION_2} -->

Other section with \`code\` and ==highlight==.

<details>
<summary>More</summary>

Hidden text.

</details>

<!-- /live -->

Outro.
`;

const ids = (d: PMNode, sectionId: string) => buildProjection(d).blocks.filter((b) => b.sectionId === sectionId);
const byType = (d: PMNode, type: string, sectionId = SECTION, nth = 0) => ids(d, sectionId).filter((b) => b.type === type)[nth]!.id;
const nodeOf = (d: PMNode, id: string) => find(d, (n) => n.attrs['id'] === id).node;
const replace = (d: PMNode, id: string, markdown: string): PatchEdit => ({ op: 'replace', block: id, markdown, baseHash: blockHash(nodeOf(d, id)) });
const del = (d: PMNode, id: string): PatchEdit => ({ op: 'delete', block: id, baseHash: blockHash(nodeOf(d, id)) });

/** Patch scenarios on RICH's first section: a name and the edits. */
export const PATCHES: [string, (d: PMNode) => PatchEdit[], string?][] = [
  ['a word changed', (d) => [replace(d, byType(d, 'paragraph'), `The Starter plan costs **$15** per month for 3 seats, says @[Ann](arxtic-user:${USER}).`)]],
  ['marks changed', (d) => [replace(d, byType(d, 'paragraph'), `The *Starter* plan costs $12 per month for 3 seats, says @[Ann](arxtic-user:${USER}).`)]],
  ['a mention removed', (d) => [replace(d, byType(d, 'paragraph'), 'The Starter plan costs **$12** per month for 3 seats.')]],
  ['a mention and a line break added', (d) => [replace(d, byType(d, 'heading'), `## Pricing for @[Bo](arxtic-user:${OTHER})<br>today`)]],
  ['a list item added, one removed, one edited', (d) => [replace(d, byType(d, 'bulletList'), '- Alpha ships in April\n- Gamma ships in July\n- Delta ships in August')]],
  ['a nested list changed', (d) => [replace(d, byType(d, 'bulletList'), '- Alpha ships in May\n- Beta ships in June\n  - nested detail, changed\n  - another\n- Gamma ships in July')]],
  ['a task checked', (d) => [replace(d, byType(d, 'taskList'), '- [x] write the summary\n- [x] check the prices')]],
  ['a table cell changed', (d) => [replace(d, byType(d, 'table'), '| Plan | Price | Seats |\n| --- | --- | --- |\n| Starter | $15 | 3 |\n| Team | $40 | 10 |')]],
  ['a table row added and one removed', (d) => [replace(d, byType(d, 'table'), '| Plan | Price | Seats |\n| --- | --- | --- |\n| Team | $40 | 10 |\n| Scale | $90 | 50 |')]],
  ['a table column added (structural)', (d) => [replace(d, byType(d, 'table'), '| Plan | Price | Seats | Support |\n| --- | --- | --- | --- |\n| Starter | $12 | 3 | email |')]],
  ['a heading becomes a paragraph (structural)', (d) => [replace(d, byType(d, 'heading'), 'Pricing, as a paragraph')]],
  ['a diagram and code replaced', (d) => [replace(d, byType(d, 'mermaid'), '```mermaid\ngraph LR; B-->C\n```'), replace(d, byType(d, 'codeBlock'), '```js\nconst price = 15;\n```')]],
  ['one block becomes several', (d) => [replace(d, byType(d, 'callout'), '> [!WARNING]\n> Prices change.\n\nAnd a paragraph after.')]],
  ['inserts before and after', (d) => [{ op: 'insert_before', block: byType(d, 'heading'), markdown: 'Before the heading.' }, { op: 'insert_after', block: byType(d, 'image'), markdown: '## Added at the end\n\nWith text.' }]],
  ['items and rows merged into their neighbours', (d) => [{ op: 'insert_after', block: byType(d, 'bulletList'), markdown: '- Epsilon ships in October' }, { op: 'insert_after', block: byType(d, 'table'), markdown: '| Scale | $90 | 50 |' }]],
  ['blocks deleted', (d) => [del(d, byType(d, 'image')), del(d, byType(d, 'callout'))]],
  ['everything at once', (d) => [
    replace(d, byType(d, 'paragraph'), `The Starter plan costs $13 a month, says @[Ann](arxtic-user:${USER}).`),
    del(d, byType(d, 'taskList')),
    { op: 'insert_after', block: byType(d, 'codeBlock'), markdown: 'A new paragraph with @[Cy](arxtic-user:c0ffee00-1111-4c3a-8d7e-0000000000cc).' },
  ]],
  ['the other section', (d) => [replace(d, byType(d, 'paragraph', SECTION_2), 'Other section, rewritten with `code`.'), del(d, byType(d, 'details', SECTION_2))], SECTION_2],
];

export interface CorpusDoc {
  name: string;
  doc: PMNode;
  /** The document before its suggestions (absent for documents built some other way). */
  base?: PMNode;
}

/** Applies a scenario in suggest mode; throws if any edit conflicts, so the corpus stays meaningful. */
export function suggested(base: PMNode, edits: PatchEdit[], opts: { sectionId?: string; suggestionId?: string } = {}): PMNode {
  const state = stateOf(base);
  const r = applyBlockPatch(state, { sectionId: opts.sectionId ?? SECTION, suggestionId: opts.suggestionId ?? SUGGESTION, mode: 'suggest', edits });
  if (r.conflicts.length) throw new Error(`corpus patch conflicts: ${JSON.stringify(r.conflicts)}`);
  const next = state.apply(r.tr).doc;
  next.check();
  return next;
}

/** Hand-built suggestions: a whole pending section, a container all of whose content is pending, pending atoms. */
function handBuilt(): CorpusDoc[] {
  const out: CorpusDoc[] = [];
  const base = doc(`Before\n\n<!-- live:${SECTION} -->\n\nInside.\n\n<!-- /live -->\n\nAfter`);
  {
    const section = find(base, (n) => n.type.name === 'liveSection');
    const tr = stateOf(base).tr.setNodeAttribute(section.pos, 'suggestion', { id: SUGGESTION, op: 'insert' });
    out.push({ name: 'a whole pending section', doc: tr.doc });
  }
  {
    const section = find(base, (n) => n.type.name === 'liveSection');
    const p = schema.nodes['paragraph']!.create({ id: 'pend1', suggestion: { id: SUGGESTION, op: 'insert' } }, schema.text('All pending.'));
    const tr = stateOf(base).tr.replaceWith(section.pos + 1, section.pos + section.node.nodeSize - 1, p);
    out.push({ name: 'a section whose content is all pending', doc: tr.doc });
  }
  {
    const d = doc('A line with a mention and a break.');
    const tr = stateOf(d).tr;
    const mention = schema.nodes['mention']!.create({ kind: 'user', id: USER, label: 'Ann', suggestion: { id: SUGGESTION, op: 'insert' } });
    const br = schema.nodes['hardBreak']!.create({ suggestion: { id: SUGGESTION, op: 'delete' } });
    tr.insert(3, mention).insert(9, br);
    out.push({ name: 'pending inline atoms', doc: tr.doc });
  }
  {
    // Embedded sections (C42.1) beside a section with pending suggestions, and embeds that are themselves pending.
    const withEmbeds = doc(`<!-- arxtic:embed ${EMBEDDED} -->\n\n${RICH}\n<!-- arxtic:embed ${EMBEDDED} -->\n\n<!-- arxtic:embed ${EMBEDDED_2} -->\n`);
    for (const [name, edits] of [PATCHES[0]!, PATCHES[15]!, PATCHES[16]!]) out.push({ name: `with embeds: ${name}`, doc: suggested(withEmbeds, edits(withEmbeds)), base: withEmbeds });
    const embeds: { node: PMNode; pos: number }[] = [];
    withEmbeds.forEach((node, pos) => (node.type.name === 'sectionEmbed' ? embeds.push({ node, pos }) : undefined));
    const tr = stateOf(withEmbeds).tr;
    tr.setNodeAttribute(embeds[1]!.pos, 'suggestion', { id: SUGGESTION, op: 'delete' });
    tr.setNodeAttribute(embeds[2]!.pos, 'suggestion', { id: OTHER, op: 'insert' });
    out.push({ name: 'a pending embed and an embed pending deletion', doc: tr.doc });
  }
  {
    // A suggestion attribute and marks a client wrote with an ID that isn't a UUID (skipped repairDoc).
    const d = doc('Forged attribute.\n\nForged mark.');
    const tr = stateOf(d).tr.setNodeAttribute(0, 'suggestion', { id: 'NOT-A-UUID', op: 'insert' });
    const p2 = find(tr.doc, (n) => n.attrs['id'] === 'b2');
    tr.addMark(p2.pos + 1, p2.pos + 7, schema.marks['suggestionInsert']!.create({ suggestionId: 'nope' }));
    out.push({ name: 'malformed suggestion IDs', doc: tr.doc });
  }
  return out;
}

/** Documents holding pending suggestions, each with the document it was made from where there is one. */
export function suggestionCorpus(): CorpusDoc[] {
  const base = doc(RICH);
  const out: CorpusDoc[] = [];
  for (const [name, edits, sectionId] of PATCHES) {
    const d = suggested(base, edits(base), { sectionId });
    out.push({ name, doc: d, base });
    // Half of it accepted, and half of it rejected: partial resolves leave the rest pending.
    const listing = buildProjection(d).suggestions.find((s) => s.id === SUGGESTION)!;
    const half = listing.blocks.slice(0, Math.ceil(listing.blocks.length / 2));
    for (const action of ['accept', 'reject'] as const) {
      const r = resolveSuggestion(stateOf(d), SUGGESTION, action, half);
      if (r.remainingBlocks.length) out.push({ name: `${name}, partly ${action}ed`, doc: EditorState.create({ schema, doc: d }).apply(r.tr).doc });
    }
  }
  // Two suggestions at once, on different blocks and sections.
  const first = suggested(base, PATCHES[0]![1](base));
  out.push({ name: 'two suggestions', doc: suggested(first, PATCHES[17]![1](first), { sectionId: SECTION_2, suggestionId: OTHER }), base });
  return [...out, ...handBuilt()];
}

/** Every Markdown corpus case as a document. */
export function markdownCorpusDocs(): CorpusDoc[] {
  return corpus.map((c) => ({ name: `markdown: ${c.name}`, doc: doc(c.md) }));
}

/** A small deterministic generator, so the corpus is the same on every run. */
export function seeded(seed: number): () => number {
  let s = seed >>> 0;
  return () => {
    s = (s * 1664525 + 1013904223) >>> 0;
    return s / 2 ** 32;
  };
}

/** `d` with up to three comment threads over pseudo-random ranges (overlapping ones included). */
export function withComments(d: PMNode, seed: number): PMNode {
  const random = seeded(seed);
  let state = stateOf(d);
  const size = d.content.size;
  for (const threadId of THREADS) {
    const a = Math.floor(random() * size);
    const b = Math.min(size, a + 1 + Math.floor(random() * 40));
    state = state.apply(addCommentMark(state, threadId, a, b));
  }
  return state.doc;
}

/** Both corpora, then each of them with comment threads over it. */
export function allCorpora(): CorpusDoc[] {
  const plain = [...markdownCorpusDocs(), ...suggestionCorpus()];
  return [...plain, ...plain.map((c, k) => ({ ...c, name: `${c.name}, with comments`, doc: withComments(c.doc, k + 1) }))];
}
