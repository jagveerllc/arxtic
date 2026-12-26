import type { Node as PMNode } from '@tiptap/pm/model';
import { describe, expect, it } from 'vitest';
import {
  applyBlockPatch,
  blockHash,
  blockToMarkdown,
  buildProjection,
  listSuggestions,
  resolveSuggestion,
  type PatchEdit,
} from '../src/index.js';
import { SECTION, SUGGESTION, doc, find, rangeOf, schema, stateOf, suggestionMarks } from './helpers.js';

const OTHER = 'b7c1d2e3-2222-4c3a-8d7e-000000000002';

const MD = `Intro.

<!-- live:${SECTION} -->

The Starter plan costs $12 per month.

| Plan | Price |
| --- | --- |
| Starter | $12 |

<!-- /live -->
`;

const nodeOf = (d: PMNode, id: string) => find(d, (n) => n.attrs['id'] === id).node;
const sectionBlocks = (d: PMNode) => buildProjection(d).sections[0]!.blocks;

function suggest(d: PMNode, edits: (d: PMNode) => PatchEdit[], suggestionId = SUGGESTION): PMNode {
  const state = stateOf(d);
  const { tr, conflicts } = applyBlockPatch(state, { sectionId: SECTION, suggestionId, mode: 'suggest', edits: edits(d) });
  expect(conflicts).toEqual([]);
  return state.apply(tr).doc;
}

function resolve(d: PMNode, action: 'accept' | 'reject', blocks?: string[], sid = SUGGESTION) {
  const state = stateOf(d);
  const { tr, remainingBlocks } = resolveSuggestion(state, sid, action, blocks);
  const next = state.apply(tr).doc;
  next.check();
  return { doc: next, remainingBlocks, tr };
}

const replace = (d: PMNode, id: string, markdown: string): PatchEdit => ({ op: 'replace', block: id, markdown, baseHash: blockHash(nodeOf(d, id)) });

