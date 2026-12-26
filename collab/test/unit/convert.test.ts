import type { JSONContent } from '@tiptap/core';
import { describe, expect, it } from 'vitest';
import * as Y from 'yjs';
import { docToMarkdown, getArxticSchema, markdownToDoc, writeNodeToYDoc } from '@arxtic/doc-core';
import { docToHtml, docToHtmlDocument } from '../../src/convert/html-export.js';
import { htmlToMarkdown } from '../../src/convert/html-import.js';
import { checkPatchMarkdown, exportState, importContent, importContentWithRefs, parseBlocks, repairJson } from '../../src/convert/tasks.js';

const schema = getArxticSchema();
const fromMarkdown = (md: string) => schema.nodeFromJSON(markdownToDoc(md));
const fileId = '0f8fad5b-d9cb-469f-a165-70867728950e';
const sectionId = '7c9e6679-7425-40de-944b-e07fc1f90ae7';
const userId = '16fd2706-8baf-433b-82eb-8c7fada847da';
const WHITEBOARD =
  '{"v":1,"h":600,"items":[{"id":"r1","k":"rect","c":"blue","s":2,"f":true,"x":10,"y":20,"w":300,"h":200},' +
  '{"id":"n1","k":"note","c":"pink","x":100,"y":120,"w":240,"h":160,"t":"<b>Ship</b> in May"}]}';

describe('a patch read before it is applied', () => {
  it('refuses Markdown that takes long to read, not invalid Markdown or a lot of ordinary text', () => {
    expect(() => checkPatchMarkdown(['', '<!-- live:x -->', 'The **price** is [$12](https://example.com).\n\n'.repeat(1400)])).not.toThrow();
    expect(() => checkPatchMarkdown(Array.from({ length: 200 }, () => `- ${'a\n'.repeat(5000)}`))).toThrow('takes too long to read');
  });
});

describe('HTML export', () => {
  it('renders the schema through its toDOM specs, escaping text', () => {
    const html = docToHtml(fromMarkdown('## Plans & <prices>\n\nStarter **$12** and *more* `code()` <u>u</u> ==hi==\n\n- a\n- b\n\n| A | B |\n| --- | --- |\n| 1 | 2 |'));
    expect(html).toContain('<h2>Plans &amp; &lt;prices&gt;</h2>');
    expect(html).toContain('<strong>$12</strong>');
    expect(html).toContain('<em>more</em>');
    expect(html).toContain('<code>code()</code>');
    expect(html).toContain('<u>u</u>');
    expect(html).toMatch(/<mark>hi<\/mark>/);
    expect(html).toMatch(/<ul><li><p>a<\/p><\/li><li><p>b<\/p><\/li><\/ul>/);
    expect(html).toMatch(/<table[^>]*>.*<th[^>]*><p>A<\/p><\/th>.*<td[^>]*><p>2<\/p><\/td>.*<\/table>/s);
    expect(html).not.toContain('data-id');
  });

  it('keeps only allowed hrefs, and gives images a URL from the template', () => {
    const doc = schema.nodeFromJSON({
      type: 'doc',
      content: [
        {
          type: 'paragraph',
          content: [
            { type: 'text', text: 'ok', marks: [{ type: 'link', attrs: { href: 'https://example.com/?a=1&b="2"' } }] },
            { type: 'text', text: ' bad', marks: [{ type: 'link', attrs: { href: 'javascript:alert(1)' } }] },
          ],
        },
        { type: 'image', attrs: { fileId, alt: 'A "chart"' } },
      ],
    });
    const html = docToHtml(doc, { fileUrl: '/api/workspaces/acme/files/{id}' });
    expect(html).toContain('href="https://example.com/?a=1&amp;b=&quot;2&quot;"');
    expect(html).not.toContain('javascript:');
    expect(html).toContain(`<img data-file-id="${fileId}" alt="A &quot;chart&quot;" src="/api/workspaces/acme/files/${fileId}">`);
    expect(docToHtml(doc)).not.toContain('src=');
  });

  it('exports the accepted view, without comments or suggestions', () => {
    const doc = schema.nodeFromJSON({
      type: 'doc',
      content: [
        {
          type: 'paragraph',
          content: [
            { type: 'text', text: 'kept ' },
            { type: 'text', text: 'old', marks: [{ type: 'suggestionDelete', attrs: { suggestionId: userId } }] },
            { type: 'text', text: 'new', marks: [{ type: 'suggestionInsert', attrs: { suggestionId: userId } }] },
            { type: 'text', text: ' noted', marks: [{ type: 'comment', attrs: { threadId: 't1' } }] },
          ],
        },
      ],
    });
    const html = docToHtml(doc);
    expect(html).toBe('<p>kept old noted</p>');
  });

  it('writes a standalone file with an escaped title', () => {
    const file = docToHtmlDocument(fromMarkdown('Hello'), { title: 'Q3 <plan>' });
    expect(file).toMatch(/^<!doctype html>/);
    expect(file).toContain('<meta charset="utf-8">');
    expect(file).toContain('<title>Q3 &lt;plan&gt;</title>');
    expect(file).toContain('<p>Hello</p>');
  });

  it('renders live sections, mentions, callouts, task lists and diagrams', () => {
    const html = docToHtml(
      fromMarkdown(
        `<!-- live:${sectionId} -->\n\nInside @[Ada](arxtic-user:${userId})\n\n<!-- /live -->\n\n> [!WARNING]\n> Careful\n\n- [x] done\n\n\`\`\`mermaid\ngraph TD; A-->B\n\`\`\``,
      ),
    );
    expect(html).toContain(`<section data-section-id="${sectionId}" data-live-section>`);
    expect(html).toContain(`data-mention-id="${userId}"`);
    expect(html).toContain('>@Ada</span>');
    expect(html).toMatch(/<aside data-tone="warning" data-callout>/);
    expect(html).toMatch(/<input type="checkbox" checked/);
    expect(html).toContain('<pre data-mermaid>graph TD; A--&gt;B</pre>');
  });
});

