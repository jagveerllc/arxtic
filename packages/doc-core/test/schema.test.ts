import { createHash } from 'node:crypto';
import { getSchema } from '@tiptap/core';
import { describe, expect, it } from 'vitest';
import {
  BLOCK_ID_TYPES,
  INLINE_SUGGESTION_TYPES,
  TOP_LEVEL_TYPES,
  arxticExtensions,
  assignBlockIds,
  assignYBlockIds,
  getArxticSchema,
  hasBlockId,
  isAllowedHref,
  markdownToBlocks,
  newId,
  normalizeText,
  publicView,
  repairDoc,
  sha256Hex,
  writeNodeToYDoc,
  yDocToNode,
} from '../src/index.js';
import * as Y from 'yjs';
import { SUGGESTION, counter, doc, schema } from './helpers.js';

const attrs = (type: string) => Object.keys(schema.nodes[type]!.spec.attrs ?? {}).sort();

describe('schema (C2)', () => {
  it('has exactly the C2 nodes and marks', () => {
    expect(Object.keys(schema.nodes).sort()).toEqual(
      [
        'doc', 'paragraph', 'heading', 'text', 'hardBreak',
        'bulletList', 'orderedList', 'listItem', 'taskList', 'taskItem',
        'blockquote', 'codeBlock', 'horizontalRule',
        'table', 'tableRow', 'tableHeader', 'tableCell',
        'image', 'mermaid', 'whiteboard', 'callout', 'details', 'detailsSummary', 'detailsContent',
        'liveSection', 'sectionEmbed', 'mention',
      ].sort(),
    );
    expect(Object.keys(schema.marks).sort()).toEqual(
      ['bold', 'italic', 'underline', 'strike', 'code', 'link', 'highlight', 'comment', 'suggestionInsert', 'suggestionDelete'].sort(),
    );
  });

  it('has the C2 attributes', () => {
    expect(attrs('heading')).toEqual(['id', 'level', 'suggestion']);
    expect(attrs('orderedList')).toEqual(['id', 'start', 'suggestion']);
    expect(attrs('taskItem')).toEqual(['checked', 'id']);
    expect(attrs('codeBlock')).toEqual(['id', 'language', 'suggestion']);
    // `align` is GFM's column alignment (a contract addition).
    expect(attrs('tableCell')).toEqual(['align', 'colspan', 'colwidth', 'id', 'rowspan']);
    expect(attrs('tableHeader')).toEqual(['align', 'colspan', 'colwidth', 'id', 'rowspan']);
    expect(attrs('image')).toEqual(['alt', 'fileId', 'id', 'suggestion', 'width']);
    expect(attrs('mermaid')).toEqual(['id', 'source', 'suggestion']);
    expect(attrs('whiteboard')).toEqual(['id', 'scene', 'suggestion']);
    expect(attrs('callout')).toEqual(['id', 'suggestion', 'tone']);
    expect(attrs('details')).toEqual(['id', 'suggestion']);
    expect(attrs('liveSection')).toEqual(['id', 'sectionId', 'suggestion']);
    expect(attrs('sectionEmbed')).toEqual(['id', 'sectionId', 'suggestion']);
    // Inline atoms carry the suggestion attribute: Yjs drops marks on inline elements.
    expect(attrs('mention')).toEqual(['id', 'kind', 'label', 'suggestion']);
    expect(attrs('hardBreak')).toEqual(['suggestion']);
    expect(Object.keys(schema.marks['link']!.spec.attrs ?? {})).toEqual(['href']);
    expect(Object.keys(schema.marks['highlight']!.spec.attrs ?? {})).toEqual([]);
    expect(Object.keys(schema.marks['comment']!.spec.attrs ?? {})).toEqual(['threadId']);
    expect(Object.keys(schema.marks['suggestionInsert']!.spec.attrs ?? {})).toEqual(['suggestionId']);
    expect(Object.keys(schema.marks['suggestionDelete']!.spec.attrs ?? {})).toEqual(['suggestionId']);
  });

  it('gives every block type an id, and the suggestion attribute to top-level types and inline atoms', () => {
    for (const [name, type] of Object.entries(schema.nodes)) {
      expect('id' in (type.spec.attrs ?? {}), name).toBe(type.isBlock && name !== 'doc' ? true : name === 'mention');
      expect('suggestion' in (type.spec.attrs ?? {}), name).toBe(
        [...TOP_LEVEL_TYPES, ...INLINE_SUGGESTION_TYPES].includes(name as (typeof TOP_LEVEL_TYPES)[number]),
      );
      expect(hasBlockId(name), name).toBe((BLOCK_ID_TYPES as readonly string[]).includes(name));
    }
    // Everything a doc or a section can hold directly is a top-level type.
    for (const type of Object.values(schema.nodes)) {
      if (type.isInGroup('block')) expect(TOP_LEVEL_TYPES as readonly string[], type.name).toContain(type.name);
    }
  });

  it('fills new content with paragraphs', () => {
    expect(schema.topNodeType.contentMatch.defaultType?.name).toBe('paragraph');
    expect(schema.nodes['liveSection']!.contentMatch.defaultType?.name).toBe('paragraph');
    expect(schema.topNodeType.createAndFill()!.firstChild!.type.name).toBe('paragraph');
  });

  it('allows live sections only directly in the document', () => {
    expect(schema.nodes['liveSection']!.isInGroup('block')).toBe(false);
    const section = (content: ReturnType<typeof schema.text>[] | ReturnType<typeof schema.node>[]) =>
      schema.nodes['liveSection']!.create({ sectionId: 's' }, content);
    const p = () => schema.nodes['paragraph']!.create(null, schema.text('x'));
    expect(() => schema.nodes['doc']!.create(null, [section([p()])]).check()).not.toThrow();
    expect(() => schema.nodes['doc']!.create(null, [section([section([p()])])]).check()).toThrow();
    expect(() => schema.nodes['doc']!.create(null, [schema.nodes['blockquote']!.create(null, [section([p()])])]).check()).toThrow();
    expect(() => schema.nodes['doc']!.create(null, [section([])]).check()).toThrow();
  });

  it('builds the same schema from arxticExtensions() each time, and caches getArxticSchema()', () => {
    expect(getArxticSchema()).toBe(getArxticSchema());
    const fresh = getSchema(arxticExtensions({ collaboration: false }));
    expect(Object.keys(fresh.nodes)).toEqual(Object.keys(schema.nodes));
    expect(Object.keys(fresh.marks)).toEqual(Object.keys(schema.marks));
  });

  it('leaves out the undo history unless collaboration is off', () => {
    const starterKit = (opts?: { collaboration?: false }) => arxticExtensions(opts).find((e) => e.name === 'starterKit')!.options;
    expect(starterKit()).toMatchObject({ undoRedo: false, dropcursor: false, gapcursor: false });
    expect(starterKit({ collaboration: false })).toMatchObject({ undoRedo: {} });
  });
});

