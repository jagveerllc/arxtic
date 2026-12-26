// Workspaces from Accounts (docs/workspaces.md): the switcher lists them; the plan's project limit, a workspace whose plan
// leaves Arxtic out, and roles apply; a workspace is managed in Accounts; and a new role or a removal arrives with the
// next token.
import { expect, test, type Page } from '@playwright/test';
import { accounts } from '../../lib/accounts.ts';
import { Api, type Workspace } from '../../lib/api.ts';
import { editorText, openEditor } from '../../lib/editor.ts';
import { ACCOUNTS, APP, OUT, RUN } from '../../lib/env.ts';
import { signIn } from '../../lib/session.ts';

test.describe.configure({ mode: 'serial' });

const bess = new Api('bess'); // Owner of both Teams
const bob = new Api('bob');
let personal: Workspace;
let acme: Workspace;
let without: Workspace;
let page: Page;
let documentId = '';
const toast = () => page.locator('app-toast-container');

async function createProject(name: string) {
  await page.getByTestId('create-project').click();
  await page.locator('app-create-project-dialog input[type="text"]').fill(name);
  await page.locator('app-create-project-dialog').getByRole('button', { name: 'Create Project' }).click();
}

test.beforeAll(async ({ browser }) => {
  await Promise.all([bess, bob].map((person) => person.provision()));
  personal = await bob.personal();
  await accounts('PATCH', `/workspaces/${personal.externalId}`, { limits: { projects: 1 } });
  acme = await bess.createTeam(`Acme ${RUN}`);
  await bess.setMember(acme.slug, bob, 'admin');
  without = await bess.createTeam(`Elsewhere ${RUN}`);
  await bess.setMember(without.slug, bob, 'member');
  await accounts('PATCH', `/workspaces/${without.externalId}`, { included: false });
  ({ page } = await signIn(browser, 'bob'));
});

test('the switcher lists the workspaces, the personal one first; Create team opens Accounts', async () => {
  await expect(page).toHaveURL(new RegExp(`/w/${personal.slug}$`));
  await page.getByTestId('workspace-switcher').click();
  for (const { slug } of [personal, acme, without]) await expect(page.getByTestId(`switch-${slug}`)).toBeVisible();
  await expect(page.locator('[data-testid^="switch-"]').first()).toHaveAttribute('data-testid', `switch-${personal.slug}`);
  await expect(page.getByTestId('create-team')).toHaveAttribute('href', new RegExp(`^${ACCOUNTS}/`));
  await page.screenshot({ path: OUT + 'switcher.png' });
  await page.getByTestId(`switch-${acme.slug}`).click();
  await expect(page).toHaveURL(new RegExp(`/w/${acme.slug}$`));
  await page.goto(`${APP}/`);
  await expect(page).toHaveURL(new RegExp(`/w/${acme.slug}$`));
});

test("the plan's limit applies: one project in the personal workspace, then a refusal with an Upgrade link", async () => {
  await page.goto(`${APP}/w/${personal.slug}/projects`);
  await expect(page.getByTestId('projects-summary')).toBeVisible();
  // The personal workspace keeps its project across runs on the same stack.
  if ((await bob.get<unknown[]>(`/workspaces/${personal.slug}/projects`)).length === 0) {
    await createProject('Personal one');
    await expect(page).toHaveURL(/\/projects\/[0-9a-f-]{36}/);
    await page.goto(`${APP}/w/${personal.slug}/projects`);
  }
  await expect(page.getByTestId('project-card')).toHaveCount(1);
  await createProject('One too many');
  await expect(toast()).toContainText(/limit of 1 active project/);
  await expect(page.getByTestId('toast-link').first()).toHaveAttribute('href', new RegExp(`^${ACCOUNTS}/.*${personal.externalId}`));
  await page.screenshot({ path: OUT + 'limit.png' });
  await page.keyboard.press('Escape');
});

test('a workspace whose plan leaves Arxtic out says so', async () => {
  await page.goto(`${APP}/w/${without.slug}`);
  await expect(page.getByTestId('not-included')).toBeVisible();
  await page.screenshot({ path: OUT + 'not-included.png' });
});

test('the workspace itself is managed in Accounts: its settings link there', async () => {
  await page.goto(`${APP}/w/${acme.slug}/settings`);
  await expect(page.getByTestId('manage-workspace')).toHaveAttribute('href', new RegExp(`^${ACCOUNTS}/.*${acme.externalId}`));
  await page.screenshot({ path: OUT + 'workspace-settings.png' });
});

test('an Admin creates a document from the project and writes in it', async () => {
  const project = await bob.project(acme.slug, 'Roadmap');
  await page.goto(`${APP}/w/${acme.slug}/projects/${project.id}`);
  await page.getByTestId('new-document').click();
  await expect(page).toHaveURL(/\/d\/[0-9a-f-]{36}$/);
  documentId = page.url().split('/d/')[1]!;
  await openEditor(page, acme.slug, documentId);
  await page.locator('.ProseMirror').click();
  await page.keyboard.type(`Written in ${RUN}.`);
  await expect.poll(() => bob.markdown(acme.slug, documentId), { timeout: 20_000 }).toContain(`Written in ${RUN}.`);
});

test('made a Viewer, bob reads but changes nothing', async ({ browser }) => {
  await bess.setMember(acme.slug, bob, 'viewer');
  const { page: viewer } = await signIn(browser, 'bob', { path: `/w/${acme.slug}/projects` });
  await expect(viewer.getByTestId('projects-summary')).toContainText("You're a Viewer here");
  await expect(viewer.getByTestId('create-project')).toHaveCount(0);

  await viewer.getByTestId('project-card').first().click();
  await expect(viewer.getByTestId('tab-documents')).toBeVisible();
  await expect(viewer.getByTestId('new-document')).toHaveCount(0);
  await expect(viewer.getByTestId('import-markdown')).toHaveCount(0);
  await viewer.getByTestId('tab-settings').click();
  await expect(viewer.getByTestId('viewer-note')).toBeVisible();
  // Every settings form is read-only for a Viewer; Export, which Viewers may use (C48.1), sits between them.
  await expect(viewer.locator('fieldset[disabled]')).toHaveCount(2);
  await expect(viewer.locator('fieldset:not([disabled])')).toHaveCount(0);
  await expect(viewer.getByTestId('settings-export')).toBeEnabled();
  await expect(viewer.getByTestId('settings-import')).toHaveCount(0);
  await viewer.screenshot({ path: OUT + 'viewer.png' });

  await openEditor(viewer, acme.slug, documentId);
  await expect(viewer.getByTestId('save-status')).toHaveText('View only');
  expect(await editorText(viewer)).toContain(`Written in ${RUN}.`);
  expect((await bob.call('PUT', `/workspaces/${acme.slug}/documents/${documentId}`, { title: 'x' })).status).toBe(403);
});

test('removed from the Team, bob finds nothing of it', async () => {
  await bess.removeMember(acme.slug, bob);
  expect((await bob.workspaces()).map((w) => w.slug)).not.toContain(acme.slug);
  expect((await bob.call('GET', `/workspaces/${acme.slug}/projects`)).status).toBe(404);
  expect((await bob.call('GET', `/workspaces/${acme.slug}/documents/${documentId}`)).status).toBe(404);
});
