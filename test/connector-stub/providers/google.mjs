// @ts-check
// The `google` provider (CONTRACTS C36.6): Google's sign-in, Drive API v3 and Sheets API v4, as far as the GoogleDrive
// connector and the Google Docs import use them. Shapes follow fixtures/google/ (google.test.mjs checks them).
//
//   GET  /google/accounts/o/oauth2/v2/auth      sign-in in the browser (PKCE; client stub-google-client), then the picker
//                                               (trigger_onepick): a page with the account's files of the `mimetypes`.
//                                               Choosing sends the page to itself with `stub_pick=<id>` for each, which a
//                                               test without a browser adds by hand, or with `stub_cancel`
//   POST /google/oauth/token                    authorization_code and refresh_token (secret stub-google-secret)
//   POST /google/oauth/revoke                   forgets the token (RFC 7009)
//   GET  /google/api/drive/v3/about             the account: {user: {displayName, permissionId}}
//   GET  /google/api/drive/v3/files/<id>        metadata (only the `fields` asked for); alt=media: the bytes, with Range
//   GET  /google/api/drive/v3/files/<id>/export a Doc as text/markdown, text/plain or Word; Slides as text/plain; a Sheet
//                                               as text/csv (its first sheet)
//   GET  /google/api/sheets/v4/spreadsheets/<id>                  {sheets: [{properties}]}
//   GET  /google/api/sheets/v4/spreadsheets/<id>/values/<range>   {range, majorDimension, values} for an A1 range
//
// As with Google's drive.file scope, the API knows only the files the account picked: any other is a 404.
//
// The state (PUT /_state/google, C36.6): {about?, picked?: [id], files: [{id, name, mimeType, version,
// content | contentBase64 | sheets, trashed?, createdTime?, modifiedTime?, access?: "none" | "noDownload", docx?, images?}]}
//   - content: the text of a Doc (Markdown), Slides or a text file; contentBase64 for a binary one (a PDF)
//   - sheets: [{title, sheetId?, rows: [[cell, ...], ...]}] for a spreadsheet
//   - access "none": the account can't see the file (404, as Drive answers); "noDownload": its bytes and exports are
//     refused (403 cannotDownloadFile)
//   - docx: base64 of the Word file the export answers; without it, a small one is built from content (headings and
//     paragraphs) and images (base64 PNGs, each an inline picture)
//
// Control:
//   POST /_google/edit {id, content? | contentBase64? | sheets?, name?, trashed?, access?}   changes a file, bumps its version
import { fixture } from '../lib/fixtures.mjs';

export const CLIENT_ID = 'stub-google-client';
export const CLIENT_SECRET = 'stub-google-secret';

export const DOC = 'application/vnd.google-apps.document';
export const SHEET = 'application/vnd.google-apps.spreadsheet';
export const SLIDES = 'application/vnd.google-apps.presentation';
export const DOCX = 'application/vnd.openxmlformats-officedocument.wordprocessingml.document';

/** @typedef {{ title: string, sheetId?: number, rows: unknown[][] }} Sheet */
/**
 * @typedef {{ id: string, name: string, mimeType: string, version: string, content?: string, contentBase64?: string,
 *   sheets?: Sheet[], trashed?: boolean, createdTime?: string, modifiedTime?: string,
 *   access?: 'none' | 'noDownload', docx?: string, images?: string[] }} DriveFile
 * @typedef {import('../server.mjs').Context} Context
 */

/** @type {import('../lib/oauth.mjs').OAuthConfig} */
const oauthConfig = {
  clientId: CLIENT_ID,
  clientSecret: CLIENT_SECRET,
  pkce: true,
};

const ID = /^[A-Za-z0-9_-]{10,200}$/;

// ---- Google's error answers ----------------------------------------------------------------------------------------

/** Drive API v3's error shape (fixtures/google/error-404.json). */
function driveError(/** @type {Context} */ ctx, /** @type {number} */ status, /** @type {string} */ reason, /** @type {string} */ message, extra = {}) {
  return ctx.send(status, { error: { code: status, message, errors: [{ message, domain: 'global', reason, ...extra }] } });
}

/** Sheets API v4's error shape (fixtures/google/sheets-error-400.json). */
function sheetsError(/** @type {Context} */ ctx, /** @type {number} */ status, /** @type {string} */ statusText, /** @type {string} */ message) {
  return ctx.send(status, { error: { code: status, message, status: statusText } });
}

