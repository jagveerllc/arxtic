// DOCX import and export (C24): every fixture's outcome, the ZIP reader's refusals, and the export's mapping and
// round trip back through the import.
import { randomBytes } from 'node:crypto';
import { describe, expect, it } from 'vitest';
import mammoth from 'mammoth';
import { DOMParser } from '@xmldom/xmldom';
import type { JSONContent } from '@tiptap/core';
import { getArxticSchema, markdownToDoc } from '@arxtic/doc-core';
import { docToDocx, imageSize } from '../../src/convert/docx-export.js';
import { checkBlocksEarly, importDocx, MAX_WARNINGS, type MammothElement } from '../../src/convert/docx-import.js';
import { MAX_BLOCKS, TooLargeToConvertError } from '../../src/convert/limits.js';
import { hasDeclaration, MAX_ZIP_UNCOMPRESSED_BYTES, openDocx } from '../../src/convert/docx-zip.js';
import { DOCX_FIXTURES, EMF, GIF, JPEG, WEBP, docxOf, fixture, image, imagePart, para, png, text, wordParts, zip, type ZipInput } from '../support/docx-fixtures.js';

const schema = getArxticSchema();
type Node = JSONContent;

/** Every node of a document, depth first. */
function nodes(doc: Node): Node[] {
  const out: Node[] = [];
  const visit = (n: Node) => {
    out.push(n);
    n.content?.forEach(visit);
  };
  visit(doc);
  return out;
}
const textOf = (n: Node): string => (n.type === 'text' ? (n.text ?? '') : (n.content ?? []).map(textOf).join(''));
const blocks = (doc: Node) => (doc.content ?? []).map((b) => [b.type, textOf(b)]);
const marksOf = (doc: Node, s: string) => nodes(doc).find((n) => n.type === 'text' && n.text === s)?.marks?.map((m) => m.type) ?? [];
const linkOf = (doc: Node, s: string) => nodes(doc).find((n) => n.type === 'text' && n.text === s)?.marks?.find((m) => m.type === 'link')?.attrs?.['href'];

describe('DOCX fixtures', () => {
  it('has at least 15 fixtures, each with an expected outcome', () => {
    expect(DOCX_FIXTURES.length).toBeGreaterThanOrEqual(15);
    expect(new Set(DOCX_FIXTURES.map((f) => f.name)).size).toBe(DOCX_FIXTURES.length);
  });

  for (const f of DOCX_FIXTURES) {
    it(`${f.name}: ${f.expect.status === 200 ? 'imports' : `is refused (${f.expect.status})`}`, async () => {
      const result = importDocx(f.build());
      if (f.expect.status === 200) {
        const { json } = await result;
        // What comes back fits the schema.
        expect(() => schema.nodeFromJSON(json).check()).not.toThrow();
        return;
      }
      const error = await result.then(
        () => null,
        (e: Error) => e,
      );
      expect(error, 'refused').not.toBeNull();
      // The pool maps TooLargeToConvertError to 413 and anything else to 422.
      expect(error!.name === 'TooLargeToConvertError' ? 413 : 422).toBe(f.expect.status);
      expect(error!.message).toMatch(f.expect.detail);
    });
  }
});

