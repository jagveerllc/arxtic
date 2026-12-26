import { MarkdownManager } from '@tiptap/markdown';
import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  InvalidMarkdownError,
  arxticExtensions,
  blockToMarkdown,
  docToMarkdown,
  fenceFor,
  markdownToBlocks,
  markdownToDoc,
} from '../src/index.js';
import { corpus } from './markdown-corpus.js';
import { SECTION, SUGGESTION, doc, schema, stripIds } from './helpers.js';

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;

describe('Markdown round-trip corpus', () => {
  it('has at least 40 cases', () => {
    expect(corpus.length).toBeGreaterThanOrEqual(40);
  });

  it.each(corpus.map((c) => [c.name, c] as const))('%s', (_name, c) => {
    const json = markdownToDoc(c.md);
    const node = schema.nodeFromJSON(json);
    node.check();
    expect((json.content ?? []).map((b) => b.type)).toEqual(c.types);

    const out = docToMarkdown(node);
    expect(out).toBe(c.out ?? `${c.md}\n`);

    const again = markdownToDoc(out);
    expect(stripIds(again)).toEqual(stripIds(json));
    expect(docToMarkdown(schema.nodeFromJSON(again))).toBe(out);
  });
});

it('fences code that holds more backtick runs than a call takes arguments', () => {
  const code = '`` x\n'.repeat(200_000);
  expect(fenceFor(code)).toBe('```');
  expect(fenceFor('no ticks')).toBe('```');
  expect(fenceFor('a ```` b')).toBe('`````');
  const node = schema.nodeFromJSON({ type: 'doc', content: [{ type: 'codeBlock', attrs: { language: null }, content: [{ type: 'text', text: code }] }] });
  expect(docToMarkdown(node).startsWith('```\n`` x\n')).toBe(true);
});

