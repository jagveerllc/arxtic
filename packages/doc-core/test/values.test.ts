// C42.8: live values. A value is a mention of kind `value` whose label is what its section says: every reader of a
// document reads that text, and only setValues changes it for everyone.
import { describe, expect, it } from 'vitest';
import {
  applyBlockPatch,
  buildProjection,
  docToMarkdown,
  mentionText,
  publicView,
  readerView,
  setValues,
  substituteEmbeds,
} from '../src/index.js';
import { SECTION, SECTION_2, SUGGESTION, doc, schema, stateOf } from './helpers.js';

const VALUE = 'c0ffee00-1111-4c3a-8d7e-000000000001';
const OTHER_VALUE = 'c0ffee00-1111-4c3a-8d7e-000000000002';
const SENTENCE = `Pro costs @[$49](arxtic-value:${VALUE}) a month.`;

describe('live values (C42.8)', () => {
  it('reads as what it says, in the text, the Markdown and the projection', () => {
    const d = doc(`${SENTENCE}\n\n| Plan | Price |\n| --- | --- |\n| Pro | @[$49](arxtic-value:${VALUE}) |`);
    const projection = buildProjection(d);
    expect(projection.blocks.map((b) => b.text)).toEqual(['Pro costs $49 a month.', 'Plan Price Pro $49']);
    expect(projection.values).toEqual(projection.blocks.map((b) => ({ block: b.id, sectionId: VALUE, text: '$49' })));
    expect(projection.mentions).toEqual([]);
    expect(docToMarkdown(d)).toContain(SENTENCE);
    expect(mentionText({ kind: 'user', label: 'Ana' })).toBe('@Ana');
  });

  it('is plain text on a public page and in a file, and stays a value for readers', () => {
    const d = doc(SENTENCE);
    for (const outside of [publicView(d), substituteEmbeds(d)]) {
      expect(outside.textContent).toBe('Pro costs $49 a month.');
      expect(JSON.stringify(outside.toJSON())).not.toContain(VALUE);
    }
    expect(buildProjection(readerView(d)).values).toHaveLength(1);
  });

  it('changes everywhere in the document at once, and only where the text differs', () => {
    const d = doc(`${SENTENCE}\n\n- Again @[$49](arxtic-value:${VALUE})\n- Other @[3 days](arxtic-value:${OTHER_VALUE})`);
    const { tr } = stateOf(d);
    expect(setValues(tr, { [VALUE]: '$59' })).toBe(2);
    expect(buildProjection(tr.doc).values.map((v) => v.text)).toEqual(['$59', '$59', '3 days']);
    expect(setValues(stateOf(tr.doc).tr, { [VALUE]: '$59' })).toBe(0);
  });

  it('leaves a value inside a live section to the section', () => {
    const d = doc(`<!-- live:${SECTION} -->\n\n${SENTENCE}\n\n<!-- /live -->`);
    expect(buildProjection(d).values).toEqual([]);
    expect(setValues(stateOf(d).tr, { [VALUE]: '$59' })).toBe(0);
  });

  it('keeps its place when an edit changes the words around it', () => {
    const d = doc(`${SENTENCE}\n\nEnd.`);
    const block = buildProjection(d).blocks[0]!;
    const { tr } = applyBlockPatch(stateOf(d), {
      sectionId: null,
      suggestionId: SUGGESTION,
      mode: 'suggest',
      edits: [{ op: 'replace', block: block.id, markdown: `Pro is @[$49](arxtic-value:${VALUE}) per month.`, baseHash: block.hash }],
    });
    expect(setValues(tr, { [VALUE]: '$59' })).toBe(1);
    expect(buildProjection(tr.doc).values).toEqual([{ block: block.id, sectionId: VALUE, text: '$59' }]);
  });

  it('is what a section says when that is one short text', () => {
    const value = (body: string) => buildProjection(doc(`<!-- live:${SECTION} -->\n\n${body}\n\n<!-- /live -->`)).sections[0]!.value;
    expect(value('## Pro price\n\n**$49**  per “seat”')).toBe('$49 per “seat”');
    for (const other of ['_Arxtic fills this in._', 'x'.repeat(101), 'One\n\nTwo', '- $49', '## Pro price']) expect(value(other), other).toBeUndefined();
  });

  it('counts only a section ID as a value', () => {
    const d = schema.topNodeType.create(null, schema.nodes['paragraph']!.create({ id: 'b1' }, schema.nodes['mention']!.create({ kind: 'value', id: 'nope', label: '$49' })));
    expect(buildProjection(d).values).toEqual([]);
    expect(setValues(stateOf(d).tr, { nope: '$59', [SECTION_2]: 'x' })).toBe(0);
  });
});