describe('assignBlockIds', () => {
  it('fills missing ids and replaces duplicates and malformed ones, keeping the first occurrence', () => {
    const p = (id: unknown, text: string) => schema.nodes['paragraph']!.create({ id }, schema.text(text));
    const node = schema.nodes['doc']!.create(null, [p('keep', 'a'), p('keep', 'b'), p(null, 'c'), p('bad id with spaces', 'd'), p('x'.repeat(65), 'e')]);
    const out = assignBlockIds(node, counter('n'));
    const ids: unknown[] = [];
    out.forEach((c) => ids.push(c.attrs['id']));
    expect(ids).toEqual(['keep', 'n1', 'n2', 'n3', 'n4']);
  });

  it('lets an accepted block keep its ID when a pending suggestion adds one with the same ID before it', () => {
    const p = (id: string, op?: 'insert' | 'delete') => schema.nodes['paragraph']!.create({ id, suggestion: op ? { id: SUGGESTION, op } : null });
    const quote = schema.nodes['blockquote']!.create({ id: 'q', suggestion: { id: SUGGESTION, op: 'insert' } }, [p('b')]);
    const node = schema.nodes['doc']!.create(null, [p('a', 'insert'), quote, p('new', 'insert'), p('a', 'delete'), p('b')]);
    const out = assignBlockIds(node, counter('n'));
    const ids: unknown[] = [];
    out.descendants((n) => void ids.push(n.attrs['id']));
    expect(ids).toEqual(['n1', 'q', 'n2', 'new', 'a', 'b']);

    const ydoc = new Y.Doc();
    writeNodeToYDoc(ydoc, node);
    ydoc.transact(() => expect(assignYBlockIds(ydoc, { generate: counter('n') })).toBe(2));
    expect(yDocToNode(ydoc).toJSON()).toEqual(out.toJSON());
  });

  it('reaches nested blocks and leaves mentions alone', () => {
    const node = doc('- a\n  - b\n\n| x |\n| - |\n| @[Ada](arxtic-user:u1) |');
    const cleared = schema.nodeFromJSON(JSON.parse(JSON.stringify(node.toJSON()).replace(/"id":"b\d+"/g, '"id":null')));
    const out = assignBlockIds(cleared, counter('n'));
    const seen: string[] = [];
    out.descendants((n) => {
      if (n.type.name === 'mention') expect(n.attrs['id']).toBe('u1');
      else if (n.isBlock) seen.push(n.attrs['id'] as string);
      return true;
    });
    expect(new Set(seen).size).toBe(seen.length);
    expect(seen.every((id) => /^n\d+$/.test(id))).toBe(true);
  });

  it('returns the same node when nothing changes', () => {
    const node = doc('# Title\n\nText');
    expect(assignBlockIds(node)).toBe(node);
  });

  it('gives at most `limit` blocks a new id, leaving the rest for a later call', () => {
    const p = (id: string | null) => schema.nodes['paragraph']!.create({ id });
    const node = schema.nodes['doc']!.create(null, [p('a'), p(null), p('a'), p(null), p('ok')]);
    const once = assignBlockIds(node, counter('n'), { limit: 2 });
    const ids = (n: typeof node) => Array.from({ length: n.childCount }, (_, i) => n.child(i).attrs['id'] as unknown);
    expect(ids(once)).toEqual(['a', 'n1', 'n2', null, 'ok']);
    expect(ids(assignBlockIds(once, counter('m'), { limit: 2 }))).toEqual(['a', 'n1', 'n2', 'm1', 'ok']);
    expect(assignBlockIds(node, counter('n'), { limit: 0 })).toBe(node);
  });

  it('repairs a wide document in one pass', () => {
    const p = schema.nodes['paragraph']!;
    const node = schema.nodes['doc']!.create(null, Array.from({ length: 50_000 }, () => p.create({ id: 'same' })));
    const started = performance.now();
    const out = assignBlockIds(node);
    expect(performance.now() - started).toBeLessThan(3000);
    const seen = new Set<unknown>();
    out.forEach((c) => seen.add(c.attrs['id']));
    expect(seen.size).toBe(50_000);
  });

  it('never assigns an id that is already taken', () => {
    const p = (id: string | null) => schema.nodes['paragraph']!.create({ id });
    const node = schema.nodes['doc']!.create(null, [p('n1'), p(null)]);
    let n = 0;
    const out = assignBlockIds(node, () => (++n <= 1 ? 'n1' : 'n2'));
    expect([out.child(0).attrs['id'], out.child(1).attrs['id']]).toEqual(['n1', 'n2']);
  });
});

