// Collab tokens (CONTRACTS C6, C17): HS256 JWTs the API signs with Collab:TokenSecret. Verified here with the
// algorithm pinned, the issuer and audience checked, the claims C6 requires present and typed, a lifetime of at
// most 15 minutes, and the Hocuspocus document name matching the token: `view:<doc>` (the reader document, C18) for
// a `view` token, `doc:<doc>` for `comment`, `suggest` and `edit`.
import { jwtVerify, errors as joseErrors } from 'jose';
import { documentIdOf, isUuid, kindOf, type DocumentKind } from './names.js';

export const ISSUER = 'arxtic-api';
export const AUDIENCE = 'arxtic-collab';
export const MAX_TOKEN_LIFETIME_SECONDS = 900;
/** Clock skew allowed between the API and collab when checking `exp`. */
const CLOCK_TOLERANCE_SECONDS = 5;

export type Access = 'view' | 'comment' | 'suggest' | 'edit';

export interface TokenClaims {
  /** Seconds since the epoch, as issued. */
  issuedAt: number;
  /** `iat_ms`: milliseconds since the epoch, when the token has it (revocation compares it, C7). */
  issuedAtMs?: number;
  /** When the token expires (`exp`, seconds since the epoch); its connection is closed then. */
  expiresAt: number;
  userId: string;
  documentId: string;
  workspaceId: string | null;
  access: Access;
  /** The document the token opens: `view` for a view token, `doc` otherwise. */
  kind: DocumentKind;
  /** `gst`: the user is a guest (not a member of the workspace, C16); shown in presence. */
  guest: boolean;
  name: string;
  color: string;
}

/**
 * Why a token was refused; logged, never sent to the client, which sees only `clientReason`: permission-denied, or
 * for the limits too-many-connections, rate-limited (authenticating too often) and unavailable (try again later).
 */
export class TokenRejected extends Error {
  constructor(
    message: string,
    readonly clientReason: 'permission-denied' | 'too-many-connections' | 'rate-limited' | 'unavailable' = 'permission-denied',
  ) {
    super(message);
  }
}

const COLOR = /^#[0-9a-f]{6}$/i;
const DEFAULT_COLOR = '#64748b';
const MAX_NAME_LENGTH = 200;

/**
 * Verifies a collab token for the document a client asked for. Throws TokenRejected with the reason.
 */
export async function verifyCollabToken(
  token: string,
  requestedDocumentName: string,
  key: Uint8Array,
  now: Date = new Date(),
): Promise<TokenClaims> {
  if (!token) throw new TokenRejected('no token');
  let payload;
  try {
    ({ payload } = await jwtVerify(token, key, {
      algorithms: ['HS256'],
      issuer: ISSUER,
      audience: AUDIENCE,
      requiredClaims: ['sub', 'doc', 'acc', 'iat', 'exp'],
      clockTolerance: CLOCK_TOLERANCE_SECONDS,
      currentDate: now,
    }));
  } catch (e) {
    if (e instanceof joseErrors.JWTExpired) throw new TokenRejected('token expired');
    if (e instanceof joseErrors.JWTClaimValidationFailed) throw new TokenRejected(`claim ${e.claim}: ${e.reason}`);
    if (e instanceof joseErrors.JOSEError) throw new TokenRejected(e.code);
    throw new TokenRejected('invalid token');
  }

  const { sub, iat, exp } = payload;
  const doc = payload['doc'];
  const acc = payload['acc'];
  if (typeof iat !== 'number' || typeof exp !== 'number') throw new TokenRejected('iat and exp must be numbers');
  if (exp <= iat || exp - iat > MAX_TOKEN_LIFETIME_SECONDS) throw new TokenRejected(`lifetime of ${exp - iat} s is not allowed`);
  if (iat > now.getTime() / 1000 + CLOCK_TOLERANCE_SECONDS) throw new TokenRejected('issued in the future');
  if (!isUuid(sub)) throw new TokenRejected('sub is not a lower-case UUID');
  if (!isUuid(doc)) throw new TokenRejected('doc is not a lower-case UUID');
  if (acc !== 'view' && acc !== 'comment' && acc !== 'suggest' && acc !== 'edit') throw new TokenRejected('acc is not view, comment, suggest or edit');
  const kind = kindOf(requestedDocumentName);
  if (!kind || documentIdOf(requestedDocumentName) !== doc) throw new TokenRejected('the document name does not match the token');
  // C17: View access gets the reader document only, and the full document needs at least Comment.
  if (acc === 'view' && kind !== 'view') throw new TokenRejected('a view token opens only the reader document (view:)');
  if (acc !== 'view' && kind !== 'doc') throw new TokenRejected(`a ${acc} token opens only the full document (doc:)`);

  const ws = payload['ws'];
  // `ws` isn't required, but one that is there must be a workspace ID.
  if (ws !== undefined && !isUuid(ws)) throw new TokenRejected('ws is not a lower-case UUID');
  // `iat_ms` isn't required (older tokens), but one that is there must be the same instant as `iat`.
  const iatMs = payload['iat_ms'];
  if (iatMs !== undefined && (typeof iatMs !== 'number' || !Number.isSafeInteger(iatMs) || Math.floor(iatMs / 1000) !== iat)) {
    throw new TokenRejected('iat_ms is not iat in milliseconds');
  }
  // `gst` isn't required either; when there, it is a boolean.
  const gst = payload['gst'];
  if (gst !== undefined && typeof gst !== 'boolean') throw new TokenRejected('gst is not a boolean');
  const name = payload['name'];
  const color = payload['color'];
  return {
    issuedAt: iat,
    ...(typeof iatMs === 'number' ? { issuedAtMs: iatMs } : {}),
    expiresAt: exp,
    userId: sub,
    documentId: doc,
    workspaceId: isUuid(ws) ? ws : null,
    access: acc,
    kind,
    guest: gst === true,
    name: typeof name === 'string' ? name.slice(0, MAX_NAME_LENGTH) : '',
    color: typeof color === 'string' && COLOR.test(color) ? color.toLowerCase() : DEFAULT_COLOR,
  };
}