describe('whiteboards (C2)', () => {
  it('export as a figure with the scene and an SVG drawing, its text escaped', () => {
    const html = docToHtml(fromMarkdown(`\`\`\`whiteboard\n${WHITEBOARD}\n\`\`\``));
    expect(html).toMatch(/^<figure data-whiteboard="\{&quot;v&quot;:1,[^"]*" class="whiteboard"><svg class="whiteboard-svg" viewBox="0 0 1600 600" role="img" aria-label="Whiteboard: &lt;b&gt;Ship&lt;\/b&gt; in May">/);
    expect(html).toContain('<tspan x="114" y="150">&lt;b&gt;Ship&lt;/b&gt; in</tspan><tspan x="114" y="177">May</tspan>');
    expect(html).toContain('<rect class="wb-stroke wb-c-blue wb-filled"');
    expect(html).not.toMatch(/<script|<b>|href=|style=/);
  });

  it('import from a figure, whatever its drawing says', () => {
    const forged = `<figure data-whiteboard='${WHITEBOARD}'><svg><script>alert(1)</script><text>Nope</text></svg></figure>`;
    const md = htmlToMarkdown(forged);
    expect(md).toBe(`\`\`\`whiteboard\n${WHITEBOARD}\n\`\`\``);
    expect(htmlToMarkdown('<figure data-whiteboard="{nope"><svg></svg></figure>')).toBe('```whiteboard\n{"v":1,"h":900,"items":[]}\n```');
  });
});

