// Groups for sharing (CONTRACTS C16.8). Users: bram (Owner of a new team), cleo (Member), fern (Viewer), hal and kai
// (guests). Sharing with people needs sign-in, so these run in the local project only.
//
//   1. Through the API: a group with a guest and a Viewer, shared at Comment, raises both (Shared with me, the collab
//      token); someone added later gets the access at once and someone removed loses it; lowering the share to View
//      lowers everyone; removing the share takes it away. A Member shares with a group but can't make one; a name is
//      one per workspace (409 group-name-taken); Edit is 422 share-level-not-allowed.
//   2. In the browser: the Owner makes a group on the Groups page (the sidebar), adds a guest by email, and shares a
//      document with it from the Share dialog; the guest finds it in Shared with me. Deleting the group takes the
//      access away. A Member sees the groups read-only.
//
// The backend's GroupSharingApiTests and PostgresSharingTests, and the SPA's share dialog and groups page tests,
// cover the same rules.
import { expect, test } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { openEditor } from '../../lib/editor.ts';
import { APP, RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

type Group = { id: string; name: string; memberCount: number; documentCount: number };
type GroupShare = { id: string; group: { id: string; name: string; memberCount: number }; access: string };
type Sharing = { groups: GroupShare[]; shares: { user: { id: string }; source: string }[] };
type Shared = { id: string; access: string }[];
type Token = { documentName: string; token: string };

const bram = new Api('bram'); // Owner
const cleo = new Api('cleo'); // Member
const fern = new Api('fern'); // Viewer
const hal = new Api('hal'); // guest
const kai = new Api('kai'); // guest, added later
let team = '';
let projectId = '';
let doc: DocumentDetail;
const ids: Record<string, string> = {};

const claims = (token: string) => JSON.parse(Buffer.from(token.split('.')[1]!, 'base64url').toString('utf8')) as Record<string, unknown>;
const sharedAccess = async (api: Api, id: string) => (await api.get<Shared>('/shared')).find((d) => d.id === id)?.access ?? null;

test.beforeAll(async () => {
  await Promise.all([bram, cleo, fern, hal, kai].map((person) => person.provision()));
  team = (await bram.createTeam(`Groups ${RUN}`)).slug;
  await bram.setMember(team, cleo, 'member');
  await bram.setMember(team, fern, 'viewer');
  projectId = (await bram.project(team, 'Groups E2E')).id;
  doc = await bram.createDocument(team, projectId, `Brief ${RUN}`, '# Brief\n\nThe launch is in May.');
  for (const [name, api] of [['fern', fern], ['hal', hal], ['kai', kai]] as const) ids[name] = await api.userId();
});

test('1. a group shares a document with its people, and follows who is in it', async () => {
  const groups = `/workspaces/${team}/groups`;
  const group = await bram.post<Group>(groups, { name: 'Client team' });
  expect(group).toMatchObject({ name: 'Client team', memberCount: 0, documentCount: 0 });
  const taken = await bram.call<{ type: string }>('POST', groups, { name: '  client   TEAM ' });
  expect([taken.status, taken.json.type]).toEqual([409, 'group-name-taken']);
  expect((await cleo.call('POST', groups, { name: 'Mine' })).status).toBe(403);

  // A guest found by email, and a Viewer.
  const candidates = await bram.post<{ userId: string; isMember: boolean }[]>(`${groups}/${group.id}/candidates`, { q: 'hal@example.com' });
  expect(candidates).toEqual([expect.objectContaining({ userId: ids.hal, isMember: false })]);
  await bram.put(`${groups}/${group.id}/members/${ids.hal}`);
  await bram.put(`${groups}/${group.id}/members/${ids.fern}`);

  // A Member shares with it (Edit is refused: a group gives View or Comment).
  const base = `/workspaces/${team}/documents/${doc.id}`;
  const edit = await cleo.call<{ type: string }>('POST', `${base}/group-shares`, { groupId: group.id, access: 'Edit' });
  expect([edit.status, edit.json.type]).toEqual([422, 'share-level-not-allowed']);
  const share = await cleo.post<GroupShare>(`${base}/group-shares`, { groupId: group.id, access: 'Comment' });
  expect(share).toMatchObject({ group: { id: group.id, name: 'Client team', memberCount: 2 }, access: 'Comment' });

  expect(await sharedAccess(hal, doc.id)).toBe('Comment');
  const token = await hal.post<Token>(`/shared/documents/${doc.id}/collab-token`);
  expect(token.documentName).toBe(`doc:${doc.id}`);
  expect(claims(token.token)).toMatchObject({ acc: 'comment', gst: true });
  expect((await fern.document(team, doc.id)).access).toBe('Comment');
  // The dialog lists the group, not the rows it made for each person.
  const sharing = await bram.get<Sharing>(`${base}/sharing`);
  expect(sharing.groups.map((g) => g.id)).toEqual([share.id]);
  expect(sharing.shares).toEqual([]);

  // Someone added later has it at once; someone removed loses it.
  expect(await sharedAccess(kai, doc.id)).toBeNull();
  await bram.put(`${groups}/${group.id}/members/${ids.kai}`);
  expect(await sharedAccess(kai, doc.id)).toBe('Comment');
  expect((await bram.call('DELETE', `${groups}/${group.id}/members/${ids.kai}`)).status).toBe(204);
  expect(await sharedAccess(kai, doc.id)).toBeNull();
  expect((await kai.call('POST', `/shared/documents/${doc.id}/collab-token`)).status).toBe(404);

  // Lowered to View: everyone in it.
  await bram.put(`/workspaces/${team}/document-group-shares/${share.id}`, { access: 'View' });
  expect(await sharedAccess(hal, doc.id)).toBe('View');
  expect((await fern.document(team, doc.id)).access).toBe('View');

  const listed = await bram.get<Group[]>(groups);
  expect(listed).toEqual([expect.objectContaining({ id: group.id, memberCount: 2, documentCount: 1 })]);

  // Removed: the access goes with it.
  expect((await cleo.call('DELETE', `/workspaces/${team}/document-group-shares/${share.id}`)).status).toBe(204);
  expect(await sharedAccess(hal, doc.id)).toBeNull();
  expect((await bram.get<Sharing>(`${base}/sharing`)).groups).toEqual([]);
  expect((await bram.call('DELETE', `${groups}/${group.id}`)).status).toBe(204);
});

test('2. the Groups page makes a group, and the Share dialog shares with it', async ({ browser }) => {
  const title = `Plan ${RUN}`;
  const plan = await bram.createDocument(team, projectId, title, '# Plan\n\nWe ship on Friday.');
  const { page } = await signIn(browser, 'bram', { path: `/w/${team}/settings` });
  await page.getByTestId('settings-nav').getByRole('link', { name: 'Groups' }).click();
  await expect(page).toHaveURL(new RegExp(`/w/${team}/settings/groups$`));
  await expect(page.getByRole('heading', { name: 'Groups', level: 1 })).toBeVisible();
  await expect(page.getByTestId('groups-empty')).toBeVisible();

  await page.getByLabel('New group').fill('Contractors');
  await page.getByTestId('group-create').click();
  const detail = page.getByRole('region', { name: 'Contractors' });
  await expect(detail.getByTestId('group-members-none')).toBeVisible();
  const search = detail.getByRole('combobox', { name: 'Name or email' });
  await search.fill('hal@example.com');
  const option = detail.getByRole('option', { name: /Hal/ });
  await expect(option).toContainText('Guest');
  await search.press('Enter');
  await expect(detail.getByTestId('group-member')).toHaveCount(1);
  await expect(detail.getByTestId('group-member')).toContainText('Hal E2e');
  await expect(search).toHaveValue('');
  await expect(page.getByTestId('group-row').filter({ hasText: 'Contractors' })).toContainText('1 person · not shared yet');

  await openEditor(page, team, plan.id);
  await page.getByTestId('share-button').click();
  const dialog = page.getByRole('dialog', { name: `Share “${title}”` });
  await dialog.getByLabel('Access for the person you add').selectOption('Comment');
  await dialog.getByRole('combobox', { name: 'Name or email' }).fill('contract');
  await dialog.getByRole('option', { name: /Contractors/ }).click();
  const row = dialog.getByTestId('share-entry').filter({ hasText: 'Contractors' });
  await expect(row).toContainText('Group, 1 person');
  await expect(row.getByLabel('Access for Contractors')).toHaveValue('Comment');
  await page.keyboard.press('Escape');
  await expect(dialog).toBeHidden();

  const guest = await signIn(browser, 'hal');
  await guest.page.getByTestId('nav-shared').click();
  const item = guest.page.getByTestId('shared-document').filter({ hasText: title });
  await expect(item).toContainText('Can comment');

  // The group's page lists the document; deleting the group takes the access away.
  await page.goto(`${APP}/w/${team}/settings/groups`);
  await page.getByTestId('group-open').filter({ hasText: 'Contractors' }).click();
  await expect(detail.getByTestId('group-document')).toContainText(title);
  await detail.getByTestId('group-delete').click();
  const confirm = page.getByRole('alertdialog', { name: 'Delete this group?' });
  await expect(confirm).toContainText('Everyone in it (1 person) loses the access it gave them to 1 document at once');
  await confirm.getByTestId('confirm').click();
  await expect(page.getByTestId('groups-empty')).toBeVisible();
  expect(await sharedAccess(hal, plan.id)).toBeNull();

  // A Member sees the groups, read-only.
  await bram.post(`/workspaces/${team}/groups`, { name: 'Board' });
  const member = await signIn(browser, 'cleo', { path: `/w/${team}/settings/groups` });
  await expect(member.page.getByTestId('groups-read-only')).toBeVisible();
  await expect(member.page.getByTestId('group-row')).toContainText('Board');
  await expect(member.page.getByTestId('group-create-form')).toHaveCount(0);
});
