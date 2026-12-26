// A DOCX is a ZIP of XML parts, so it is opened here, never by a general ZIP library (C24.1). Before anything is
// inflated, the central directory is checked: at most MAX_ZIP_ENTRIES entries, at most MAX_ZIP_UNCOMPRESSED_BYTES
// declared uncompressed, and at most MAX_ZIP_RATIO uncompressed bytes per compressed byte in any one entry. A part is
// then inflated only when the converter reads it, with zlib's output capped at its declared size, so a size that lies
// can't inflate past what was checked. Encrypted entries, ZIP64, split archives, overlapping entries and methods other
// than stored and deflate are refused. Any part read as text is refused if it holds a document type or entity
// declaration: Word files never have one (OOXML forbids DTDs), and the XML parser then never sees one.
import { crc32, inflateRawSync } from 'node:zlib';
import { TooLargeToConvertError } from './limits.js';

export const MAX_ZIP_ENTRIES = 1000;
export const MAX_ZIP_UNCOMPRESSED_BYTES = 64 * 1024 * 1024;
export const MAX_ZIP_RATIO = 100;
/**
 * Entries up to this size skip the ratio check: a few kilobytes of repeated markup compress far better than 100 to 1,
 * and MAX_ZIP_ENTRIES of them stay within the uncompressed cap anyway.
 */
export const RATIO_EXEMPT_BYTES = 64 * 1024;

/** The main part's content type in `[Content_Types].xml` (a `.docx`; not a macro-enabled file or a template). */
export const WORD_MAIN_CONTENT_TYPE = 'application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml';

/** A file that isn't a Word document, or is damaged: 422 (the API's `invalid-content`). */
export class InvalidDocxError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'InvalidDocxError';
  }
}

const LOCAL_HEADER = 0x04034b50;
const CENTRAL_HEADER = 0x02014b50;
const END_OF_DIRECTORY = 0x06054b50;
const EOCD_SIZE = 22;
const MAX_COMMENT = 0xffff;

interface Entry {
  name: string;
  method: number;
  crc: number;
  compressedSize: number;
  size: number;
  localOffset: number;
  dataStart: number;
}

/** A checked DOCX: its parts by name, each inflated and verified on first read. */
export interface DocxPackage {
  readonly names: readonly string[];
  exists(name: string): boolean;
  /** The part's bytes; throws InvalidDocxError or TooLargeToConvertError. */
  bytes(name: string): Uint8Array;
  /** The part as text; also refuses a document type or entity declaration in it. */
  text(name: string, encoding?: string): string;
}

const notWord = () => new InvalidDocxError("The file isn't a Word document (.docx).");
const damaged = (why: string) => new InvalidDocxError(`The Word document is damaged: ${why}.`);

/**
 * Checks a DOCX's ZIP structure and caps (TooLargeToConvertError past them; InvalidDocxError for anything that isn't a
 * plain, unencrypted ZIP), and that `[Content_Types].xml` declares a Word document's main part.
 */
