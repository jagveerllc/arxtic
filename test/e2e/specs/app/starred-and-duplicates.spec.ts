// A person's starred and recent documents (CONTRACTS C12.1) and Duplicate (C12): stars from the editor's top bar (the
// More menu on a phone) show on home and in the sidebar, each person's own (a Viewer stars too); opening a document
// puts it first under "Opened by you"; nothing scrolls sideways on a phone; the trash takes a document out of both
// lists and a restore brings its star back. Duplicate copies the accepted text, the brief and the live sections (same
// settings and inputs, asking first) into another project, and opens the copy; Viewers and the trash are refused.
import { expect, test, type Page } from '@playwright/test';
import { Api, type DocumentDetail } from '../../lib/api.ts';
import { openEditor } from '../../lib/editor.ts';
import { APP, OUT, RUN } from '../../lib/env.ts';
import { blockIds, sections, type LiveSection } from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

const stella = new Api('stella');
const dora = new Api('dora');
let team = '';
let projectId = '';
let otherProjectId = '';
let brief: DocumentDetail;
let notes: DocumentDetail;
let page: Page;

type Summary = { id: string; title: string };
const starred = (api: Api) => api.get<Summary[]>(`/workspaces/${team}/documents/starred`);
const recent = (api: Api) => api.get<Summary[]>(`/workspaces/${team}/documents/recent`);

test.beforeAll(async ({ browser }) => {
  await stella.provision();
  await dora.provision();
  team = (await stella.createTeam(`Starred ${RUN}`)).slug;
  await stella.setMember(team, dora, 'viewer');
  projectId = (await stella.project(team, 'Briefs')).id;
  otherProjectId = (await stella.project(team, 'Archive copies')).id;
  brief = await stella.createDocument(team, projectId, `Market brief ${RUN}`, '# Market brief\n\n## Pricing\n\nStarter is $12.\n\n## Notes\n\nKept by hand.');
  notes = await stella.createDocument(team, projectId, `Meeting notes ${RUN}`, 'Agenda for Monday.');
  ({ page } = await signIn(browser, 'stella', { path: `/w/${team}` }));
});

test('a star from the editor shows on home and in the sidebar, and the document opened is first under Opened by you', async () => {
  await openEditor(page, team, brief.id);
  const star = page.getByTestId('star-document');
  await expect(star).toHaveAttribute('aria-pressed', 'false');
  await star.click();
  await expect(star).toHaveAttribute('aria-pressed', 'true');
  await expect.poll(async () => (await starred(stella)).map((d) => d.id)).toEqual([brief.id]);
  await expect.poll(async () => (await recent(stella)).map((d) => d.id)).toEqual([brief.id]);

  await page.goto(`${APP}/w/${team}`);
  await expect(page.getByTestId('starred-documents').getByTestId('document-title')).toHaveText([brief.title]);
  await expect(page.getByTestId('sidebar-starred').getByRole('link')).toHaveText([brief.title]);
  await expect(page.getByTestId('recent-opened')).toHaveAttribute('aria-pressed', 'true');
  await expect(page.getByTestId('recent-documents').getByTestId('document-title')).toHaveText([brief.title]);
  await page.getByTestId('recent-edited').click();
  await expect(page.getByTestId('recent-documents').getByTestId('document-title')).toHaveText([notes.title, brief.title]);
  await page.screenshot({ path: OUT + 'home-starred.png' });

  // The sidebar's star opens the document.
  await page.getByTestId('sidebar-starred').getByRole('link', { name: brief.title }).click();
  await expect(page).toHaveURL(new RegExp(`/d/${brief.id}$`));
});

test('on a phone nothing scrolls sideways, and the star moves into the More menu', async ({ browser }) => {
  const { page: phone } = await signIn(browser, 'stella', {
    path: `/w/${team}`,
    context: { viewport: { width: 390, height: 844 }, hasTouch: true },
  });
  const sideways = () => phone.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
  await expect(phone.getByTestId('recent-views')).toBeVisible();
  expect(await sideways()).toBeLessThanOrEqual(0);
  await phone.screenshot({ path: OUT + 'home-starred-phone.png' });

  await openEditor(phone, team, brief.id);
  expect(await sideways()).toBeLessThanOrEqual(0);
  await expect(phone.getByTestId('star-document')).toBeHidden();
  // It opens for reading; Edit makes it writable.
  await expect(phone.locator('.ProseMirror')).toHaveAttribute('contenteditable', 'false');
  await phone.getByTestId('mode-edit').click();
  await expect(phone.locator('.ProseMirror')).toHaveAttribute('contenteditable', 'true');
  expect(await sideways()).toBeLessThanOrEqual(0);
  await phone.getByTestId('more-menu').click();
  await expect(phone.getByTestId('star-document-menu')).toHaveText('Remove the star');
  await phone.getByTestId('star-document-menu').click();
  await expect.poll(async () => await starred(stella)).toEqual([]);
  await phone.getByTestId('more-menu').click();
  await phone.getByTestId('star-document-menu').click();
  await expect.poll(async () => (await starred(stella)).map((d) => d.id)).toEqual([brief.id]);
});

test("stars are each person's own: a Viewer stars too, and nobody else sees it", async () => {
  expect(await starred(dora)).toEqual([]);
  expect((await dora.call('PUT', `/workspaces/${team}/documents/${notes.id}/star`)).status).toBe(200);
  expect((await starred(dora)).map((d) => d.id)).toEqual([notes.id]);
  expect((await starred(stella)).map((d) => d.id)).toEqual([brief.id]);
  expect((await dora.call('DELETE', `/workspaces/${team}/documents/${notes.id}/star`)).status).toBe(204);
  expect((await dora.call('DELETE', `/workspaces/${team}/documents/${notes.id}/star`)).status).toBe(204);
  expect(await starred(dora)).toEqual([]);
});

