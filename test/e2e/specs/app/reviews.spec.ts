// Document reviews (CONTRACTS C12.2): an Owner sets a document's owner from the editor's review line; the owner, a
// Member, is reminded at once (never verified, so due from the moment they became its owner), in the inbox with a link
// that opens the review; the project's documents filter what's due; the owner verifies with a note from that link,
// which marks the reminder read and shows Verified and the history; a person's edit afterwards shows Edited since; a
// Viewer sees the review but can't verify or assign, a Member can't assign; the public page says when it was last
// verified, with no name. Weekly checks (C12.3), once an Admin turns them on, suggest a correction and tell the owner.
import { expect, test, type Page } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { stub } from '../../lib/connectors.ts';
import { openEditor } from '../../lib/editor.ts';
import { APP, OUT, RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';
import { psql } from '../../lib/stack.ts';

test.describe.configure({ mode: 'serial' });

const rhea = new Api('rhea');
const milo = new Api('milo');
const wren = new Api('wren');
/** Milo's name as the identity provider gives it (the suite's users are "<first name> E2e"). */
const MILO = 'Milo E2e';
let team = '';
let projectId = '';
let policy: DocumentDetail;
let hours: DocumentDetail;
let page: Page;

type Review = {
  state: 'Verified' | 'Due' | 'Overdue';
  owner: { id: string; name: string } | null;
  verifiedAt: string | null;
  verifiedBy: { id: string; name: string } | null;
  changedSinceVerified: boolean;
};
type Detail = {
  review: Review | null;
  verifications: { note: string | null; verifiedBy: { name: string } }[];
  canVerify: boolean;
  canAssign: boolean;
};
type Notification = { id: string; kind: string; documentId: string; url: string; text: string };

const base = (id: string) => `/workspaces/${team}/documents/${id}/review`;
const reviewOf = (api: Api, id: string) => api.get<Detail>(base(id));
const reminders = async (api: Api) =>
  (await api.get<{ items: Notification[] }>('/notifications?unread=true')).items.filter((n) => n.kind === 'ReviewDue' && n.documentId === policy.id);

test.beforeAll(async ({ browser }) => {
  await rhea.provision();
  await milo.provision();
  await wren.provision();
  team = (await rhea.createTeam(`Reviews ${RUN}`)).slug;
  await rhea.setMember(team, milo, 'member');
  await rhea.setMember(team, wren, 'viewer');
  projectId = (await rhea.project(team, 'Policies')).id;
  policy = await rhea.createDocument(team, projectId, `Refund policy ${RUN}`, '# Refund policy\n\nRefunds within 30 days of purchase.');
  hours = await rhea.createDocument(team, projectId, `Office hours ${RUN}`, 'Open 9 to 5.');
  ({ page } = await signIn(browser, 'rhea', { path: `/w/${team}` }));
});

test('an Owner gives the document an owner from the editor, and the owner is reminded at once', async () => {
  await openEditor(page, team, policy.id);
  await expect(page.getByTestId('document-review')).toHaveCount(0);
  await page.getByTestId('review-start').click();
  const dialog = page.getByTestId('review-dialog');
  await expect(dialog.getByTestId('review-history')).toHaveCount(0);
  await dialog.getByTestId('review-owner').selectOption({ label: MILO });
  // Wren is a Viewer: Viewers can't own documents.
  await expect(dialog.getByTestId('review-owner').locator('option', { hasText: 'Wren' })).toHaveCount(0);
  await dialog.getByTestId('review-interval').selectOption({ label: 'Every 30 days' });
  await dialog.getByTestId('review-save').click();
  await expect(dialog.getByTestId('review-status').getByTestId('review-badge')).toHaveText('Not verified yet');
  await page.screenshot({ path: OUT + 'review-dialog.png' });
  await page.keyboard.press('Escape');
  await expect(dialog).toHaveCount(0);
  await expect(page.getByTestId('document-review')).toContainText(`Owner: ${MILO}`);

  const detail = await reviewOf(rhea, policy.id);
  expect(detail.review).toMatchObject({ state: 'Due', owner: { name: MILO }, verifiedAt: null });

  // The worker's sweep reminds Milo; nobody else.
  await expect.poll(async () => (await reminders(milo)).length, { timeout: 30_000 }).toBe(1);
  const [reminder] = await reminders(milo);
  expect(reminder.text).toContain("you own it, and it hasn't been verified yet");
  expect(reminder.url).toBe(`/w/${team}/d/${policy.id}?review=open`);
  expect(await reminders(rhea)).toEqual([]);
});

test("the project's documents filter what's due for review", async () => {
  await page.goto(`${APP}/w/${team}/projects/${projectId}`);
  const list = page.getByTestId('documents');
  await expect(list.getByTestId('document-title')).toHaveCount(2);
  await expect(page.getByTestId('documents-filter-due')).toContainText('1');
  await page.getByTestId('documents-filter-due').click();
  await expect(page.getByTestId('documents-filter-due')).toHaveAttribute('aria-pressed', 'true');
  await expect(list.getByTestId('document-title')).toHaveText([policy.title]);
  await expect(list.getByTestId('review-badge')).toHaveText(['Not verified yet']);
  await page.screenshot({ path: OUT + 'review-filter.png' });
  await page.getByTestId('documents-filter-all').click();
  await expect(list.getByTestId('document-title')).toHaveCount(2);
});

test("the owner verifies from the reminder's link, which marks the reminder read", async ({ browser }) => {
  const [reminder] = await reminders(milo);
  const { page: mine } = await signIn(browser, 'milo', { path: reminder.url });
  const dialog = mine.getByTestId('review-dialog');
  await expect(dialog).toBeVisible();
  await dialog.getByTestId('review-note').fill('Checked against the billing page');
  await dialog.getByTestId('review-verify').click();
  await expect(dialog.getByTestId('review-status').getByTestId('review-badge')).toHaveText('Verified');
  await expect(dialog.getByTestId('review-history')).toContainText(MILO);
  await expect(dialog.getByTestId('review-history')).toContainText('Checked against the billing page');
  // A Member verifies, but only Owners and Admins change the owner and the interval.
  await expect(dialog.getByTestId('review-owner')).toHaveCount(0);
  await expect(dialog.getByTestId('review-settings')).toContainText(`Owned by ${MILO}.`);
  await mine.keyboard.press('Escape');
  await expect(mine).not.toHaveURL(/review=open/);
  await expect(mine.getByTestId('document-review')).toContainText('Verified');
  await expect(mine.getByTestId('document-review')).toContainText(`by ${MILO}`);

  await expect.poll(async () => (await reminders(milo)).length).toBe(0);
  const detail = await reviewOf(milo, policy.id);
  expect(detail.review).toMatchObject({ state: 'Verified', verifiedBy: { name: MILO }, changedSinceVerified: false });
  expect(detail.verifications.map((v) => v.note)).toEqual(['Checked against the billing page']);
  await mine.context().close();
});

test("a Viewer sees the review but can't verify it, and only Owners and Admins assign", async () => {
  const seen = await reviewOf(wren, policy.id);
  expect(seen).toMatchObject({ canVerify: false, canAssign: false, review: { state: 'Verified' } });
  expect((await wren.call('POST', `${base(policy.id)}/verify`, {})).status).toBe(403);
  expect((await wren.call('PUT', base(policy.id), { ownerUserId: null, intervalDays: null })).status).toBe(403);
  expect((await milo.call('PUT', base(policy.id), { ownerUserId: null, intervalDays: null })).status).toBe(403);
  // Nor can a Viewer own one.
  const wrenId = await wren.userId();
  expect((await rhea.call('PUT', base(hours.id), { ownerUserId: wrenId, intervalDays: null })).status).toBe(400);
  // A document nobody reviews has no review yet.
  expect((await reviewOf(wren, hours.id)).review).toBeNull();
});

test('an edit after the verification shows Edited since', async () => {
  await openEditor(page, team, policy.id);
  const paragraph = page.locator('.ProseMirror p').last();
  const box = (await paragraph.boundingBox())!;
  await paragraph.click({ position: { x: box.width - 2, y: 8 } });
  await page.keyboard.type(' Store credit after that.');
  await expect.poll(async () => (await reviewOf(rhea, policy.id)).review?.changedSinceVerified, { timeout: 30_000 }).toBe(true);
  await page.reload();
  await expect(page.getByTestId('review-changed-badge')).toHaveText('Edited since');
  await page.screenshot({ path: OUT + 'review-edited-since.png' });
});

test('the public page says when it was last verified, without a name', async ({ browser }) => {
  const published = await rhea.put<{ url: string }>(`/workspaces/${team}/documents/${policy.id}/public-page`, {});
  const token = published.url.split('/p/')[1];
  const context = await browser.newContext();
  const reader = await context.newPage();
  await reader.goto(`${APP}/p/${token}`);
  await expect(reader.getByTestId('public-title')).toHaveText(policy.title);
  await expect(reader.getByTestId('public-verified')).toBeVisible();
  await expect(reader.getByTestId('public-page')).not.toContainText('Milo');
  const view = await (await fetch(`${APP}/api/public/${token}`)).json();
  expect(view.lastVerifiedAt).toBeTruthy();
  expect(JSON.stringify(view)).not.toContain('Milo');
  await context.close();
});

test('weekly checks: turned on in the project, the first corrects a document and tells its owner', async () => {
  const prices = await rhea.createDocument(team, projectId, `Prices ${RUN}`, '# Prices\n\nStarter costs $12 a month.');
  await rhea.put(base(prices.id), { ownerUserId: await milo.userId(), intervalDays: null });
  await stub('/_example/page', { name: `weekly${RUN}`, html: '<html><body><main><p>Starter costs $15 per month.</p></main></body></html>' });
  await rhea.post(`/workspaces/${team}/projects/${projectId}/sources`, {
    connectorType: 'WebPage',
    name: 'Pricing page',
    connectionConfig: JSON.stringify({ url: `http://connector-stub:8080/example/pages/weekly${RUN}` }),
    checkInterval: 'Daily',
  });

  await page.goto(`${APP}/w/${team}/projects/${projectId}?tab=settings`);
  await page.getByTestId('project-weekly-checks').check();
  await page.getByTestId('project-review-save').click();
  await expect(page.getByTestId('project-review-save')).toBeDisabled();

  // Nobody has edited the prices for a while; the project's other documents are still being written.
  psql(`update documents set last_edited_at = now() - interval '2 hours', created_at = now() - interval '2 hours' where id = '${prices.id}'`);
  type Waiting = { author: { kind: string; userId: string | null; name: string }; summary: string };
  const waiting = () => rhea.get<Waiting[]>(`/workspaces/${team}/documents/${prices.id}/suggestions?status=Pending`);
  await expect.poll(async () => (await waiting()).length, { timeout: 60_000 }).toBe(1);
  expect((await waiting())[0]).toMatchObject({
    author: { kind: 'Agent', userId: null, name: 'Weekly check' },
    summary: 'Corrected by the stub model.',
  });
  // The suggestion is there a moment before its owner hears of it.
  const told = async () =>
    (await milo.get<{ items: Notification[] }>('/notifications?unread=true')).items.filter((n) => n.documentId === prices.id).map((n) => n.kind);
  await expect.poll(told, { timeout: 15_000 }).toContain('ChangesWaiting');

  await page.goto(`${APP}/w/${team}/d/${prices.id}?review=open`);
  await expect(page.getByTestId('review-checked')).toContainText('Last checked against its sources');
});
