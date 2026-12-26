// C2, "IDs must be UUIDs": the API parses section, suggestion and comment-thread IDs as Guids, so a client that
// writes anything else must never reach the projection.
import type { Node as PMNode } from '@tiptap/pm/model';
import { describe, expect, it } from 'vitest';
import * as Y from 'yjs';
import { YFIELD, acceptedView, applyBlockPatch, buildProjection, docToMarkdown, listSuggestions, repairDoc, yDocToNode } from '../src/index.js';
import { SECTION, SUGGESTION, schema, stateOf } from './helpers.js';

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
const BAD = ['not-a-uuid', '', 'x'.repeat(36), "'); DROP TABLE documents; --", '7d1c0a52-5b0e-4a51-9a39-0c6f7c0f2a1'];

/** Every section and suggestion ID the projection holds is a lower-case UUID. */
function expectUuids(node: PMNode) {
  const p = buildProjection(node);
  for (const s of p.sections) expect(s.sectionId).toMatch(UUID);
  for (const b of p.blocks) {
    if (b.sectionId !== null) expect(b.sectionId).toMatch(UUID);
    for (const id of b.pendingSuggestionIds) expect(id).toMatch(UUID);
  }
  for (const s of p.suggestions) expect(s.id).toMatch(UUID);
  for (const id of p.duplicateSectionIds) expect(id).toMatch(UUID);
  for (const s of listSuggestions(node)) expect(s.id).toMatch(UUID);
  acceptedView(node).forEach((c) => {
    if (c.type.name === 'liveSection') expect(c.attrs['sectionId']).toMatch(UUID);
  });
  return p;
}

const element = (name: string, attrs: Record<string, unknown> = {}, children: (Y.XmlElement | Y.XmlText)[] = []) => {
  const el = new Y.XmlElement(name);
  for (const [k, v] of Object.entries(attrs)) el.setAttribute(k, v as string);
  el.insert(0, children);
  return el;
};
const text = (s: string, format?: Record<string, unknown>) => {
  const t = new Y.XmlText();
  t.insert(0, s, format);
  return t;
};
function hostile(...nodes: Y.XmlElement[]): PMNode {
  const ydoc = new Y.Doc();
  ydoc.getXmlFragment(YFIELD).insert(0, nodes);
  return yDocToNode(ydoc);
}

describe('IDs must be UUIDs (hostile Yjs content)', () => {
  it.each(BAD)('unwraps a section whose ID is %j, keeping its content', (bad) => {
    const node = hostile(element('liveSection', { sectionId: bad, id: 's1' }, [element('paragraph', { id: 'p1' }, [text('kept')])]));
    const p = expectUuids(node);
    expect(p.sections).toEqual([]);
    expect(p.blocks.map((b) => [b.id, b.sectionId, b.text])).toEqual([['p1', null, 'kept']]);
  });

  it.each(BAD)('drops block and inline suggestion attributes and marks whose ID is %j; the text stays', (bad) => {
    const node = hostile(
      element('liveSection', { sectionId: SECTION, id: 's1' }, [
        element('paragraph', { id: 'p1', suggestion: { id: bad, op: 'insert' } }, [
          text('inserted ', { suggestionInsert: { suggestionId: bad } }),
          text('deleted ', { suggestionDelete: { suggestionId: bad } }),
          text('commented', { comment: { threadId: bad } }),
          element('mention', { kind: 'user', id: 'u1', label: 'Ada', suggestion: { id: bad, op: 'delete' } }),
          element('hardBreak', { suggestion: { id: bad, op: 'insert' } }),
        ]),
      ]),
    );
    const p = expectUuids(node);
    expect(p.suggestions).toEqual([]);
    expect(p.blocks[0]!.text).toBe('inserted deleted commented@Ada');
    node.descendants((n) => {
      expect(n.marks).toEqual([]);
      if ('suggestion' in n.attrs) expect(n.attrs['suggestion']).toBeNull();
      return true;
    });
  });

  it('lower-cases upper-case UUIDs, and keeps valid ones', () => {
    const upper = SECTION.toUpperCase();
    const node = hostile(
      element('liveSection', { sectionId: upper, id: 's1' }, [
        element('paragraph', { id: 'p1', suggestion: { id: SUGGESTION.toUpperCase(), op: 'delete' } }, [
          text('a', { suggestionInsert: { suggestionId: SUGGESTION.toUpperCase() } }),
          text('b', { comment: { threadId: SUGGESTION } }),
        ]),
      ]),
    );
    const p = expectUuids(node);
    expect(p.sections.map((s) => s.sectionId)).toEqual([SECTION]);
    expect(p.suggestions).toEqual([{ id: SUGGESTION, blocks: ['p1'] }]);
    expect(node.firstChild!.firstChild!.child(1).marks.map((m) => m.attrs['threadId'])).toEqual([SUGGESTION]);
  });

  it('repairs JSON the same way', () => {
    const node = repairDoc(
      {
        type: 'doc',
        content: [
          { type: 'liveSection', attrs: { sectionId: 'nope' }, content: [{ type: 'paragraph', content: [{ type: 'text', text: 'x', marks: [{ type: 'suggestionInsert', attrs: { suggestionId: 1 } }] }] }] },
        ],
      },
      schema,
    );
    expect(node.toJSON().content).toEqual([{ type: 'paragraph', attrs: { id: null, suggestion: null }, content: [{ type: 'text', text: 'x' }] }]);
  });
});

describe('IDs must be UUIDs (documents that skipped repair)', () => {
  it('never puts a non-UUID ID in the projection, the suggestion list or the accepted view', () => {
    const p = (attrs: Record<string, unknown>, ...marks: ReturnType<typeof schema.mark>[]) =>
      schema.nodes['paragraph']!.create({ id: 'p', ...attrs }, schema.text('t', marks));
    const d = schema.nodes['doc']!.create(null, [
      schema.nodes['liveSection']!.create({ id: 's', sectionId: 'bad-section' }, [p({ suggestion: { id: 'bad', op: 'delete' } })]),
      p({}, schema.marks['suggestionInsert']!.create({ suggestionId: 'bad' })),
    ]);
    const projection = expectUuids(d);
    expect(projection.sections).toEqual([]);
    expect(projection.suggestions).toEqual([]);
    expect(docToMarkdown(d)).not.toContain('bad');
  });

  it('refuses to write a patch under a non-UUID suggestion ID', () => {
    const d = schema.nodes['doc']!.create(null, [schema.nodes['liveSection']!.create({ id: 's', sectionId: SECTION }, [schema.nodes['paragraph']!.create({ id: 'p' })])]);
    expect(() => applyBlockPatch(stateOf(d), { sectionId: SECTION, suggestionId: 'not-a-uuid', mode: 'suggest', edits: [] })).toThrow(TypeError);
  });
});