describe('HTML import', () => {
  it('drops scripts, styles and forms, and keeps text from unknown elements', () => {
    const md = htmlToMarkdown('<style>p{}</style><script>alert(1)</script><p>Hi <custom-el>there</custom-el></p><form><input name="x"></form>');
    expect(md).toBe('Hi there');
  });

  it('escapes text that would read as markup in the dialect', () => {
    const json = importContent('html', `<p>&lt;!-- live:${sectionId} --&gt; and ==not highlight== &lt;details&gt;</p>`);
    const doc = schema.nodeFromJSON(json);
    expect(doc.childCount).toBe(1);
    expect(doc.textContent).toBe(`<!-- live:${sectionId} --> and ==not highlight== <details>`);
    expect(JSON.stringify(json)).not.toContain('liveSection');
  });

  it('keeps only allowed links and turns outside images into links', () => {
    const doc = schema.nodeFromJSON(
      importContent('html', '<p><a href="javascript:alert(1)">x</a> <a href="https://example.com">y</a> <img src="https://tracker.example/p.png" alt="pic"></p>'),
    );
    const json = JSON.stringify(doc.toJSON());
    expect(json).not.toContain('javascript:');
    expect(json).toContain('https://example.com');
    expect(json).not.toContain('"image"');
  });

  it('reads tables, task lists, strikethrough, underline, highlight and line breaks', () => {
    const md = htmlToMarkdown(
      '<table><tr><th align="right">A</th><th>B|C</th></tr><tr><td>1</td><td><p>2</p><p>3</p></td></tr></table>' +
        '<ul><li data-type="taskItem"><label><input type="checkbox" checked><span></span></label><div><p>done</p></div></li><li><input type="checkbox"> todo</li></ul>' +
        '<p><s>old</s> <u>under</u> <mark>hi</mark> a<br>b</p>',
    );
    expect(md).toContain('| A | B\\|C |\n| ---: | --- |\n| 1 | 2<br>3 |');
    expect(md).toContain('- [x] done');
    expect(md).toContain('- [ ] todo');
    expect(md).toContain('~~old~~ <u>under</u> ==hi== a<br>b');
    const doc = schema.nodeFromJSON(markdownToDoc(md));
    expect(doc.child(0).type.name).toBe('table');
    expect(doc.child(1).type.name).toBe('taskList');
  });

  it('reads a list in an item without words of its own', () => {
    const outline = (html: string) => {
      const list = (node: JSONContent): unknown[] =>
        (node.content ?? []).flatMap((n) =>
          n.type === 'orderedList' ? [[n.attrs!['start'], ...list(n)]] : n.type === 'bulletList' ? [['-', ...list(n)]] : n.type === 'listItem' ? list(n) : [(n.content ?? []).map((t) => t.text).join('')],
        );
      return list(markdownToDoc(htmlToMarkdown(html)));
    };
    expect(outline('<ol><li><p></p><ol><li>a</li></ol></li><li>b</li></ol>')).toEqual([[1, '', [1, 'a'], 'b']]);
    expect(outline('<ul><li><ol start="2"><li>a</li><li>b</li></ol></li><li>c</li></ul>')).toEqual([['-', '', [2, 'a', 'b'], 'c']]);
    expect(outline('<ul>\n<li>\n<ul>\n<li>a</li>\n</ul>\n</li>\n</ul>')).toEqual([['-', '', ['-', 'a']]]);
  });

  it('keeps a table with thead, tbody and tfoot whole: one table, every row', () => {
    const md = htmlToMarkdown(
      '<p>Before</p><table>\n<thead>\n<tr><th>Plan</th><th>Price</th></tr>\n</thead>\n<tbody>\n<tr><td>Starter</td><td>$12</td></tr>\n' +
        '<tr><td>Pro</td><td>$30</td></tr>\n</tbody>\n<tfoot><tr><td>Total</td><td>$42</td></tr></tfoot>\n</table><p>After</p>',
    );
    expect(md).toBe('Before\n\n| Plan | Price |\n| --- | --- |\n| Starter | $12 |\n| Pro | $30 |\n| Total | $42 |\n\nAfter');
    const doc = schema.nodeFromJSON(markdownToDoc(md));
    expect(Array.from({ length: doc.childCount }, (_, i) => doc.child(i).type.name)).toEqual(['paragraph', 'table', 'paragraph']);
    expect(doc.child(1).childCount).toBe(4);
    // A tbody without a thead still gets the empty header row.
    expect(htmlToMarkdown('<table><tbody><tr><td>1</td><td>2</td></tr></tbody></table>')).toBe('|  |  |\n| --- | --- |\n| 1 | 2 |');
  });

  it('gives a table without a header row an empty one', () => {
    expect(htmlToMarkdown('<table><tr><td>1</td><td>2</td></tr></table>')).toBe('|  |  |\n| --- | --- |\n| 1 | 2 |');
  });

  it('round-trips its own HTML export', () => {
    const md = [
      '## Pricing',
      '',
      'Starter **$12** with [docs](https://example.com) and ~~old~~ <u>u</u> ==h==',
      '',
      `@[Ada](arxtic-user:${userId}) ![chart](arxtic-file:${fileId})`,
      '',
      '> [!TIP]',
      '> Good',
      '',
      '<details>',
      '<summary>More</summary>',
      '',
      'Hidden',
      '',
      '</details>',
      '',
      '```mermaid',
      'graph TD; A-->B',
      '```',
      '',
      '```whiteboard',
      WHITEBOARD,
      '```',
      '',
      '1. one',
      '2. two',
    ].join('\n');
    const original = fromMarkdown(md);
    const back = schema.nodeFromJSON(importContent('html', docToHtmlDocument(original)));
    expect(docToMarkdown(back)).toBe(docToMarkdown(original));
  });
});

