// Document scope (C3, C26.3): `applyBlockPatch` and `sectionDeletion` with `sectionId: null`, for the assistant and
// agents. The scope is the top-level blocks outside live sections; a live section's node can have blocks inserted
// next to it but is never replaced or deleted.
import type { Node as PMNode } from '@tiptap/pm/model';
import { describe, expect, it } from 'vitest';
import { applyBlockPatch, blockHash, buildProjection, docToMarkdown, resolveSuggestion, sectionDeletion, type PatchEdit } from '../src/index.js';
import { SECTION, SUGGESTION, doc, find, stateOf } from './helpers.js';

const OTHER = 'b7c1d2e3-2222-4c3a-8d7e-000000000002';

const MD = `# Brief

Intro paragraph by a person.

- one
- two

<!-- live:${SECTION} -->

## Pricing

Starter costs $12.

<!-- /live -->

Outro.
`;

const base = () => doc(MD);
const nodeOf = (d: PMNode, id: string) => find(d, (n) => n.attrs['id'] === id).node;
const top = (d: PMNode, type: string, nth = 0) => buildProjection(d).blocks.filter((b) => b.sectionId === null && b.type === type)[nth]!.id;
const sectionNode = (d: PMNode) => find(d, (n) => n.type.name === 'liveSection').node.attrs['id'] as string;
const replace = (d: PMNode, id: string, markdown: string): PatchEdit => ({ op: 'replace', block: id, markdown, baseHash: blockHash(nodeOf(d, id)) });

function patch(d: PMNode, edits: PatchEdit[], mode: 'suggest' | 'direct' = 'suggest') {
  const state = stateOf(d);
  const result = applyBlockPatch(state, { sectionId: null, suggestionId: SUGGESTION, mode, edits });
  const next = state.apply(result.tr).doc;
  next.check();
  return { ...result, doc: next };
}

const accept = (d: PMNode) => stateOf(d).apply(resolveSuggestion(stateOf(d), SUGGESTION, 'accept').tr).doc;

