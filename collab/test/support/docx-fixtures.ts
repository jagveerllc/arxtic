// DOCX fixtures (C24), built in memory: Word packages written as raw WordprocessingML, so each one has
// exactly the feature or attack it names, and ZIPs built byte by byte, so the bombs and lies are exact. Each fixture
// says what importing it must give: 200 with checks of its own, 413 `too-large-to-convert`, or 422 `invalid-request`.
import { randomBytes } from 'node:crypto';
import { crc32, deflateRawSync } from 'node:zlib';

export interface ZipInput {
  name: string;
  data: Buffer | string;
  /** Stored instead of deflated. */
  store?: boolean;
  /** Overrides the uncompressed size the central directory declares. */
  declaredSize?: number;
  /** General-purpose flags (bit 0: encrypted). */
  flags?: number;
  /** Overrides the compression method in both headers. */
  method?: number;
  /** Writes a wrong checksum. */
  badCrc?: boolean;
}

/** A ZIP of these entries, in order, with a central directory. */
export function zip(inputs: ZipInput[], opts: { overlap?: boolean } = {}): Buffer {
  const locals: Buffer[] = [];
  const central: Buffer[] = [];
  let offset = 0;
  let previousOffset = 0;
  for (const input of inputs) {
    const data = Buffer.isBuffer(input.data) ? input.data : Buffer.from(input.data, 'utf8');
    const compressed = input.store ? data : deflateRawSync(data);
    const method = input.method ?? (input.store ? 0 : 8);
    const name = Buffer.from(input.name, 'utf8');
    const crc = (crc32(data) ^ (input.badCrc ? 0xffffffff : 0)) >>> 0;
    const size = input.declaredSize ?? data.length;
    // An overlapping entry points its directory record at the previous entry's local header.
    const localOffset = opts.overlap && locals.length > 0 ? previousOffset : offset;

    const local = Buffer.alloc(30);
    local.writeUInt32LE(0x04034b50, 0);
    local.writeUInt16LE(20, 4);
    local.writeUInt16LE((input.flags ?? 0) | 0x800, 6);
    local.writeUInt16LE(method, 8);
    local.writeUInt32LE(crc, 14);
    local.writeUInt32LE(compressed.length, 18);
    local.writeUInt32LE(size, 22);
    local.writeUInt16LE(name.length, 26);
    locals.push(local, name, compressed);

    const record = Buffer.alloc(46);
    record.writeUInt32LE(0x02014b50, 0);
    record.writeUInt16LE(20, 4);
    record.writeUInt16LE(20, 6);
    record.writeUInt16LE((input.flags ?? 0) | 0x800, 8);
    record.writeUInt16LE(method, 10);
    record.writeUInt32LE(crc, 16);
    record.writeUInt32LE(compressed.length, 20);
    record.writeUInt32LE(size, 24);
    record.writeUInt16LE(name.length, 28);
    record.writeUInt32LE(localOffset, 42);
    central.push(record, name);

    previousOffset = offset;
    offset += 30 + name.length + compressed.length;
  }
  const directory = Buffer.concat(central);
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0);
  end.writeUInt16LE(inputs.length, 8);
  end.writeUInt16LE(inputs.length, 10);
  end.writeUInt32LE(directory.length, 12);
  end.writeUInt32LE(offset, 16);
  return Buffer.concat([...locals, directory, end]);
}

// ---- WordprocessingML ----------------------------------------------------------------------------------------------

const W = 'http://schemas.openxmlformats.org/wordprocessingml/2006/main';
const R = 'http://schemas.openxmlformats.org/officeDocument/2006/relationships';
const REL = 'http://schemas.openxmlformats.org/officeDocument/2006/relationships';
const MAIN = 'application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml';

export const esc = (s: string) => s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');

