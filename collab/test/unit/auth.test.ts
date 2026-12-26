import { randomUUID } from 'node:crypto';
import { SignJWT, UnsecuredJWT } from 'jose';
import { describe, expect, it } from 'vitest';
import { TokenRejected, verifyCollabToken } from '../../src/auth.js';
import { collabToken } from '../support/clients.js';
import { TOKEN_SECRET } from '../support/service.js';

const key = new TextEncoder().encode(TOKEN_SECRET);
const doc = randomUUID();
const name = `doc:${doc}`;
const now = () => Math.floor(Date.now() / 1000);

const rejected = async (token: string, documentName = name) => {
  const error = await verifyCollabToken(token, documentName, key).catch((e: unknown) => e);
  expect(error).toBeInstanceOf(TokenRejected);
  return (error as Error).message;
};

describe('collab tokens (C6)', () => {
  it('accepts a token from the API and reads its claims', async () => {
    const sub = randomUUID();
    const claims = await verifyCollabToken(await collabToken({ doc, sub, acc: 'comment', name: 'Grace', color: '#E11D48' }), name, key);
    expect(claims).toMatchObject({ userId: sub, documentId: doc, access: 'comment', name: 'Grace', color: '#e11d48', issuedAt: expect.any(Number) });
    // The connection is closed when the token expires.
    expect(claims.expiresAt).toBe(claims.issuedAt + 900);
    // Revocation compares iat_ms, the same instant as iat in milliseconds.
    expect(Math.floor(claims.issuedAtMs! / 1000)).toBe(claims.issuedAt);
    expect(claims.workspaceId).toMatch(/^[0-9a-f-]{36}$/);
  });

  it('reads iat_ms, and refuses one that is not iat in milliseconds; a token without it still works', async () => {
    const t = now();
    expect((await verifyCollabToken(await collabToken({ doc, iatMs: t * 1000 + 999 }), name, key)).issuedAtMs).toBe(t * 1000 + 999);
    expect(await rejected(await collabToken({ doc, iat: t, iatMs: (t + 1) * 1000 }))).toMatch(/iat_ms/);
    expect((await verifyCollabToken(await collabToken({ doc, omit: ['iat_ms'] }), name, key)).issuedAtMs).toBeUndefined();
  });

  it('opens view: with a view token only, and doc: with comment or edit only (C17)', async () => {
    const reader = `view:${doc}`;
    expect(await verifyCollabToken(await collabToken({ doc, acc: 'view' }), reader, key)).toMatchObject({ access: 'view', kind: 'view' });
    expect(await rejected(await collabToken({ doc, acc: 'view' }))).toMatch(/reader document/);
    for (const acc of ['comment', 'edit']) {
      expect(await verifyCollabToken(await collabToken({ doc, acc }), name, key)).toMatchObject({ access: acc, kind: 'doc' });
      expect(await rejected(await collabToken({ doc, acc }), reader)).toMatch(/full document/);
    }
    expect(await rejected(await collabToken({ doc, acc: 'view' }), `view:${randomUUID()}`)).toMatch(/document name/);
    expect(await rejected(await collabToken({ doc, acc: 'view' }), `view:${doc.toUpperCase()}`)).toMatch(/document name/);
  });

  it('reads gst, a guest; a token without it is a member\'s, and anything but a boolean is refused (C17)', async () => {
    const guest = await verifyCollabToken(await collabToken({ doc, acc: 'comment', extra: { gst: true } }), name, key);
    expect(guest.guest).toBe(true);
    expect((await verifyCollabToken(await collabToken({ doc, extra: { gst: false } }), name, key)).guest).toBe(false);
    expect((await verifyCollabToken(await collabToken({ doc }), name, key)).guest).toBe(false);
    expect(await rejected(await collabToken({ doc, extra: { gst: 'yes' } }))).toMatch(/gst/);
  });

  it('defaults a missing or odd name and colour', async () => {
    const claims = await verifyCollabToken(await collabToken({ doc, omit: ['name'], color: 'red' }), name, key);
    expect(claims).toMatchObject({ name: '', color: '#64748b' });
  });

  it('rejects another document name, including another spelling of the same document', async () => {
    const token = await collabToken({ doc });
    expect(await rejected(token, `doc:${randomUUID()}`)).toMatch(/document name/);
    expect(await rejected(token, `doc:${doc.toUpperCase()}`)).toMatch(/document name/);
    expect(await rejected(token, doc)).toMatch(/document name/);
    expect(await rejected(await collabToken({ doc: doc.toUpperCase() }), `doc:${doc.toUpperCase()}`)).toMatch(/doc is not/);
  });

  it('rejects an expired token, one living longer than 15 minutes, and one issued in the future', async () => {
    expect(await rejected(await collabToken({ doc, iat: now() - 1000, exp: now() - 100 }))).toBe('token expired');
    expect(await rejected(await collabToken({ doc, iat: now(), exp: now() + 901 }))).toMatch(/lifetime/);
    expect(await rejected(await collabToken({ doc, iat: now() + 600, exp: now() + 900 }))).toMatch(/future/);
    expect(await rejected(await collabToken({ doc, iat: now(), exp: now() }))).toMatch(/lifetime|expired/);
  });

  it('rejects the wrong issuer, audience or secret', async () => {
    expect(await rejected(await collabToken({ doc, iss: 'someone-else' }))).toMatch(/iss/);
    expect(await rejected(await collabToken({ doc, aud: 'arxtic-api' }))).toMatch(/aud/);
    expect(await rejected(await collabToken({ doc, secret: 'another-secret-0123456789abcdefghijklmnop' }))).toBe('ERR_JWS_SIGNATURE_VERIFICATION_FAILED');
  });

  it.each(['sub', 'doc', 'acc', 'iat', 'exp', 'iss', 'aud'])('rejects a token without %s', async (claim) => {
    await rejected(await collabToken({ doc, omit: [claim] }));
  });

  it('rejects bad claim values', async () => {
    expect(await rejected(await collabToken({ doc, ws: 'acme' }))).toMatch(/ws/);
    expect(await rejected(await collabToken({ doc, ws: randomUUID().toUpperCase() }))).toMatch(/ws/);
    expect(await rejected(await collabToken({ doc, acc: 'admin' }))).toMatch(/acc/);
    expect(await rejected(await collabToken({ doc, sub: 'not-a-uuid' }))).toMatch(/sub/);
  });

  it('pins HS256: no alg none, no other algorithm', async () => {
    const unsigned = new UnsecuredJWT({ doc, acc: 'edit', sub: randomUUID() })
      .setIssuer('arxtic-api').setAudience('arxtic-collab').setIssuedAt().setExpirationTime('10m').encode();
    expect(await rejected(unsigned)).toMatch(/ERR_JOSE_ALG_NOT_ALLOWED|ERR_JWS_INVALID/);
    const hs512 = await new SignJWT({ doc, acc: 'edit', sub: randomUUID() })
      .setProtectedHeader({ alg: 'HS512' }).setIssuer('arxtic-api').setAudience('arxtic-collab').setIssuedAt().setExpirationTime('10m')
      .sign(new TextEncoder().encode(TOKEN_SECRET + TOKEN_SECRET));
    expect(await rejected(hs512)).toBe('ERR_JOSE_ALG_NOT_ALLOWED');
    expect(await rejected('')).toBe('no token');
    expect(await rejected('not.a.jwt')).toMatch(/ERR_/);
  });
});
