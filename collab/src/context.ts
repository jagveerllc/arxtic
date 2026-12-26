import type { Access } from './auth.js';
import type { DocumentKind } from './names.js';

/**
 * A connection's context: what onAuthenticate returns for a browser, or what the internal API passes for a
 * server-side change (`server: true`, with the user the change is made for, if any).
 */
export interface CollabContext {
  userId?: string;
  documentId?: string;
  /** The document's workspace (which the token's `ws`, when present, must match). */
  workspaceId?: string | null;
  /** The token's `iat` (seconds) and `iat_ms` (milliseconds, when it has one), checked against revocations. */
  issuedAt?: number;
  issuedAtMs?: number;
  /** The token's `exp` (seconds): the connection is closed then, and the client reconnects with a fresh token. */
  expiresAt?: number;
  access?: Access;
  /** `doc` for the full document, `view` for its reader document (C18). */
  kind?: DocumentKind;
  /** The token's `gst`: a guest, shown as one in presence (C17). */
  guest?: boolean;
  readOnly?: boolean;
  name?: string;
  color?: string;
  server?: boolean;
}
