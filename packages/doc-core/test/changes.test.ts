import type { Node as PMNode } from '@tiptap/pm/model';
import { describe, expect, it } from 'vitest';
import {
  applyBlockPatch,
  blockHash,
  buildProjection,
  listSuggestions,
  resolveSuggestion,
  resolvedBlocks,
  suggestionChanges,
  undoResolve,
  type PatchEdit,
} from '../src/index.js';
import { SECTION, SUGGESTION, doc, find, stateOf } from './helpers.js';

const OTHER = 'b7c1d2e3-2222-4c3a-8d7e-000000000002';
const LONG = 'The team meets every week to look at what customers asked for, and writes the outcome down here for everybody.';

const nodeOf = (d: PMNode, id: string) => find(d, (n) => n.attrs['id'] === id).node;
const sectionBlocks = (d: PMNode) => buildProjection(d).sections[0]!.blocks;
const replace = (d: PMNode, id: string, markdown: string): PatchEdit => ({ op: 'replace', block: id, markdown, baseHash: blockHash(nodeOf(d, id)) });

function suggest(d: PMNode, edits: PatchEdit[], suggestionId = SUGGESTION): PMNode {
  const state = stateOf(d);
  const { tr, conflicts } = applyBlockPatch(state, { sectionId: SECTION, suggestionId, mode: 'suggest', edits });
  expect(conflicts).toEqual([]);
  return state.apply(tr).doc;
}

const section = (body: string) => doc(`Intro.\n\n<!-- live:${SECTION} -->\n\n${body}\n\n<!-- /live -->\n\nOutro.\n`);

/** Changed words between brackets, unchanged ones as they are. */
const shown = (d: PMNode) =>
  suggestionChanges(d).map((c) => `${c.op}: ${c.words.map((w) => (w.op === 'equal' ? w.text : `[${w.op === 'insert' ? '+' : '-'}${w.text}]`)).join('')}`);

describe('suggestionChanges', () => {
  it('shows the words that change, with a little of what is around them', () => {
    const base = section(`${LONG} The Starter plan costs $12 per month. ${LONG}`);
    const [paragraph] = sectionBlocks(base) as [string];
    const pending = suggest(base, [replace(base, paragraph, `${LONG} The Starter plan costs $15 per month. ${LONG}`)]);
    expect(shown(pending)).toEqual([
      'change: …for, and writes the outcome down here for everybody. The Starter plan costs $[-12][+15] ' +
        'per month. The team meets every week to look at what customers asked for, and…',
    ]);
  });

  it('shows only the rows of a table and the items of a list that change', () => {
    const base = section('| Plan | Price |\n| --- | --- |\n| Free | $0 |\n| Starter | $12 |\n\n- One\n- Two and a half');
    const [table, list] = sectionBlocks(base) as [string, string];
    const pending = suggest(base, [
      replace(base, table, '| Plan | Price |\n| --- | --- |\n| Free | $0 |\n| Starter | $15 |\n| Team | $30 |'),
      replace(base, list, '- One\n- Two and a half things'),
    ]);
    expect(shown(pending)).toEqual(['change: Starter | $[-12][+15]\n[+Team] | [+$30]', 'change: Two and a half[+ things]']);
  });

  it('shows all of a block that is new or goes, and names its type', () => {
    const base = section('Old news.\n\nStays.');
    const [old] = sectionBlocks(base) as [string];
    const pending = suggest(base, [
      { op: 'insert_before', block: old, markdown: '| Plan | Price |\n| --- | --- |\n| Free | $0 |' },
      { op: 'delete', block: old, baseHash: blockHash(nodeOf(base, old)) },
    ]);
    expect(shown(pending)).toEqual(['insert: [+Plan | Price\nFree | $0]', 'delete: [-Old news.]']);
    expect(suggestionChanges(pending).map((c) => c.type)).toEqual(['table', 'paragraph']);
  });

  it("leaves out what someone else's suggestion adds", () => {
    const base = section('One.\n\nTwo.');
    const [one, two] = sectionBlocks(base) as [string, string];
    const pending = suggest(suggest(base, [replace(base, one, 'One more.')]), [replace(base, two, 'Two more.')], OTHER);
    expect(suggestionChanges(pending).map((c) => [c.suggestionId, c.block])).toEqual([
      [SUGGESTION, one],
      [OTHER, two],
    ]);
    expect(buildProjection(pending).changes).toEqual(suggestionChanges(pending));
  });
});

describe('undoResolve', () => {
  const base = section('The Starter plan costs $12.\n\nGoes.\n\nStays.');
  const [price, goes, stays] = sectionBlocks(base) as [string, string, string];
  const pending = suggest(base, [
    replace(base, price, 'The Starter plan costs $15.'),
    { op: 'delete', block: goes, baseHash: blockHash(nodeOf(base, goes)) },
    { op: 'insert_after', block: stays, markdown: 'New.' },
  ]);

  function resolve(d: PMNode, action: 'accept' | 'reject', blocks?: string[]) {
    const { tr, resolvedBlocks: ids } = resolveSuggestion(stateOf(d), SUGGESTION, action, blocks);
    return { doc: tr.doc, undo: resolvedBlocks(d, tr.doc, ids) };
  }

  it.each(['accept', 'reject'] as const)('takes back an %s: the suggestion waits again', (action) => {
    const resolved = resolve(pending, action);
    expect(listSuggestions(resolved.doc)).toEqual([]);
    const tr = undoResolve(stateOf(resolved.doc), resolved.undo)!;
    expect(tr.doc.eq(pending)).toBe(true);
    expect(tr.getMeta('addToHistory')).toBe(false);
    // Again: nothing is left to do.
    expect(undoResolve(stateOf(tr.doc), resolved.undo)!.docChanged).toBe(false);
  });

  it('takes back one block and leaves the others', () => {
    const resolved = resolve(pending, 'accept', [price]);
    expect(resolved.undo.map((b) => b.id)).toEqual([price]);
    expect(undoResolve(stateOf(resolved.doc), resolved.undo)!.doc.eq(pending)).toBe(true);
  });

  it('puts back a section whose blocks all went', () => {
    const all = suggest(
      base,
      [price, goes, stays].map((block) => ({ op: 'delete' as const, block, baseHash: blockHash(nodeOf(base, block)) })),
    );
    const resolved = resolve(all, 'accept');
    expect(sectionBlocks(resolved.doc)).toHaveLength(1);
    expect(undoResolve(stateOf(resolved.doc), resolved.undo)!.doc.eq(all)).toBe(true);
  });

  it('keeps what people wrote elsewhere since, and refuses when they changed the same block', () => {
    const resolved = resolve(pending, 'accept');
    const edit = (id: string) => {
      const { pos } = find(resolved.doc, (n) => n.attrs['id'] === id);
      return stateOf(resolved.doc).tr.insertText('Really: ', pos + 1).doc;
    };
    const elsewhere = undoResolve(stateOf(edit(stays)), resolved.undo)!.doc;
    expect(nodeOf(elsewhere, stays).textContent).toBe('Really: Stays.');
    expect(listSuggestions(elsewhere)).toEqual(listSuggestions(pending));
    expect(undoResolve(stateOf(edit(price)), resolved.undo)).toBeNull();
  });
});