export const run = (text: string, props = '') => `<w:r>${props ? `<w:rPr>${props}</w:rPr>` : ''}<w:t xml:space="preserve">${esc(text)}</w:t></w:r>`;
export const para = (content: string, props = '') => `<w:p>${props ? `<w:pPr>${props}</w:pPr>` : ''}${content}</w:p>`;
export const text = (s: string, props = '') => para(run(s), props);
const styled = (style: string, s: string) => text(s, `<w:pStyle w:val="${style}"/>`);
const listItem = (numId: number, level: number, s: string) => text(s, `<w:numPr><w:ilvl w:val="${level}"/><w:numId w:val="${numId}"/></w:numPr>`);

export const image = (rel: string, alt: string) =>
  '<w:r><w:drawing><wp:inline xmlns:wp="http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing">' +
  `<wp:extent cx="952500" cy="952500"/><wp:docPr id="1" name="Picture" descr="${esc(alt)}"/>` +
  '<a:graphic xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"><a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/picture">' +
  `<pic:pic xmlns:pic="http://schemas.openxmlformats.org/drawingml/2006/picture"><pic:blipFill><a:blip r:embed="${rel}"/></pic:blipFill></pic:pic>` +
  '</a:graphicData></a:graphic></wp:inline></w:drawing></w:r>';

interface Part {
  name: string;
  data: Buffer | string;
  contentType?: string;
  /** A relationship from the main document part. */
  rel?: { id: string; type: string; target: string; external?: boolean };
}

const STYLES =
  `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:styles xmlns:w="${W}">` +
  '<w:style w:type="paragraph" w:default="1" w:styleId="Normal"><w:name w:val="Normal"/></w:style>' +
  [1, 2, 3, 4, 5, 6].map((n) => `<w:style w:type="paragraph" w:styleId="Heading${n}"><w:name w:val="heading ${n}"/></w:style>`).join('') +
  '</w:styles>';

const NUMBERING =
  `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:numbering xmlns:w="${W}">` +
  `<w:abstractNum w:abstractNumId="0">${[0, 1, 2].map((l) => `<w:lvl w:ilvl="${l}"><w:start w:val="1"/><w:numFmt w:val="bullet"/><w:lvlText w:val="•"/></w:lvl>`).join('')}</w:abstractNum>` +
  `<w:abstractNum w:abstractNumId="1">${[0, 1, 2].map((l) => `<w:lvl w:ilvl="${l}"><w:start w:val="1"/><w:numFmt w:val="decimal"/><w:lvlText w:val="%${l + 1}."/></w:lvl>`).join('')}</w:abstractNum>` +
  '<w:num w:numId="1"><w:abstractNumId w:val="0"/></w:num><w:num w:numId="2"><w:abstractNumId w:val="1"/></w:num>' +
  '</w:numbering>';

/** The parts of a Word package whose body is `body`, with extra parts and relationships. */
export function wordParts(body: string, extra: Part[] = [], opts: { prolog?: string } = {}): ZipInput[] {
  const parts: Part[] = [
    { name: 'word/styles.xml', data: STYLES, contentType: 'application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml', rel: { id: 'rIdStyles', type: `${REL}/styles`, target: 'styles.xml' } },
    { name: 'word/numbering.xml', data: NUMBERING, contentType: 'application/vnd.openxmlformats-officedocument.wordprocessingml.numbering+xml', rel: { id: 'rIdNumbering', type: `${REL}/numbering`, target: 'numbering.xml' } },
    ...extra,
  ];
  const overrides = [`<Override PartName="/word/document.xml" ContentType="${MAIN}"/>`]
    .concat(parts.filter((p) => p.contentType).map((p) => `<Override PartName="/${p.name}" ContentType="${p.contentType}"/>`))
    .join('');
  const contentTypes =
    '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">' +
    '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/>' +
    '<Default Extension="png" ContentType="image/png"/><Default Extension="jpeg" ContentType="image/jpeg"/><Default Extension="gif" ContentType="image/gif"/>' +
    '<Default Extension="webp" ContentType="image/webp"/><Default Extension="emf" ContentType="image/x-emf"/>' +
    `${overrides}</Types>`;
  const packageRels =
    '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">' +
    `<Relationship Id="rId1" Type="${REL}/officeDocument" Target="word/document.xml"/></Relationships>`;
  const documentRels =
    '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">' +
    parts
      .filter((p) => p.rel)
      .map((p) => `<Relationship Id="${p.rel!.id}" Type="${p.rel!.type}" Target="${esc(p.rel!.target)}"${p.rel!.external ? ' TargetMode="External"' : ''}/>`)
      .join('') +
    '</Relationships>';
  const document =
    `${opts.prolog ?? '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'}<w:document xmlns:w="${W}" xmlns:r="${R}"><w:body>${body}</w:body></w:document>`;
  return [
    { name: '[Content_Types].xml', data: contentTypes },
    { name: '_rels/.rels', data: packageRels },
    { name: 'word/document.xml', data: document },
    { name: 'word/_rels/document.xml.rels', data: documentRels },
    ...parts.filter((p) => !p.name.startsWith('#')).map((p) => ({ name: p.name, data: p.data })),
  ];
}

