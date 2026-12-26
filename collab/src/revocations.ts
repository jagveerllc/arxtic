// Token revocation (C7). Collab tokens live 15 minutes and a client fetches a fresh one on every reconnect, so after
// an access change it's enough to refuse, for a while, tokens issued before the change: per (document, user), per
// document, or per (workspace, user). Tokens issued before this process started are refused too, so nothing from
// before a restart is trusted. All in memory.
//
// The comparison is in milliseconds on one clock: the API stamps each token with `iat_ms` (taken before it read the
// access the token carries) and each change with `issuedBefore` (taken once the change was saved), and a token is
// refused when `iat_ms < issuedBefore`. So a stale token is always refused and one issued after the change never is,
// even in the same second. A token without `iat_ms` falls back to whole seconds, refused up to the change's second.

/** Longest a token lives (C6), plus clock skew between the API and collab. */
export const REVOCATION_TTL_SECONDS = 900 + 60;

interface Cutoffs {
  /** Refuse tokens issued before this time (milliseconds since the epoch), for everyone (0: none). */
  all: number;
  /** Refuse a user's tokens issued before this time (milliseconds). */
  users: Map<string, number>;
  /** When this entry can be forgotten (seconds). */
  until: number;
}

export interface TokenSubject {
  documentId: string;
  workspaceId: string;
  userId: string;
  /** The token's `iat`, in seconds. */
  issuedAt: number;
  /** The token's `iat_ms`, in milliseconds, when it has one. */
  issuedAtMs?: number;
}

const nowSeconds = () => Math.floor(Date.now() / 1000);

/** Whether a cutoff (milliseconds; 0 for none) refuses the token. */
function refuses(cutoffMs: number, t: TokenSubject): boolean {
  if (cutoffMs <= 0) return false;
  return t.issuedAtMs !== undefined ? t.issuedAtMs < cutoffMs : t.issuedAt <= Math.floor(cutoffMs / 1000);
}

const revokedBy = (c: Cutoffs, t: TokenSubject) => refuses(c.all, t) || refuses(c.users.get(t.userId) ?? 0, t);

export class Revocations {
  private readonly documents = new Map<string, Cutoffs>();
  private readonly workspaces = new Map<string, Cutoffs>();

  /** @param startedAt seconds since the epoch; tokens issued earlier are always refused. */
  constructor(private readonly startedAt: number = nowSeconds()) {}

  /**
   * Refuses tokens issued before `atMs` (the API's time of the change, in milliseconds; this service's now without
   * one) for a document: one user's, or everyone's.
   */
  revokeDocument(documentId: string, userId?: string, atMs = Date.now()): void {
    this.revoke(this.documents, documentId, userId, atMs);
  }

  /** Refuses a user's tokens issued before `atMs` for every document of a workspace. */
  revokeWorkspaceUser(workspaceId: string, userId: string, atMs = Date.now()): void {
    this.revoke(this.workspaces, workspaceId, userId, atMs);
  }

  /**
   * Why a token must be refused, or null. The start is compared strictly and in seconds, so the clients that
   * reconnect right after a restart aren't refused.
   */
  check(t: TokenSubject): string | null {
    this.prune();
    if (t.issuedAt < this.startedAt) return 'issued before this service started';
    const doc = this.documents.get(t.documentId);
    if (doc && revokedBy(doc, t)) return 'revoked for this document';
    const ws = this.workspaces.get(t.workspaceId);
    if (ws && revokedBy(ws, t)) return 'revoked for this workspace';
    return null;
  }

  private revoke(map: Map<string, Cutoffs>, key: string, userId: string | undefined, atMs: number): void {
    this.prune();
    let entry = map.get(key);
    if (!entry) {
      entry = { all: 0, users: new Map(), until: 0 };
      map.set(key, entry);
    }
    if (userId) entry.users.set(userId, Math.max(entry.users.get(userId) ?? 0, atMs));
    else entry.all = Math.max(entry.all, atMs);
    entry.until = Math.max(entry.until, Math.floor(atMs / 1000) + REVOCATION_TTL_SECONDS, nowSeconds() + REVOCATION_TTL_SECONDS);
  }

  private prune(): void {
    const t = nowSeconds();
    for (const map of [this.documents, this.workspaces]) {
      for (const [key, entry] of map) if (entry.until < t) map.delete(key);
    }
  }
}