function unauthorized(/** @type {Context} */ ctx) {
  const body = fixture('google', 'error-401.json');
  return ctx.send(401, body, { 'WWW-Authenticate': 'Bearer realm="https://accounts.google.com/", error="invalid_token"' });
}

// ---- Files ----------------------------------------------------------------------------------------------------------

/** @param {Context} ctx @returns {DriveFile[]} */
const filesOf = (ctx) => (Array.isArray(ctx.state.files) ? ctx.state.files : (ctx.state.files = []));

/** The files people picked for the app. @param {Context} ctx @returns {string[]} */
const pickedOf = (ctx) => (Array.isArray(ctx.state.picked) ? ctx.state.picked : (ctx.state.picked = []));

/** A picked file the account can see, or undefined. @param {Context} ctx @param {string} id */
const visible = (ctx, id) => filesOf(ctx).find((f) => f.id === id && f.access !== 'none' && pickedOf(ctx).includes(id));

const isGoogleType = (/** @type {string} */ mimeType) => mimeType.startsWith('application/vnd.google-apps.');

/** @param {DriveFile} file */
function bytesOf(file) {
  if (typeof file.contentBase64 === 'string') return Buffer.from(file.contentBase64, 'base64');
  return Buffer.from(file.content ?? '', 'utf8');
}

/** @param {DriveFile} file */
function webViewLink(file) {
  switch (file.mimeType) {
    case DOC:
      return `https://docs.google.com/document/d/${file.id}/edit?usp=drivesdk`;
    case SHEET:
      return `https://docs.google.com/spreadsheets/d/${file.id}/edit?usp=drivesdk`;
    case SLIDES:
      return `https://docs.google.com/presentation/d/${file.id}/edit?usp=drivesdk`;
    default:
      return `https://drive.google.com/file/d/${file.id}/view?usp=drivesdk`;
  }
}

/** The file as Drive's `File` resource: every field the stub knows. @param {DriveFile} file */
function resource(file) {
  /** @type {Record<string, unknown>} */
  const out = {
    kind: 'drive#file',
    id: file.id,
    name: file.name,
    mimeType: file.mimeType,
    trashed: Boolean(file.trashed),
    webViewLink: webViewLink(file),
    version: String(file.version ?? '1'),
    createdTime: file.createdTime ?? '2026-01-01T00:00:00.000Z',
    modifiedTime: file.modifiedTime ?? file.createdTime ?? '2026-01-01T00:00:00.000Z',
  };
  // Drive gives no size for Google's own types.
  if (!isGoogleType(file.mimeType)) out.size = String(bytesOf(file).length);
  return out;
}

/**
 * A `fields` selector applied to a resource: `a,b,c` keeps those keys; without one, Drive's default (kind, id, name,
 * mimeType).
 * @param {Record<string, unknown>} value
 * @param {string | null} fields
 */
function select(value, fields) {
  const keys = fields ? fields.split(',').map((f) => f.trim()).filter(Boolean) : ['kind', 'id', 'name', 'mimeType'];
  return Object.fromEntries(keys.filter((k) => k in value).map((k) => [k, value[k]]));
}

// ---- The picker ----------------------------------------------------------------------------------------------------

/**
 * Signs in and lets the person choose files, as Google's picker by redirect does: `picked_file_ids` comes back with the
 * code.
 * @param {Context} ctx
 */
function signIn(ctx) {
  const ids = ctx.query.getAll('stub_pick').flatMap((value) => value.split(','));
  if (ctx.query.get('trigger_onepick') === 'true' && !ctx.oauth.denies(ctx) && !ctx.query.has('stub_cancel') && !ids.length) {
    const types = (ctx.query.get('mimetypes') ?? '').split(',').filter(Boolean);
    const files = filesOf(ctx).filter((f) => !f.trashed && f.access !== 'none' && (!types.length || types.includes(f.mimeType)));
    const hidden = [...ctx.query].map(([name, value]) => `<input type="hidden" name="${xmlEscape(name)}" value="${xmlEscape(value)}">`);
    const type = ctx.query.get('allow_multiple') === 'true' ? 'checkbox' : 'radio';
    const choices = files.map((f) => `<li><label><input type="${type}" name="stub_pick" value="${f.id}"> ${xmlEscape(f.name)}</label></li>`);
    return ctx.text(
      200,
      `<!doctype html><html lang="en"><title>Select a file</title><h1>Select a file</h1><form>${hidden.join('')}<ul>${choices.join('')}</ul>` +
        `<button>Select</button> <button name="stub_cancel" value="1">Cancel</button></form></html>`,
      'text/html; charset=utf-8',
    );
  }
  ctx.state.picked = [...new Set([...pickedOf(ctx), ...ids])];
  /** @type {Record<string, string>} */
  const answer = ids.length ? { picked_file_ids: ids.join(',') } : {};
  return ctx.oauth.authorize(ctx, oauthConfig, { subject: 'google-user-1', answer, cancelled: ctx.query.has('stub_cancel') });
}