describe('DOCX import', () => {
  it('refuses a file surely past the block cap before converting it, and never counts what may not become a block', async () => {
    const paragraph = (value: string, styleName: string | null = null): MammothElement => ({
      type: 'paragraph',
      styleName,
      children: [{ type: 'run', children: [{ type: 'text', value }] }],
    });
    const many = (n: number, make: (i: number) => MammothElement) => Array.from({ length: n }, (_, i) => make(i));
    const doc = (...children: MammothElement[]): MammothElement => ({ type: 'document', children });
    const over = MAX_BLOCKS + 1;
    expect(() => checkBlocksEarly(doc(...many(over, (i) => paragraph(`Line ${i}`))))).toThrow(TooLargeToConvertError);
    const rows = many(over - 10, () => ({ type: 'tableRow', children: [] }));
    expect(() => checkBlocksEarly(doc(...many(10, () => paragraph('x')), { type: 'table', children: rows }))).toThrow(/more than 20000 blocks/);
    // A code block's or a quote's lines become one block, empty paragraphs none, a table's cells none of their own.
    expect(() => checkBlocksEarly(doc(...many(over, () => paragraph('let x = 1;', 'Code Block'))))).not.toThrow();
    expect(() => checkBlocksEarly(doc(...many(over, () => paragraph('Said', 'Quote'))))).not.toThrow();
    expect(() => checkBlocksEarly(doc(...many(over, () => paragraph('  '))))).not.toThrow();
    const cell = { type: 'tableCell', children: many(over, () => paragraph('In a cell')) };
    expect(() => checkBlocksEarly(doc({ type: 'table', children: [{ type: 'tableRow', children: [cell] }] }))).not.toThrow();

    // The whole file stops there, long before the 10 s conversion limit.
    const started = Date.now();
    await expect(importDocx(fixture('too-many-blocks').build())).rejects.toThrow(/more than 20000 blocks/);
    expect(Date.now() - started).toBeLessThan(5000);
  });

  it('maps headings 1 to 6 to levels 1 to 3', async () => {
    const { json } = await importDocx(fixture('headings-1-6').build());
    const headings = (json.content ?? []).filter((b) => b.type === 'heading');
    expect(headings.map((h) => [h.attrs?.['level'], textOf(h)])).toEqual([
      [1, 'Heading 1'],
      [2, 'Heading 2'],
      [3, 'Heading 3'],
      [3, 'Heading 4'],
      [3, 'Heading 5'],
      [3, 'Heading 6'],
    ]);
  });

  it('keeps nested lists, bullets and numbers', async () => {
    const { json } = await importDocx(fixture('nested-lists').build());
    const [fruit, between, numbered] = json.content ?? [];
    expect(fruit?.type).toBe('bulletList');
    const apple = fruit?.content?.[0]?.content?.[1];
    expect(apple?.type).toBe('bulletList');
    const steps = apple?.content?.[0]?.content?.[1];
    expect(steps?.type).toBe('orderedList');
    expect(steps?.content?.map(textOf)).toEqual(['First step', 'Second step']);
    expect(fruit?.content?.map((i) => textOf(i.content![0]!))).toEqual(['Fruit', 'Vegetables']);
    expect(textOf(between!)).toBe('Between');
    expect(numbered?.type).toBe('orderedList');
    expect(numbered?.content?.map(textOf)).toEqual(['One', 'Two']);
  });

  it('goes on counting after a picture or a paragraph between two steps', async () => {
    const step = (list: number, level: number, s: string) => text(s, `<w:numPr><w:ilvl w:val="${level}"/><w:numId w:val="${list}"/></w:numPr>`);
    const styled = (s: string) => text(s, '<w:pStyle w:val="Steps"/>');
    const num = (id: number, override = '') => `<w:num w:numId="${id}"><w:abstractNumId w:val="1"/>${override}</w:num>`;
    const level = (n: number, start: number, style = '') => `<w:lvl w:ilvl="${n}"><w:start w:val="${start}"/><w:numFmt w:val="decimal"/>${style}</w:lvl>`;
    const wordXml = (name: string, inner: string) => `<?xml version="1.0"?><w:${name} xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">${inner}</w:${name}>`;
    const body = [
      step(1, 0, 'Open'),
      text('A picture'),
      step(1, 0, 'Click'),
      step(1, 1, 'Left'),
      text('Another picture'),
      step(1, 1, 'Right'),
      // Its formatting changed with Track changes on: the properties before are in the paragraph too.
      text('Close', '<w:numPr><w:ilvl w:val="0"/><w:numId w:val="1"/></w:numPr><w:pPrChange w:id="1" w:author="A"><w:pPr><w:jc w:val="left"/></w:pPr></w:pPrChange>'),
      text('A new list'),
      step(2, 0, 'Seven'),
      text('Steps by their style'),
      styled('One'),
      text('Between'),
      styled('Two'),
    ].join('');
    const parts = wordParts(body).map((part) => {
      if (part.name === 'word/numbering.xml')
        return {
          ...part,
          data: wordXml(
            'numbering',
            `<w:abstractNum w:abstractNumId="1">${level(0, 1)}${level(1, 1)}</w:abstractNum><w:abstractNum w:abstractNumId="2">${level(0, 1, '<w:pStyle w:val="Steps"/>')}</w:abstractNum>` +
              `${num(1)}${num(2, '<w:lvlOverride w:ilvl="0"><w:startOverride w:val="7"/></w:lvlOverride>')}<w:num w:numId="3"><w:abstractNumId w:val="2"/></w:num>`,
          ),
        };
      if (part.name === 'word/styles.xml')
        return { ...part, data: wordXml('styles', '<w:style w:type="paragraph" w:styleId="Steps"><w:name w:val="Steps"/><w:pPr><w:numPr><w:numId w:val="3"/></w:numPr></w:pPr></w:style>') };
      return part;
    });

    const { json } = await importDocx(zip(parts));

    const lists = nodes(json).filter((n) => n.type === 'orderedList');
    expect(lists.map((l) => [l.attrs!['start'], ...l.content!.map((i) => textOf(i.content![0]!))])).toEqual([
      [1, 'Open'],
      [2, 'Click'],
      [1, 'Left'],
      // The step it belongs to is in the list above: here it has no words.
      [2, '', 'Close'],
      [2, 'Right'],
      [7, 'Seven'],
      [1, 'One'],
      [2, 'Two'],
    ]);
  });

  it('reads the numbers of an exported guide back, pictures between its steps and lists in its bullets included', async () => {
    const guide = '1. Open\n   ![Page](arxtic-file:' + PNG_ID + ')\n2. Click\n\nText\n\n5. five\n\n- a\n  1. x\n- b\n  1. y';
    const file = await docToDocx(schema.nodeFromJSON(markdownToDoc(guide)), { title: 'Guide', images });
    const { json } = await importDocx(file);
    const lists = nodes(json).filter((n) => n.type === 'orderedList');
    expect(lists.map((l) => [l.attrs!['start'], ...l.content!.map(textOf)])).toEqual([[1, 'Open'], [2, 'Click'], [5, 'five'], [1, 'x'], [1, 'y']]);
  });

  it('flattens merged cells into a rectangular table', async () => {
    const { json } = await importDocx(fixture('merged-cells').build());
    const table = json.content?.find((b) => b.type === 'table');
    expect(table?.content?.map((row) => row.content?.map(textOf))).toEqual([
      ['A', 'B', 'C'],
      ['AB wide', '', 'C tall'],
      ['a3', 'b3', ''],
    ]);
    for (const cell of nodes(table!).filter((n) => n.type === 'tableCell' || n.type === 'tableHeader')) {
      expect([cell.attrs?.['colspan'] ?? 1, cell.attrs?.['rowspan'] ?? 1]).toEqual([1, 1]);
    }
  });

  it('takes PNG and JPEG images out as references, checked by their bytes', async () => {
    const pngImport = await importDocx(fixture('image-png').build());
    expect(pngImport.images).toEqual([{ ref: 'arxtic-import:0', contentType: 'image/png', data: png(4, 4, 200).toString('base64') }]);
    expect(pngImport.json.content?.[0]).toMatchObject({ type: 'image', attrs: { fileId: 'arxtic-import:0', alt: 'A red square' } });

    const jpegImport = await importDocx(fixture('image-jpeg').build());
    expect(jpegImport.images.map((i) => i.contentType)).toEqual(['image/jpeg']);
    expect(blocks(jpegImport.json)).toEqual([
      ['paragraph', 'Photo:'],
      ['image', ''],
    ]);

    const both = await importDocx(fixture('images-gif-webp').build());
    expect(both.images.map((i) => [i.ref, i.contentType])).toEqual([
      ['arxtic-import:0', 'image/gif'],
      ['arxtic-import:1', 'image/webp'],
    ]);
  });

  it('leaves out EMF images with a warning, and keeps the others', async () => {
    const { json, images, warnings } = await importDocx(fixture('image-emf').build());
    expect(images.map((i) => i.contentType)).toEqual(['image/png']);
    expect(nodes(json).filter((n) => n.type === 'image').map((n) => n.attrs?.['fileId'])).toEqual(['arxtic-import:0']);
    expect(warnings).toContain('An image in EMF was left out: only PNG, JPEG, GIF and WebP images are imported.');
  });

  it('stores an image used twice, or in two parts with the same bytes, once', async () => {
    const file = docxOf(para(image('rIdA', 'One')) + para(image('rIdB', 'Two')) + para(image('rIdA', 'Again')), [
      imagePart('rIdA', 'a.png', png(3, 3)),
      imagePart('rIdB', 'b.png', png(3, 3)),
    ]);
    const { json, images } = await importDocx(file);
    expect(images).toHaveLength(1);
    expect(nodes(json).filter((n) => n.type === 'image').map((n) => [n.attrs?.['fileId'], n.attrs?.['alt']])).toEqual([
      ['arxtic-import:0', 'One'],
      ['arxtic-import:0', 'Two'],
      ['arxtic-import:0', 'Again'],
    ]);
  });

  it('drops javascript: and data: links, keeping their text, and keeps mailto: and https:', async () => {
    const { json } = await importDocx(fixture('links').build());
    expect(textOf(json)).toBe('evil data mail us site');
    expect(linkOf(json, 'evil')).toBeUndefined();
    expect(linkOf(json, 'data')).toBeUndefined();
    expect(linkOf(json, 'mail us')).toBe('mailto:team@example.com');
    expect(linkOf(json, 'site')).toBe('https://example.com/page');
    expect(JSON.stringify(json)).not.toMatch(/javascript:|data:text/);
  });

  it('appends footnotes as a list, with their numbers and without back links', async () => {
    const { json } = await importDocx(fixture('footnotes').build());
    expect(blocks(json)).toEqual([
      ['paragraph', 'A claim[1].'],
      ['orderedList', 'The source of the claim.'],
    ]);
    expect(JSON.stringify(json)).not.toMatch(/↑|#footnote/);
  });

  it('reads tracked changes as their current text, and leaves comments out', async () => {
    expect(blocks((await importDocx(fixture('tracked-changes').build())).json)).toEqual([['paragraph', 'Kept inserted text']]);
    const { json } = await importDocx(fixture('comments').build());
    expect(blocks(json)).toEqual([['paragraph', 'Commented text']]);
    expect(JSON.stringify(json)).not.toContain('PRIVATE REVIEW NOTE');
  });

  it('imports a 9.9 MiB file', async () => {
    const file = fixture('large-9.9mib').build();
    expect(file.length).toBeGreaterThan(9.8 * 1024 * 1024);
    expect(file.length).toBeLessThan(10 * 1024 * 1024);
    const { images } = await importDocx(file);
    expect(images).toHaveLength(5);
  });

  it('keeps at most 20 warnings of at most 200 characters', async () => {
    const body = Array.from({ length: 30 }, (_, i) => text(`p${i}`, `<w:pStyle w:val="Unknown${i}${'x'.repeat(300)}"/>`)).join('');
    const { warnings } = await importDocx(zip(wordParts(body)));
    expect(warnings).toHaveLength(MAX_WARNINGS);
    for (const w of warnings) expect(w.length).toBeLessThanOrEqual(200);
  });

  it("never lets mammoth's own XML parser resolve an entity (defence in depth)", async () => {
    // Even without the declaration check, mammoth's parser (xmldom) neither reads the file nor expands the entity.
    const outcome = await mammoth.convertToHtml({ buffer: fixture('xxe-external-entity').build() }).then(
      (r) => r.value,
      (e: Error) => e.message,
    );
    expect(outcome).not.toMatch(/root:|daemon:/);
    const laughs = await mammoth.convertToHtml({ buffer: fixture('xxe-entity-expansion').build() }).then(
      (r) => r.value,
      (e: Error) => e.message,
    );
    expect(laughs).not.toContain('aaaaaaaaaaaaaaaaaaaa');
  });
});

describe('DOCX ZIP reader', () => {
  const plain = () => wordParts(text('Hello'));
  const refused = (inputs: ZipInput[], opts?: { overlap?: boolean }) => {
    try {
      openDocx(zip(inputs, opts)).text('word/document.xml');
      return null;
    } catch (e) {
      return (e as Error).message;
    }
  };

  it('opens a plain package and reads its parts', () => {
    const pkg = openDocx(zip(plain()));
    expect(pkg.names).toContain('word/document.xml');
    expect(pkg.text('word/document.xml')).toContain('Hello');
  });

  it('refuses encryption, other compression methods, duplicate names and overlapping entries', () => {
    expect(refused(plain().map((e) => (e.name === 'word/document.xml' ? { ...e, flags: 1 } : e)))).toMatch(/encrypted/);
    expect(refused(plain().map((e) => (e.name === 'word/document.xml' ? { ...e, method: 12 } : e)))).toMatch(/compression method 12/);
    expect(refused([...plain(), { name: 'word/document.xml', data: 'again' }])).toMatch(/same name/);
    expect(refused(plain(), { overlap: true })).toMatch(/overlap/);
  });

  it('refuses a file that goes on after its end record, but not a comment there', () => {
    const file = zip(plain());
    const tail = Buffer.from('abc');
    expect(() => openDocx(Buffer.concat([file, tail]))).toThrow(/its end is out of place/);
    file.writeUInt16LE(3, file.length - 2);
    expect(() => openDocx(file)).toThrow(/its end is out of place/);
    expect(openDocx(Buffer.concat([file, tail])).names).toContain('word/document.xml');
  });

  it('refuses parts that add up to more than 64 MiB before inflating any', () => {
    // 65 parts that each claim 1 MiB from 11 KiB of incompressible data: within the ratio, past the total.
    const claims = Array.from({ length: 65 }, (_, i) => ({ name: `customXml/item${i}.bin`, data: randomBytes(11 * 1024), declaredSize: 1024 * 1024 }));
    expect(refused([...plain(), ...claims])).toMatch(new RegExp(`more than ${MAX_ZIP_UNCOMPRESSED_BYTES / (1024 * 1024)} MiB uncompressed`));
  });

  it('skips the ratio check for small parts', () => {
    const pkg = openDocx(zip([...plain(), { name: 'customXml/item1.xml', data: `<a>${' '.repeat(60 * 1024)}</a>` }]));
    expect(pkg.bytes('customXml/item1.xml').length).toBe(60 * 1024 + 7);
  });

  it('finds document type and entity declarations in any case and in UTF-16', () => {
    expect(hasDeclaration(Buffer.from('<?xml?><!DOCTYPE x><x/>'))).toBe(true);
    expect(hasDeclaration(Buffer.from('<!doctype x>'))).toBe(true);
    expect(hasDeclaration(Buffer.from('<x><!ENTITY a "b"></x>'))).toBe(true);
    expect(hasDeclaration(Buffer.from('\ufeff<!DOCTYPE x>', 'utf16le'))).toBe(true);
    expect(hasDeclaration(Buffer.from('<!DOC', 'utf16le'))).toBe(false);
    expect(hasDeclaration(Buffer.from('<!-- a comment --><![CDATA[<x>]]><w:t>&lt;!DOCTYPE</w:t>'))).toBe(false);
  });
});

// ---- export ----------------------------------------------------------------------------------------------------

const PNG_ID = '0f8fad5b-d9cb-469f-a165-70867728950e';
const JPEG_ID = '1f8fad5b-d9cb-469f-a165-70867728950e';
const GIF_ID = '2f8fad5b-d9cb-469f-a165-70867728950e';
const WEBP_ID = '3f8fad5b-d9cb-469f-a165-70867728950e';
const MISSING_ID = '4f8fad5b-d9cb-469f-a165-70867728950e';
const images = {
  [PNG_ID]: { contentType: 'image/png', data: png(1300, 650).toString('base64') },
  [JPEG_ID]: { contentType: 'image/jpeg', data: JPEG.toString('base64') },
  [GIF_ID]: { contentType: 'image/gif', data: GIF.toString('base64') },
  [WEBP_ID]: { contentType: 'image/webp', data: WEBP.toString('base64') },
};

const RICH = `# Report

## Section

Some **bold**, *italic*, <u>underlined</u>, ~~struck~~, \`code\`, ==marked== and a [link](https://example.com/a?b=1) and [mail](mailto:team@example.com), [a fragment](#section) and [a document](arxtic-document:${PNG_ID}).

- one
  - nested
    1. deep
- two

3. three
4. four

- [ ] open task
- [x] done task

> A quote
> with two lines

\`\`\`ts
const a = 1;

  indented();
\`\`\`

\`\`\`mermaid
graph TD; A-->B
\`\`\`

\`\`\`whiteboard
{"v":1,"h":600,"items":[{"id":"n1","k":"note","c":"pink","x":100,"y":120,"w":240,"h":160,"t":"Ship in May"}]}
\`\`\`

> [!WARNING]
> Careful now.

<details>
<summary>More</summary>

Hidden text

</details>

| Name | Value |
| --- | --- |
| a | 1 |
| b | 2 |

![A wide chart](arxtic-file:${PNG_ID})

![A photo](arxtic-file:${JPEG_ID})

![An animation](arxtic-file:${GIF_ID})

![A modern format](arxtic-file:${WEBP_ID})

![Gone](arxtic-file:${MISSING_ID})

---

Line one<br>line two and @[Ada Lovelace](arxtic-user:${PNG_ID})
`;

/** Every XML part of a DOCX, parsed strictly. */
function xmlParts(file: Uint8Array): Record<string, string> {
  const pkg = openDocx(file);
  const out: Record<string, string> = {};
  for (const name of pkg.names.filter((n) => /\.(xml|rels)$/.test(n))) {
    const xml = pkg.text(name);
    const errors: string[] = [];
    new DOMParser({ errorHandler: (level: string, msg: string) => errors.push(`${level}: ${msg}`) }).parseFromString(xml, 'text/xml');
    expect(errors, name).toEqual([]);
    out[name] = xml;
  }
  return out;
}

describe('DOCX export', () => {
  it('writes a well-formed file that the import reads back: headings, lists, tables, marks, links and images', async () => {
    const file = await docToDocx(schema.nodeFromJSON(markdownToDoc(RICH)), { title: 'Quarterly report', images });
    const parts = xmlParts(file);
    expect(Object.keys(parts)).toEqual(expect.arrayContaining(['word/document.xml', 'docProps/core.xml', 'word/numbering.xml']));

    const { json, images: back } = await importDocx(file);
    const content = json.content ?? [];
    expect(content.slice(0, 2).map((b) => [b.type, b.attrs?.['level'], textOf(b)])).toEqual([
      ['heading', 1, 'Report'],
      ['heading', 2, 'Section'],
    ]);
    for (const [s, mark] of [
      ['bold', 'bold'],
      ['italic', 'italic'],
      ['underlined', 'underline'],
      ['struck', 'strike'],
      ['code', 'code'],
      ['marked', 'highlight'],
    ] as const) {
      expect(marksOf(json, s), s).toEqual([mark]);
    }
    expect(linkOf(json, 'link')).toBe('https://example.com/a?b=1');
    expect(linkOf(json, 'mail')).toBe('mailto:team@example.com');
    // Links that mean nothing outside Arxtic are text.
    expect(linkOf(json, 'a fragment')).toBeUndefined();
    expect(linkOf(json, 'a document')).toBeUndefined();

    const lists = content.filter((b) => b.type === 'bulletList' || b.type === 'orderedList');
    expect(lists[0]?.type).toBe('bulletList');
    expect(lists[0]?.content?.[0]?.content?.[1]?.type).toBe('bulletList');
    expect(lists[0]?.content?.[0]?.content?.[1]?.content?.[0]?.content?.[1]?.type).toBe('orderedList');
    expect(lists[1]?.content?.map(textOf)).toEqual(['three', 'four']);
    expect(content.filter((b) => b.type === 'paragraph').map(textOf)).toEqual(expect.arrayContaining(['☐ open task', '☑ done task']));

    expect(content.find((b) => b.type === 'blockquote')).toBeDefined();
    const code = content.filter((b) => b.type === 'codeBlock').map(textOf);
    expect(code).toEqual(['const a = 1;\n\n  indented();', 'graph TD; A-->B']);
    expect(content.map(textOf)).toEqual(expect.arrayContaining(['Mermaid diagram', 'Whiteboard: Ship in May', 'Warning', 'Careful now.', 'More', 'Hidden text']));

    const table = content.find((b) => b.type === 'table');
    expect(table?.content?.map((r) => r.content?.map((c) => [c.type, textOf(c)]))).toEqual([
      [['tableHeader', 'Name'], ['tableHeader', 'Value']],
      [['tableCell', 'a'], ['tableCell', '1']],
      [['tableCell', 'b'], ['tableCell', '2']],
    ]);

    // PNG, JPEG and GIF are embedded and come back; WebP and a missing image are placeholders.
    expect(back.map((i) => i.contentType)).toEqual(['image/png', 'image/jpeg', 'image/gif']);
    expect(Buffer.from(back[0]!.data, 'base64').equals(png(1300, 650))).toBe(true);
    expect(nodes(json).filter((n) => n.type === 'image').map((n) => n.attrs?.['alt'])).toEqual(['A wide chart', 'A photo', 'An animation']);
    expect(content.map(textOf)).toEqual(expect.arrayContaining(['[Image not included: A modern format]', '[Image not included: Gone]']));
    expect(textOf(json)).toContain('@Ada Lovelace');
  });

  it('scales images to fit 6.5 in, keeping their shape', async () => {
    const file = await docToDocx(schema.nodeFromJSON(markdownToDoc(`![](arxtic-file:${PNG_ID})`)), { images });
    const document = xmlParts(file)['word/document.xml']!;
    // 624 by 312 pixels at 9525 EMU each.
    expect(document).toContain(`cx="${624 * 9525}" cy="${312 * 9525}"`);
    expect(imageSize(png(1300, 650))).toEqual({ width: 1300, height: 650 });
    expect(imageSize(JPEG)).toEqual({ width: 5, height: 3 });
    expect(imageSize(GIF)).toEqual({ width: 2, height: 3 });
    expect(imageSize(WEBP)).toBeNull();
    expect(imageSize(EMF)).toBeNull();
  });

  it('flattens nothing on export: merged cells are spans in Word', async () => {
    const doc = schema.nodeFromJSON({
      type: 'doc',
      content: [
        {
          type: 'table',
          content: [
            { type: 'tableRow', content: ['A', 'B', 'C'].map((t) => ({ type: 'tableHeader', content: [{ type: 'paragraph', content: [{ type: 'text', text: t }] }] })) },
            {
              type: 'tableRow',
              content: [
                { type: 'tableCell', attrs: { colspan: 2 }, content: [{ type: 'paragraph', content: [{ type: 'text', text: 'wide' }] }] },
                { type: 'tableCell', attrs: { rowspan: 2 }, content: [{ type: 'paragraph', content: [{ type: 'text', text: 'tall' }] }] },
              ],
            },
            { type: 'tableRow', content: ['x', 'y'].map((t) => ({ type: 'tableCell', content: [{ type: 'paragraph', content: [{ type: 'text', text: t }] }] })) },
          ],
        },
      ],
    });
    const file = await docToDocx(doc);
    const document = xmlParts(file)['word/document.xml']!;
    expect(document).toContain('<w:gridSpan w:val="2"/>');
    expect(document).toMatch(/<w:vMerge w:val="restart"\/>/);
    expect(document).toMatch(/<w:vMerge w:val="continue"\/>|<w:vMerge\/>/);
    const { json } = await importDocx(file);
    expect(json.content?.[0]?.content?.map((r) => r.content?.map(textOf))).toEqual([
      ['A', 'B', 'C'],
      ['wide', '', 'tall'],
      ['x', 'y', ''],
    ]);
  });

  it('exports the accepted view: no pending insertions, no comments; live sections keep their content', async () => {
    const sid = '7c9e6679-7425-40de-944b-e07fc1f90ae7';
    const doc = schema.nodeFromJSON({
      type: 'doc',
      content: [
        {
          type: 'paragraph',
          content: [
            { type: 'text', text: 'Kept ' },
            { type: 'text', text: 'PENDING INSERT ', marks: [{ type: 'suggestionInsert', attrs: { suggestionId: sid } }] },
            { type: 'text', text: 'pending delete ', marks: [{ type: 'suggestionDelete', attrs: { suggestionId: sid } }] },
            { type: 'text', text: 'commented', marks: [{ type: 'comment', attrs: { threadId: sid } }] },
          ],
        },
        { type: 'liveSection', attrs: { sectionId: sid }, content: [{ type: 'paragraph', content: [{ type: 'text', text: 'Live content' }] }] },
      ],
    });
    const file = await docToDocx(doc);
    const document = xmlParts(file)['word/document.xml']!;
    expect(document).not.toContain('PENDING INSERT');
    expect(document).not.toContain(sid);
    expect(blocks((await importDocx(file)).json)).toEqual([
      ['paragraph', 'Kept pending delete commented'],
      ['paragraph', 'Live content'],
    ]);
  });

  it('names the title and Arxtic as creator, and nothing else about people', async () => {
    const file = await docToDocx(schema.nodeFromJSON(markdownToDoc('Hi @[Ada](arxtic-user:' + PNG_ID + ')')), { title: 'Plans & "ideas" <2026>' });
    const core = xmlParts(file)['docProps/core.xml']!;
    expect(core).toContain('<dc:title>Plans &amp; &quot;ideas&quot; &lt;2026&gt;</dc:title>');
    expect(core).toContain('<dc:creator>Arxtic</dc:creator>');
    expect(core).toContain('<cp:lastModifiedBy>Arxtic</cp:lastModifiedBy>');
    expect(core).not.toMatch(/@|Un-named/);
  });

  it("removes characters XML can't hold, so Word still opens the file", async () => {
    const doc = schema.nodeFromJSON({ type: 'doc', content: [{ type: 'paragraph', content: [{ type: 'text', text: 'a\u0001b\u000bc\ud800d' }] }] });
    const file = await docToDocx(doc, { title: 'x\u0000y' });
    xmlParts(file);
    expect(textOf((await importDocx(file)).json)).toBe('abcd');
  });

  it('refuses a file over the size cap', async () => {
    const doc = schema.nodeFromJSON(markdownToDoc('Hello'));
    await expect(docToDocx(doc, { maxBytes: 1000 })).rejects.toMatchObject({ name: 'TooLargeToConvertError', message: /larger than/ });
  });
});