describe('newId', () => {
  const UUID4 = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;

  it('is a UUID v4', () => {
    expect(newId()).toMatch(UUID4);
  });

  it('falls back to getRandomValues where randomUUID is missing (non-secure origins)', () => {
    const original = globalThis.crypto.randomUUID;
    Object.defineProperty(globalThis.crypto, 'randomUUID', { value: undefined, configurable: true });
    try {
      const ids = new Set(Array.from({ length: 50 }, () => newId()));
      expect(ids.size).toBe(50);
      for (const id of ids) expect(id).toMatch(UUID4);
    } finally {
      Object.defineProperty(globalThis.crypto, 'randomUUID', { value: original, configurable: true });
    }
  });
});

describe('normalizeText (C2)', () => {
  it.each([
    ['NFKC', '\uFB01ve \u2460', 'five 1'],
    ['curly quotes', '\u2018a\u2019 \u201Cb\u201D \u201Ac\u201B \u201Ed\u201F', `'a' "b" 'c' "d"`],
    ['dashes', 'a\u2013b\u2014c', 'a-b-c'],
    ['non-breaking spaces', 'a\u00A0b', 'a b'],
    ['whitespace runs', ' a \t\n b  ', 'a b'],
    // C2's explicit class: U+0085 and U+FEFF are whitespace (JS \\s disagrees on U+0085).
    ['C2 whitespace class', '\u0085a\u2028b\u3000c\uFEFF', 'a b c'],
    ['empty', '   ', ''],
  ])('%s', (_name, input, expected) => {
    expect(normalizeText(input)).toBe(expected);
  });
});