// ---- Sheets ---------------------------------------------------------------------------------------------------------

/** Column letters to a number (A is 1). @param {string} letters */
const columnOf = (letters) => [...letters.toUpperCase()].reduce((n, c) => n * 26 + (c.charCodeAt(0) - 64), 0);

/** A number to column letters. @param {number} n */
function lettersOf(n) {
  let s = '';
  while (n > 0) {
    s = String.fromCharCode(65 + ((n - 1) % 26)) + s;
    n = Math.floor((n - 1) / 26);
  }
  return s;
}

/**
 * An A1 range with a sheet (`'Plans, 2027'!A1:F200`, `Prices!B:C`, `Prices`), against a spreadsheet's sheets: the
 * sheet and the cell bounds (1-based, inclusive; Infinity for an open end), or null when it doesn't parse.
 * @param {string} range
 * @param {Sheet[]} sheets
 */
function parseRange(range, sheets) {
  let rest = range;
  let title;
  if (rest.startsWith("'")) {
    const m = /^'((?:[^']|'')*)'(?:!(.*))?$/.exec(rest);
    if (!m) return null;
    title = (m[1] ?? '').replace(/''/g, "'");
    rest = m[2] ?? '';
  } else {
    const bang = rest.indexOf('!');
    title = bang < 0 ? rest : rest.slice(0, bang);
    rest = bang < 0 ? '' : rest.slice(bang + 1);
  }
  const sheet = sheets.find((s) => s.title === title);
  if (!sheet) return null;
  if (rest === '') return { sheet, c1: 1, r1: 1, c2: Infinity, r2: Infinity };
  const m = /^([A-Za-z]{1,3})?(\d+)?(?::([A-Za-z]{1,3})?(\d+)?)?$/.exec(rest);
  if (!m || (!m[1] && !m[2])) return null;
  const twoSided = rest.includes(':');
  const c1 = m[1] ? columnOf(m[1]) : 1;
  const r1 = m[2] ? Number(m[2]) : 1;
  const c2 = twoSided ? (m[3] ? columnOf(m[3]) : Infinity) : m[1] ? c1 : Infinity;
  const r2 = twoSided ? (m[4] ? Number(m[4]) : Infinity) : m[2] ? r1 : Infinity;
  return { sheet, c1, r1, c2, r2 };
}

/** Sheets leaves out trailing empty cells and rows. @param {unknown[][]} rows */
function trimmed(rows) {
  const out = rows.map((row) => {
    const cells = [...row];
    while (cells.length && (cells.at(-1) === '' || cells.at(-1) === null || cells.at(-1) === undefined)) cells.pop();
    return cells;
  });
  while (out.length && out.at(-1)?.length === 0) out.pop();
  return out;
}

