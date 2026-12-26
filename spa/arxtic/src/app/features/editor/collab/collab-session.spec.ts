import { signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import * as Y from 'yjs';
import { fakeProviders, testToken, type FakeProvider } from '../testing';
import {
  ACCESS_CHANGED_CODE,
  CollabSession,
  accessFromToken,
  documentKind,
  RESUME_CODE,
  RESUME_GRACE_MS,
  RETRY_AFTER_CLOSE_MS,
  TRY_AGAIN_CODE,
  collabUrl,
  peersFrom,
  tokenDeadline,
  userFromToken,
} from './collab-session';
import type { KeptEdits } from './kept-edits';

function session(
  options: {
    fetchToken?: () => Promise<ReturnType<typeof testToken>>;
    claims?: Record<string, unknown>;
    now?: () => number;
    first?: ReturnType<typeof testToken>;
    kept?: KeptEdits;
    onRestored?: () => void;
  } = {}
) {
  const { factory, created } = fakeProviders();
  const fetchToken = vi.fn(
    options.fetchToken ?? (() => Promise.resolve(testToken({}, { token: 'fresh' })))
  );
  const first = options.first ?? testToken(options.claims);
  const s = new CollabSession({
    first,
    fetchToken,
    location: { href: 'https://arxtic.test/w/acme/d/d1' },
    createProvider: factory,
    retryDelayMs: 10,
    now: options.now,
    kept: options.kept,
    onRestored: options.onRestored,
  });
  return { session: s, provider: created[0] as FakeProvider, fetchToken, first };
}

describe('collabUrl', () => {
  it("builds the WebSocket URL from the page's origin and the token's path", () => {
    expect(collabUrl({ href: 'https://arxtic.test/w/acme/d/1#x' }, '/collab')).toBe(
      'wss://arxtic.test/collab'
    );
    expect(collabUrl({ href: 'http://localhost:4200/w/acme' }, '/collab')).toBe(
      'ws://localhost:4200/collab'
    );
  });
});

describe('userFromToken', () => {
  it("reads the display claims and the access level from the token's payload", () => {
    expect(
      userFromToken(
        testToken({ sub: 'u1', name: 'Grace Hopper', color: '#123abc', acc: 'edit' }).token
      )
    ).toEqual({
      id: 'u1',
      name: 'Grace Hopper',
      color: '#123abc',
      readOnly: false,
    });
    expect(userFromToken(testToken({ acc: 'view' }).token).readOnly).toBe(true);
    expect(userFromToken(testToken({ acc: 'comment' }).token).readOnly).toBe(true);
    expect(userFromToken(testToken({ acc: 'suggest' }).token).readOnly).toBe(false);
  });

  it('decodes names in any script', () => {
    expect(userFromToken(testToken({ name: 'Zoë 李' }).token).name).toBe('Zoë 李');
  });

  it('falls back to harmless values for a malformed token or claims', () => {
    expect(userFromToken('not-a-jwt')).toEqual({
      id: '',
      name: 'Someone',
      color: '#7c889b',
      readOnly: true,
    });
    const odd = userFromToken(
      testToken({ name: 42, color: 'red; background: url(x)', acc: 'admin' }).token
    );
    expect(odd).toMatchObject({ name: 'Someone', color: '#7c889b', readOnly: true });
  });
});

describe('peersFrom', () => {
  const user = (id: string, extra: Record<string, unknown> = {}) => ({
    id,
    name: id.toUpperCase(),
    color: '#112233',
    ...extra,
  });

  it('lists everyone else once, without this connection or this user’s other tabs', () => {
    const peers = peersFrom(
      [
        { clientId: 1, user: user('me') },
        { clientId: 2, user: user('bo') },
        { clientId: 3, user: user('bo') },
        { clientId: 4, user: user('me') },
        { clientId: 5, user: user('cy', { readOnly: true }) },
      ],
      1,
      'me'
    );
    expect(peers.map((p) => [p.id, p.clientId, p.readOnly])).toEqual([
      ['bo', 2, false],
      ['cy', 5, true],
    ]);
  });

  it('ignores states without a user and cleans up bad colours', () => {
    const peers = peersFrom(
      [
        { clientId: 2 },
        { clientId: 3, user: 'x' },
        { clientId: 4, user: { name: 'Dee', color: 'javascript:1' } },
      ],
      1
    );
    expect(peers).toEqual([
      { clientId: 4, id: 'client-4', name: 'Dee', color: '#7c889b', readOnly: false, guest: false },
    ]);
  });

  it('marks guests, as the collab service says from their token (C17 `gst`)', () => {
    const peers = peersFrom(
      [
        {
          clientId: 2,
          user: { id: 'u2', name: 'Gil', color: '#112233', readOnly: true, guest: true },
        },
        { clientId: 3, user: { id: 'u3', name: 'Mo', color: '#112233', guest: 'yes' } },
      ],
      1
    );
    expect(peers.map((p) => [p.name, p.guest, p.readOnly])).toEqual([
      ['Gil', true, true],
      ['Mo', false, false],
    ]);
  });
});

describe('documentKind and accessFromToken', () => {
  it('tells the reader document from the full one (C17, C18)', () => {
    expect(documentKind('view:d1')).toBe('view');
    expect(documentKind('doc:d1')).toBe('doc');
  });

  it("reads the token's level, view when it can't be read", () => {
    expect(accessFromToken(testToken({ acc: 'edit' }).token)).toBe('edit');
    expect(accessFromToken(testToken({ acc: 'suggest' }).token)).toBe('suggest');
    expect(accessFromToken(testToken({ acc: 'comment' }).token)).toBe('comment');
    expect(accessFromToken(testToken({ acc: 'admin' }).token)).toBe('view');
    expect(accessFromToken('not a token')).toBe('view');
  });
});

describe('CollabSession: reader sessions and replacement (C17, C18)', () => {
  const viewToken = (token = 'first') =>
    testToken({ acc: 'view' }, { token, documentName: 'view:d1' });
  /** What the server sends a reader: the reader document's content. */
  const receive = (provider: FakeProvider) =>
    provider.document.getXmlFragment('default').insert(0, [new Y.XmlElement('paragraph')]);

  it('connects a reader to the reader document, read-only', async () => {
    const { session: s, provider } = session({ first: viewToken() });
    expect(provider.configuration.name).toBe('view:d1');
    expect(s.kind).toBe('view');
    expect(s.reader).toBe(true);
    expect(s.access()).toBe('view');
    expect(provider.awareness.getLocalState()?.['user']).toEqual({ readOnly: true });
    expect(await provider.open('readonly')).toBe('first');
    s.destroy();
  });

  it('never reconnects a reader with the Y.Doc it has: it offers a fresh token for a new session instead', async () => {
    const fresh = viewToken('fresh');
    const {
      session: s,
      provider,
      fetchToken,
    } = session({ first: viewToken(), fetchToken: () => Promise.resolve(fresh) });
    await provider.open('readonly');
    receive(provider);
    // The reader document was rebuilt (or the token expired, or the network dropped): the provider reconnects.
    provider.close(4206, 'reader-rebuilt');
    await expect(provider.token()).rejects.toThrow('replaced');
    expect(fetchToken).toHaveBeenCalledTimes(1);
    expect(s.replacement()).toBe(fresh);
    // The provider reports the stopped connect as a refusal: nothing is retried, nothing is shown.
    provider.authenticationFailed('Failed to get token during sendToken()');
    expect(s.saveState()).not.toBe('denied');
    expect(s.saveState()).not.toBe('offline');
    expect(provider.disconnects).toBeGreaterThan(0);
    // It never connects again.
    await expect(provider.token()).rejects.toThrow('replaced');
    expect(fetchToken).toHaveBeenCalledTimes(1);
    s.destroy();
  });

  it('retries a reader that has received nothing yet with the same Y.Doc, as any session', async () => {
    vi.useFakeTimers();
    try {
      const { session: s, provider } = session({
        first: viewToken(),
        fetchToken: () => Promise.resolve(viewToken('fresh')),
      });
      await expect(provider.token()).resolves.toBe('first');
      provider.authenticationFailed('permission-denied');
      provider.status('disconnected');
      vi.advanceTimersByTime(RETRY_AFTER_CLOSE_MS);
      expect(provider.connects).toBe(1);
      await expect(provider.token()).resolves.toBe('fresh');
      expect(s.replacement()).toBeNull();
      s.destroy();
    } finally {
      vi.useRealTimers();
    }
  });

  it('a reader whose token can no longer be fetched is told access was removed, with no new session', async () => {
    vi.useFakeTimers();
    try {
      const gone = new HttpErrorResponse({ status: 404 });
      const { session: s, provider } = session({
        first: viewToken(),
        fetchToken: () => Promise.reject(gone),
      });
      await provider.open('readonly');
      receive(provider);
      provider.close(ACCESS_CHANGED_CODE, 'access-changed');
      await expect(provider.token()).rejects.toBe(gone);
      provider.authenticationFailed('Failed to get token');
      expect(s.saveState()).toBe('removed');
      expect(s.replacement()).toBeNull();
      s.destroy();
    } finally {
      vi.useRealTimers();
    }
  });

  it('offers a replacement when a reconnect token names another document: the level changed (C17)', async () => {
    const demoted = viewToken('demoted');
    const { session: s, provider } = session({ fetchToken: () => Promise.resolve(demoted) });
    await provider.open();
    provider.unsynced(0);
    provider.close(ACCESS_CHANGED_CODE, 'access-changed');
    await expect(provider.token()).rejects.toThrow('replaced');
    expect(s.replacement()).toBe(demoted);
    s.destroy();
  });

  it.each(['suggest', 'edit'])(
    'replaces a commenter’s editor on promotion to %s so it has the editing extensions',
    async (acc) => {
      const writing = testToken({ acc });
      const { session: s, provider } = session({
        first: testToken({ acc: 'comment' }),
        fetchToken: () => Promise.resolve(writing),
      });
      await provider.open('readonly');
      provider.close(ACCESS_CHANGED_CODE, 'access-changed');
      await expect(provider.token()).rejects.toThrow('replaced');
      expect(s.replacement()).toBe(writing);
      s.destroy();
    }
  );

  it('keeps the session when the level drops from Edit to Comment, and says so', async () => {
    const commenting = testToken({ acc: 'comment' });
    const { session: s, provider } = session({ fetchToken: () => Promise.resolve(commenting) });
    await provider.open();
    expect(s.access()).toBe('edit');
    provider.close(ACCESS_CHANGED_CODE, 'access-changed');
    await expect(provider.token()).resolves.toBe(commenting.token);
    expect(s.access()).toBe('comment');
    expect(s.replacement()).toBeNull();
    s.destroy();
  });
});

describe('CollabSession', () => {
  it('connects to the document with the first token, then fetches a fresh one for every reconnect', async () => {
    const { session: s, provider, fetchToken, first } = session();
    expect((provider.configuration as { url?: string }).url).toBe('wss://arxtic.test/collab');
    expect(provider.configuration.name).toBe('doc:d1');

    expect(await provider.open()).toBe(first.token);
    expect(fetchToken).not.toHaveBeenCalled();
    provider.status('disconnected');
    expect(await provider.open()).toBe('fresh');
    expect(fetchToken).toHaveBeenCalledTimes(1);
    s.destroy();
    expect(provider.destroyed).toBe(true);
  });

  it('announces only whether it is read-only (the server adds the name and colour from the token)', () => {
    const { session: s, provider } = session({
      claims: { sub: 'u7', name: 'Ada', color: '#00ff00' },
    });
    expect(provider.awareness.getLocalState()?.['user']).toEqual({ readOnly: false });
    expect(s.user).toMatchObject({ id: 'u7', name: 'Ada', color: '#00ff00' });
    provider.peers([
      { clientId: provider.document.clientID, user: { id: 'u7', name: 'Ada' } },
      { clientId: 99, user: { id: 'u8', name: 'Bo', color: '#0000ff' } },
    ]);
    expect(s.peers().map((p) => p.name)).toEqual(['Bo']);
    s.destroy();
  });

  it('goes from connecting to saved, saving while changes are on their way, offline when the connection drops', async () => {
    const { session: s, provider } = session();
    expect(s.saveState()).toBe('connecting');
    expect(s.loaded()).toBe(false);

    await provider.open();
    expect(s.saveState()).toBe('saved');
    expect(s.loaded()).toBe(true);
    expect(s.live()).toBe(true);

    provider.unsynced(2);
    expect(s.saveState()).toBe('saving');
    expect(s.hasUnsavedChanges()).toBe(true);
    provider.unsynced(0);
    expect(s.saveState()).toBe('saved');

    provider.status('disconnected');
    expect(s.saveState()).toBe('offline');
    expect(s.live()).toBe(false);
    provider.status('connected');
    expect(s.saveState()).toBe('saving');
    provider.sync();
    expect(s.saveState()).toBe('saved');
    s.destroy();
  });

  it('stops and waits for the person when the server refuses the connection, after one retry', () => {
    const { session: s, provider } = session();
    provider.authenticationFailed();
    expect(s.saveState()).not.toBe('denied');
    provider.authenticationFailed();
    expect(s.saveState()).toBe('denied');
    expect(provider.disconnects).toBe(2);
    provider.status('disconnected');

    s.retry();
    expect(s.saveState()).not.toBe('denied');
    expect(provider.connects).toBe(1);
    s.destroy();
  });

  it('retries on its own when a token could not be fetched for network or server reasons', async () => {
    vi.useFakeTimers();
    try {
      const { session: s, provider } = session({
        fetchToken: () => Promise.reject(new HttpErrorResponse({ status: 503 })),
      });
      await provider.open();
      provider.status('disconnected');
      await expect(provider.token()).rejects.toBeInstanceOf(HttpErrorResponse);
      provider.authenticationFailed('Failed to get token');
      expect(s.saveState()).not.toBe('denied');
      expect(provider.connects).toBe(0);
      vi.advanceTimersByTime(10);
      expect(provider.connects).toBe(1);
      s.destroy();
    } finally {
      vi.useRealTimers();
    }
  });

  it('backs off and retries when the collab service is unavailable, and starts over once it connects', async () => {
    vi.useFakeTimers();
    try {
      const { session: s, provider } = session();
      // Each refusal is followed by the server closing the socket.
      const refuse = () => {
        provider.authenticationFailed('unavailable');
        provider.status('disconnected');
      };
      refuse();
      expect(s.saveState()).not.toBe('denied');
      vi.advanceTimersByTime(9);
      expect(provider.connects).toBe(0);
      vi.advanceTimersByTime(1);
      expect(provider.connects).toBe(1);

      refuse();
      vi.advanceTimersByTime(10);
      expect(provider.connects).toBe(1);
      vi.advanceTimersByTime(10);
      expect(provider.connects).toBe(2);

      await provider.open();
      refuse();
      vi.advanceTimersByTime(10);
      expect(provider.connects).toBe(3);
      s.destroy();
    } finally {
      vi.useRealTimers();
    }
  });

  it("follows the server's read-only scope", async () => {
    const { session: s, provider } = session();
    await provider.open('readonly');
    expect(s.serverReadOnly()).toBe(true);
    s.destroy();
  });

  it("sends the page's first token only while it is fresh; a first connect that waited fetches a new one", async () => {
    let clock = Date.now();
    const late = session({ now: () => clock });
    clock += 14 * 60_000 + 31_000; // 29 s left of 15 minutes: too close
    expect(await late.provider.token()).toBe('fresh');
    expect(late.fetchToken).toHaveBeenCalledTimes(1);
    late.session.destroy();

    clock = Date.now();
    const soon = session({ now: () => clock });
    clock += 10 * 60_000;
    expect(await soon.provider.token()).toBe(soon.first.token);
    expect(soon.fetchToken).not.toHaveBeenCalled();
    soon.session.destroy();
  });

  it('takes the earlier of expiresAt and the lifetime counted from arrival', () => {
    const received = Date.parse('2026-11-05T10:00:00Z');
    // A clock here that runs behind: expiresAt looks far off, the lifetime still counts.
    expect(
      tokenDeadline(
        testToken({ iat: 1000, exp: 1900 }, { expiresAt: '2026-11-05T11:00:00Z' }),
        received
      )
    ).toBe(received + 900_000);
    // A token that was old when it arrived: expiresAt has passed.
    expect(
      tokenDeadline(
        testToken({ iat: 1000, exp: 1900 }, { expiresAt: '2026-11-05T09:58:20Z' }),
        received
      )
    ).toBe(Date.parse('2026-11-05T09:58:20Z'));
    // Without the claims, expiresAt; without either, now (fetch a fresh one).
    expect(
      tokenDeadline(
        testToken({ iat: 'x', exp: null }, { expiresAt: '2026-11-05T10:05:00Z' }),
        received
      )
    ).toBe(Date.parse('2026-11-05T10:05:00Z'));
    expect(tokenDeadline(testToken({ iat: 'x', exp: null }, { expiresAt: 'soon' }), received)).toBe(
      received
    );
  });

  it('fetches a fresh token at once when the first one arrived already expired', async () => {
    const {
      session: s,
      provider,
      fetchToken,
    } = session({
      first: testToken({}, { expiresAt: new Date(Date.now() - 100_000).toISOString() }),
    });
    expect(await provider.token()).toBe('fresh');
    expect(fetchToken).toHaveBeenCalledTimes(1);
    s.destroy();
  });

  it("tries once more, 1.5 s later with a fresh token, when a page's first token is refused (opened just after an access change)", async () => {
    vi.useFakeTimers();
    try {
      const { session: s, provider, fetchToken, first } = session();
      expect(await provider.token()).toBe(first.token);
      // Fetched while the change was being made: refused, while the next one isn't.
      provider.authenticationFailed('permission-denied');
      expect(s.saveState()).not.toBe('denied');
      // The provider ignores connect() until the socket has closed, and the retry waits a moment.
      provider.status('disconnected');
      vi.advanceTimersByTime(RETRY_AFTER_CLOSE_MS - 1);
      expect(provider.connects).toBe(0);
      vi.advanceTimersByTime(1);
      expect(provider.connects).toBe(1);

      expect(await provider.token()).toBe('fresh');
      expect(fetchToken).toHaveBeenCalledTimes(1);
      // Accepted: the next refusal gets its own retry. Refused again: the page says it can't connect.
      provider.authenticationFailed('permission-denied');
      expect(s.saveState()).toBe('denied');
      s.destroy();
    } finally {
      vi.useRealTimers();
    }
  });

  it('gives every refusal after a connection its own retry', async () => {
    vi.useFakeTimers();
    try {
      const { session: s, provider } = session();
      await provider.open();
      provider.status('disconnected');
      provider.authenticationFailed('permission-denied');
      vi.advanceTimersByTime(RETRY_AFTER_CLOSE_MS);
      await provider.open();
      provider.status('disconnected');
      provider.authenticationFailed('permission-denied');
      expect(s.saveState()).not.toBe('denied');
      s.destroy();
    } finally {
      vi.useRealTimers();
    }
  });

  it('reconnects without showing offline when the server closes for an expired token, keeping local edits', async () => {
    vi.useFakeTimers();
    try {
      const { session: s, provider, fetchToken } = session();
      await provider.open();
      provider.unsynced(1);
      provider.close(RESUME_CODE, 'token-expired');
      expect(s.saveState()).toBe('saving');
      expect(s.hasUnsavedChanges()).toBe(true);
      // The provider reconnects on its own, with a fresh token.
      const reopened = provider.open();
      await vi.advanceTimersByTimeAsync(0);
      expect(await reopened).toBe('fresh');
      expect(fetchToken).toHaveBeenCalledTimes(1);
      provider.unsynced(0);
      expect(s.saveState()).toBe('saved');

      // A reconnect that doesn't come back in time shows as offline after all.
      provider.close(RESUME_CODE, 'token-expired');
      expect(s.saveState()).toBe('saving');
      vi.advanceTimersByTime(RESUME_GRACE_MS);
      expect(s.saveState()).toBe('offline');
      // Any other drop is offline at once.
      await provider.open();
      provider.close(1006);
      expect(s.saveState()).toBe('offline');
      s.destroy();
    } finally {
      vi.useRealTimers();
    }
  });

  it('tries again a second later when a reconnect after an access change is refused, then waits for the person', async () => {
    vi.useFakeTimers();
    try {
      const { session: s, provider, fetchToken } = session();
      await provider.open();
      provider.close(ACCESS_CHANGED_CODE, 'access-changed');
      await expect(provider.token()).resolves.toBe('fresh');
      // A token from the same second as the change is refused once.
      provider.authenticationFailed('permission-denied');
      expect(s.saveState()).not.toBe('denied');
      vi.advanceTimersByTime(RETRY_AFTER_CLOSE_MS - 1);
      expect(provider.connects).toBe(0);
      vi.advanceTimersByTime(1);
      expect(provider.connects).toBe(1);
      await provider.token();
      expect(fetchToken).toHaveBeenCalledTimes(2);
      provider.authenticationFailed('permission-denied');
      expect(s.saveState()).toBe('denied');
      s.destroy();
    } finally {
      vi.useRealTimers();
    }
  });

  it("goes read-only when the server says the document is too large, until a connection where it isn't", async () => {
    const { session: s, provider } = session();
    await provider.open();
    expect(s.tooLarge()).toBe(false);
    provider.stateless('not json');
    provider.stateless(JSON.stringify({ type: 'something-else' }));
    expect(s.tooLarge()).toBe(false);
    provider.stateless(
      JSON.stringify({ type: 'read-only', reason: 'too-large', maxBlocks: 20000 })
    );
    expect(s.tooLarge()).toBe(true);
    // Under the limit again, the server closes the connection; the next one starts editable.
    provider.close(RESUME_CODE, 'document-editable');
    await provider.open();
    expect(s.tooLarge()).toBe(false);
    s.destroy();
  });

  it('stops, and says so, when a change is refused as too large (1009, 4413), instead of sending it again', async () => {
    for (const code of [1009, 4413]) {
      const { session: s, provider } = session();
      await provider.open();
      const disconnects = provider.disconnects;
      provider.close(code);
      expect(s.changeRefused()).toBe(true);
      expect(s.refusal()).toBe('too-large');
      expect(provider.disconnects).toBe(disconnects + 1);
      s.retry();
      expect(provider.connects).toBe(0);
      s.destroy();
    }
  });

  it('stops, and says why, when collab can never take a change (4429), but not for other 4429s', async () => {
    for (const reason of ['malformed-text', 'not-a-suggestion']) {
      const refused = session();
      await refused.provider.open();
      refused.provider.close(4429, reason);
      expect(refused.session.changeRefused()).toBe(true);
      expect(refused.session.refusal()).toBe(reason);
      refused.session.destroy();
    }

    const limited = session();
    await limited.provider.open();
    limited.provider.close(4429, 'forged-marks');
    expect(limited.session.changeRefused()).toBe(false);
    limited.session.destroy();
  });

  it('backs off and retries when the service is short of memory (1013)', async () => {
    vi.useFakeTimers();
    try {
      const { session: s, provider } = session();
      await provider.open();
      provider.close(TRY_AGAIN_CODE);
      expect(s.busy()).toBe(true);
      expect(s.changeRefused()).toBe(false);
      vi.advanceTimersByTime(10);
      expect(provider.connects).toBe(1);
      await provider.open();
      expect(s.busy()).toBe(false);
      s.destroy();
    } finally {
      vi.useRealTimers();
    }
  });

  it('retries too many connections or attempts, and a 429 for the token, with backoff and a message, not as lost access', async () => {
    vi.useFakeTimers();
    try {
      let refuse = true;
      const { session: s, provider } = session({
        fetchToken: () =>
          refuse
            ? Promise.reject(new HttpErrorResponse({ status: 429 }))
            : Promise.resolve(testToken({}, { token: 'fresh' })),
      });
      await provider.open();
      for (const reason of ['too-many-connections', 'rate-limited']) {
        provider.status('disconnected');
        provider.authenticationFailed(reason);
        expect(s.saveState()).not.toBe('denied');
        expect(s.busy()).toBe(true);
      }
      provider.status('disconnected');
      await expect(provider.token()).rejects.toBeInstanceOf(HttpErrorResponse);
      provider.authenticationFailed('Failed to get token');
      expect(s.saveState()).not.toBe('denied');
      expect(s.busy()).toBe(true);
      vi.advanceTimersByTime(60_000);
      expect(provider.connects).toBeGreaterThan(0);
      refuse = false;
      await provider.open();
      expect(s.busy()).toBe(false);
      s.destroy();
    } finally {
      vi.useRealTimers();
    }
  });

  it('says access was removed at once when the token route answers 404 (no retry: the API is the judge)', async () => {
    vi.useFakeTimers();
    try {
      const {
        session: s,
        provider,
        fetchToken,
      } = session({
        fetchToken: () => Promise.reject(new HttpErrorResponse({ status: 404 })),
      });
      await provider.open();
      provider.close(ACCESS_CHANGED_CODE, 'access-changed');
      await expect(provider.token()).rejects.toBeInstanceOf(HttpErrorResponse);
      provider.authenticationFailed('Failed to get token');
      expect(s.saveState()).toBe('removed');
      vi.advanceTimersByTime(RETRY_AFTER_CLOSE_MS * 2);
      expect(provider.connects).toBe(0);
      expect(fetchToken).toHaveBeenCalledTimes(1);
      // "Try again" asks once more; access back, the notice goes.
      s.retry();
      expect(s.saveState()).not.toBe('removed');
      s.destroy();
    } finally {
      vi.useRealTimers();
    }
  });

  it('keeps the one retry for a refused token from a fetch that worked (an access change in the same moment)', async () => {
    vi.useFakeTimers();
    try {
      const { session: s, provider } = session();
      await provider.open();
      provider.close(ACCESS_CHANGED_CODE, 'access-changed');
      await provider.token();
      provider.authenticationFailed('permission-denied');
      expect(s.saveState()).not.toBe('denied');
      provider.status('disconnected');
      vi.advanceTimersByTime(RETRY_AFTER_CLOSE_MS);
      expect(provider.connects).toBe(1);
      await provider.token();
      provider.authenticationFailed('permission-denied');
      expect(s.saveState()).toBe('denied');
      s.destroy();
    } finally {
      vi.useRealTimers();
    }
  });
});

describe('edits kept on the device', () => {
  const kept = () => ({
    add: vi.fn(),
    keep: vi.fn(),
    restore: vi.fn(() => true),
    confirmed: vi.fn(),
    refused: vi.fn(),
    withhold: vi.fn(),
    follow: vi.fn(),
    onDevice: signal(false),
    lost: signal<string[]>([]),
  });
  type Kept = ReturnType<typeof kept>;
  const as = (value: Kept) => value as unknown as KeptEdits;

  it('hears of edits made here, and of the server having them', async () => {
    const edits = kept();
    const { session: s, provider } = session({ kept: as(edits) });
    await provider.open();
    s.ydoc.getText('t').insert(0, 'mine');
    expect(edits.add).toHaveBeenCalledTimes(1);
    const other = new Y.Doc();
    other.getText('t').insert(0, 'theirs');
    Y.applyUpdate(s.ydoc, Y.encodeStateAsUpdate(other), provider);
    expect(edits.add, "not of other people's").toHaveBeenCalledTimes(1);

    provider.unsynced(1);
    expect(edits.confirmed).not.toHaveBeenCalled();
    provider.unsynced(0);
    expect(edits.confirmed).toHaveBeenCalledTimes(1);
  });

  it('adds what waited on the device once the document is here, and says so', async () => {
    const edits = kept();
    const onRestored = vi.fn();
    const { session: s, provider } = session({ kept: as(edits), onRestored });
    expect(edits.restore).not.toHaveBeenCalled();
    await provider.open();
    expect(edits.restore).toHaveBeenCalledWith(s.ydoc);
    expect(onRestored).toHaveBeenCalledTimes(1);
  });

  it('shows them, and leaves them on the device, while the person may only read', async () => {
    const edits = kept();
    const { provider } = session({ kept: as(edits), claims: { acc: 'comment' } });
    await provider.open('readonly');
    provider.unsynced(0);
    expect(edits.restore).not.toHaveBeenCalled();
    expect(edits.confirmed).not.toHaveBeenCalled();
    expect(edits.withhold).toHaveBeenCalledTimes(1);
  });

  it('keeps unconfirmed edits when it ends, and shows the ones the server refused', async () => {
    const edits = kept();
    const { session: s, provider } = session({ kept: as(edits) });
    await provider.open();
    s.keepEdits();
    expect(edits.keep, 'nothing waits').not.toHaveBeenCalled();
    provider.unsynced(1);
    provider.close(1009);
    expect(edits.refused).toHaveBeenCalledTimes(1);
    s.destroy();
    expect(edits.keep).toHaveBeenCalledTimes(1);
  });
});