describe('sha256Hex', () => {
  it('is lowercase hex sha256 of UTF-8', () => {
    expect(sha256Hex('abc')).toBe('ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad');
    for (const s of ['\u00e9t\u00e9', 'paragraph\nText \u{1F600}', '']) {
      expect(sha256Hex(s)).toBe(createHash('sha256').update(s, 'utf8').digest('hex'));
    }
  });
});

describe('isAllowedHref (C2)', () => {
  it.each([
    ['https://example.com', true],
    ['HTTP://EXAMPLE.COM', true],
    ['mailto:a@example.com', true],
    ['arxtic-document:d1', true],
    ['arxtic-file:f1', true],
    ['javascript:alert(1)', false],
    [' javascript:alert(1)', false],
    ['java\nscript:alert(1)', false],
    ['https://ex\u0000ample.com', false],
    ['data:text/html,x', false],
    ['vbscript:x', false],
    ['/relative', false],
    ['#anchor', true],
    ['#pricing-plans_2', true],
    ['#', true],
    ['#a b', false],
    ['#"onmouseover=x', false],
    ['#<script>', false],
    ['//protocol-relative.example', false],
    ['ftp://example.com', false],
    ['', false],
  ])('%j \u2192 %s', (href, allowed) => {
    expect(isAllowedHref(href)).toBe(allowed);
  });

  it('rejects non-strings', () => {
    expect(isAllowedHref(null)).toBe(false);
    expect(isAllowedHref(42)).toBe(false);
  });
});

// C2's same-document `#fragment` links (heading links, tables of contents), checked end to end, as public pages need
// them (C21).
describe('#fragment links', () => {
  const MD = '[See pricing](#pricing) and [the top](#) and [notes](#n%C3%A9-1.2:x~) but not [rel](page.html#a) or [up](../x#y)';
  const hrefsOf = (json: unknown): string[] => {
    const out: string[] = [];
    const visit = (n: { marks?: { type: string; attrs?: { href?: string } }[]; content?: unknown[] }) => {
      for (const m of n.marks ?? []) if (m.type === 'link') out.push(String(m.attrs?.href));
      (n.content ?? []).forEach((c) => visit(c as typeof n));
    };
    visit(json as never);
    return out;
  };
  const kept = ['#pricing', '#', '#n%C3%A9-1.2:x~'];

  it('are kept on import and in patch Markdown; other relative links lose their href', () => {
    expect(hrefsOf(doc(MD).toJSON())).toEqual(kept);
    expect(hrefsOf({ content: markdownToBlocks(MD) })).toEqual(kept);
  });

  it('survive repairDoc, a Yjs round trip, the HTML render and the public view', () => {
    const d = doc(MD);
    expect(hrefsOf(repairDoc(d.toJSON(), schema).toJSON())).toEqual(kept);
    const ydoc = new Y.Doc();
    writeNodeToYDoc(ydoc, d);
    expect(hrefsOf(yDocToNode(ydoc).toJSON())).toEqual(kept);
    expect(hrefsOf(publicView(d).toJSON())).toEqual(kept);
    const rendered: string[] = [];
    d.descendants((n) => {
      for (const m of n.marks) {
        const spec = m.type.spec.toDOM!(m, true) as [string, Record<string, string>];
        if (m.type.name === 'link') rendered.push(spec[1]['href']!);
      }
      return true;
    });
    expect(rendered).toEqual(kept);
  });
});
