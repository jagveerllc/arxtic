import { getArxticSchema, markdownToDoc } from '@arxtic/doc-core';
import {
  countWords,
  exportMarkdown,
  fileName,
  importMarkdown,
  importTooLarge,
  outlineOf,
} from './document-io';
import { normalizeHref } from './menus/link-editor';
import { initials } from './presence';

const SECTION = '7d1c0a52-5b0e-4a51-9a39-0c6f7c0f2a11';
const node = (markdown: string) => getArxticSchema().nodeFromJSON(markdownToDoc(markdown));

describe('importMarkdown', () => {
  it("reads the Arxtic dialect with doc-core, and unwraps live sections (their IDs aren't this document's)", () => {
    const blocks = importMarkdown(
      `# Plan\n\n<!-- live:${SECTION} -->\n\nKept text.\n\n<!-- /live -->\n\n> [!WARNING]\n> Careful\n\n\`\`\`mermaid\nflowchart LR\n  A --> B\n\`\`\``
    );
    expect(blocks.map((b) => b.type)).toEqual(['heading', 'paragraph', 'callout', 'mermaid']);
    expect(JSON.stringify(blocks)).not.toContain(SECTION);
  });

  it('keeps raw HTML as text and drops unsafe links', () => {
    const blocks = importMarkdown('<img src=x onerror=alert(1)> and [x](javascript:alert(1))');
    const json = JSON.stringify(blocks);
    expect(json).toContain('onerror');
    expect(json).not.toContain('"href":"javascript');
    expect(blocks[0]!.type).toBe('paragraph');
  });
});

describe('importTooLarge', () => {
  it('lets a 1 MiB file of prose through, and stops one of many short blocks that would pass the 2 MiB change limit', () => {
    const prose = (
      'Lorem ipsum dolor sit amet, consectetur adipiscing elit, sed do eiusmod tempor. '.repeat(
        10
      ) + '\n\n'
    ).repeat(1300);
    expect(importTooLarge(prose.length, importMarkdown(prose))).toBe(false);
    const short = 'A short line of text.\n\n'.repeat(40_000);
    expect(importTooLarge(short.length, importMarkdown(short))).toBe(true);
    // Parsing two megabytes of Markdown takes seconds on a busy machine: more than the default 5 s.
  }, 30_000);
});

describe('exportMarkdown', () => {
  it('writes the accepted view in the C2 dialect', () => {
    const markdown = exportMarkdown(
      node(`# Title\n\n<!-- live:${SECTION} -->\n\nLive text\n\n<!-- /live -->`)
    );
    expect(markdown).toContain('# Title');
    expect(markdown).toContain(`<!-- live:${SECTION} -->`);
  });
});

describe('fileName', () => {
  it('turns a title into a safe file name', () => {
    expect(fileName('Q3 plan: pricing/packaging?', 'md')).toBe('Q3 plan pricing packaging.md');
    expect(fileName('  ..hidden', 'md')).toBe('hidden.md');
    expect(fileName('', 'html')).toBe('Untitled.html');
    expect(fileName('a\u0000b', 'md')).toBe('a b.md');
    expect(fileName('x'.repeat(300), 'md')).toHaveLength(103);
  });
});

describe('outlineOf and countWords', () => {
  it("lists the document's headings by level, inside sections too", () => {
    const doc = node(
      `# One\n\nText\n\n## Two\n\n<!-- live:${SECTION} -->\n\n### Three\n\n<!-- /live -->\n\n## \n\nEnd`
    );
    expect(outlineOf(doc).map((e) => [e.level, e.text])).toEqual([
      [1, 'One'],
      [2, 'Two'],
      [3, 'Three'],
    ]);
    expect(outlineOf(doc).every((e) => typeof e.id === 'string')).toBe(true);
  });

  it('leaves out what pending suggestions insert, in the accepted view', () => {
    const insert = [{ type: 'suggestionInsert', attrs: { suggestionId: SECTION } }];
    const doc = getArxticSchema().nodeFromJSON({
      type: 'doc',
      content: [
        {
          type: 'heading',
          attrs: { level: 2 },
          content: [
            { type: 'text', text: 'Visible' },
            { type: 'text', text: ' PENDING words', marks: insert },
          ],
        },
        {
          type: 'heading',
          attrs: { level: 2, suggestion: { id: SECTION, op: 'insert' } },
          content: [{ type: 'text', text: 'PENDING heading' }],
        },
        {
          type: 'heading',
          attrs: { level: 3 },
          content: [{ type: 'text', text: 'PENDING only', marks: insert }],
        },
        { type: 'heading', attrs: { level: 3 }, content: [{ type: 'text', text: 'Last' }] },
      ],
    });
    expect(outlineOf(doc, true).map((e) => e.text)).toEqual(['Visible', 'Last']);
    expect(outlineOf(doc).map((e) => e.text)).toEqual([
      'Visible PENDING words',
      'PENDING heading',
      'PENDING only',
      'Last',
    ]);
    // Positions stay those of the document the editor holds.
    expect(outlineOf(doc, true)[1]!.pos).toBe(outlineOf(doc)[3]!.pos);
  });

  it('counts the words of the accepted view', () => {
    expect(countWords(node('Hello, world — this is *five* words? No: seven.'))).toBe(8);
    expect(countWords(node(''))).toBe(0);
    const suggested = getArxticSchema().nodeFromJSON({
      type: 'doc',
      content: [
        {
          type: 'paragraph',
          content: [
            { type: 'text', text: 'one two ' },
            {
              type: 'text',
              text: 'three four',
              marks: [{ type: 'suggestionInsert', attrs: { suggestionId: SECTION } }],
            },
          ],
        },
      ],
    });
    expect(countWords(suggested)).toBe(2);
  });
});

describe('normalizeHref', () => {
  it('accepts the schemes the schema keeps, and completes bare domains and addresses', () => {
    expect(normalizeHref('https://example.com/a')).toBe('https://example.com/a');
    expect(normalizeHref('example.com/pricing')).toBe('https://example.com/pricing');
    expect(normalizeHref('ada@example.com')).toBe('mailto:ada@example.com');
    expect(normalizeHref('#pricing')).toBe('#pricing');
    expect(normalizeHref('  ')).toBeNull();
  });

  it('refuses anything else', () => {
    expect(normalizeHref('javascript:alert(1)')).toBeNull();
    expect(normalizeHref('data:text/html,x')).toBeNull();
    expect(normalizeHref('ftp://example.com')).toBeNull();
  });
});

describe('initials', () => {
  it('uses the first and last word', () => {
    expect(initials('Ada Lovelace')).toBe('AL');
    expect(initials('grace')).toBe('G');
    expect(initials('Jean Baptiste de Lamarck')).toBe('JL');
    expect(initials('  ')).toBe('?');
    expect(initials('李 小龍')).toBe('李小');
  });
});