test('the trash takes a document out of both lists; restored, its star is back', async () => {
  expect((await stella.call('DELETE', `/workspaces/${team}/documents/${brief.id}`)).status).toBe(204);
  expect(await starred(stella)).toEqual([]);
  expect(await recent(stella)).toEqual([]);
  // Starred before it went to the trash: starring it again changes nothing. One that wasn't can't be starred there.
  expect((await stella.call('PUT', `/workspaces/${team}/documents/${brief.id}/star`)).status).toBe(200);
  expect((await stella.call('DELETE', `/workspaces/${team}/documents/${notes.id}`)).status).toBe(204);
  expect((await stella.call('PUT', `/workspaces/${team}/documents/${notes.id}/star`)).status).toBe(409);
  expect((await stella.call('POST', `/workspaces/${team}/documents/${notes.id}/duplicate`)).status).toBe(409);

  await page.goto(`${APP}/w/${team}/trash`);
  await page.getByTestId('document-row').filter({ hasText: brief.title }).getByTestId('restore').click();
  await expect(page.getByTestId('sidebar-starred').getByRole('link')).toHaveText([brief.title]);
  expect((await starred(stella)).map((d) => d.id)).toEqual([brief.id]);
});

test('Duplicate copies the text, the brief and the live sections into another project, asking first', async () => {
  await stella.put(`/workspaces/${team}/documents/${brief.id}`, { brief: 'For the pricing team.' });
  const sourceId = (
    await stella.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'Manual',
      name: 'Price list',
      connectionConfig: 'Starter is $14 from January.',
    })
  ).id;
  const ids = await blockIds(stella, team, brief);
  const original = await stella.post<LiveSection>(`/workspaces/${team}/documents/${brief.id}/sections`, {
    title: 'Pricing',
    instruction: 'The current plan prices.',
    inputs: [{ kind: 'Source', sourceId }],
    placement: { wrapBlocks: [ids[1], ids[2]] },
  });
  await stella.put(`/workspaces/${team}/sections/${original.id}`, { changes: 'ApplyAutomatically' });

  // Viewers can't.
  expect((await dora.call('POST', `/workspaces/${team}/documents/${brief.id}/duplicate`)).status).toBe(403);

  await openEditor(page, team, brief.id);
  await page.getByTestId('more-menu').click();
  await page.getByTestId('duplicate-document').click();
  const dialog = page.getByTestId('duplicate-dialog');
  await expect(dialog.getByTestId('duplicate-title')).toHaveValue(`Copy of ${brief.title}`);
  await dialog.getByTestId('duplicate-project').selectOption(otherProjectId);
  await page.screenshot({ path: OUT + 'duplicate-dialog.png' });
  await dialog.getByTestId('duplicate-submit').click();
  await expect(page).not.toHaveURL(new RegExp(`/d/${brief.id}$`));
  await expect(page).toHaveURL(/\/d\/[0-9a-f-]{36}$/);
  await expect(page.getByTestId('save-status')).toHaveText('Saved', { timeout: 30_000 });
  await expect(page.locator('.ProseMirror')).toContainText('Starter is $12.');
  const copyId = page.url().split('/d/')[1]!;

  const copy = await stella.document(team, copyId);
  expect(copy).toMatchObject({ title: `Copy of ${brief.title}`, projectId: otherProjectId, brief: 'For the pricing team.' });
  const [copied] = await sections(stella, team, copyId);
  expect(copied).toMatchObject({
    documentId: copyId,
    title: 'Pricing',
    instruction: 'The current plan prices.',
    mode: 'KeepCurrent',
    changes: 'AskFirst',
    inputs: [expect.objectContaining({ kind: 'Source', sourceId })],
  });
  expect(copied!.id).not.toBe(original.id);
  const markdown = await stella.markdown(team, copyId);
  expect(markdown).toMatch(new RegExp(`<!-- live:${copied!.id} -->\\s*## Pricing\\s*Starter is \\$12\\.\\s*<!-- /live -->`));
  expect(markdown).toContain('Kept by hand.');

  // The original keeps its own section and settings.
  const [kept] = await sections(stella, team, brief.id);
  expect(kept).toMatchObject({ id: original.id, changes: 'ApplyAutomatically' });
  expect(await stella.markdown(team, brief.id)).toContain(`<!-- live:${original.id} -->`);
});

test('the More menu moves a document to another project, and to the trash', async () => {
  const plan = await stella.createDocument(team, projectId, 'Plan to move', 'Moves along.');
  await openEditor(page, team, plan.id);
  await page.getByTestId('more-menu').click();
  await page.getByTestId('move-document').click();
  await page.getByTestId('move-project').selectOption(otherProjectId);
  await page.getByTestId('move-submit').click();
  await expect(page.getByTestId('move-dialog')).toHaveCount(0);
  expect(await stella.document(team, plan.id)).toMatchObject({ projectId: otherProjectId });
  await expect(page.locator('.ProseMirror')).toContainText('Moves along.');

  await page.getByTestId('more-menu').click();
  await page.getByTestId('trash-document').click();
  await page.getByRole('alertdialog').getByRole('button', { name: 'Move to trash' }).click();
  await expect(page).toHaveURL(new RegExp(`/projects/${otherProjectId}`));
  await page.goto(`${APP}/w/${team}/trash`);
  await expect(page.getByTestId('document-row').filter({ hasText: plan.title })).toBeVisible();
});