export function openDocx(input: Uint8Array): DocxPackage {
  const buf = Buffer.from(input.buffer, input.byteOffset, input.byteLength);
  if (buf.length < EOCD_SIZE || buf.readUInt32LE(0) !== LOCAL_HEADER) throw notWord();

  const eocd = findEndOfDirectory(buf);
  const disk = buf.readUInt16LE(eocd + 4);
  const directoryDisk = buf.readUInt16LE(eocd + 6);
  const entriesHere = buf.readUInt16LE(eocd + 8);
  const entryCount = buf.readUInt16LE(eocd + 10);
  const directorySize = buf.readUInt32LE(eocd + 12);
  const directoryOffset = buf.readUInt32LE(eocd + 16);
  if (entryCount === 0xffff || directorySize === 0xffffffff || directoryOffset === 0xffffffff) {
    throw damaged('it uses ZIP64, which Word documents of this size never need');
  }
  if (disk !== 0 || directoryDisk !== 0 || entriesHere !== entryCount) throw damaged('it is split across several files');
  if (entryCount > MAX_ZIP_ENTRIES) {
    throw new TooLargeToConvertError(entryCount, `The file has more than ${MAX_ZIP_ENTRIES} parts: ${entryCount}.`);
  }
  if (directoryOffset + directorySize > eocd) throw damaged('its directory is out of place');

  const entries = new Map<string, Entry>();
  const all: Entry[] = [];
  let total = 0;
  let p = directoryOffset;
  const end = directoryOffset + directorySize;
  for (let i = 0; i < entryCount; i++) {
    if (p + 46 > end || buf.readUInt32LE(p) !== CENTRAL_HEADER) throw damaged('its directory is cut short');
    const flags = buf.readUInt16LE(p + 8);
    const method = buf.readUInt16LE(p + 10);
    const crc = buf.readUInt32LE(p + 16);
    const compressedSize = buf.readUInt32LE(p + 20);
    const size = buf.readUInt32LE(p + 24);
    const nameLength = buf.readUInt16LE(p + 28);
    const extraLength = buf.readUInt16LE(p + 30);
    const commentLength = buf.readUInt16LE(p + 32);
    const localOffset = buf.readUInt32LE(p + 42);
    const next = p + 46 + nameLength + extraLength + commentLength;
    if (next > end || nameLength === 0) throw damaged('its directory is cut short');
    const name = buf.toString('utf8', p + 46, p + 46 + nameLength);
    p = next;

    if (flags & 0x1) throw new InvalidDocxError('The Word document is encrypted. Remove the password in Word, then import it.');
    if (method !== 0 && method !== 8) throw damaged(`a part uses compression method ${method}`);
    if (compressedSize === 0xffffffff || size === 0xffffffff || localOffset === 0xffffffff) {
      throw damaged('it uses ZIP64, which Word documents of this size never need');
    }
    if (method === 0 && compressedSize !== size) throw damaged('a stored part has two sizes');
    total += size;
    if (total > MAX_ZIP_UNCOMPRESSED_BYTES) {
      throw new TooLargeToConvertError('?', `The file's parts add up to more than ${MAX_ZIP_UNCOMPRESSED_BYTES / (1024 * 1024)} MiB uncompressed.`);
    }
    if (size > RATIO_EXEMPT_BYTES && size > compressedSize * MAX_ZIP_RATIO) {
      throw new TooLargeToConvertError('?', `A part of the file is compressed more than ${MAX_ZIP_RATIO} to 1, as only a ZIP bomb is.`);
    }
    if (entries.has(name)) throw damaged('two parts have the same name');

    if (localOffset + 30 > directoryOffset || buf.readUInt32LE(localOffset) !== LOCAL_HEADER) throw damaged('a part is missing');
    const dataStart = localOffset + 30 + buf.readUInt16LE(localOffset + 26) + buf.readUInt16LE(localOffset + 28);
    if (dataStart + compressedSize > directoryOffset) throw damaged('a part runs past the end of the data');
    const entry: Entry = { name, method, crc, compressedSize, size, localOffset, dataStart };
    all.push(entry);
    if (!name.endsWith('/')) entries.set(name, entry);
  }

  // Entries that share bytes are how a small ZIP pretends to hold far more; a real one never does.
  all.sort((a, b) => a.localOffset - b.localOffset);
  for (let i = 1; i < all.length; i++) {
    const before = all[i - 1]!;
    if (before.dataStart + before.compressedSize > all[i]!.localOffset) throw damaged('two parts overlap');
  }

  const inflated = new Map<string, Uint8Array>();
  const bytes = (name: string): Uint8Array => {
    const done = inflated.get(name);
    if (done) return done;
    const entry = entries.get(name);
    if (!entry) throw damaged(`the part ${name.slice(0, 100)} is missing`);
    const data = buf.subarray(entry.dataStart, entry.dataStart + entry.compressedSize);
    let out: Uint8Array;
    if (entry.method === 0) {
      out = data;
    } else {
      try {
        // Never more than the size the directory declared (and was checked against the caps).
        out = inflateRawSync(data, { maxOutputLength: Math.max(entry.size, 1) });
      } catch (e) {
        if ((e as { code?: string }).code === 'ERR_BUFFER_TOO_LARGE') {
          throw new TooLargeToConvertError('?', 'A part of the file inflates to more than its declared size, as only a ZIP bomb does.');
        }
        throw damaged('a part cannot be decompressed');
      }
    }
    if (out.length !== entry.size) throw damaged('a part is shorter than its declared size');
    if (crc32(out) !== entry.crc) throw damaged('a part fails its checksum');
    inflated.set(name, out);
    return out;
  };

  const text = (name: string, encoding = 'utf-8'): string => {
    const data = bytes(name);
    if (hasDeclaration(data)) {
      throw new InvalidDocxError('The file has an XML document type or entity declaration, which Word documents never have.');
    }
    return new TextDecoder(encoding).decode(data);
  };

  if (!entries.has('[Content_Types].xml') || !declaresWordMain(text('[Content_Types].xml'))) throw notWord();

  return { names: [...entries.keys()], exists: (name) => entries.has(name), bytes, text };
}

/**
 * The end-of-central-directory record: the last one, searched backwards over the longest possible comment. Its comment
 * must close the file: otherwise programs may disagree about which record counts.
 */
function findEndOfDirectory(buf: Buffer): number {
  const lowest = Math.max(0, buf.length - EOCD_SIZE - MAX_COMMENT);
  for (let i = buf.length - EOCD_SIZE; i >= lowest; i--) {
    if (buf.readUInt32LE(i) !== END_OF_DIRECTORY) continue;
    if (i + EOCD_SIZE + buf.readUInt16LE(i + 20) !== buf.length) throw damaged('its end is out of place');
    return i;
  }
  throw notWord();
}

const DECLARATIONS = ['!doctype', '!entity'];

/**
 * Whether `<!DOCTYPE` or `<!ENTITY` (any case) appears, ignoring NUL bytes so that UTF-16 text is caught too. Scans
 * the bytes without decoding them.
 */
export function hasDeclaration(data: Uint8Array): boolean {
  for (let i = data.indexOf(0x3c); i >= 0 && i < data.length; i = data.indexOf(0x3c, i + 1)) {
    let j = i + 1;
    let k = 0;
    // The longest keyword, read past NULs, lower-cased.
    let word = '';
    while (j < data.length && k < 8) {
      const c = data[j++]!;
      if (c === 0) continue;
      word += String.fromCharCode(c >= 0x41 && c <= 0x5a ? c + 0x20 : c);
      k++;
      if (!DECLARATIONS.some((d) => d.startsWith(word))) break;
      if (DECLARATIONS.includes(word)) return true;
    }
  }
  return false;
}

/** Whether `[Content_Types].xml` gives some part the Word main document's content type. */
function declaresWordMain(contentTypes: string): boolean {
  for (const m of contentTypes.matchAll(/ContentType\s*=\s*("([^"]*)"|'([^']*)')/g)) {
    if ((m[2] ?? m[3] ?? '').trim().toLowerCase() === WORD_MAIN_CONTENT_TYPE) return true;
  }
  return false;
}
