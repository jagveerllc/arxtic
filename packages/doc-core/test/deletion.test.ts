// sectionDeletion: what a change removes from a section as a reader sees it (C7 `large-deletion`, C8 LargeDeletion).
import type { Node as PMNode } from '@tiptap/pm/model';
import { describe, expect, it } from 'vitest';
import { applyBlockPatch, blockHash, buildProjection, isPlaceholderBlock, sectionDeletion, visibleWords, type PatchEdit } from '../src/index.js';
import { textWords } from '../src/deletion.js';
import words from './fixtures/words.json' with { type: 'json' };
import { doc, find, SECTION, stateOf } from './helpers.js';

const OLD = 'The Starter plan costs fifteen dollars for five seats and includes email support';

const section = (body: string) => doc(`# Brief\n\n<!-- live:${SECTION} -->\n\n## Pricing\n\n${body}\n\n<!-- /live -->\n\nOutro.\n`);
const blocksOf = (d: PMNode) => buildProjection(d).sections[0]!.blocks;
const nodeOf = (d: PMNode, id: string) => find(d, (n) => n.attrs['id'] === id).node;

/** The section after a direct patch, and what it removed. */
function direct(d: PMNode, edits: PatchEdit[]): { after: PMNode; removed: number; total: number } {
  const state = stateOf(d);
  const r = applyBlockPatch(state, { sectionId: SECTION, suggestionId: 'a6f0b9a6-1111-4c3a-8d7e-0000000000aa', mode: 'direct', edits });
  expect(r.conflicts).toEqual([]);
  const after = state.apply(r.tr).doc;
  return { after, ...sectionDeletion(d, after, SECTION) };
}

/** Replaces the section's paragraph (its second block) with `markdown`. */
function replaceParagraph(markdown: string) {
  const d = section(`${OLD}.`);
  const p = blocksOf(d)[1]!;
  return direct(d, [{ op: 'replace', block: p, markdown, baseHash: blockHash(nodeOf(d, p)) }]);
}

describe('textWords', () => {
  it.each(words.cases)('splits $text as the API does', ({ text, words: expected }) => {
    expect(textWords(text)).toEqual(expected);
  });
});