export const docxOf = (body: string, extra: Part[] = []) => zip(wordParts(body, extra));

/** A link relationship (external target) for a hyperlink in the body. */
const linkRel = (id: string, target: string): Part => ({ name: `#${id}`, data: '', rel: { id, type: `${REL}/hyperlink`, target, external: true } });
const hyperlink = (id: string, s: string) => `<w:hyperlink r:id="${id}">${run(s)}</w:hyperlink>`;
export const imagePart = (id: string, name: string, data: Buffer): Part => ({ name: `word/media/${name}`, data, rel: { id, type: `${REL}/image`, target: `media/${name}` } });

// ---- images -------------------------------------------------------------------------------------------------------

function chunk(type: string, data: Buffer): Buffer {
  const length = Buffer.alloc(4);
  length.writeUInt32BE(data.length);
  const body = Buffer.concat([Buffer.from(type, 'latin1'), data]);
  const crc = Buffer.alloc(4);
  crc.writeUInt32BE(crc32(body));
  return Buffer.concat([length, body, crc]);
}

/** A valid RGB PNG of this size, every pixel `shade`. */
export function png(width: number, height: number, shade = 0): Buffer {
  const header = Buffer.alloc(13);
  header.writeUInt32BE(width, 0);
  header.writeUInt32BE(height, 4);
  header[8] = 8;
  header[9] = 2;
  const raw = Buffer.alloc((width * 3 + 1) * height, shade);
  for (let y = 0; y < height; y++) raw[y * (width * 3 + 1)] = 0;
  return Buffer.concat([
    Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]),
    chunk('IHDR', header),
    chunk('IDAT', deflateRawSync(raw)),
    chunk('IEND', Buffer.alloc(0)),
  ]);
}

/**
 * A PNG signature and IHDR followed by `size` bytes, random in 1 of every 32: imported by its bytes, never decoded.
 * It deflates about 30 to 1, so many megabytes of it fit in a small file without looking like a ZIP bomb.
 */
export function compressiblePng(size: number): Buffer {
  const body = Buffer.alloc(size);
  const noise = randomBytes(Math.ceil(size / 32));
  for (let i = 0; i < noise.length; i++) body[i * 32] = noise[i]!;
  return Buffer.concat([png(1, 1).subarray(0, 33), body]);
}

/** A PNG signature and IHDR followed by `size` random bytes: imported by its bytes, never decoded. Incompressible. */
export function noisyPng(size: number): Buffer {
  return Buffer.concat([png(1, 1).subarray(0, 33), randomBytes(size)]);
}

/** A JPEG's headers for a 5×3 image (JFIF, then a baseline start of frame); never decoded. */
export const JPEG = Buffer.from([
  0xff, 0xd8, 0xff, 0xe0, 0x00, 0x10, 0x4a, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00,
  0xff, 0xc0, 0x00, 0x11, 0x08, 0x00, 0x03, 0x00, 0x05, 0x03, 0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01, 0xff, 0xd9,
]);

/** A WebP header (never decoded). */
export const WEBP = Buffer.concat([Buffer.from('RIFF', 'latin1'), Buffer.from([30, 0, 0, 0]), Buffer.from('WEBPVP8 ', 'latin1'), Buffer.alloc(18)]);

