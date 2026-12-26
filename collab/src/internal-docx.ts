// The DOCX parts of the internal API (C24.1, C24.2):
// - POST /internal/import with {format: "docx", content: <base64>} answers {json, images, warnings}.
// - POST /internal/documents/{id}/export with {format: "docx", images: {<fileId>: {contentType, data}}} answers the
//   file: internal.ts handles that POST for every format (C42.3), with the images read here.
// Both convert in the pool, with its time limit and worker heap; collab never reads or writes stored files: the API
// sends the images an export needs, and stores the ones an import returns.
import type { ServerResponse } from 'node:http';
import type { ExportImage } from './convert/docx-export.js';
import { HttpError, invalid } from './http.js';
import { convert } from './internal.js';
import type { CollabService } from './service.js';

/** The largest DOCX collab converts: the API allows at most 20 MiB (`Documents:MaxDocxImportBytes`), and base64 makes it 27 MiB, within the 32 MiB body cap. */
export const MAX_DOCX_IMPORT_BYTES = 20 * 1024 * 1024;
/** Images an export may carry in all (C24.2, as built): base64 makes 20 MiB about 27 MiB, within the body cap. */
export const MAX_EXPORT_IMAGE_BYTES = 20 * 1024 * 1024;
export const MAX_EXPORT_IMAGES = 1000;
const BASE64 = /^[A-Za-z0-9+/]*={0,2}$/;
const FILE_ID = /^[A-Za-z0-9_-]{1,64}$/;
const IMAGE_TYPES = new Set(['image/png', 'image/jpeg', 'image/gif', 'image/webp']);

type Json = Record<string, unknown>;

const isObject = (v: unknown): v is Json => typeof v === 'object' && v !== null && !Array.isArray(v);

/** Decoded size of base64 text without decoding it. */
const decodedBytes = (b64: string) => Math.floor((b64.length * 3) / 4) - (b64.endsWith('==') ? 2 : b64.endsWith('=') ? 1 : 0);

/** POST /internal/import, format docx: the body is already read (internal.ts reads it to learn the format). */
export async function importDocx(svc: CollabService, body: Json, res: ServerResponse): Promise<void> {
  const content = body['content'];
  if (typeof content !== 'string' || !content || content.length % 4 !== 0 || !BASE64.test(content)) {
    throw invalid('content must be the DOCX file in base64.');
  }
  if (decodedBytes(content) > MAX_DOCX_IMPORT_BYTES) {
    throw new HttpError(413, 'invalid-request', `A DOCX import is at most ${MAX_DOCX_IMPORT_BYTES / (1024 * 1024)} MiB.`);
  }
  const bytes = new Uint8Array(Buffer.from(content, 'base64'));
  const text = await convert<string>(svc, 'importDocx', [bytes]);
  res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8', 'Content-Length': Buffer.byteLength(text), 'Cache-Control': 'no-store' });
  res.end(text);
}

/** The images of an export request: file IDs to PNG, JPEG, GIF or WebP in base64, at most MAX_EXPORT_IMAGE_BYTES. */
export function exportImages(value: unknown): Record<string, ExportImage> {
  if (value === undefined || value === null) return {};
  if (!isObject(value)) throw invalid('images must be an object of file IDs.');
  const entries = Object.entries(value);
  if (entries.length > MAX_EXPORT_IMAGES) throw new HttpError(413, 'invalid-request', `An export carries at most ${MAX_EXPORT_IMAGES} images.`);
  const out: Record<string, ExportImage> = Object.create(null) as Record<string, ExportImage>;
  let total = 0;
  for (const [id, image] of entries) {
    if (!FILE_ID.test(id)) throw invalid('images must be keyed by file ID.');
    if (!isObject(image) || typeof image['contentType'] !== 'string' || typeof image['data'] !== 'string') {
      throw invalid(`images.${id} must be {contentType, data}.`);
    }
    const data = image['data'];
    if (!IMAGE_TYPES.has(image['contentType']) || data.length % 4 !== 0 || !BASE64.test(data)) {
      throw invalid(`images.${id} must be a PNG, JPEG, GIF or WebP image in base64.`);
    }
    total += decodedBytes(data);
    if (total > MAX_EXPORT_IMAGE_BYTES) {
      throw new HttpError(413, 'invalid-request', `An export carries at most ${MAX_EXPORT_IMAGE_BYTES / (1024 * 1024)} MiB of images.`);
    }
    out[id] = { contentType: image['contentType'], data };
  }
  return out;
}
