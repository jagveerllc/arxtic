// Comments, mentions and notifications through the API and the real collab service (CONTRACTS C19, C20.4, C23; the
// Comments tab and the inbox in the browser are in sharing-ui.spec.ts and editor-comments.spec.ts):
// - An anchored thread is marked by the collab service: the projection lists it, and a second thread on text that
//   changed is 409 anchor-moved with no thread left behind.
// - A reply and a mention reach the inbox of the right people (the thread's author; the mentioned Member), with a
//   url that opens the thread, and a Viewer mentioned in the same comment is neither told nor listed.
// - Resolving and reopening; deleting the thread removes its marks.
// - Entering suggesting mode registers a person suggestion (and reuses it).
// - The cross-workspace inbox, and marking read.
// - A guest shared at Comment gets a ShareInvitation (url under /shared), and comments through /api/shared; a guest
//   at View can't. This needs sharing with people, so the OIDC stack.
import { expect, test } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { RUN } from '../../lib/env.ts';
import { blockIds } from '../../lib/live.ts';
import { psql } from '../../lib/stack.ts';

test.describe.configure({ mode: 'serial' });

type Person = { id: string; name: string; isGuest: boolean };
type Comment = { id: string; threadId: string; author: Person; body: string; deleted: boolean; mentions: { id: string; name: string }[] };
type Thread = {
  id: string;
  status: 'Open' | 'Resolved';
  anchor: { quote: string; blocks: string[]; state: 'Anchored' | 'Detached' } | null;
  canResolve: boolean;
  comments: Comment[];
};
type Notification = { id: string; kind: string; documentId: string; url: string; text: string; place: string; readAt: string | null };

const notices = async (person: Api, query = '') => (await person.get<{ items: Notification[] }>(`/notifications${query}`)).items;

const rita = new Api('rita');
const sam = new Api('sam');
const tess = new Api('tess');
const wes = new Api('wes');
let team = '';
let doc: DocumentDetail;
let blocks: string[] = [];
let ids: Record<string, string> = {};

test.beforeAll(async () => {
  await Promise.all([rita, sam, tess, wes].map((person) => person.provision()));
  team = (await rita.createTeam(`Comments ${RUN}`)).slug;
  await rita.setMember(team, sam, 'member');
  await rita.setMember(team, tess, 'viewer');
  const projectId = (await rita.project(team, 'Comments E2E')).id;
  doc = await rita.createDocument(team, projectId, `Brief ${RUN}`, '## Pricing\n\nStarter costs $12 a month.\n\nPro costs $30.');
  blocks = await blockIds(rita, team, doc);
  ids = { rita: await rita.userId(), sam: await sam.userId(), tess: await tess.userId(), wes: await wes.userId() };
});

const base = () => `/workspaces/${team}`;
const threads = async (query = '') =>
  (await rita.get<{ items: Thread[] }>(`${base()}/documents/${doc.id}/comments${query}`)).items;
// "Starter costs $12 a month." is the second block; offsets count UTF-16 units (C19.2).
const starter = () => ({ start: { block: blocks[1], offset: 0 }, end: { block: blocks[1], offset: 7 }, quote: 'Starter' });

test('an anchored comment is marked, and text that changed is anchor-moved', async () => {
  const thread = await sam.post<Thread>(`${base()}/documents/${doc.id}/comments`, { anchor: starter(), body: 'Is $12 still right?' });

  expect(thread.anchor).toMatchObject({ quote: 'Starter', blocks: [blocks[1]], state: 'Anchored' });
  expect(thread.comments[0]!.author).toMatchObject({ id: ids.sam, isGuest: false });

  const moved = await sam.call('POST', `${base()}/documents/${doc.id}/comments`, {
    anchor: { ...starter(), quote: 'Basic' },
    body: 'Wrong text',
  });
  expect(moved.status).toBe(409);
  expect((moved.json as { type: string }).type).toMatch(/anchor-moved$/);
  const listed = await threads();
  expect(listed.map((t) => t.id)).toEqual([thread.id]);
  // The collab service marked the words, in the full document only: the projection lists the thread.
  await expect.poll(() => psql(`select projection->'threads' from document_projections where document_id = '${doc.id}'`)).toContain(thread.id);
});