describe('sectionDeletion', () => {
  it('counts the words a reader sees: text, mention labels, line breaks as spaces', () => {
    const d = section('A **bold** [link](https://x.example "a title") with `code`  \nand a break, @[Ada](arxtic-user:u1).');
    expect(visibleWords(nodeOf(d, blocksOf(d)[1]!))).toEqual(['a', 'bold', 'link', 'with', 'code', 'and', 'a', 'break', 'ada']);
  });

  it('leaves struck-through text out, even inside a word', () => {
    const d = section('Kept ~~gone **also gone**~~ kept, half~~way~~ there.');
    expect(visibleWords(nodeOf(d, blocksOf(d)[1]!))).toEqual(['kept', 'kept', 'half', 'there']);
  });

  it('a rewording that keeps the words removes nothing; plain removals count', () => {
    expect(replaceParagraph(`The **Starter** plan costs fifteen dollars, for _five_ seats, and includes email support.`)).toMatchObject({ removed: 0, total: 14 });
    expect(replaceParagraph('Starter costs fifteen dollars for five seats with email support.')).toMatchObject({ removed: 4, total: 14 });
    expect(replaceParagraph('Starter.')).toMatchObject({ removed: 12, total: 14 });
  });

  // Each keeps the old words in the Markdown where a reader doesn't see them: all of them count as removed.
  const hidden: [string, string][] = [
    ['a link title', `[Plans](https://x.example "${OLD}")`],
    ['a link destination', `[Plans](https://x.example/${OLD.replaceAll(' ', '-')})`],
    ['image alt text', `![${OLD}](arxtic-file:0661f583-54b4-47ad-8979-00812f955145)`],
    ['a reference definition', `Plans [a].\n\n[a]: https://x.example "${OLD}"`],
    ['a reference definition in a list', `- Plans\n- [a]: # "${OLD}"`],
    ['a reference definition in a quote', `> Plans\n>\n> [a]: # "${OLD}"`],
    ['a reference definition whose label spans lines', `Plans.\n\n[${OLD.split(' ').slice(0, 7).join(' ')}\n${OLD.split(' ').slice(7).join(' ')}]: #`],
    ['table cells past the header row', `| Plans |\n| --- |\n| Soon | ${OLD} |`],
    ['table cells past the header row, in a list', `- | Plans |\n  | --- |\n  | Soon | ${OLD} |`],
    ['a Mermaid comment', '```mermaid\ngraph TD\n%% ' + OLD + '\nA[Plans]\n```'],
    ['a Mermaid label (a diagram source)', '```mermaid\ngraph TD\nA[' + OLD + ']\n```'],
    ['a reference that is a quote, inside a title', `Plans [a].\n\n[a]: # "The &#34; ${OLD}"`],
    ['a reference that is a pipe, inside an extra cell', `| Plans |\n| --- |\n| Soon | The &#124; ${OLD} |`],
    ['a reference that is a bracket, inside a label', `Plans.\n\n[a&#93; ${OLD}]: #`],
    ['a reference that is a parenthesis, inside a destination title', `[Plans](# (${OLD} &#41; more))`],
    ['struck-through text', `~~${OLD}~~ Plans.`],
    ['struck-through text in a list', `- ~~${OLD}~~\n- Plans`],
  ];
  it.each(hidden)('words moved into %s count as removed', (_name, markdown) => {
    const { removed, total } = replaceParagraph(markdown);
    expect(total).toBe(14);
    expect(removed).toBeGreaterThanOrEqual(13);
  });

  // What doc-core shows as text is text: an HTML comment, or an image from elsewhere (a link to it, its alt the link's text).
  it.each([
    ['an HTML comment', `Plans <!-- ${OLD} -->`],
    ['an HTML comment block', `Plans\n\n<!--\n${OLD}\n-->`],
    ['an image from elsewhere', `![${OLD}](https://x.example/a.png)`],
  ])('words in %s are shown, so they are kept', (_name, markdown) => {
    expect(replaceParagraph(markdown)).toMatchObject({ removed: 0, total: 14 });
  });

  it('placeholder paragraphs count on neither side', () => {
    const d = section('_Arxtic fills this in._');
    const [heading, placeholder] = blocksOf(d);
    expect(isPlaceholderBlock(nodeOf(d, placeholder!))).toBe(true);
    const fill = { op: 'replace' as const, block: placeholder!, markdown: OLD, baseHash: blockHash(nodeOf(d, placeholder!)) };
    expect(direct(d, [fill])).toMatchObject({ removed: 0, total: 1 });
    // Also deleting the heading removes all the section had.
    expect(direct(d, [fill, { op: 'delete', block: heading!, baseHash: blockHash(nodeOf(d, heading!)) }])).toMatchObject({ removed: 1, total: 1 });
    // Text that only looks like the placeholder is text.
    expect(isPlaceholderBlock(nodeOf(section('_Arxtic fills this in._ And more.'), blocksOf(section('_Arxtic fills this in._ And more.'))[1]!))).toBe(false);
  });

  it('reads the accepted view: a pending insertion is no text yet, a pending deletion still is', () => {
    const d = section(`${OLD}.`);
    const p = blocksOf(d)[1]!;
    const state = stateOf(d);
    const suggested = applyBlockPatch(state, {
      sectionId: SECTION,
      suggestionId: 'a6f0b9a6-1111-4c3a-8d7e-0000000000bb',
      mode: 'suggest',
      edits: [{ op: 'replace', block: p, markdown: 'Starter is free now.', baseHash: blockHash(nodeOf(d, p)) }],
    });
    const pending = state.apply(suggested.tr).doc;
    // As the accepted view reads, nothing changed: the old words are there, "free" and "now" aren't.
    expect(sectionDeletion(d, pending, SECTION)).toEqual({ removed: 0, total: 14 });
    expect(sectionDeletion(pending, d, SECTION)).toEqual({ removed: 0, total: 14 });
  });

  it('a section that is not in the document has nothing to remove', () => {
    const d = section(OLD);
    expect(sectionDeletion(d, d, 'b7c1d2e3-2222-4c3a-8d7e-000000000002')).toEqual({ removed: 0, total: 0 });
  });
});
