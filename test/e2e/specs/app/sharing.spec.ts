// Sharing through the API and the real collab service (CONTRACTS C16, C17; the share dialog, /l/:token and the guest
// shell in the browser are in sharing-ui.spec.ts):
// - a Viewer raised to Comment by a share: the document says Comment and the collab token is comment on doc:<id>;
// - a guest shared at Comment: Shared with me, a comment token with gst on doc:<id>, and no workspace route;
// - the link: created at View, redeemed by another guest (view token on view:<id>), rotated (the old token 404
//   link-not-found), revoked (the guest loses access);
// - an expired link: it opens nothing at once, and the expiry sweep closes the guest's open editor;
// - problems: Edit is share-level-not-allowed, a Member is share-not-needed, an unknown token is link-not-found;
// - a guest leaves.
import { expect, test } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';
import { psql } from '../../lib/stack.ts';

test.describe.configure({ mode: 'serial' });

type Token = { token: string; documentName: string; url: string; expiresAt: string };
type Sharing = {
  access: string;
  canManage: boolean;
  link: { url: string | null; access: string; redemptions: number } | null;
  shares: { id: string; user: { id: string; name: string }; access: string; source: string; isMember: boolean }[];
  guests: { count: number; limit: number | null };
};
type Redemption = { documentId: string; access: string; url: string; workspaceSlug: string | null };

const rita = new Api('rita'); // Owner
const sam = new Api('sam'); // Member
const tess = new Api('tess'); // Viewer
const gina = new Api('gina'); // guest by a Direct share
const hugo = new Api('hugo'); // guest by the link
let team = '';
let doc: DocumentDetail;
let ids: Record<string, string> = {};

const claims = (token: string) => JSON.parse(Buffer.from(token.split('.')[1]!, 'base64url').toString('utf8')) as Record<string, unknown>;

test.beforeAll(async () => {
  await Promise.all([rita, sam, tess, gina, hugo].map((person) => person.provision()));
  team = (await rita.createTeam(`Sharing ${RUN}`)).slug;
  await rita.setMember(team, sam, 'member');
  await rita.setMember(team, tess, 'viewer');
  const projectId = (await rita.project(team, 'Sharing E2E')).id;
  doc = await rita.createDocument(team, projectId, `Brief ${RUN}`, '## Pricing\n\nStarter costs $12 a month.');
  ids = { tess: await tess.userId(), gina: await gina.userId(), hugo: await hugo.userId() };
});

const base = () => `/workspaces/${team}/documents/${doc.id}`;

test('a share raises a Viewer to Comment, and the token follows', async () => {
  expect((await tess.document(team, doc.id)).access).toBe('View');
  const view = await tess.post<Token>(`${base()}/collab-token`);
  expect(view.documentName).toBe(`view:${doc.id}`);

  await rita.post(`${base()}/shares`, { userId: ids.tess, access: 'Comment' });

  expect((await tess.document(team, doc.id)).access).toBe('Comment');
  const comment = await tess.post<Token>(`${base()}/collab-token`);
  expect(comment.documentName).toBe(`doc:${doc.id}`);
  expect(claims(comment.token)).toMatchObject({ acc: 'comment' });
});

test('a guest shared at Comment finds it in Shared with me, and reaches no workspace route', async () => {
  const candidates = await rita.post<{ userId: string; isMember: boolean }[]>(`${base()}/share-candidates`, { q: 'gina@example.com' });
  expect(candidates).toEqual([expect.objectContaining({ userId: ids.gina, isMember: false })]);
  await rita.post(`${base()}/shares`, { userId: ids.gina, access: 'Comment' });

  const shared = await gina.get<{ id: string; access: string; workspaceName: string }[]>('/shared');
  expect(shared).toEqual([expect.objectContaining({ id: doc.id, access: 'Comment', workspaceName: `Sharing ${RUN}` })]);
  const token = await gina.post<Token>(`/shared/documents/${doc.id}/collab-token`);
  expect(token.documentName).toBe(`doc:${doc.id}`);
  expect(claims(token.token)).toMatchObject({ acc: 'comment', gst: true });

  for (const path of [`/workspaces/${team}`, `/workspaces/${team}/projects`, base(), `${base()}/sharing`]) {
    expect((await gina.call('GET', path)).status, path).toBe(404);
  }
});

