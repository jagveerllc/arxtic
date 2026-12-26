// The workspace activity log (CONTRACTS C50). Users: ines (Owner of a new team), umar (a Viewer).
//
//   1. Sharing, the link, a public page and an API key are each logged once, newest first, with who did it and to
//      whom; a category narrows the log. Members can't read it (403).
//   2. The Activity page (in the settings, for Owners and Admins) says each change as a sentence, links the document
//      while it exists and keeps its name once it is deleted for good; the filter narrows it. Anyone else has no such
//      page, and its address leads to the workspace's settings.
//
// The backend's WorkspaceActivityApiTests and the SPA's activity page tests cover the same rules.
import { expect, test, type Page } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { APP, RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

type Entry = {
  id: number;
  action: string;
  category: string;
  actor: { id: string; name: string } | null;
  person: { id: string; name: string } | null;
  target: { kind: string; id: string; label: string; exists: boolean } | null;
  from: string | null;
  to: string | null;
};
type ActivityPage = { items: Entry[]; nextCursor: string | null };

const ines = new Api('ines');
const umar = new Api('umar');
let team = '';
let doc: DocumentDetail;
let umarId = '';
let page: Page;
const TITLE = `Roadmap ${RUN}`;

const activity = (query = '') => ines.get<ActivityPage>(`/workspaces/${team}/activity${query}`);

test.beforeAll(async ({ browser }) => {
  await ines.provision();
  await umar.provision();
  team = (await ines.createTeam(`Activity ${RUN}`)).slug;
  await ines.setMember(team, umar, 'viewer');
  umarId = await umar.userId();
  const projectId = (await ines.project(team, 'Plans')).id;
  doc = await ines.createDocument(team, projectId, TITLE, '# Roadmap\n\nShip it.');
  ({ page } = await signIn(browser, 'ines', { path: `/w/${team}` }));
});

test('1. each change is logged once, newest first, with who did it and to whom', async () => {
  const base = `/workspaces/${team}/documents/${doc.id}`;
  await ines.post(`${base}/shares`, { userId: umarId, access: 'Comment' });
  await ines.put(`${base}/link`, { access: 'View' });
  await ines.put(`${base}/link`, { access: 'View' });
  await ines.put(`${base}/public-page`, { showCitations: false });
  const { key } = await ines.post<{ key: { id: string } }>(`/workspaces/${team}/api-keys`, {
    name: `CI bot ${RUN}`,
    scopes: ['read', 'comment'],
  });
  expect((await ines.call('DELETE', `/workspaces/${team}/api-keys/${key.id}`)).status).toBe(204);

  const { items } = await activity();
  expect(items.map((e) => e.action)).toEqual([
    'agent_token.revoked',
    'agent_token.created',
    'page.published',
    'link.created',
    'share.added',
  ]);
  const [, created, , link, share] = items;
  expect(created).toMatchObject({ actor: { name: 'Ines E2e' }, target: { kind: 'agent_token', label: `CI bot ${RUN}` }, to: 'read comment' });
  expect(link).toMatchObject({ target: { id: doc.id, label: TITLE, exists: true }, to: 'View' });
  expect(share).toMatchObject({ person: { id: umarId }, to: 'Comment', category: 'sharing' });

  const sharing = await activity('?category=sharing&limit=1');
  expect(sharing.items.map((e) => e.action)).toEqual(['link.created']);
  const older = await activity(`?category=sharing&limit=1&cursor=${sharing.nextCursor}`);
  expect(older.items.map((e) => e.action)).toEqual(['share.added']);
  expect((await ines.call('GET', `/workspaces/${team}/activity?category=nope`)).status).toBe(400);
  expect((await umar.call('GET', `/workspaces/${team}/activity`)).status).toBe(403);
});

test('2. the Activity page says each change, links what is still there and names what is gone', async ({ browser }) => {
  await page.goto(`${APP}/w/${team}/settings`);
  await page.getByTestId('settings-nav').getByRole('link', { name: 'Activity' }).click();
  await expect(page).toHaveURL(new RegExp(`/w/${team}/settings/activity$`));
  await expect(page.getByRole('heading', { name: 'Activity', level: 1 })).toBeVisible();
  const entries = page.getByTestId('activity-text');
  await expect(entries).toHaveCount(5);
  await expect(entries.filter({ hasText: 'shared' })).toHaveText(`Ines E2e shared ${TITLE} with Umar E2e (can comment).`);
  await expect(entries.filter({ hasText: 'created the API key' })).toHaveText(`Ines E2e created the API key “CI bot ${RUN}” (read, comment).`);
  await expect(page.getByRole('heading', { name: 'Today', level: 2 })).toBeVisible();
  const target = page.getByTestId('activity-target').filter({ hasText: TITLE }).first();
  await expect(target).toHaveAttribute('href', `/w/${team}/d/${doc.id}`);

  await page.getByLabel('Show').selectOption({ label: 'Public pages' });
  await expect(entries).toHaveCount(1);
  await expect(entries).toHaveText(`Ines E2e published ${TITLE} as a public page.`);

  // Deleted for good: the entries keep its name, without a link.
  expect((await ines.call('DELETE', `/workspaces/${team}/documents/${doc.id}`)).status).toBe(204);
  expect((await ines.call('DELETE', `/workspaces/${team}/documents/${doc.id}?permanent=true`)).status).toBe(204);
  await page.reload();
  await expect(entries.filter({ hasText: 'shared' })).toHaveText(`Ines E2e shared “${TITLE}” with Umar E2e (can comment).`);
  await expect(page.getByTestId('activity-target')).toHaveCount(0);

  const { page: umarPage } = await signIn(browser, 'umar', { path: `/w/${team}/settings/activity` });
  await expect(umarPage.getByTestId('workspace-details')).toBeVisible();
  await expect(umarPage).toHaveURL(new RegExp(`/w/${team}/settings$`));
  await expect(umarPage.getByTestId('settings-nav').getByRole('link', { name: 'Notifications' })).toBeVisible();
  await expect(umarPage.getByTestId('settings-nav').getByRole('link', { name: 'Activity' })).toHaveCount(0);
});