test('a reply and a mention reach the inbox, and a Viewer is neither told nor listed', async () => {
  const [thread] = await threads();
  const reply = await rita.post<Comment>(`${base()}/comment-threads/${thread!.id}/replies`, {
    body: `Checked it. @[Sam](arxtic-user:${ids.sam}) and @[Tess](arxtic-user:${ids.tess}), see the new page.`,
  });

  expect(reply.mentions.map((m) => m.id)).toEqual([ids.sam]);
  await expect
    .poll(async () => (await notices(sam, '?unread=true')).filter((n) => n.url.endsWith(thread!.id)).map((n) => n.kind))
    .toEqual(['Mention']);
  const mention = (await notices(sam, '?unread=true')).find((n) => n.url.endsWith(thread!.id));
  expect(mention!.url).toBe(`/w/${team}/d/${doc.id}?panel=comments&thread=${thread!.id}`);
  expect(mention!.place).toBe(`Comments ${RUN}`);
  expect((await notices(tess)).filter((n) => n.documentId === doc.id)).toEqual([]);
  expect((await tess.call('GET', `${base()}/documents/${doc.id}/comments`)).status).toBe(403);

  await sam.post('/notifications/read', {});
  expect((await notices(sam)).every((n) => n.readAt !== null)).toBe(true);
  expect(await notices(sam, '?unread=true')).toEqual([]);
});

test('resolve, reopen by reply, and deleting the thread removes its marks', async () => {
  const [thread] = await threads();
  expect(thread!.canResolve).toBe(true);

  expect((await sam.post<Thread>(`${base()}/comment-threads/${thread!.id}/resolve`)).status).toBe('Resolved');
  await rita.post(`${base()}/comment-threads/${thread!.id}/replies`, { body: 'One more thing.' });
  expect((await threads('?status=Open')).map((t) => t.id)).toEqual([thread!.id]);

  const deleted = await rita.call('DELETE', `${base()}/comment-threads/${thread!.id}`);
  expect(deleted.status).toBe(204);
  expect(await threads()).toEqual([]);
  // Its marks went with it.
  await expect.poll(() => psql(`select projection->'threads' from document_projections where document_id = '${doc.id}'`)).not.toContain(thread!.id);
});

test('entering suggesting mode registers a person suggestion and reuses it', async () => {
  const first = await sam.post<{ suggestionId: string }>(`${base()}/documents/${doc.id}/person-suggestion`);
  const again = await sam.post<{ suggestionId: string }>(`${base()}/documents/${doc.id}/person-suggestion`);
  expect(again.suggestionId).toBe(first.suggestionId);
  expect((await tess.call('POST', `${base()}/documents/${doc.id}/person-suggestion`)).status).toBe(403);
});

test('a guest shared at Comment is invited, and comments through /api/shared', async () => {
  await rita.post(`${base()}/documents/${doc.id}/shares`, { userId: ids.wes, access: 'Comment' });

  const invite = (await notices(wes)).find((n) => n.kind === 'ShareInvitation' && n.documentId === doc.id);
  expect(invite!.url).toBe(`/shared/d/${doc.id}`);
  expect((await wes.call('GET', `${base()}/documents/${doc.id}/comments`)).status).toBe(404);

  const thread = await wes.post<Thread>(`/shared/documents/${doc.id}/comments`, { anchor: starter(), body: 'A guest question' });
  expect(thread.comments[0]!.author.isGuest).toBe(true);
  const reply = await rita.post<Comment>(`${base()}/comment-threads/${thread.id}/replies`, { body: 'An answer' });
  expect(reply.author.isGuest).toBe(false);
  await expect
    .poll(async () => (await notices(wes, '?unread=true')).filter((n) => n.url.endsWith(thread.id)).map((n) => n.url))
    .toEqual([`/shared/d/${doc.id}?panel=comments&thread=${thread.id}`]);

  // Lowered to View, Wes can still read the document but no longer comment.
  const sharing = await rita.get<{ shares: { id: string; user: { id: string } }[] }>(`${base()}/documents/${doc.id}/sharing`);
  const share = sharing.shares.find((s) => s.user.id === ids.wes)!;
  await rita.put(`${base()}/document-shares/${share.id}`, { access: 'View' });
  expect((await wes.call('POST', `/shared/comment-threads/${thread.id}/replies`, { body: 'Now I can only view' })).status).toBe(403);
});