test('the link: redeem, lower, rotate and revoke', async () => {
  const link = await rita.put<{ url: string; access: string }>(`${base()}/link`, { access: 'View' });
  const token = link.url.split('/').pop()!;
  expect(token).toHaveLength(43);

  const redeemed = await hugo.post<Redemption>(`/links/${token}/redeem`);
  expect(redeemed).toEqual({ documentId: doc.id, access: 'View', url: `/shared/d/${doc.id}`, workspaceSlug: null });
  expect((await hugo.post<Token>(`/shared/documents/${doc.id}/collab-token`)).documentName).toBe(`view:${doc.id}`);

  const sharing = await rita.get<Sharing>(`${base()}/sharing`);
  expect(sharing.link).toMatchObject({ access: 'View', redemptions: 1 });
  expect(sharing.guests.count).toBe(2);
  expect(JSON.stringify(sharing)).not.toContain('@');

  // Rotating: the old token is dead, and Hugo's access with it.
  const rotated = await rita.put<{ url: string }>(`${base()}/link`, { access: 'View', rotate: true });
  const old = await hugo.call<{ type: string }>('POST', `/links/${token}/redeem`);
  expect([old.status, old.json.type]).toEqual([404, 'link-not-found']);
  expect((await hugo.call('GET', `/shared/documents/${doc.id}`)).status).toBe(404);

  // Redeeming the new one, then turning the link off.
  await hugo.post(`/links/${rotated.url.split('/').pop()}/redeem`);
  expect((await hugo.call('GET', `/shared/documents/${doc.id}`)).status).toBe(200);
  expect((await rita.call('DELETE', `${base()}/link`)).status).toBe(204);
  expect((await hugo.call('GET', `/shared/documents/${doc.id}`)).status).toBe(404);
});

test('an expired link opens nothing at once, and the sweep closes the open editor of the guest it let in', async ({ browser }) => {
  const link = await rita.put<{ url: string; expiresAt: string | null }>(`${base()}/link`, {
    access: 'View',
    expiresAt: new Date(Date.now() + 60 * 60_000).toISOString(),
  });
  expect(link.expiresAt).not.toBeNull();
  const token = link.url.split('/').pop()!;
  expect(token).toMatch(/^[A-Za-z0-9_-]{43}$/);
  await hugo.post(`/links/${token}/redeem`);
  const { page } = await signIn(browser, 'hugo', { path: `/shared/d/${doc.id}` });
  await expect(page.getByTestId('editor')).toContainText('Starter costs $12 a month.');

  // The API refuses an expiry in the past (invalid-expiry), so the clock is moved in the database instead.
  const past = await rita.call<{ type: string }>('PUT', `${base()}/link`, { access: 'View', expiresAt: new Date(Date.now() - 60_000).toISOString() });
  expect([past.status, past.json.type]).toEqual([422, 'invalid-expiry']);
  // Links are found by their token's hash; the token column holds it encrypted (C16.2).
  const byToken = `token_hash = encode(sha256(convert_to('${token}', 'UTF8')), 'hex')`;
  expect(psql(`select strpos(token, '${token}') from document_links where ${byToken}`)).toBe('0');
  psql(`update document_links set expires_at = now() where ${byToken}`);
  expect((await hugo.call('GET', `/shared/documents/${doc.id}`)).status).toBe(404);
  const again = await hugo.call<{ type: string }>('POST', `/links/${token}/redeem`);
  expect([again.status, again.json.type]).toEqual([404, 'link-not-found']);
  // LinkExpirySweep runs every Worker:SweepIntervalMs (2 s here): it closes Hugo's connection, and his editor's next
  // token is refused.
  await expect(page.getByTestId('access-removed')).toBeVisible({ timeout: 20_000 });
  expect(psql(`select expiry_processed_at is not null from document_links where ${byToken}`)).toBe('t');
  expect((await rita.call('DELETE', `${base()}/link`)).status).toBe(204);
});

test('sharing refuses what C16.5 refuses', async () => {
  const edit = await rita.call<{ type: string }>('POST', `${base()}/shares`, { userId: ids.hugo, access: 'Edit' });
  expect([edit.status, edit.json.type]).toEqual([422, 'share-level-not-allowed']);
  const samId = await sam.userId();
  const needless = await rita.call<{ type: string }>('POST', `${base()}/shares`, { userId: samId, access: 'Comment' });
  expect([needless.status, needless.json.type]).toEqual([422, 'share-not-needed']);
  const viewer = await tess.call('POST', `${base()}/shares`, { userId: ids.hugo, access: 'View' });
  expect(viewer.status).toBe(403);
  const unknown = await hugo.call<{ type: string }>('POST', `/links/${'A'.repeat(43)}/redeem`);
  expect([unknown.status, unknown.json.type]).toEqual([404, 'link-not-found']);
});

test('a guest leaves', async () => {
  expect((await gina.call('DELETE', `/shared/documents/${doc.id}`)).status).toBe(204);
  expect(await gina.get<unknown[]>('/shared')).toEqual([]);
  expect((await gina.call('GET', `/shared/documents/${doc.id}`)).status).toBe(404);
});