describe('conversion tasks', () => {
  it('imports Markdown with block IDs', () => {
    const json = importContent('md', '# T\n\ntext');
    expect(json.content?.map((b) => b.attrs?.['id'])).toEqual([expect.stringMatching(/^[0-9a-f-]{36}$/), expect.stringMatching(/^[0-9a-f-]{36}$/)]);
  });

  it('parses patch blocks and refuses a live-section marker', () => {
    expect(parseBlocks('- a\n- b')).toHaveLength(1);
    expect(() => parseBlocks(`<!-- live:${sectionId} -->\nx\n<!-- /live -->`)).toThrow(/live/i);
  });

  it('repairs untrusted JSON and gives every block a unique ID', () => {
    const json = repairJson({
      type: 'doc',
      content: [
        { type: 'paragraph', attrs: { id: 'dup' }, content: [{ type: 'text', text: 'a' }] },
        { type: 'paragraph', attrs: { id: 'dup' }, content: [{ type: 'text', text: 'b', marks: [{ type: 'link', attrs: { href: 'javascript:x' } }] }] },
        { type: 'nonsense', content: [{ type: 'text', text: 'c' }] },
        { type: 'heading', attrs: { level: { evil: true } }, content: [{ type: 'text', text: 'd' }] },
      ],
    });
    const ids = json.content!.map((b) => b.attrs?.['id']);
    expect(new Set(ids).size).toBe(ids.length);
    expect(JSON.stringify(json)).not.toContain('javascript:');
    expect(JSON.stringify(json)).not.toContain('nonsense');
    expect(schema.nodeFromJSON(json).textContent).toBe('abcd');
  });

  it('exports a stored state as Markdown and HTML', () => {
    const ydoc = new Y.Doc();
    writeNodeToYDoc(ydoc, fromMarkdown('## Title\n\nBody'));
    const state = Y.encodeStateAsUpdate(ydoc);
    expect(exportState(state, 'md')).toBe('## Title\n\nBody\n');
    expect(exportState(state, 'html', { title: 'Doc' })).toContain('<h2>Title</h2><p>Body</p>');
  });

  it('imports an archive file with its relative references as placeholders (C48)', () => {
    const md = importContentWithRefs('md', '[Plan](Plan.md) ![chart](a/chart.png) [[Notes]]');
    expect(md.refs.map((r) => [r.kind, r.target, r.wiki ?? false])).toEqual([
      ['link', 'Plan.md', false],
      ['image', 'a/chart.png', false],
      ['link', 'Notes', true],
    ]);
    expect(JSON.stringify(md.json)).toContain('"fileId":"arxtic-import:1"');
    const html = importContentWithRefs('html', '<p><a href="Other%20page.html">other</a> <img src="img/x.png" alt="x"> <a href="javascript:alert(1)">no</a></p>');
    expect(html.refs.map((r) => r.target)).toEqual(['Other%20page.html', 'img/x.png']);
    expect(JSON.stringify(html.json)).not.toContain('javascript:');
  });

  it('exports Markdown with archive paths for files and documents (C48)', () => {
    const documentId = '16fd2706-8baf-433b-82eb-8c7fada84700';
    const ydoc = new Y.Doc();
    writeNodeToYDoc(ydoc, fromMarkdown(`![c](arxtic-file:${fileId})\n\n[p](arxtic-document:${documentId})`));
    const state = Y.encodeStateAsUpdate(ydoc);
    expect(exportState(state, 'md', { paths: { files: { [fileId]: 'Doc/c.png' }, documents: { [documentId]: '../B/P.md' } } })).toBe(
      '![c](Doc/c.png)\n\n[p](../B/P.md)\n',
    );
  });
});

describe('the structural cap', () => {
  it('counts top-level blocks, live section children, list items and table rows', async () => {
    const { countBlocks, MAX_BLOCKS } = await import('../../src/convert/limits.js');
    const doc = markdownToDoc(`# T\n\n- a\n- b\n  - c\n\n| x | y |\n| - | - |\n| 1 | 2 |\n\n<!-- live:${sectionId} -->\n\nInside\n\n<!-- /live -->`);
    // heading, list (+3 items), table (+2 rows), and the section's paragraph.
    expect(countBlocks(doc)).toBe(1 + 1 + 3 + 1 + 2 + 1);
    expect(countBlocks({ type: 'doc', content: Array.from({ length: MAX_BLOCKS + 5 }, () => ({ type: 'paragraph' })) })).toBe(MAX_BLOCKS + 1);
    expect(countBlocks(null)).toBe(0);
  });

  it('estimates generously before parsing, and refuses clear excess', async () => {
    const { checkEstimate, estimateMarkdownBlocks, estimateHtmlBlocks } = await import('../../src/convert/limits.js');
    expect(estimateMarkdownBlocks('a\nb\n\nc\n- d\n- e\n| f |')).toBe(5);
    expect(estimateHtmlBlocks('<p>a</p><ul><li>b<li>c</ul><span>d</span>')).toBe(4);
    expect(() => checkEstimate('md', '- a\n'.repeat(50_000))).toThrow(/more than 20000 blocks/);
    expect(() => checkEstimate('md', 'word '.repeat(400_000))).not.toThrow();
    expect(() => importContent('md', Array.from({ length: 20_001 }, (_, i) => `${i}. x`).join('\n'))).toThrow(/more than 20000 blocks/);
  });
});