describe('markdownToDoc', () => {
  it('gives every block a UUID v4 and keeps mention ids', () => {
    const json = markdownToDoc(`# T\n\n- a\n\n| x |\n| - |\n| 1 |\n\n<!-- live:${SECTION} -->\n\n> [!NOTE]\n> n\n\n<!-- /live -->\n\n@[Ada](arxtic-user:u-1)`);
    const node = schema.nodeFromJSON(json);
    const ids = new Set<string>();
    node.descendants((n) => {
      if (n.type.name === 'mention') expect(n.attrs['id']).toBe('u-1');
      else if (n.isBlock) {
        expect(n.attrs['id'], n.type.name).toMatch(UUID);
        ids.add(n.attrs['id'] as string);
      }
      return true;
    });
    let blocks = 0;
    node.descendants((n) => {
      if (n.isBlock) blocks++;
      return true;
    });
    expect(ids.size).toBe(blocks);
  });

  it('keeps section IDs, lowercased', () => {
    const json = markdownToDoc(`<!-- live:${SECTION.toUpperCase()} -->\nx\n<!-- /live -->`);
    expect(json.content![0]!.attrs!['sectionId']).toBe(SECTION);
  });

  it('never hands raw HTML to a DOM parser, so a browser reads Markdown as Node does', () => {
    // @tiptap/markdown parses HTML with DOMParser when `window` has one; doc-core must not get there.
    const parseFromString = vi.fn(() => {
      throw new Error('DOMParser used');
    });
    vi.stubGlobal('window', { DOMParser: class { parseFromString = parseFromString } });
    try {
      const json = markdownToDoc('<div>block</div>\n\ninline <b>b</b> <img src=x onerror=alert(1)>');
      expect(parseFromString).not.toHaveBeenCalled();
      expect(json.content!.map((b) => b.content![0]!.text)).toEqual(['<div>block</div>', 'inline <b>b</b> <img src=x onerror=alert(1)>']);
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it('drops javascript: links but keeps their text', () => {
    const json = markdownToDoc('[click me](javascript:alert(1)) and [ok](https://example.com)');
    const marks = json.content![0]!.content!.map((t) => [t.text, t.marks?.map((m) => m.attrs?.['href'])]);
    expect(marks).toEqual([['click me and ', undefined], ['ok', ['https://example.com']]]);
  });

  it('rejects hrefs with control characters or disguised schemes', () => {
    for (const href of ['java\tscript:alert(1)', 'JAVASCRIPT:alert(1)', '&#106;avascript:alert(1)', 'vbscript:x', '//evil.example']) {
      const json = markdownToDoc(`[x](${href})`);
      expect(JSON.stringify(json), href).not.toContain('"link"');
    }
  });
});

describe('code-aware markers', () => {
  it('keep markers inside code as code, document to Markdown and back', () => {
    const code = (text: string, language: string | null = null) => schema.nodes['codeBlock']!.create({ language }, schema.text(text));
    const p = (...content: ReturnType<typeof schema.text>[]) => schema.nodes['paragraph']!.create(null, content);
    const d = schema.nodes['doc']!.create(null, [
      schema.nodes['liveSection']!.create({ sectionId: SECTION }, [
        code(`<!-- live:${SECTION} -->\n<!-- /live -->`),
        p(schema.text('after the code')),
      ]),
      schema.nodes['details']!.create(null, [
        schema.nodes['detailsSummary']!.create(null, [schema.text('Use '), schema.text('<details>', [schema.marks['code']!.create()])]),
        schema.nodes['detailsContent']!.create(null, [
          code('</details>\n<details>', 'html'),
          p(schema.text('</details>', [schema.marks['code']!.create()])),
        ]),
      ]),
    ]);
    const back = schema.nodeFromJSON(markdownToDoc(docToMarkdown(d)));
    expect(stripIds(back.toJSON())).toEqual(stripIds(d.toJSON()));
  });
});

describe('markdownToBlocks', () => {
  it('returns top-level blocks with IDs, without empty paragraphs', () => {
    const blocks = markdownToBlocks('\n\nFirst\n\n\n\n| A | B |\n| - | - |\n| 1 | 2 |\n\n');
    expect(blocks.map((b) => b.type)).toEqual(['paragraph', 'table']);
    expect(blocks.every((b) => UUID.test(String(b.attrs?.['id'])))).toBe(true);
  });

  it('reads a header row whose cells differ from its delimiter row as GFM does: a paragraph, every cell kept', () => {
    for (const md of ['| a | b |\n|---|\n| c | d |', '| a |\n|---|---|\n| c | d |', 'Before.\n\n| a | b |\n|---|']) {
      const blocks = markdownToBlocks(md).map((b) => schema.nodeFromJSON(b));
      expect(blocks.map((b) => b.type.name)).not.toContain('table');
      const text = blocks.map((b) => b.textContent).join(' ');
      for (const cell of md.match(/[a-z]+/g)!) expect(text).toContain(cell);
    }
    // A matching header still makes a table, and cells past its columns go, as GFM drops them.
    const [table] = markdownToBlocks('| a | b |\n|---|---|\n| c | d | e |').map((b) => schema.nodeFromJSON(b));
    expect(table!.type.name).toBe('table');
    expect(table!.textContent).toBe('abcd');
  });

  it('returns nothing for empty Markdown', () => {
    expect(markdownToBlocks('')).toEqual([]);
    expect(markdownToBlocks('  \n\n ')).toEqual([]);
  });

  it('rejects a live section, at the top or nested', () => {
    expect(() => markdownToBlocks(`<!-- live:${SECTION} -->\n\nx\n\n<!-- /live -->`)).toThrow(InvalidMarkdownError);
    expect(() => markdownToBlocks(`> <!-- live:${SECTION} -->\n> x\n> <!-- /live -->`)).toThrow(InvalidMarkdownError);
  });

  it('never throws on a mark combination, in patches too', () => {
    for (const md of ['**bold with `code` inside**', '[the `foo()` function](https://x.example)', '*see `npm ci` first*', '~~old `x` value~~', '==hi `x`==', '<u>a `b`</u>', '[**[`x`](https://a.example)**](https://b.example)']) {
      expect(() => markdownToBlocks(md), md).not.toThrow();
    }
    const [linked] = markdownToBlocks('[the `foo()` function](https://x.example)');
    expect(linked!.content![1]).toEqual({ type: 'text', text: 'foo()', marks: [{ type: 'link', attrs: { href: 'https://x.example' } }, { type: 'code' }] });
  });

  it('lets suggestions and comments cover code text, and keeps formatting off it', () => {
    const code = schema.marks['code']!.create();
    const set = schema.marks['suggestionDelete']!.create({ suggestionId: SUGGESTION }).addToSet(
      schema.marks['comment']!.create({ threadId: 't' }).addToSet(code.addToSet([])),
    );
    expect(set.map((m) => m.type.name).sort()).toEqual(['code', 'comment', 'suggestionDelete']);
    expect(schema.marks['bold']!.create().addToSet([code]).map((m) => m.type.name)).toEqual(['code']);
  });

  it('drops disallowed links in patch Markdown', () => {
    const [block] = markdownToBlocks('[x](javascript:alert(1))');
    expect(block!.content).toEqual([{ type: 'text', text: 'x' }]);
  });

  it('reads the dialect: mermaid, callouts, details, images and mentions', () => {
    const blocks = markdownToBlocks(
      '```mermaid\ngraph TD\n```\n\n> [!TIP]\n> t\n\n<details>\n<summary>s</summary>\n\nb\n\n</details>\n\n![a](arxtic-file:f1)\n\n@[Ada](arxtic-user:u1)',
    );
    expect(blocks.map((b) => b.type)).toEqual(['mermaid', 'callout', 'details', 'image', 'paragraph']);
    expect(blocks[1]!.attrs!['tone']).toBe('success');
    expect(blocks[3]!.attrs).toMatchObject({ fileId: 'f1', alt: 'a', width: null });
    expect(blocks[4]!.content![0]).toEqual({ type: 'mention', attrs: { kind: 'user', id: 'u1', label: 'Ada', suggestion: null } });
  });
});

describe('docToMarkdown', () => {
  it('lines up table columns to 80 characters, and leaves a row with fewer cells short', () => {
    const cell = (type: string, text: string) => ({ type, content: [{ type: 'paragraph', content: [{ type: 'text', text }] }] });
    const long = 'x'.repeat(100);
    const plans = schema.nodeFromJSON({
      type: 'doc',
      content: [
        {
          type: 'table',
          content: [
            { type: 'tableRow', content: [cell('tableHeader', 'Plan'), cell('tableHeader', 'Notes')] },
            { type: 'tableRow', content: [cell('tableCell', 'Starter'), cell('tableCell', long)] },
            { type: 'tableRow', content: [cell('tableCell', 'Pro')] },
          ],
        },
      ],
    });
    const out = docToMarkdown(plans);
    expect(out.split('\n')).toEqual([
      `| Plan    | ${'Notes'.padEnd(80)} |`,
      `| ------- | ${'-'.repeat(80)} |`,
      `| Starter | ${long} |`,
      '| Pro     |',
      '',
    ]);
    const table = markdownToDoc(out).content![0]!;
    expect(table.content!.map((row) => row.content!.length)).toEqual([2, 2, 2]);
  });

  it('exports the accepted view: no suggestions, no comments', () => {
    const node = doc('Keep **this** text.');
    const commented = node.copy(
      node.content.replaceChild(
        0,
        node.firstChild!.copy(
          node.firstChild!.content.replaceChild(0, schema.text('Keep ', [schema.marks['comment']!.create({ threadId: 't1' })])),
        ),
      ),
    );
    expect(docToMarkdown(commented)).toBe('Keep **this** text.\n');
  });

  it('writes suggestions as plain text when asked for the raw document', () => {
    const ins = schema.marks['suggestionInsert']!.create({ suggestionId: SUGGESTION });
    const del = schema.marks['suggestionDelete']!.create({ suggestionId: SUGGESTION });
    const p = schema.nodes['paragraph']!.create({ id: 'p' }, [schema.text('$'), schema.text('12', [del]), schema.text('15', [ins])]);
    const inserted = schema.nodes['paragraph']!.create({ id: 'q', suggestion: { id: SUGGESTION, op: 'insert' } }, schema.text('New'));
    const d = schema.nodes['doc']!.create(null, [p, inserted]);
    expect(docToMarkdown(d)).toBe('$12\n');
    expect(docToMarkdown(d, { accepted: false })).toBe('$1215\n\nNew\n');
  });

  it('never writes markup from attribute values a collaborator could set', () => {
    // Any client can write any attribute through Yjs; exports go to other Markdown renderers.
    const p = (...content: ReturnType<typeof schema.text>[]) => schema.nodes['paragraph']!.create(null, content);
    const mention = (attrs: Record<string, unknown>) => schema.nodes['mention']!.create(attrs);
    const evil = '<img src=x onerror=alert(1)>';
    const d = schema.nodes['doc']!.create(null, [
      schema.nodes['liveSection']!.create({ sectionId: `x --> ${evil} <!--` }, [p(schema.text('In a section'))]),
      p(schema.text('js', [schema.marks['link']!.create({ href: 'javascript:alert(1)' })])),
      schema.nodes['paragraph']!.create(null, [
        mention({ kind: 'user', id: 'u1', label: `${evil}]` }),
        schema.text(' '),
        mention({ kind: 'user', id: 'bad id) [x](javascript:alert(1)', label: 'Ada' }),
        schema.text(' '),
        mention({ kind: 'admin', id: 'u2', label: 'Root' }),
      ]),
      schema.nodes['image']!.create({ fileId: 'f1', alt: `${evil}]` }),
      schema.nodes['image']!.create({ fileId: 'f2) [x](javascript:alert(1)', alt: 'a' }),
    ]);
    const md = docToMarkdown(d);
    expect(md).toBe(
      'In a section\n\njs\n\n@[&lt;img src=x onerror=alert(1)&gt;\\]](arxtic-user:u1) @Ada @Root\n\n![&lt;img src=x onerror=alert(1)&gt;\\]](arxtic-file:f1)\n',
    );
    expect(md).not.toContain('<img');
    expect(md).not.toContain('javascript:');
    // The escaped label and alt read back as they were.
    const back = markdownToDoc(md).content!;
    expect(back[2]!.content![0]!.attrs!['label']).toBe(`${evil}]`);
    expect(back[3]!.attrs!['alt']).toBe(`${evil}]`);
  });

  it('closes a code span where its link changes, so partly linked code keeps the link', () => {
    const code = schema.marks['code']!.create();
    const link = (href: string) => schema.marks['link']!.create({ href });
    const paragraph = (...content: ReturnType<typeof schema.text>[]) => schema.nodes['doc']!.create(null, [schema.nodes['paragraph']!.create(null, content)]);
    const cases = [
      paragraph(schema.text('foo ', [code]), schema.text('bar', [link('https://x.example'), code])),
      paragraph(schema.text('a', [link('https://x.example'), code]), schema.text('b', [link('https://y.example'), code])),
    ];
    const outputs = cases.map((d) => docToMarkdown(d));
    // Before: `foo [bar](https://x.example)` and `[a](https://x.example)[b](https://y.example)`, read back as code.
    expect(outputs).toEqual(['`foo` [`bar`](https://x.example)\n', '[`a`](https://x.example)[`b`](https://y.example)\n']);
    for (const [k, d] of cases.entries()) {
      const back = schema.nodeFromJSON(markdownToDoc(outputs[k]!));
      const hrefs: string[] = [];
      back.descendants((n) => {
        const l = n.marks.find((m) => m.type.name === 'link');
        if (l && n.marks.some((m) => m.type.name === 'code')) hrefs.push(`${n.text}:${l.attrs['href'] as string}`);
        return true;
      });
      expect(hrefs).toEqual(k === 0 ? ['bar:https://x.example'] : ['a:https://x.example', 'b:https://y.example']);
      expect(back.textContent.replace(/\s+/g, ' ')).toBe(d.textContent.replace(/\s+/g, ' '));
    }
  });

  it.each(['bulletList', 'orderedList'])('reads the empty paragraphs of a %s back', (type) => {
    const text = (s?: string) => ({ type: 'paragraph', content: s ? [{ type: 'text', text: s }] : [] });
    const item = (...content: unknown[]) => ({ type: 'listItem', content });
    const list = (...items: unknown[]) => ({ type, content: items });
    for (const block of [
      list(item(text())),
      list(item(text('a')), item(text()), item(text('b')), item(text())),
      list(item(text(), text('second')), item(text(), text())),
      list(item(text('a'), text(), text('b')), item(text('c'))),
      list(item(text('a'), list(item(text(), list(item(text()))), item(text('b'))))),
      list(item(text('&nbsp;'))),
    ]) {
      const node = schema.nodeFromJSON({ type: 'doc', content: [block] });
      expect(schema.nodeFromJSON(markdownToDoc(docToMarkdown(node))).toString()).toBe(node.toString());
    }
  });

  it('writes one block without surrounding blank lines', () => {
    const node = doc('| A | B |\n| - | - |\n| 1 | 2 |');
    expect(blockToMarkdown(node.firstChild!)).toBe('| A   | B   |\n| --- | --- |\n| 1   | 2   |');
  });

  it("matches what the editor's Markdown extension writes and reads", () => {
    // editor.getMarkdown() and editor.markdown.parse() are a MarkdownManager over the editor's extensions,
    // on marked's global instance.
    const md = `# Title\n\n<!-- live:${SECTION} -->\n\n> [!NOTE]\n> Hello @[Ada](arxtic-user:u1)\n\n\`\`\`mermaid\ngraph TD\n\`\`\`\n\n<details>\n<summary>S</summary>\n\n![x](arxtic-file:f1)\n\n</details>\n\n<!-- /live -->\n`;
    const editorManager = new MarkdownManager({ extensions: arxticExtensions({ collaboration: false }) });
    const json = markdownToDoc(md);
    expect(`${editorManager.serialize(json)}\n`).toBe(md);
    expect(stripIds(schema.nodeFromJSON(editorManager.parse(md)).toJSON())).toEqual(stripIds(json));
  });
});

afterEach(() => vi.unstubAllGlobals());