/** A sheet's rows as CSV (RFC 4180). @param {unknown[][]} rows */
const csv = (rows) =>
  rows
    .map((row) =>
      row
        .map((cell) => {
          const text = cell === null || cell === undefined ? '' : String(cell);
          return /[",\r\n]/.test(text) ? `"${text.replace(/"/g, '""')}"` : text;
        })
        .join(','),
    )
    .join('\r\n');

// ---- A small Word file ----------------------------------------------------------------------------------------------

const CRC_TABLE = Array.from({ length: 256 }, (_, n) => {
  let c = n;
  for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
  return c >>> 0;
});

/** @param {Buffer} bytes */
function crc32(bytes) {
  let c = 0xffffffff;
  for (const b of bytes) c = /** @type {number} */ (CRC_TABLE[(c ^ b) & 0xff]) ^ (c >>> 8);
  return (c ^ 0xffffffff) >>> 0;
}

/**
 * A ZIP of `entries`, stored without compression (a ratio of 1, so the import's ZIP checks pass).
 * @param {[string, Buffer][]} entries
 */
export function zip(entries) {
  const locals = [];
  const centrals = [];
  let offset = 0;
  for (const [name, data] of entries) {
    const nameBytes = Buffer.from(name, 'utf8');
    const crc = crc32(data);
    const local = Buffer.alloc(30);
    local.writeUInt32LE(0x04034b50, 0);
    local.writeUInt16LE(20, 4);
    local.writeUInt16LE(0, 6);
    local.writeUInt16LE(0, 8);
    local.writeUInt16LE(0, 10);
    local.writeUInt16LE(0x21, 12);
    local.writeUInt32LE(crc, 14);
    local.writeUInt32LE(data.length, 18);
    local.writeUInt32LE(data.length, 22);
    local.writeUInt16LE(nameBytes.length, 26);
    local.writeUInt16LE(0, 28);
    const central = Buffer.alloc(46);
    central.writeUInt32LE(0x02014b50, 0);
    central.writeUInt16LE(20, 4);
    central.writeUInt16LE(20, 6);
    central.writeUInt16LE(0, 8);
    central.writeUInt16LE(0, 10);
    central.writeUInt16LE(0, 12);
    central.writeUInt16LE(0x21, 14);
    central.writeUInt32LE(crc, 16);
    central.writeUInt32LE(data.length, 20);
    central.writeUInt32LE(data.length, 24);
    central.writeUInt16LE(nameBytes.length, 28);
    central.writeUInt32LE(offset, 42);
    locals.push(local, nameBytes, data);
    centrals.push(central, nameBytes);
    offset += local.length + nameBytes.length + data.length;
  }
  const directory = Buffer.concat(centrals);
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0);
  end.writeUInt16LE(entries.length, 8);
  end.writeUInt16LE(entries.length, 10);
  end.writeUInt32LE(directory.length, 12);
  end.writeUInt32LE(offset, 16);
  return Buffer.concat([...locals, directory, end]);
}

const xmlEscape = (/** @type {string} */ s) =>
  s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');

/**
 * A Word file with the Doc's Markdown as headings (`#` to `###`) and paragraphs, and each image (base64 PNG) as an
 * inline picture after them: what Drive's Word export gives, small enough for a test.
 * @param {string} markdown
 * @param {string[]} images
 */
export function docx(markdown, images = []) {
  const W = 'http://schemas.openxmlformats.org/wordprocessingml/2006/main';
  const R = 'http://schemas.openxmlformats.org/officeDocument/2006/relationships';
  const paragraphs = markdown
    .split(/\n{2,}/)
    .map((block) => block.trim())
    .filter(Boolean)
    .map((block) => {
      const heading = /^(#{1,3})\s+(.*)$/s.exec(block);
      const style = heading ? `<w:pPr><w:pStyle w:val="Heading${heading[1]?.length}"/></w:pPr>` : '';
      return `<w:p>${style}<w:r><w:t xml:space="preserve">${xmlEscape(heading ? (heading[2] ?? '') : block.replace(/\n/g, ' '))}</w:t></w:r></w:p>`;
    });
  images.forEach((_, i) => {
    const n = i + 1;
    paragraphs.push(
      `<w:p><w:r><w:drawing><wp:inline><wp:extent cx="952500" cy="952500"/><wp:docPr id="${n}" name="Picture ${n}"/>` +
        `<a:graphic xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"><a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/picture">` +
        `<pic:pic xmlns:pic="http://schemas.openxmlformats.org/drawingml/2006/picture"><pic:nvPicPr><pic:cNvPr id="${n}" name="image${n}.png"/><pic:cNvPicPr/></pic:nvPicPr>` +
        `<pic:blipFill><a:blip r:embed="rIdImage${n}"/></pic:blipFill><pic:spPr/></pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p>`,
    );
  });
  const document =
    `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:document xmlns:w="${W}" xmlns:r="${R}" ` +
    `xmlns:wp="http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing"><w:body>${paragraphs.join('')}</w:body></w:document>`;
  const styles =
    `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:styles xmlns:w="${W}">` +
    [1, 2, 3].map((n) => `<w:style w:type="paragraph" w:styleId="Heading${n}"><w:name w:val="heading ${n}"/></w:style>`).join('') +
    `</w:styles>`;
  const documentRels =
    `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">` +
    `<Relationship Id="rIdStyles" Type="${R}/styles" Target="styles.xml"/>` +
    images.map((_, i) => `<Relationship Id="rIdImage${i + 1}" Type="${R}/image" Target="media/image${i + 1}.png"/>`).join('') +
    `</Relationships>`;
  const contentTypes =
    `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">` +
    `<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>` +
    `<Default Extension="xml" ContentType="application/xml"/><Default Extension="png" ContentType="image/png"/>` +
    `<Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>` +
    `<Override PartName="/word/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml"/></Types>`;
  const rootRels =
    `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">` +
    `<Relationship Id="rId1" Type="${R}/officeDocument" Target="word/document.xml"/></Relationships>`;
  /** @type {[string, Buffer][]} */
  const entries = [
    ['[Content_Types].xml', Buffer.from(contentTypes)],
    ['_rels/.rels', Buffer.from(rootRels)],
    ['word/document.xml', Buffer.from(document)],
    ['word/styles.xml', Buffer.from(styles)],
    ['word/_rels/document.xml.rels', Buffer.from(documentRels)],
    ...images.map((png, i) => /** @type {[string, Buffer]} */ ([`word/media/image${i + 1}.png`, Buffer.from(png, 'base64')])),
  ];
  return zip(entries);
}

/** A Doc's Markdown as plain text, roughly as Drive's text/plain export gives it. @param {string} markdown */
const plain = (markdown) =>
  markdown
    .split('\n')
    .map((line) => line.replace(/^#{1,6}\s+/, '').replace(/\*\*|__|`/g, ''))
    .join('\n');

// ---- The routes -----------------------------------------------------------------------------------------------------

/** @param {Context} ctx @param {DriveFile} file */
function download(ctx, file) {
  if (isGoogleType(file.mimeType))
    return driveError(ctx, 403, 'fileNotDownloadable', 'Only files with binary content can be downloaded. Use Export with Docs Editors files.');
  if (file.access === 'noDownload') return driveError(ctx, 403, 'cannotDownloadFile', 'The user does not have sufficient permissions for this file.');
  const bytes = bytesOf(file);
  const type = file.mimeType.startsWith('text/') || file.mimeType === 'application/json' ? `${file.mimeType}; charset=utf-8` : file.mimeType;
  const range = /^bytes=(\d+)-(\d*)$/.exec(String(ctx.req.headers.range ?? ''));
  if (range) {
    const start = Number(range[1]);
    const end = Math.min(range[2] ? Number(range[2]) : bytes.length - 1, bytes.length - 1);
    if (start >= bytes.length) {
      ctx.res.writeHead(416, { 'Content-Range': `bytes */${bytes.length}` });
      return ctx.res.end();
    }
    ctx.res.writeHead(206, { 'Content-Type': type, 'Content-Range': `bytes ${start}-${end}/${bytes.length}` });
    return ctx.res.end(bytes.subarray(start, end + 1));
  }
  ctx.res.writeHead(200, { 'Content-Type': type });
  return ctx.res.end(bytes);
}

/** @param {Context} ctx @param {DriveFile} file */
function exportFile(ctx, file) {
  const as = ctx.query.get('mimeType') ?? '';
  if (file.access === 'noDownload') return driveError(ctx, 403, 'cannotDownloadFile', 'The user does not have sufficient permissions for this file.');
  const text = file.content ?? '';
  if (file.mimeType === DOC && as === 'text/markdown') return ctx.text(200, text, 'text/markdown; charset=utf-8');
  if (file.mimeType === DOC && as === 'text/plain') return ctx.text(200, plain(text), 'text/plain; charset=utf-8');
  if (file.mimeType === DOC && as === DOCX) {
    const bytes = typeof file.docx === 'string' ? Buffer.from(file.docx, 'base64') : docx(text, file.images ?? []);
    ctx.res.writeHead(200, { 'Content-Type': DOCX });
    return ctx.res.end(bytes);
  }
  if (file.mimeType === SLIDES && as === 'text/plain') return ctx.text(200, text, 'text/plain; charset=utf-8');
  if (file.mimeType === SHEET && as === 'text/csv') return ctx.text(200, csv(trimmed(file.sheets?.[0]?.rows ?? [])), 'text/csv; charset=utf-8');
  if (!isGoogleType(file.mimeType)) return driveError(ctx, 403, 'fileNotExportable', 'Export only supports Docs Editors files.');
  return driveError(ctx, 400, 'badRequest', 'The requested conversion is not supported.');
}

/** @param {Context} ctx @param {string} id @param {string | undefined} valuesRange */
function spreadsheet(ctx, id, valuesRange) {
  const file = visible(ctx, id);
  if (!file) return sheetsError(ctx, 404, 'NOT_FOUND', 'Requested entity was not found.');
  if (file.mimeType !== SHEET) return sheetsError(ctx, 400, 'FAILED_PRECONDITION', 'This operation is not supported for this document');
  const sheets = file.sheets ?? [];
  if (valuesRange === undefined) {
    return ctx.send(200, {
      sheets: sheets.map((s, index) => ({
        properties: {
          sheetId: s.sheetId ?? index,
          title: s.title,
          index,
          sheetType: 'GRID',
          gridProperties: { rowCount: Math.max(1000, s.rows.length), columnCount: Math.max(26, ...s.rows.map((r) => r.length)) },
        },
      })),
    });
  }
  const range = parseRange(valuesRange, sheets);
  if (!range) return sheetsError(ctx, 400, 'INVALID_ARGUMENT', `Unable to parse range: ${valuesRange}`);
  const rows = trimmed(
    range.sheet.rows.slice(range.r1 - 1, range.r2 === Infinity ? undefined : range.r2).map((row) =>
      row.slice(range.c1 - 1, range.c2 === Infinity ? undefined : range.c2),
    ),
  );
  const height = Math.max(rows.length, 1);
  const width = Math.max(1, ...rows.map((r) => r.length));
  const quoted = /^[A-Za-z0-9_]+$/.test(range.sheet.title) ? range.sheet.title : `'${range.sheet.title.replace(/'/g, "''")}'`;
  /** @type {Record<string, unknown>} */
  const answer = {
    range: `${quoted}!${lettersOf(range.c1)}${range.r1}:${lettersOf(range.c1 + width - 1)}${range.r1 + height - 1}`,
    majorDimension: 'ROWS',
  };
  // Sheets leaves `values` out of an empty range.
  if (rows.length) answer.values = rows;
  return ctx.send(200, answer);
}

/** @type {import('../server.mjs').Provider} */
export default {
  name: 'google',

  initialState: () => ({ about: fixture('google', 'about.json'), ...fixture('google', 'files.json') }),

  async handle(ctx) {
    const route = `${ctx.method} ${ctx.path}`;
    if (route === 'GET /accounts/o/oauth2/v2/auth') return signIn(ctx);
    if (route === 'POST /oauth/token') return ctx.oauth.token(ctx, oauthConfig);
    if (route === 'POST /oauth/revoke') return ctx.oauth.revoke(ctx);
    if (!ctx.path.startsWith('/api/')) return false;

    const grant = ctx.oauth.bearer(ctx);
    if (!grant) return unauthorized(ctx);
    if (route === 'GET /api/drive/v3/about') return ctx.send(200, ctx.state.about ?? fixture('google', 'about.json'));
    if (ctx.method !== 'GET') return false;

    const export_ = /^\/api\/drive\/v3\/files\/([^/]+)\/export$/.exec(ctx.path);
    const get = /^\/api\/drive\/v3\/files\/([^/]+)$/.exec(ctx.path);
    const fileId = decodeURIComponent(export_?.[1] ?? get?.[1] ?? '');
    if (export_ || get) {
      const file = ID.test(fileId) ? visible(ctx, fileId) : undefined;
      if (!file) return driveError(ctx, 404, 'notFound', `File not found: ${fileId}.`, { location: 'fileId', locationType: 'parameter' });
      if (export_) return exportFile(ctx, file);
      if (ctx.query.get('alt') === 'media') return download(ctx, file);
      return ctx.send(200, select(resource(file), ctx.query.get('fields')));
    }

    const sheets = /^\/api\/sheets\/v4\/spreadsheets\/([^/]+)(?:\/values\/(.+))?$/.exec(ctx.path);
    if (sheets) return spreadsheet(ctx, decodeURIComponent(sheets[1] ?? ''), sheets[2] === undefined ? undefined : decodeURIComponent(sheets[2]));
    return false;
  },

  async control(ctx) {
    const route = `${ctx.method} ${ctx.path}`;
    const body = ctx.json() ?? {};
    if (route === 'POST /edit') {
      const file = filesOf(ctx).find((f) => f.id === body.id);
      if (!file) return ctx.send(404, { error: `No file ${body.id}.` });
      for (const key of ['content', 'contentBase64', 'sheets', 'name', 'trashed', 'docx', 'images', 'access']) {
        if (key in body) /** @type {any} */ (file)[key] = body[key];
      }
      file.version = String(Number(file.version ?? 0) + 1);
      file.modifiedTime = ctx.clock.nextIso();
      return ctx.send(200, resource(file));
    }
    return false;
  },
};
