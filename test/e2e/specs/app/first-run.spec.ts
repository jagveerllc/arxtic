// The first run (home's one question), with the stub model and the connector stub's pages, as one new team's Owner:
//
//   1. An empty workspace asks what should stay up to date; what isn't an address is refused in place. Show me a sample
//      makes the project and the sample document, whose change arrives by itself with its source.
//   2. Home still asks, without the sample, and a link makes a document in the same project that reads the page; then
//      home is the usual page.
//   3. Live section is in the slash menu; a link added in its form shows how the page starts before the section is made.
//   4. The gallery makes a template's sample at once. A link to a template opens its form, where an optional source can
//      be left out, with the sections that read only it.
import { expect, test, type Page } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import { stub } from '../../lib/connectors.ts';
import { openEditor, settle } from '../../lib/editor.ts';
import { APP, OUT, RUN } from '../../lib/env.ts';
import { pendingSuggestion, sections } from '../../lib/live.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

const nora = new Api('nora');
const PLANS = `plans${RUN}`;
const PAGE = `http://connector-stub:8080/example/pages/${PLANS}`;
let team = '';
let page: Page;

test.beforeAll(async ({ browser }) => {
  await nora.provision();
  team = (await nora.createTeam(`First run ${RUN}`)).slug;
  await stub('/_example/page', { name: PLANS, html: '<html><body><main><h1>Plans</h1><p>Starter costs $10 per month.</p></main></body></html>' });
  ({ page } = await signIn(browser, 'nora', { path: `/w/${team}` }));
});

const documentId = () => page.url().split('/d/')[1]!;

test('an empty workspace asks what should stay up to date, and the sample shows a change with its source', async () => {
  await expect(page.getByTestId('start-card')).toBeVisible();
  await expect(page.getByTestId('needs-review')).toHaveCount(0);
  await page.getByTestId('start-link').fill('our pricing page');
  await page.getByTestId('start-submit').click();
  await expect(page.getByTestId('start-problem')).toBeVisible();
  await page.screenshot({ path: OUT + 'first-run.png' });

  await page.getByTestId('start-sample').click();
  await expect(page).toHaveURL(/\/d\/[0-9a-f-]{36}$/, { timeout: 30_000 });
  await settle(page);
  await expect(page.getByTestId('live-title')).toHaveText(['How we win', 'Pricing', 'What they shipped']);
  const pricing = (await sections(nora, team, documentId())).find((s) => s.title === 'Pricing')!;
  const change = await pendingSuggestion(nora, team, documentId(), pricing.id);
  expect(change.edits[0]!.citations[0]).toMatchObject({ name: 'Acme Desk pricing page', verified: true });
  await expect(page.getByTestId('live-state').nth(1)).toHaveText('1 change waiting', { timeout: 30_000 });
  await page.screenshot({ path: OUT + 'first-run-sample.png' });
});

test('a link makes a document that reads the page, and home is the usual page from then on', async () => {
  await page.goto(`${APP}/w/${team}`);
  await expect(page.getByTestId('start-card')).toBeVisible();
  await expect(page.getByTestId('start-sample')).toHaveCount(0);
  await page.getByTestId('start-link').fill(PAGE);
  await page.getByTestId('start-submit').click();
  await expect(page).toHaveURL(/\/d\/[0-9a-f-]{36}$/, { timeout: 30_000 });
  await settle(page);
  await expect(page.getByTestId('live-title')).toHaveText('What it says');
  const [facts] = await sections(nora, team, documentId());
  const change = await pendingSuggestion(nora, team, documentId(), facts!.id);
  expect(change.edits[0]!.citations[0]!.verified).toBe(true);
  expect(await nora.get<unknown[]>(`/workspaces/${team}/projects`)).toHaveLength(1);

  await page.goto(`${APP}/w/${team}`);
  await expect(page.getByTestId('needs-review')).toBeVisible();
  await expect(page.getByTestId('start-card')).toHaveCount(0);
});

test('a link added in the live section form shows how the page starts', async () => {
  const [project] = await nora.get<{ id: string }[]>(`/workspaces/${team}/projects`);
  await openEditor(page, team, (await nora.createDocument(team, project!.id, 'Our own')).id);
  await page.locator('.ProseMirror').click();
  await page.keyboard.type('/');
  await expect(page.getByTestId('slash-menu').getByRole('option').first()).toContainText('Live section');
  await page.keyboard.press('Enter');
  await page.getByTestId('section-url').fill(`${PAGE}?again`);
  await page.getByTestId('section-add-url').click();
  await expect(page.getByTestId('section-source-added')).toContainText('Starter costs $10 per month.', { timeout: 30_000 });
  await page.screenshot({ path: OUT + 'first-run-form.png' });
});

test('the gallery makes a sample at once, and a link to a template opens its form, where a source can be left out', async () => {
  await page.goto(`${APP}/w/${team}/templates`);
  const card = page.getByTestId('template-card').filter({ hasText: 'Vendor register entry' });
  await card.getByTestId('show-sample').scrollIntoViewIfNeeded();
  await page.screenshot({ path: OUT + 'templates-gallery.png' });
  await card.getByTestId('show-sample').click();
  await expect(page).toHaveURL(/\/d\/[0-9a-f-]{36}$/, { timeout: 30_000 });
  await settle(page);
  await expect(page.getByTestId('live-title')).toHaveText(['Our decision', 'Terms', 'Subprocessors', 'Personal data', 'Record of changes']);
  await expect(page.locator('.ProseMirror')).toContainText('Acme Mail');

  await page.goto(`${APP}/templates/help-article`);
  const dialog = page.getByTestId('template-dialog');
  await expect(dialog).toBeVisible();
  await expect(page).toHaveURL(`${APP}/w/${team}/templates`);
  await dialog.getByTestId('slot-field-productPage-url').fill(PAGE);
  await dialog.getByTestId('slot-none-releaseNotes').click();
  await page.screenshot({ path: OUT + 'template-optional.png' });
  await dialog.getByTestId('template-create').click();
  await expect(page).toHaveURL(/\/d\/[0-9a-f-]{36}$/, { timeout: 30_000 });
  await settle(page);
  const steps = (await sections(nora, team, documentId())).find((s) => s.title === 'Steps')!;
  expect(steps.inputs).toEqual([expect.objectContaining({ kind: 'Source' })]);
});
