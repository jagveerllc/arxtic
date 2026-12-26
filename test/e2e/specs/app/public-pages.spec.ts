// Public pages and signed file URLs through the API and the collab render (CONTRACTS C21, C22; the /p/:token page
// itself, and the leak test over a live section, comments and sources, are in sharing-ui.spec.ts):
// - publishing: an Owner publishes, a Member can't (403); the page reads signed out with noindex, no-cache and
//   no-referrer headers, and a 304 on its ETag;
// - a brief, the author's name, the workspace and the document's ID never reach the public JSON;
// - an edit in the editor reaches the page (a new ETag) within the save debounce;
// - a report reaches Accounts with a copy, and a moderator's decision closes the page and opens it again;
// - unpublishing gives 404 link-not-found at once;
// - signed file URLs: an uploaded image opens signed out through files/sign; a tampered signature is 404.
import { expect, test } from '@playwright/test';
import { accounts } from '../../lib/accounts.ts';
import { Api, type DocumentDetail, fileForm } from '../../lib/api.ts';
import { openEditor } from '../../lib/editor.ts';
import { APP, RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

const rita = new Api('rita'); // Owner
const sam = new Api('sam'); // Member
const tom = new Api('tom');
let team = '';
let doc: DocumentDetail;
let token = '';
const canary = `CANARY-${RUN}`;

// A 1×1 PNG.
const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==', 'base64');

test.beforeAll(async () => {
  await Promise.all([rita, sam, tom].map((person) => person.provision()));
  team = (await rita.createTeam(`Public ${RUN}`)).slug;
  await rita.setMember(team, sam, 'member');
  const projectId = (await rita.project(team, 'Public E2E')).id;
  doc = await rita.createDocument(team, projectId, `Pricing ${RUN}`, '## Pricing\n\nStarter costs $12 a month.');
  await rita.put(`/workspaces/${team}/documents/${doc.id}`, { brief: `Internal brief ${canary}` });
});

const base = () => `/workspaces/${team}/documents/${doc.id}`;

test('an Owner publishes, a Member cannot', async () => {
  expect((await sam.call('PUT', `${base()}/public-page`, {})).status).toBe(403);
  const page = await rita.put<{ url: string; indexable: boolean }>(`${base()}/public-page`, { showCitations: false });
  expect(page.indexable).toBe(false);
  token = page.url.split('/').pop()!;
  expect(token).toHaveLength(43);
});

test('the page reads signed out, with its headers and a 304', async () => {
  const res = await fetch(`${APP}/api/public/${token}`);
  expect(res.status).toBe(200);
  expect(res.headers.get('x-robots-tag')).toBe('noindex, nofollow');
  expect(res.headers.get('cache-control')).toBe('no-cache');
  expect(res.headers.get('referrer-policy')).toBe('no-referrer');
  const etag = res.headers.get('etag')!;
  const json = await res.text();
  for (const secret of [canary, 'rita', `Public ${RUN}`, team, doc.id]) expect(json, secret).not.toContain(secret);
  expect(JSON.parse(json)).toMatchObject({ title: `Pricing ${RUN}`, citations: null });

  const again = await fetch(`${APP}/api/public/${token}`, { headers: { 'If-None-Match': etag } });
  expect(again.status).toBe(304);
});

test('an edit in the editor reaches the page within the save debounce', async ({ browser }) => {
  const before = (await fetch(`${APP}/api/public/${token}`)).headers.get('etag');
  const { page } = await signIn(browser, 'rita');
  await openEditor(page, team, doc.id);
  await page.locator('.ProseMirror p').last().click();
  await page.keyboard.press('End');
  await page.keyboard.type(' Billed yearly.');
  // The page follows the stored state: the collab service stores within its save debounce (10 s at most).
  await expect
    .poll(async () => (await (await fetch(`${APP}/api/public/${token}`)).text()).includes('Billed yearly.'), { timeout: 30_000, intervals: [2_000] })
    .toBe(true);
  expect((await fetch(`${APP}/api/public/${token}`)).headers.get('etag')).not.toBe(before);
});

test('someone reports the page, and it stays closed while the moderators hide it', async ({ browser }) => {
  const visitor = await browser.newPage();
  await visitor.goto(`${APP}/p/${token}`);
  await visitor.getByRole('button', { name: 'Report this page' }).click();
  await expect(visitor.getByRole('button', { name: 'Sign in to report' })).toBeVisible();
  await visitor.close();

  const { page: reader } = await signIn(browser, 'tom');
  await reader.goto(`${APP}/p/${token}`);
  await reader.getByRole('button', { name: 'Report this page' }).click();
  await reader.getByLabel('Spam or a scam').check();
  await reader.getByRole('button', { name: 'Send report' }).click();
  await expect(reader.getByRole('dialog')).toHaveCount(0);
  const reports = await accounts<{ item: { kind: string; id: string; title: string; text: string } }[]>('GET', '/reports');
  expect(reports.at(-1)!.item).toMatchObject({ kind: 'page', id: doc.id, title: `Pricing ${RUN}` });
  expect(reports.at(-1)!.item.text).toContain('Starter costs $12 a month.');

  const status = async () => (await fetch(`${APP}/api/public/${token}`)).status;
  await accounts('POST', '/decisions', { kind: 'page', itemId: doc.id, hidden: true });
  await expect.poll(status, { timeout: 60_000, intervals: [2_000] }).toBe(404);
  const { page: owner } = await signIn(browser, 'rita');
  await openEditor(owner, team, doc.id);
  await owner.getByRole('button', { name: 'Share' }).click();
  await expect(owner.getByTestId('hidden-notice')).toContainText('Nobody can open a public page of this document.');
  await accounts('POST', '/decisions', { kind: 'page', itemId: doc.id, hidden: false });
  await expect.poll(status, { timeout: 60_000, intervals: [2_000] }).toBe(200);
});

test('unpublishing ends it at once', async () => {
  expect((await rita.call('DELETE', `${base()}/public-page`)).status).toBe(204);
  const gone = await fetch(`${APP}/api/public/${token}`);
  expect(gone.status).toBe(404);
  expect((await gone.json()).type).toBe('link-not-found');
});

test('signed file URLs open signed out, and a tampered one does not', async () => {
  const file = await rita.ok<{ id: string }>('POST', `/workspaces/${team}/files`, fileForm({ name: 'chart.png', type: 'image/png', body: png }, { documentId: doc.id }));
  const { urls } = await rita.post<{ urls: Record<string, string> }>(`/workspaces/${team}/files/sign`, { fileIds: [file.id] });
  const url = urls[file.id]!;
  expect(url).toMatch(new RegExp(`^/api/files/${file.id}\\?exp=\\d+&sig=[A-Za-z0-9_-]+&member=true$`));

  const ok = await fetch(`${APP}${url}`);
  expect(ok.status).toBe(200);
  expect(ok.headers.get('content-type')).toBe('image/png');
  expect(ok.headers.get('x-content-type-options')).toBe('nosniff');
  for (const tampered of [url.replace(/sig=../, 'sig=__'), url.replace('&member=true', ''), url.replace('&member=true', '&member=x')])
    expect((await fetch(`${APP}${tampered}`)).status, tampered).toBe(404);
});