/** A 2×3 GIF header (never decoded). */
export const GIF = Buffer.concat([Buffer.from('GIF89a', 'latin1'), Buffer.from([2, 0, 3, 0, 0, 0, 0]), Buffer.from(';', 'latin1')]);

/** An EMF header: Word's vector format, which isn't imported. */
export const EMF = (() => {
  const b = Buffer.alloc(108);
  b.writeUInt32LE(1, 0);
  b.writeUInt32LE(108, 4);
  b.write(' EMF', 40, 'latin1');
  return b;
})();

// ---- the fixtures ------------------------------------------------------------------------------------------------

export type Expectation = { status: 200 } | { status: 413 | 422; detail: RegExp };

export interface DocxFixture {
  name: string;
  build: () => Buffer;
  expect: Expectation;
}

const XXE_BODY = (doctype: string, entity: string) =>
  wordParts(text(`before &${entity}; after`), [], { prolog: `<?xml version="1.0" encoding="UTF-8"?>${doctype}` });

/** Every fixture, with what importing it gives. Their content checks are in the tests. */
export const DOCX_FIXTURES: DocxFixture[] = [
  {
    name: 'headings-1-6',
    build: () => docxOf([1, 2, 3, 4, 5, 6].map((n) => styled(`Heading${n}`, `Heading ${n}`)).join('') + text('Body')),
    expect: { status: 200 },
  },
  {
    name: 'nested-lists',
    build: () =>
      docxOf(
        listItem(1, 0, 'Fruit') + listItem(1, 1, 'Apple') + listItem(2, 2, 'First step') + listItem(2, 2, 'Second step') + listItem(1, 0, 'Vegetables') +
          text('Between') +
          listItem(2, 0, 'One') + listItem(2, 0, 'Two'),
      ),
    expect: { status: 200 },
  },
  {
    name: 'merged-cells',
    build: () => {
      const cell = (s: string, props = '') => `<w:tc>${props ? `<w:tcPr>${props}</w:tcPr>` : ''}${text(s)}</w:tc>`;
      const table =
        '<w:tbl><w:tblGrid><w:gridCol/><w:gridCol/><w:gridCol/></w:tblGrid>' +
        `<w:tr>${cell('A')}${cell('B')}${cell('C')}</w:tr>` +
        `<w:tr>${cell('AB wide', '<w:gridSpan w:val="2"/>')}${cell('C tall', '<w:vMerge w:val="restart"/>')}</w:tr>` +
        `<w:tr>${cell('a3')}${cell('b3')}${cell('', '<w:vMerge/>')}</w:tr>` +
        '</w:tbl>';
      return docxOf(table + text('After'));
    },
    expect: { status: 200 },
  },
  {
    name: 'image-png',
    build: () => docxOf(para(image('rIdImg', 'A red square')) + text('Caption'), [imagePart('rIdImg', 'image1.png', png(4, 4, 200))]),
    expect: { status: 200 },
  },
  {
    name: 'image-jpeg',
    build: () => docxOf(para(run('Photo: ') + image('rIdImg', 'A photo')), [imagePart('rIdImg', 'image1.jpeg', JPEG)]),
    expect: { status: 200 },
  },
  {
    name: 'image-emf',
    build: () => docxOf(para(image('rIdEmf', 'A chart')) + para(image('rIdPng', 'A PNG')), [imagePart('rIdEmf', 'image1.emf', EMF), imagePart('rIdPng', 'image2.png', png(2, 2))]),
    expect: { status: 200 },
  },
  {
    name: 'links',
    build: () =>
      docxOf(
        para(hyperlink('rIdJs', 'evil') + run(' ') + hyperlink('rIdData', 'data') + run(' ') + hyperlink('rIdMail', 'mail us') + run(' ') + hyperlink('rIdWeb', 'site')),
        [linkRel('rIdJs', 'javascript:alert(document.cookie)'), linkRel('rIdData', 'data:text/html,<script>alert(1)</script>'), linkRel('rIdMail', 'mailto:team@example.com'), linkRel('rIdWeb', 'https://example.com/page')],
      ),
    expect: { status: 200 },
  },
  {
    name: 'footnotes',
    build: () =>
      docxOf(para(run('A claim') + '<w:r><w:footnoteReference w:id="1"/></w:r>' + run('.')), [
        {
          name: 'word/footnotes.xml',
          data:
            `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:footnotes xmlns:w="${W}">` +
            '<w:footnote w:type="separator" w:id="-1"><w:p><w:r><w:separator/></w:r></w:p></w:footnote>' +
            `<w:footnote w:id="1">${text('The source of the claim.')}</w:footnote></w:footnotes>`,
          contentType: 'application/vnd.openxmlformats-officedocument.wordprocessingml.footnotes+xml',
          rel: { id: 'rIdFootnotes', type: `${REL}/footnotes`, target: 'footnotes.xml' },
        },
      ]),
    expect: { status: 200 },
  },
  {
    name: 'tracked-changes',
    build: () =>
      docxOf(
        para(
          run('Kept ') +
            '<w:ins w:id="1" w:author="Reviewer" w:date="2026-01-01T00:00:00Z">' + run('inserted ') + '</w:ins>' +
            '<w:del w:id="2" w:author="Reviewer" w:date="2026-01-01T00:00:00Z"><w:r><w:delText>removed </w:delText></w:r></w:del>' +
            run('text'),
        ),
      ),
    expect: { status: 200 },
  },
  {
    name: 'comments',
    build: () =>
      docxOf(para('<w:commentRangeStart w:id="0"/>' + run('Commented text') + '<w:commentRangeEnd w:id="0"/><w:r><w:commentReference w:id="0"/></w:r>'), [
        {
          name: 'word/comments.xml',
          data: `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:comments xmlns:w="${W}"><w:comment w:id="0" w:author="Reviewer">${text('PRIVATE REVIEW NOTE')}</w:comment></w:comments>`,
          contentType: 'application/vnd.openxmlformats-officedocument.wordprocessingml.comments+xml',
          rel: { id: 'rIdComments', type: `${REL}/comments`, target: 'comments.xml' },
        },
      ]),
    expect: { status: 200 },
  },
  {
    name: 'large-9.9mib',
    // Five incompressible images of 1.98 MiB: a file just under the API's 10 MiB cap.
    build: () =>
      zip(
        wordParts(
          [0, 1, 2, 3, 4].map((i) => para(image(`rIdImg${i}`, `Image ${i}`))).join(''),
          [0, 1, 2, 3, 4].map((i) => imagePart(`rIdImg${i}`, `image${i}.png`, noisyPng(Math.floor(1.98 * 1024 * 1024)))),
        ).map((e) => (e.name.startsWith('word/media/') ? { ...e, store: true } : e)),
      ),
    expect: { status: 200 },
  },
  {
    name: 'zip-bomb-ratio',
    build: () => docxOf(text('Small') + `<!-- ${' '.repeat(10 * 1024 * 1024)} -->`),
    expect: { status: 413, detail: /compressed more than 100 to 1/ },
  },
  {
    name: 'zip-bomb-entries',
    build: () => zip([...wordParts(text('Many parts')), ...Array.from({ length: 1000 }, (_, i) => ({ name: `customXml/item${i}.xml`, data: '<a/>' }))]),
    expect: { status: 413, detail: /more than 1000 parts/ },
  },
  {
    name: 'declared-size-lie',
    // The directory says the body is 2 KiB; it inflates to far more (a ratio the check allows).
    build: () => zip(wordParts(Array.from({ length: 2000 }, (_, i) => text(`Paragraph ${i} of the lie`)).join('')).map((e) => (e.name === 'word/document.xml' ? { ...e, declaredSize: 2048 } : e))),
    expect: { status: 413, detail: /inflates to more than its declared size/ },
  },
  {
    name: 'corrupt-zip',
    // The body's checksum is wrong, as in a file damaged in transfer.
    build: () => zip(wordParts(text('Soon damaged')).map((e) => (e.name === 'word/document.xml' ? { ...e, badCrc: true } : e))),
    expect: { status: 422, detail: /damaged: a part fails its checksum/ },
  },
  {
    name: 'truncated-zip',
    build: () => docxOf(text('Cut short')).subarray(0, 200),
    expect: { status: 422, detail: /isn't a Word document/ },
  },
  {
    name: 'not-word-zip',
    build: () =>
      zip([
        {
          name: '[Content_Types].xml',
          data: '<?xml version="1.0"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/></Types>',
        },
        { name: 'xl/workbook.xml', data: '<workbook/>' },
      ]),
    expect: { status: 422, detail: /isn't a Word document/ },
  },
  {
    name: 'xxe-external-entity',
    build: () => zip(XXE_BODY('<!DOCTYPE w:document [<!ENTITY xxe SYSTEM "file:///etc/passwd">]>', 'xxe')),
    expect: { status: 422, detail: /document type or entity declaration/ },
  },
  {
    name: 'xxe-entity-expansion',
    build: () =>
      zip(
        XXE_BODY(
          `<!DOCTYPE w:document [<!ENTITY a "aaaaaaaaaa">${Array.from({ length: 9 }, (_, i) => `<!ENTITY ${String.fromCharCode(98 + i)} "${`&${String.fromCharCode(97 + i)};`.repeat(10)}">`).join('')}]>`,
          'j',
        ),
      ),
    expect: { status: 422, detail: /document type or entity declaration/ },
  },
  {
    name: 'xxe-utf16',
    // A declaration in a UTF-16 part, where a plain byte search for "<!DOCTYPE" would find nothing.
    build: () =>
      zip(
        wordParts(text('Plain')).map((e) =>
          e.name === 'word/styles.xml'
            ? { ...e, data: Buffer.from(`\ufeff<?xml version="1.0" encoding="UTF-16"?><!DOCTYPE x SYSTEM "file:///etc/passwd"><w:styles xmlns:w="${W}"/>`, 'utf16le') }
            : e,
        ),
      ),
    expect: { status: 422, detail: /document type or entity declaration/ },
  },
  {
    name: 'images-gif-webp',
    build: () => docxOf(para(image('rIdGif', 'A GIF')) + para(image('rIdWebp', 'A WebP')), [imagePart('rIdGif', 'image1.gif', GIF), imagePart('rIdWebp', 'image2.webp', WEBP)]),
    expect: { status: 200 },
  },
  {
    name: 'too-many-images',
    build: () =>
      docxOf(
        Array.from({ length: 51 }, (_, i) => para(image(`rIdImg${i}`, `Image ${i}`))).join(''),
        Array.from({ length: 51 }, (_, i) => imagePart(`rIdImg${i}`, `image${i}.png`, png(1, 1, i))),
      ),
    expect: { status: 413, detail: /more than 50 images/ },
  },
  {
    name: 'too-many-image-bytes',
    // Eleven images of 1.9 MiB that deflate well: 20.9 MiB of images, past the 20 MiB the import takes, in a small file.
    build: () =>
      docxOf(
        Array.from({ length: 11 }, (_, i) => para(image(`rIdImg${i}`, `Image ${i}`))).join(''),
        Array.from({ length: 11 }, (_, i) => imagePart(`rIdImg${i}`, `image${i}.png`, compressiblePng(Math.floor(1.9 * 1024 * 1024)))),
      ),
    expect: { status: 413, detail: /images add up to more than 20 MiB/ },
  },
  {
    name: 'too-many-blocks',
    build: () => docxOf(Array.from({ length: 20_001 }, (_, i) => text(`Paragraph number ${i * 7919}`)).join('')),
    expect: { status: 413, detail: /more than 20000 blocks/ },
  },
];

export const fixture = (name: string): DocxFixture => {
  const f = DOCX_FIXTURES.find((x) => x.name === name);
  if (!f) throw new Error(`No DOCX fixture ${name}`);
  return f;
};