describe('resolveSuggestion', () => {
  const base = doc(MD);
  const [paragraph, table] = sectionBlocks(base) as [string, string];
  // "$12" becomes "$15" in the paragraph and in the table.
  const pending = suggest(base, (d) => [
    replace(d, paragraph, 'The Starter plan costs $15 per month.'),
    replace(d, table, '| Plan | Price |\n| --- | --- |\n| Starter | $15 |'),
  ]);

  it('accepts and rejects a whole suggestion', () => {
    const accepted = resolve(pending, 'accept');
    expect(accepted.remainingBlocks).toEqual([]);
    expect(accepted.tr.getMeta('addToHistory')).toBe(false);
    expect(suggestionMarks(accepted.doc)).toEqual([]);
    expect(blockToMarkdown(nodeOf(accepted.doc, paragraph))).toBe('The Starter plan costs $15 per month.');
    expect(listSuggestions(accepted.doc)).toEqual([]);
    const rejected = resolve(pending, 'reject');
    expect(rejected.doc.eq(base)).toBe(true);
    expect(rejected.remainingBlocks).toEqual([]);
  });

  it('accepts only some blocks, leaving the rest pending', () => {
    const partial = resolve(pending, 'accept', [paragraph]);
    expect(partial.remainingBlocks).toEqual([table]);
    expect(blockToMarkdown(nodeOf(partial.doc, paragraph))).toBe('The Starter plan costs $15 per month.');
    expect(suggestionMarks(nodeOf(partial.doc, table))).toEqual(['delete:12', 'insert:15']);
    const rest = resolve(partial.doc, 'reject', [table]);
    expect(rest.remainingBlocks).toEqual([]);
    expect(blockToMarkdown(nodeOf(rest.doc, table))).toBe(blockToMarkdown(nodeOf(base, table)));
  });

  it('accepts one side of a structural replace on its own', () => {
    const d = suggest(base, (b) => [replace(b, paragraph, '## A heading now')]);
    const [, added] = listSuggestions(d)[0]!.blocks as [string, string];
    const partial = resolve(d, 'accept', [added]);
    expect(partial.remainingBlocks).toEqual([paragraph]);
    expect(nodeOf(partial.doc, added).attrs['suggestion']).toBeNull();
    expect(nodeOf(partial.doc, paragraph).attrs['suggestion']).toEqual({ id: SUGGESTION, op: 'delete' });
    const done = resolve(partial.doc, 'accept');
    expect(sectionBlocks(done.doc)).toEqual([added, table]);
  });

  it('only touches its own suggestion', () => {
    const both = suggest(pending, () => [{ op: 'insert_after', block: table, markdown: 'Another pending paragraph.' }], OTHER);
    const accepted = resolve(both, 'accept');
    expect(listSuggestions(accepted.doc).map((s) => s.id)).toEqual([OTHER]);
    const rejectedOther = resolve(accepted.doc, 'reject', undefined, OTHER);
    expect(sectionBlocks(rejectedOther.doc)).toEqual([paragraph, table]);
  });

  it('does nothing for a suggestion that is not in the document', () => {
    const none = resolve(pending, 'accept', undefined, OTHER);
    expect(none.tr.docChanged).toBe(false);
    expect(none.remainingBlocks).toEqual([]);
  });

  it('keeps what people typed inside a pending insertion', () => {
    const d = suggest(base, (b) => [replace(b, paragraph, 'The Starter plan costs $15 per month for 5 seats.')]);
    // A person types into the middle of the inserted " for 5 seats". The editor keeps typed text plain;
    // ProseMirror's own insertText would carry the surrounding suggestion mark.
    const at = rangeOf(d, paragraph, ' for 5').from + ' for '.length;
    const typed = stateOf(d).apply(stateOf(d).tr.insert(at, schema.text('only '))).doc;
    expect(blockToMarkdown(nodeOf(resolve(typed, 'accept').doc, paragraph))).toBe('The Starter plan costs $15 per month for only 5 seats.');
    // Rejected, the suggestion's words go and the person's stay.
    expect(blockToMarkdown(nodeOf(resolve(typed, 'reject').doc, paragraph))).toBe('The Starter plan costs $12 per monthonly .');
  });

  it('never leaves a section empty', () => {
    const one = doc(`<!-- live:${SECTION} -->\n\nOnly block.\n\n<!-- /live -->`);
    const [only] = sectionBlocks(one) as [string];
    const d = suggest(one, (b) => [{ op: 'delete', block: only, baseHash: blockHash(nodeOf(b, only)) }]);
    const accepted = resolve(d, 'accept').doc;
    const blocks = sectionBlocks(accepted);
    expect(blocks).toHaveLength(1);
    expect(blocks[0]).not.toBe(only);
    expect(nodeOf(accepted, blocks[0]!).textContent).toBe('');
  });

  it('resolves a suggestion on a whole section, addressed by the section block', () => {
    const section = find(base, (n) => n.type.name === 'liveSection');
    const d = stateOf(base).apply(stateOf(base).tr.setNodeAttribute(section.pos, 'suggestion', { id: SUGGESTION, op: 'insert' })).doc;
    const sectionBlock = section.node.attrs['id'] as string;
    expect(listSuggestions(d)).toEqual([{ id: SUGGESTION, blocks: [sectionBlock] }]);
    const rejected = resolve(d, 'reject', [sectionBlock]).doc;
    expect(buildProjection(rejected).sections).toEqual([]);
    expect(rejected.childCount).toBe(1);
    const accepted = resolve(d, 'accept').doc;
    expect(find(accepted, (n) => n.type.name === 'liveSection').node.attrs['suggestion']).toBeNull();
  });

  it('removes a list item or table row with its text, but keeps one', () => {
    const lists = doc(`<!-- live:${SECTION} -->\n\n- one\n- two\n\n<!-- /live -->`);
    const [list] = sectionBlocks(lists) as [string];
    const removedAll = suggest(lists, (b) => [replace(b, list, '- three')]);
    expect(suggestionMarks(removedAll)).toEqual(['delete:one', 'delete:two', 'insert:three']);
    expect(blockToMarkdown(nodeOf(resolve(removedAll, 'accept').doc, list))).toBe('- three');
    expect(blockToMarkdown(nodeOf(resolve(removedAll, 'reject').doc, list))).toBe('- one\n- two');
    // Mark every item deleted by hand: one item stays (emptied), so the list stays valid.
    const listNode = find(lists, (n) => n.attrs['id'] === list);
    const all = stateOf(lists).tr.addMark(
      listNode.pos + 1,
      listNode.pos + listNode.node.nodeSize - 1,
      schema.marks['suggestionDelete']!.create({ suggestionId: SUGGESTION }),
    );
    const emptied = resolve(stateOf(lists).apply(all).doc, 'accept').doc;
    expect(nodeOf(emptied, list).childCount).toBe(1);
  });

  it('never removes a picture with the text of its item: such an item is added or removed with the whole list', () => {
    const image = '![Chart](arxtic-file:0f8fad5b-d9cb-469f-a165-70867728950e)';
    const lists = doc(`<!-- live:${SECTION} -->\n\n- one\n- two\n\n  ${image}\n\n<!-- /live -->`);
    const [list] = sectionBlocks(lists) as [string];
    for (const markdown of ['- one', `- one\n- two\n\n  ${image}\n- three\n\n  ${image}`]) {
      const pending = suggest(lists, (b) => [replace(b, list, markdown)]);
      expect(suggestionMarks(pending)).toEqual([]);
      expect(find(resolve(pending, 'accept').doc, (n) => n.type.name === 'bulletList').node.childCount).toBe(markdown === '- one' ? 1 : 3);
      expect(nodeOf(resolve(pending, 'reject').doc, list).eq(nodeOf(lists, list))).toBe(true);
    }
  });

  it('rejects an unknown action', () => {
    expect(() => resolveSuggestion(stateOf(base), SUGGESTION, 'approve' as 'accept')).toThrow(TypeError);
  });
});
