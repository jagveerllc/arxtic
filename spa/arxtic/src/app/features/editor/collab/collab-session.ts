import { InjectionToken, Signal, computed, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import {
  HocuspocusProvider,
  WebSocketStatus,
  type HocuspocusProviderConfiguration,
} from '@hocuspocus/provider';
import * as Y from 'yjs';
import type { CollabToken } from '../editor-api';
import type { KeptEdits } from './kept-edits';

/** Creates the Hocuspocus provider for a session. Tests provide a fake. */
export type CollabProviderFactory = (
  configuration: HocuspocusProviderConfiguration
) => HocuspocusProvider;

export const COLLAB_PROVIDER_FACTORY = new InjectionToken<CollabProviderFactory>(
  'COLLAB_PROVIDER_FACTORY',
  {
    providedIn: 'root',
    factory: () => (configuration) => new HocuspocusProvider(configuration),
  }
);

/** What the save indicator shows. */
/** `removed`: the API answered 404 for a new token, so the person no longer has access (C16.7); `denied`: collab refused. */
export type SaveState = 'connecting' | 'saving' | 'saved' | 'offline' | 'denied' | 'removed';

/** The person at this end of the connection, from the collab token's claims (CONTRACTS C6). */
export interface CollabUser {
  id: string;
  name: string;
  /** `#rrggbb`, stable per user. */
  color: string;
  /** `view` and `comment` connections: no caret, and the document can't be changed. Suggesting changes it. */
  readOnly: boolean;
}

/** Someone else with the document open. One entry per person, however many tabs they have open. */
export interface Peer extends CollabUser {
  clientId: number;
  /** Not a member of the workspace: a document was shared with them (the token's `gst`, C17). */
  guest: boolean;
}

/** A collab token's `acc` claim: the person's level on the document (C16, C17). */
export type TokenAccess = 'view' | 'comment' | 'suggest' | 'edit';

/**
 * Which Yjs document a connection syncs (C17, C18): `doc:<id>`, the full document (Comment and above), or
 * `view:<id>`, the reader document collab derives for View access (the accepted view, without comments).
 */
export type DocumentKind = 'doc' | 'view';

export function documentKind(documentName: string): DocumentKind {
  return documentName.startsWith('view:') ? 'view' : 'doc';
}

export interface CollabSessionOptions {
  /** The token the page fetched first: its `url` and `documentName` set up the connection. */
  first: CollabToken;
  /** A new token for every reconnect (the first connect uses `first`). */
  fetchToken: () => Promise<CollabToken>;
  /** Where the page is, for the WebSocket URL. */
  location: Pick<Location, 'href'>;
  /** Where edits wait on the device for a connection. */
  kept?: KeptEdits;
  /** The document got edits that had waited on the device. */
  onRestored?: () => void;
  /** Tests pass a fake; the app uses Hocuspocus's provider. */
  createProvider?: CollabProviderFactory;
  /** The first wait before reconnecting after a temporary refusal; it doubles each time, up to a minute. */
  retryDelayMs?: number;
  /** The clock (tests). */
  now?: () => number;
}

/** The page's first token is sent only while it has at least this long left; after that a fresh one is fetched. */
export const FIRST_TOKEN_MARGIN_MS = 30_000;

/** Hocuspocus's scope for a read-only connection (`view` and `comment` tokens). */
export const READ_ONLY_SCOPE = 'readonly';
/** The reason the collab service gives when it refuses because of its own trouble, not the token. */
export const UNAVAILABLE_REASON = 'unavailable';
/** The collab service closed the connection because access changed (CONTRACTS C7). */
export const ACCESS_CHANGED_CODE = 4205;
/** The collab service closed the connection for a reconnect the person needn't notice: the token expired (C7). */
export const RESUME_CODE = 4206;
/**
 * A refusal is retried once, this much later, with a fresh token, before the page says it can't connect: the page's
 * first token may have aged out on the way, and one fetched while an access change was being made is refused while
 * the next one isn't (CONTRACTS C7). That includes a page opened just after a change, not only a reconnect after a
 * server close.
 */
export const RETRY_AFTER_CLOSE_MS = 1500;
/** How long a reconnect after RESUME_CODE may take before the page shows it is offline. */
export const RESUME_GRACE_MS = 10_000;
/**
 * Closes for a change the collab service refused unapplied, as too large: a message over its limit (1009), or one
 * that would take the document past its size caps (4413). Sending it again would be refused again, so the session
 * stops and says so.
 */
export const REFUSED_CHANGE_CODES: ReadonlySet<number> = new Set([1009, 4413]);
/** The collab service is short of memory (1013): reconnect later, backing off. */
export const TRY_AGAIN_CODE = 1013;
/** The collab service refused a change it can't store (4429, C20.3): text holding a lone surrogate half. */
export const MALFORMED_TEXT_REASON = 'malformed-text';
/** ...or one that isn't a suggestion of the person's own, from someone who can only suggest (4429, C20.3). */
export const NOT_A_SUGGESTION_REASON = 'not-a-suggestion';

/** Why the collab service refused a change: too large (1009, 4413), or for the reason a 4429 gives. */
export type ChangeRefusal =
  'too-large' | typeof MALFORMED_TEXT_REASON | typeof NOT_A_SUGGESTION_REASON;
/** Refusals that pass on their own (the service's trouble, or too many connections or attempts): retried, backing off. */
const TEMPORARY_REASONS = new Set([UNAVAILABLE_REASON, 'too-many-connections', 'rate-limited']);
const MAX_RETRY_DELAY_MS = 60_000;

/** Thrown from the token function to stop a connect: the session is to be replaced ({@link CollabSession.replacement}). */
class SessionReplaced extends Error {
  constructor() {
    super('The collab session is being replaced');
  }
}

/**
 * One open document's collaboration: the Y.Doc, the Hocuspocus connection and what the page shows about it
 * (save state, people). Every (re)connect authenticates with a fresh collab token, sent in Hocuspocus's auth
 * message, never in the URL (CONTRACTS C6). The server closes a connection when its token expires; the provider
 * reconnects on its own with a new token, keeping local edits in the Y.Doc, and the page doesn't show it offline.
 *
 * A session is bound to one Y.Doc and one document name. When a reconnect needs another (C17, C18), the session stops
 * and offers the new token as its {@link replacement}, and the page builds a new session on it:
 * - a **reader** session (`view:`) never reuses its Y.Doc: collab may have rebuilt the reader document, which would
 *   merge with the old copy into duplicated text. Readers have no edits of their own, so nothing is lost.
 * - a token naming **another document**: the person's level moved between View and Comment or above.
 * - a commenter who can suggest or edit now needs an editor built with the editing extensions.
 */
export class CollabSession {
  readonly ydoc = new Y.Doc();
  readonly provider: HocuspocusProvider;
  readonly user: CollabUser;
  /** The Hocuspocus document name this session syncs (`doc:<id>` or `view:<id>`). */
  readonly documentName: string;
  readonly kind: DocumentKind;

  private readonly status = signal<WebSocketStatus>(WebSocketStatus.Connecting);
  private readonly synced = signal(false);
  private readonly everSynced = signal(false);
  private readonly unsynced = signal(0);
  private readonly denied = signal(false);
  private readonly removed = signal(false);
  private readonly readOnlyScope = signal(false);
  private readonly _tooLarge = signal(false);
  private readonly _changeRefused = signal(false);
  private readonly _refusal = signal<ChangeRefusal | null>(null);
  private readonly _busy = signal(false);
  /** Reconnecting after the server asked for it (RESUME_CODE): not shown as offline for a while. */
  private readonly resuming = signal(false);
  private resumeTimer: ReturnType<typeof setTimeout> | null = null;
  /** A refusal has been retried once since the last time the server accepted a token. */
  private retriedRefusal = false;
  private readonly _peers = signal<Peer[]>([]);
  private readonly _access = signal<TokenAccess>('view');
  private readonly _replacement = signal<CollabToken | null>(null);
  /** The Y.Doc has received something from the server: a reader session can't connect with it again. */
  private received = false;
  private pendingToken: string | null;
  private tokenError: unknown = null;
  private retryTimer: ReturnType<typeof setTimeout> | null = null;
  /** A reconnect waits for the socket to finish closing: the provider ignores `connect()` until it has. */
  private connectWhenClosed = false;
  private retries = 0;
  private destroyed = false;
  /** When the page's first token stops being usable, by this page's clock. */
  private readonly firstDeadline: number;
  private readonly now: () => number;

  /** Everyone else connected, in the order they arrived. */
  readonly peers: Signal<Peer[]> = this._peers.asReadonly();

  /** Connected and holding the server's copy, so edits reach everyone. */
  readonly live = computed(() => this.status() === WebSocketStatus.Connected && this.synced());

  readonly saveState = computed<SaveState>(() => {
    if (this.denied()) return this.removed() ? 'removed' : 'denied';
    if (this.status() !== WebSocketStatus.Connected && !(this.resuming() && this.everSynced())) {
      return this.everSynced() ? 'offline' : 'connecting';
    }
    if (!this.synced()) return this.everSynced() ? 'saving' : 'connecting';
    return this.unsynced() > 0 ? 'saving' : 'saved';
  });

  /** Changes made here that the server hasn't confirmed yet. */
  readonly hasUnsavedChanges = computed(() => this.unsynced() > 0);

  /** The changes made here are safe on this device, if not on the server. */
  readonly keptOnDevice = computed(() => !!this.options.kept?.onDevice());

  /** Text written here that isn't in the document and won't be ({@link KeptEdits.lost}). */
  readonly lost = computed(() => this.options.kept?.lost() ?? []);

  /** The first sync with the server finished: the document's content is here. */
  readonly loaded = this.everSynced.asReadonly();

  /**
   * The document is over the collab service's size limit, so it is read-only for everyone until it is smaller (a
   * restore, for example). The server says so in a stateless message.
   */
  readonly tooLarge = this._tooLarge.asReadonly();

  /**
   * The collab service refused a change as too large, unapplied: editing stops (sending it again is refused again),
   * and reloading the page drops that change.
   */
  readonly changeRefused = this._changeRefused.asReadonly();

  /** Why the change was refused, for what the page says. */
  readonly refusal = this._refusal.asReadonly();

  /** Retrying after a refusal that passes on its own: too many connections or attempts, or a busy service. */
  readonly busy = this._busy.asReadonly();

  /** The server made this connection read-only (its `readonly` scope), whatever the page expected. */
  readonly serverReadOnly = this.readOnlyScope.asReadonly();

  /** The level the latest token carries. A change means the page's idea of the person's access is out of date. */
  readonly access = this._access.asReadonly();

  /**
   * Set once this session can't go on (see the class comment): a fresh token for the session that replaces it. The
   * session has stopped connecting by then.
   */
  readonly replacement = this._replacement.asReadonly();

  /** A reader session: the reader document, read-only for everyone (C18). */
  readonly reader: boolean;

  /**
   * What this connection announces in awareness. The collab service fills in the token's ID, name and colour
   * (so nobody can appear as someone else), so only `readOnly` is sent: viewers show as viewers, and their caret is
   * never drawn.
   */
  readonly awarenessUser: { readOnly: boolean };

  constructor(private readonly options: CollabSessionOptions) {
    this.now = options.now ?? Date.now;
    this.pendingToken = options.first.token;
    this.firstDeadline = tokenDeadline(options.first, this.now());
    this.user = userFromToken(options.first.token);
    this._access.set(accessFromToken(options.first.token));
    this.documentName = options.first.documentName;
    this.kind = documentKind(this.documentName);
    this.reader = this.kind === 'view';
    this.awarenessUser = { readOnly: this.user.readOnly || this.reader };
    options.kept?.follow(this.ydoc);
    this.ydoc.on('update', (update: Uint8Array, origin: unknown) => {
      this.received = true;
      if (origin !== this.provider && !this.reader) options.kept?.add(update);
    });
    const create =
      options.createProvider ?? ((configuration) => new HocuspocusProvider(configuration));
    this.provider = create({
      url: collabUrl(options.location, options.first.url),
      name: this.documentName,
      document: this.ydoc,
      token: () => this.nextToken(),
      onStatus: ({ status }) => {
        this.status.set(status);
        if (status !== WebSocketStatus.Connected) {
          this.synced.set(false);
        } else {
          // Before other people's changes arrive, which may take the block that somebody wrote in.
          this.keepEdits();
        }
        if (
          status === WebSocketStatus.Disconnected &&
          this.connectWhenClosed &&
          !this.destroyed &&
          !this._changeRefused()
        ) {
          this.connectWhenClosed = false;
          void this.provider.connect();
        }
      },
      onSynced: ({ state }) => {
        this.synced.set(state);
        if (state) {
          this.everSynced.set(true);
          this.setResuming(false);
          if (this.user.readOnly || this.readOnlyScope()) options.kept?.withhold();
          else if (options.kept?.restore(this.ydoc) && !this.lost().length) options.onRestored?.();
        }
      },
      onUnsyncedChanges: ({ number }) => {
        this.unsynced.set(number);
        if (number === 0 && !this.user.readOnly) options.kept?.confirmed();
      },
      onAuthenticated: ({ scope }) => {
        this.denied.set(false);
        this.removed.set(false);
        this._busy.set(false);
        this.retries = 0;
        this.retriedRefusal = false;
        this.readOnlyScope.set(scope === READ_ONLY_SCOPE);
        // A new connection: the server repeats the size notice if it still applies.
        this._tooLarge.set(false);
      },
      onAuthenticationFailed: ({ reason }) => this.authenticationFailed(reason),
      onClose: ({ event }) => this.closed(event?.code, event?.reason),
      onStateless: ({ payload }) => this.stateless(payload),
      onAwarenessChange: ({ states }) =>
        this._peers.set(peersFrom(states, this.ydoc.clientID, this.user.id)),
    });
    this.provider.setAwarenessField('user', this.awarenessUser);
  }

  /** Connects again after the server refused the connection (the banner's "Try again"). */
  retry(): void {
    if (this.destroyed || this._changeRefused()) return;
    this.denied.set(false);
    this.removed.set(false);
    this.retries = 0;
    this.reconnect(0);
  }

  /** Keeps unconfirmed edits on the device at once: the page may be about to close. */
  keepEdits(): void {
    if (this.hasUnsavedChanges()) this.options.kept?.keep();
  }

  dismissLost(): void {
    this.options.kept?.dismissLost();
  }

  destroy(): void {
    this.destroyed = true;
    if (this.resumeTimer) clearTimeout(this.resumeTimer);
    if (this.retryTimer) {
      clearTimeout(this.retryTimer);
    }
    this.setResuming(false);
    this.keepEdits();
    this.provider.destroy();
    this.ydoc.destroy();
  }

  /**
   * The token for this connect: the page's first one while it's fresh (it's minutes old if the first connect
   * waited, offline or with the collab service down), otherwise a new one from the API.
   */
  private async nextToken(): Promise<string> {
    const pending = this.pendingToken;
    this.pendingToken = null;
    this.tokenError = null;
    if (this._replacement()) throw new SessionReplaced();
    if (pending && this.firstDeadline - this.now() > FIRST_TOKEN_MARGIN_MS) return pending;
    let token: CollabToken;
    try {
      token = await this.options.fetchToken();
    } catch (error) {
      this.tokenError = error;
      throw error;
    }
    const access = accessFromToken(token.token);
    if (
      token.documentName !== this.documentName ||
      (this.reader && this.received) ||
      (this.user.readOnly && writes(access))
    ) {
      // Not with this Y.Doc: the page builds a new session on this token (it's fresh, so it's used as it is).
      this.setResuming(true);
      this._replacement.set(token);
      throw new SessionReplaced();
    }
    this._access.set(access);
    return token.token;
  }

  /**
   * The server refused the connection, or no token could be fetched. Trouble on the way (a network or server error
   * fetching the token, or the collab service answering `unavailable`) is temporary: reconnect later, waiting twice
   * as long each time. Anything else (no access any more, the document deleted) needs the person.
   */
  private authenticationFailed(reason: string): void {
    const error = this.tokenError;
    this.tokenError = null;
    this.provider.disconnect();
    // Stopped on purpose: the page is replacing this session.
    if (this._replacement()) return;
    // The API says the document is gone for this person (a share revoked, a guest removed): final, at once. The
    // retry below is for collab refusing a token issued in the same moment as an access change.
    if (error instanceof HttpErrorResponse && error.status === 404) {
      this.setResuming(false);
      this.readOnlyScope.set(true);
      this.removed.set(true);
      this.denied.set(true);
      return;
    }
    const temporary =
      TEMPORARY_REASONS.has(reason) ||
      (error instanceof HttpErrorResponse &&
        (error.status === 0 || error.status === 429 || error.status >= 500));
    // One more try, a little later and with a fresh token, before telling the person (RETRY_AFTER_CLOSE_MS).
    if (!temporary && !this.retriedRefusal) {
      this.retriedRefusal = true;
      this.reconnect(RETRY_AFTER_CLOSE_MS);
      return;
    }
    this.setResuming(false);
    if (!temporary) {
      // Don't accept edits that cannot sync. A successful retry sets the scope again.
      this.readOnlyScope.set(true);
      this.denied.set(true);
      return;
    }
    this._busy.set(
      reason === 'too-many-connections' ||
        reason === 'rate-limited' ||
        (error instanceof HttpErrorResponse && error.status === 429)
    );
    const delay = Math.min(
      (this.options.retryDelayMs ?? 2000) * 2 ** this.retries,
      MAX_RETRY_DELAY_MS
    );
    this.retries++;
    this.reconnect(delay);
  }

  /** The connection closed. The server's own closes (C7 close codes) are followed by a reconnect with a fresh token. */
  private closed(code: number | undefined, reason?: string): void {
    const refusal =
      code !== undefined && REFUSED_CHANGE_CODES.has(code)
        ? 'too-large'
        : code === 4429 && (reason === MALFORMED_TEXT_REASON || reason === NOT_A_SUGGESTION_REASON)
          ? reason
          : null;
    if (refusal) {
      // The provider would reconnect and send the same change again: stop here.
      this._refusal.set(refusal);
      this._changeRefused.set(true);
      this.options.kept?.refused();
      this.setResuming(false);
      if (this.retryTimer) clearTimeout(this.retryTimer);
      this.provider.disconnect();
      return;
    }
    if (code === TRY_AGAIN_CODE) {
      this._busy.set(true);
      this.provider.disconnect();
      const delay = Math.min(
        (this.options.retryDelayMs ?? 2000) * 2 ** this.retries,
        MAX_RETRY_DELAY_MS
      );
      this.retries++;
      this.reconnect(delay);
      return;
    }
    if (code === RESUME_CODE) this.setResuming(true);
  }

  /** A stateless message from the collab service: only the size notice for now (CONTRACTS C7). */
  private stateless(payload: string): void {
    try {
      const message = JSON.parse(payload) as { type?: unknown; reason?: unknown };
      if (message.type === 'read-only' && message.reason === 'too-large') this._tooLarge.set(true);
    } catch {
      // Not ours.
    }
  }

  private setResuming(on: boolean): void {
    if (this.resumeTimer) clearTimeout(this.resumeTimer);
    this.resumeTimer = on ? setTimeout(() => this.setResuming(false), RESUME_GRACE_MS) : null;
    this.resuming.set(on);
  }

  /** Connects again after `delayMs`, once the socket the provider was told to drop has closed. */
  private reconnect(delayMs: number): void {
    if (this.retryTimer) clearTimeout(this.retryTimer);
    const go = () => {
      this.retryTimer = null;
      if (this.destroyed || this._changeRefused()) return;
      if (this.status() === WebSocketStatus.Disconnected) {
        void this.provider.connect();
      } else {
        this.connectWhenClosed = true;
      }
    };
    if (delayMs <= 0) {
      go();
    } else {
      this.retryTimer = setTimeout(go, delayMs);
    }
  }
}

/**
 * When a token stops being usable, by this page's clock: the earlier of its `expiresAt` and its lifetime
 * (`exp − iat`, both on the API's clock) counted from when the page received it. Either alone can mislead: a clock
 * here that runs behind makes `expiresAt` look far off, and a token that was old when it arrived has its lifetime
 * used up. Taking the earlier costs at most one extra token request when this clock runs ahead.
 */
export function tokenDeadline(token: CollabToken, receivedAt: number): number {
  const claims = tokenClaims(token.token);
  const exp = claims['exp'];
  const iat = claims['iat'];
  const byLifetime =
    typeof exp === 'number' && typeof iat === 'number' && exp > iat
      ? receivedAt + (exp - iat) * 1000
      : Infinity;
  const expiresAt = Date.parse(token.expiresAt);
  const deadline = Math.min(byLifetime, Number.isFinite(expiresAt) ? expiresAt : Infinity);
  return Number.isFinite(deadline) ? deadline : receivedAt;
}

/** The WebSocket URL for the token's `url` (`/collab`): same host, `ws:` or `wss:` like the page. */
export function collabUrl(location: Pick<Location, 'href'>, path: string): string {
  const url = new URL(path, location.href);
  url.protocol = url.protocol === 'https:' || url.protocol === 'wss:' ? 'wss:' : 'ws:';
  url.hash = '';
  return url.toString();
}

/** The token's payload, read without checking the signature (the server checks it); `{}` when it can't be read. */
export function tokenClaims(token: string): Record<string, unknown> {
  try {
    const payload = token.split('.')[1] ?? '';
    const json = atob(payload.replace(/-/g, '+').replace(/_/g, '/'));
    const bytes = Uint8Array.from(json, (c) => c.charCodeAt(0));
    const parsed: unknown = JSON.parse(new TextDecoder().decode(bytes));
    return parsed && typeof parsed === 'object' && !Array.isArray(parsed)
      ? (parsed as Record<string, unknown>)
      : {};
  } catch {
    return {};
  }
}

/**
 * Who the token is for. The token is the API's own (signed for the collab service); the page only reads the
 * display claims. Anything missing or malformed falls back to something harmless.
 */
export function accessFromToken(token: string): TokenAccess {
  const acc = tokenClaims(token)['acc'];
  return acc === 'edit' || acc === 'suggest' || acc === 'comment' ? acc : 'view';
}

/** Whether a connection with this level changes the document: itself, or with suggestions. */
export function writes(access: TokenAccess): boolean {
  return access === 'edit' || access === 'suggest';
}

export function userFromToken(token: string): CollabUser {
  const claims = tokenClaims(token);
  const text = (value: unknown) => (typeof value === 'string' ? value : '');
  const color = text(claims['color']);
  return {
    id: text(claims['sub']),
    name: text(claims['name']) || $localize`Someone`,
    color: /^#[0-9a-f]{6}$/i.test(color) ? color : '#7c889b',
    readOnly: !writes(accessFromToken(token)),
  };
}

/**
 * Other people from the awareness states: one per user, without this connection or this user's other tabs, ignoring
 * malformed entries.
 */
export function peersFrom(
  states: { clientId: number; [key: string]: unknown }[],
  ownClientId: number,
  ownUserId = ''
): Peer[] {
  const peers: Peer[] = [];
  const seen = new Set<string>(ownUserId ? [ownUserId] : []);
  for (const state of states) {
    const user = state['user'] as Partial<CollabUser> | undefined;
    if (
      state.clientId === ownClientId ||
      !user ||
      typeof user !== 'object' ||
      typeof user.name !== 'string'
    ) {
      continue;
    }
    const id = typeof user.id === 'string' && user.id ? user.id : `client-${state.clientId}`;
    if (seen.has(id)) {
      continue;
    }
    seen.add(id);
    peers.push({
      clientId: state.clientId,
      id,
      name: user.name || $localize`Someone`,
      color:
        typeof user.color === 'string' && /^#[0-9a-f]{6}$/i.test(user.color)
          ? user.color
          : '#7c889b',
      readOnly: user.readOnly === true,
      guest: (user as { guest?: unknown }).guest === true,
    });
  }
  return peers;
}