describe('applyBlockPatch in document scope', () => {
  it('suggests changes to top-level blocks, which accept like any suggestion', () => {
    const d = base();
    const intro = top(d, 'paragraph');
    const out = patch(d, [replace(d, intro, 'Intro paragraph by a person, edited.'), { op: 'insert_after', block: top(d, 'bulletList'), markdown: '- three' }]);
    expect(out.conflicts).toEqual([]);
    expect(out.editBlocks[0]).toEqual([intro]);
    expect(docToMarkdown(accept(out.doc))).toContain('Intro paragraph by a person, edited.\n\n- one\n- two\n- three');
  });

  it('applies the same changes directly', () => {
    const d = base();
    const out = patch(d, [replace(d, top(d, 'paragraph', 1), 'Outro, rewritten.')], 'direct');
    expect(out.conflicts).toEqual([]);
    expect(docToMarkdown(out.doc)).toContain('<!-- /live -->\n\nOutro, rewritten.');
  });

  it('refuses a block inside a live section (outside-section) and a nested block (missing-block)', () => {
    const d = base();
    const inSection = buildProjection(d).blocks.find((b) => b.sectionId === SECTION && b.type === 'paragraph')!.id;
    const item = find(d, (n) => n.type.name === 'listItem').node.attrs['id'] as string;
    const out = patch(d, [replace(d, inSection, 'No.'), { op: 'insert_after', block: inSection, markdown: 'No.' }, { op: 'delete', block: item, baseHash: 'x' }, { op: 'delete', block: 'nope', baseHash: 'x' }]);
    expect(out.conflicts).toEqual([
      { edit: 0, reason: 'outside-section' },
      { edit: 1, reason: 'outside-section' },
      { edit: 2, reason: 'missing-block' },
      { edit: 3, reason: 'missing-block' },
    ]);
    expect(out.doc.eq(d)).toBe(true);
  });

  it('never replaces or deletes a live section node (section-node), but inserts next to it, outside it', () => {
    const d = base();
    const node = sectionNode(d);
    const hash = blockHash(nodeOf(d, node));
    const out = patch(d, [
      { op: 'replace', block: node, markdown: 'Gone.', baseHash: hash },
      { op: 'delete', block: node, baseHash: hash },
      { op: 'insert_after', block: node, markdown: 'After the section.' },
      { op: 'insert_before', block: node, markdown: 'Before the section.' },
    ]);
    expect(out.conflicts).toEqual([
      { edit: 0, reason: 'section-node' },
      { edit: 1, reason: 'section-node' },
    ]);
    expect(out.applied).toEqual([2, 3]);
    const accepted = buildProjection(accept(out.doc));
    expect(accepted.sections[0]!.blocks).toEqual(buildProjection(d).sections[0]!.blocks);
    const texts = accepted.blocks.map((b) => `${b.sectionId ? 'in' : 'out'}:${b.text}`);
    expect(texts).toEqual([
      'out:Brief',
      'out:Intro paragraph by a person.',
      'out:one two',
      'out:Before the section.',
      'in:Pricing',
      'in:Starter costs $12.',
      'out:After the section.',
      'out:Outro.',
    ]);
    // In direct mode too.
    const direct = patch(d, [{ op: 'insert_after', block: node, markdown: 'After, directly.' }], 'direct');
    expect(buildProjection(direct.doc).blocks.find((b) => b.text === 'After, directly.')!.sectionId).toBeNull();
  });

  it('keeps C3’s other rules: pending-suggestion, hash-mismatch, merges into a top-level list', () => {
    const d = base();
    const intro = top(d, 'paragraph');
    const first = patch(d, [replace(d, intro, 'Changed by one.')]);
    const state = stateOf(first.doc);
    const other = applyBlockPatch(state, { sectionId: null, suggestionId: OTHER, mode: 'suggest', edits: [replace(first.doc, intro, 'Changed by two.'), { op: 'delete', block: top(d, 'heading'), baseHash: 'stale' }] });
    expect(other.conflicts).toEqual([
      { edit: 0, reason: 'pending-suggestion' },
      { edit: 1, reason: 'hash-mismatch' },
    ]);
    const merged = patch(d, [{ op: 'insert_before', block: top(d, 'bulletList'), markdown: '- zero' }]);
    expect(merged.editBlocks[0]).toEqual([top(d, 'bulletList')]);
  });

  it('deletes the only block outside sections directly, leaving an empty paragraph an insert then replaces', () => {
    const d = doc(`Only block.\n\n<!-- live:${SECTION} -->\n\nIn the section.\n\n<!-- /live -->`);
    const only = top(d, 'paragraph');
    const out = patch(d, [{ op: 'delete', block: only, baseHash: blockHash(nodeOf(d, only)) }], 'direct');
    expect(out.conflicts).toEqual([]);
    expect(buildProjection(out.doc).blocks.map((b) => b.text)).toEqual(['In the section.']);
    const lone = doc('Lone.');
    const replaced = patch(lone, [{ op: 'delete', block: 'b1', baseHash: blockHash(lone.child(0)) }, { op: 'insert_after', block: 'b1', markdown: 'New.' }], 'direct');
    expect(docToMarkdown(replaced.doc)).toBe('New.\n');
  });

  it('section scope is unchanged: top-level blocks are outside the section', () => {
    const d = base();
    const state = stateOf(d);
    const r = applyBlockPatch(state, { sectionId: SECTION, suggestionId: SUGGESTION, mode: 'suggest', edits: [replace(d, top(d, 'paragraph'), 'No.')] });
    expect(r.conflicts).toEqual([{ edit: 0, reason: 'outside-section' }]);
  });
});

describe('sectionDeletion in document scope', () => {
  it('measures the words outside live sections, placeholders left out, and ignores changes inside sections', () => {
    const d = base();
    const outside = patch(d, [{ op: 'delete', block: top(d, 'paragraph'), baseHash: blockHash(nodeOf(d, top(d, 'paragraph'))) }], 'direct').doc;
    // Brief (1) + Intro paragraph by a person (5) + one two (2) + Outro (1).
    expect(sectionDeletion(d, outside, null)).toEqual({ removed: 5, total: 9 });
    const inSection = stateOf(d);
    const p = buildProjection(d).blocks.find((b) => b.sectionId === SECTION && b.type === 'paragraph')!.id;
    const r = applyBlockPatch(inSection, { sectionId: SECTION, suggestionId: SUGGESTION, mode: 'direct', edits: [{ op: 'delete', block: p, baseHash: blockHash(nodeOf(d, p)) }] });
    expect(sectionDeletion(d, inSection.apply(r.tr).doc, null)).toEqual({ removed: 0, total: 9 });
    expect(sectionDeletion(d, inSection.apply(r.tr).doc, SECTION)).toEqual({ removed: 3, total: 4 });
    const placeholder = doc(`_Arxtic fills this in._\n\n<!-- live:${SECTION} -->\n\nText.\n\n<!-- /live -->`);
    expect(sectionDeletion(placeholder, placeholder, null)).toEqual({ removed: 0, total: 0 });
  });
});
