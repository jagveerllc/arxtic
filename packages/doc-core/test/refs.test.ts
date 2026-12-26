import type { JSONContent } from '@tiptap/core';
import { describe, expect, it } from 'vitest';
import { MAX_IMPORT_REFS, docToMarkdown, isRelativeTarget, markdownToDoc, markdownToDocWithRefs } from '../src/index.js';
import { schema, stripIds } from './helpers.js';

const FILE = '0f8fad5b-d9cb-469f-a165-70867728950e';
const DOCUMENT = '7c9e6679-7425-40de-944b-e07fc1f90ae7';

/** Every link href in the document, in order. */
function hrefs(json: JSONContent): string[] {
  const out: string[] = [];
  const walk = (n: JSONContent) => {
    for (const m of n.marks ?? []) if (m.type === 'link') out.push(String(m.attrs?.['href']));
    (n.content ?? []).forEach(walk);
  };
  walk(json);
  return out;
}

const blocks = (json: JSONContent) => (stripIds(json).content ?? []);

describe('isRelativeTarget', () => {
  it.each([
    ['images/a.png', true],
    ['../Plan.md#goals', true],
    ['/root/x.md', true],
    ['Plan%20one.md', true],
    ['https://example.com/a.png', false],
    ['mailto:a@b.c', false],
    ['arxtic-file:x', false],
    ['javascript:alert(1)', false],
    ['#heading', false],
    ['//evil.example/x.png', false],
    ['', false],
    ['a\u0000b', false],
  ])('%s → %s', (href, relative) => {
    expect(isRelativeTarget(href)).toBe(relative);
  });
});

describe('markdownToDocWithRefs', () => {
  it('turns relative images and links into placeholders and lists their targets', () => {
    const { doc, refs } = markdownToDocWithRefs(
      '# Plan\n\nSee [the budget](../Budget%20Q1.md#totals) and [site](https://example.com).\n\n![Chart](images/chart.png)\n',
    );
    expect(refs).toEqual([
      { ref: 'arxtic-import:0', kind: 'link', target: '../Budget%20Q1.md#totals' },
      { ref: 'arxtic-import:1', kind: 'image', target: 'images/chart.png' },
    ]);
    expect(hrefs(doc)).toEqual(['arxtic-import:0', 'https://example.com']);
    const image = blocks(doc).find((b) => b.type === 'image');
    expect(image?.attrs).toMatchObject({ fileId: 'arxtic-import:1', alt: 'Chart' });
    schema.nodeFromJSON(doc).check();
  });

  it('still drops scripts and other schemes', () => {
    const { doc, refs } = markdownToDocWithRefs('[x](javascript:alert(1)) [y](//evil.example/a) ![z](data:image/png;base64,AAAA)');
    expect(refs).toEqual([]);
    expect(hrefs(doc)).toEqual([]);
  });

  it('reads Obsidian wikilinks, with headings, labels and embedded images', () => {
    const { doc, refs } = markdownToDocWithRefs('Read [[Meeting notes]] and [[Plan#Goals|the goals]].\n\n![[chart.png]]\n\n![[Other note]]\n');
    expect(refs).toEqual([
      { ref: 'arxtic-import:0', kind: 'link', target: 'Meeting notes', wiki: true },
      { ref: 'arxtic-import:1', kind: 'link', target: 'Plan#Goals', wiki: true },
      { ref: 'arxtic-import:2', kind: 'image', target: 'chart.png', wiki: true },
      { ref: 'arxtic-import:3', kind: 'link', target: 'Other note', wiki: true },
    ]);
    const first = blocks(doc)[0]!;
    expect(first.content).toEqual([
      { type: 'text', text: 'Read ' },
      { type: 'text', text: 'Meeting notes', marks: [{ type: 'link', attrs: { href: 'arxtic-import:0' } }] },
      { type: 'text', text: ' and ' },
      { type: 'text', text: 'the goals', marks: [{ type: 'link', attrs: { href: 'arxtic-import:1' } }] },
      { type: 'text', text: '.' },
    ]);
    expect(blocks(doc).map((b) => b.type)).toEqual(['paragraph', 'image', 'paragraph']);
    schema.nodeFromJSON(doc).check();
  });

  it('leaves wikilinks in code as text', () => {
    const { doc, refs } = markdownToDocWithRefs('`[[inline]]`\n\n```\n[[fenced]]\n```\n');
    expect(refs).toEqual([]);
    expect(JSON.stringify(doc)).toContain('[[inline]]');
    expect(JSON.stringify(doc)).toContain('[[fenced]]');
  });

  it('collects relative references in HTML-converted Markdown and inside lists and tables', () => {
    const { refs } = markdownToDocWithRefs('- [a](a.md)\n\n| x |\n| - |\n| [b](sub/b.md) |\n');
    expect(refs.map((r) => r.target)).toEqual(['a.md', 'sub/b.md']);
  });

  it('stops collecting at the cap, dropping the rest as C2 does', () => {
    const md = Array.from({ length: MAX_IMPORT_REFS + 5 }, (_, i) => `[l${i}](p${i}.md)`).join(' ');
    const { doc, refs } = markdownToDocWithRefs(md);
    expect(refs).toHaveLength(MAX_IMPORT_REFS);
    expect(hrefs(doc)).toHaveLength(MAX_IMPORT_REFS);
  });

  it('leaves the ordinary import unchanged', () => {
    const json = markdownToDoc('[a](a.md) ![b](b.png) [[c]]');
    expect(hrefs(json)).toEqual([]);
    expect(JSON.stringify(json)).toContain('[[c]]');
    expect(JSON.stringify(json)).not.toContain('arxtic-import');
  });
});

describe('docToMarkdown with export paths', () => {
  const source = `![Chart](arxtic-file:${FILE})\n\nSee [the plan](arxtic-document:${DOCUMENT}) and [elsewhere](arxtic-document:${FILE}).\n`;

  it('writes the given paths for images and links to documents', () => {
    const node = schema.nodeFromJSON(markdownToDoc(source));
    const out = docToMarkdown(node, { paths: { files: { [FILE]: 'Plan/chart%201.png' }, documents: { [DOCUMENT]: '../Other/The%20plan.md' } } });
    expect(out).toBe(
      `![Chart](Plan/chart%201.png)\n\nSee [the plan](../Other/The%20plan.md) and [elsewhere](arxtic-document:${FILE}).\n`,
    );
  });

  it('wraps a path with spaces or parentheses so it reads back', () => {
    const node = schema.nodeFromJSON(markdownToDoc(source));
    const out = docToMarkdown(node, { paths: { files: { [FILE]: 'a b(1).png' } } });
    expect(out).toContain('![Chart](<a b(1).png>)');
    const { refs } = markdownToDocWithRefs(out);
    expect(refs[0]).toMatchObject({ kind: 'image', target: 'a b(1).png' });
  });

  it('writes IDs without paths, as before', () => {
    const node = schema.nodeFromJSON(markdownToDoc(source));
    expect(docToMarkdown(node)).toBe(source);
  });
});
