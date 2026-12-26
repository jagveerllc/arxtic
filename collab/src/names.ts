// Document names (CONTRACTS C6, C17, C18). Every document has two Hocuspocus documents: `doc:<uuid>`, the full
// document (pending suggestions and comment anchors included), and `view:<uuid>`, its reader document, the accepted
// view without comments that View access receives. The UUID is in its canonical lower-case form: one spelling per
// document, so the same row can never be loaded twice.

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
const UUID_ANY_CASE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const NAME = /^(doc|view):([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$/;

/** `doc`: the full document. `view`: its reader document (C18). */
export type DocumentKind = 'doc' | 'view';

/** A canonical (lower-case) UUID. */
export const isUuid = (v: unknown): v is string => typeof v === 'string' && UUID.test(v);

/** A UUID in any case, as the internal API accepts in paths and bodies; normalize with toLowerCase(). */
export const isUuidAnyCase = (v: unknown): v is string => typeof v === 'string' && UUID_ANY_CASE.test(v);

/** The full document's name. */
export const documentName = (documentId: string): string => `doc:${documentId}`;

/** The reader document's name (C18). */
export const readerName = (documentId: string): string => `view:${documentId}`;

/** The document ID of a canonical name of either kind, or null. */
export function documentIdOf(name: string): string | null {
  const m = NAME.exec(name);
  return m ? m[2]! : null;
}

/** Which kind of document a canonical name is, or null when it isn't one. */
export function kindOf(name: string): DocumentKind | null {
  const m = NAME.exec(name);
  return m ? (m[1] as DocumentKind) : null;
}

/** The document ID of a full document's name (`doc:<id>`); null for a reader document or anything else. */
export function mainIdOf(name: string): string | null {
  return kindOf(name) === 'doc' ? documentIdOf(name) : null;
}
